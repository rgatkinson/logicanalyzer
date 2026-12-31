using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.IO.Ports;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Threading.Tasks;
using static System.Collections.Specialized.BitVector32;

namespace SharedDriver
{
    public class MultiAnalyzerDriver : AnalyzerDriverBase
    {

        /*
         
        VID/PID: 1902/3020
        Windows: HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\usbser\Enum
                 HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Enum\USB\VID_1209&PID_3020&MI_00

        Linux:   /sys/bus/usb/devices/x-y
                 /sys/bus/usb/devices/x-y:1-0/tty
         */

        #region Properties
        public override bool IsCapturing { get { return capturing; } }
        public override bool IsNetwork { get { return false; } }
        public override string? DeviceVersion { get { return version; } }
        public override int ChannelCount { get { return connectedDevices.Min(d => d.ChannelCount) * connectedDevices.Length; } }
        public override int MaxFrequency { get { return connectedDevices.Min(d => d.MaxFrequency); } }
        public override int MinFrequency { get { return connectedDevices.Max(d => d.MinFrequency); } }
        public override int BufferSize { get { return connectedDevices.Min(d => d.BufferSize); } }
        public override int BlastFrequency
        {
            get
            {
                return 0;
            }
        }
        public override AnalyzerDriverType DriverType
        {
            get
            {
                return AnalyzerDriverType.Multi;
            }
        }
        #endregion

        #region Events
        public override event EventHandler<CaptureEventArgs>? CaptureCompleted;
        #endregion

        #region Variables

        //Multidevice variables
        LogicAnalyzerDriver[] connectedDevices;
        deviceCapture[]? tempCapture;
        CaptureSession? sourceSession;

        // Whether the capture running is taken as a chained history capture: asked for, or chosen by ChainedHistoryFits
        bool captureHistory;

        object locker = new object();

        //General data
        bool capturing = false;
        string? version;

        //Optional callback
        private Action<CaptureEventArgs>? currentCaptureHandler;
        #endregion

        public MultiAnalyzerDriver(string[] ConnectionStrings) //First connection string must belong to the master device
        {
            if (ConnectionStrings == null || ConnectionStrings.Length < 2 || ConnectionStrings.Length > 5)
                throw new ArgumentOutOfRangeException(nameof(ConnectionStrings), $"Invalid devices specified, 2 to 5 connection strings must be provided");

            int pos = 0;
            connectedDevices = new LogicAnalyzerDriver[ConnectionStrings.Length];

            try
            {
                for (pos = 0; pos < ConnectionStrings.Length; pos++)
                {
                    connectedDevices[pos] = new LogicAnalyzerDriver(ConnectionStrings[pos]);
                }
                foreach (var dev in connectedDevices)
                    dev.CaptureCompleted += Dev_CaptureCompleted;


            }
            catch (Exception ex)
            {
                for (int buc = 0; buc < connectedDevices.Length; buc++)
                {
                    if (connectedDevices[buc] != null)
                        connectedDevices[buc].Dispose();
                }

                // With the device's reason, such as a firmware version that is not supported (U2)
                throw new DeviceConnectionException($"Error connecting to device {ConnectionStrings[pos]}: {ex.Message}", ex);
            }

            DeviceVersion? masterVersion = null;

            // By index: Tag is set only when a capture starts, so it named no device here (F49)
            for (int devIndex = 0; devIndex < connectedDevices.Length; devIndex++)
            {
                var device = connectedDevices[devIndex];

                var devVer = VersionValidator.GetVersion(device.DeviceVersion);

                if (!devVer.IsValid)
                {
                    Dispose();
                    throw new DeviceConnectionException($"Device {ConnectionStrings[devIndex]}: {VersionValidator.GetProblem(devVer, device.DeviceVersion)}");
                }

                if (masterVersion == null)
                    masterVersion = devVer;
                else
                {
                    if (masterVersion.Major != devVer.Major || masterVersion.Minor != devVer.Minor)
                    {
                        Dispose();
                        throw new DeviceConnectionException($"Different device versions found. Master version: V{masterVersion.Major}_{masterVersion.Minor}, device {ConnectionStrings[devIndex]} version: V{devVer.Major}_{devVer.Minor}.");
                    }
                }
            }

            if (masterVersion == null)
                throw new DeviceConnectionException("No devices found.");

            version = $"MULTI_ANALYZER_{masterVersion.Major}_{masterVersion.Minor}";
        }

        #region Breadbox extensions

        // A chained history capture's reserve (I20): each slave takes this many more pre-trigger samples than asked, so that
        // Dev_CaptureCompleted can move its samples to line up with the master's however far after the master's trigger
        // sample the chain line rose (CaptureStatus.TriggerInputOffset). The firmware looks back at most HISTORY_REFINE_WINDOW
        // (32) samples from that rise for the trigger's own edge or pattern, so the offset is at most that
        const int HistoryChainReserve = 32;

        // A chained history capture's slaves, lined up on the chain line's rise, come out this late against the master: 2.0 ns
        // at 200 MS/s and 2.1 ns at 400 MS/s, measured on two chained boards against one signal, either board the master (the
        // bias changed sign with the roles, so it is the slave's, not a board's or the signal's; plan, Phase 1 "Progress",
        // step 32). Its cause is not known. Taken off in whole samples (Dev_CaptureCompleted): one at 400 MS/s, none at 200
        // and below. A slave takes HistoryChainLateReserve more post-trigger samples to leave room for it
        const double HistoryChainSlaveLateNs = 2.0;
        const int HistoryChainLateReserve = 2;

        // Whether EnableBreadboxExtensions found the extensions on every device
        bool extensions;

        // Turns on the Breadbox extensions on every device, as LogicAnalyzerDriver.EnableBreadboxExtensions does on one
        // (I20): captures then end with each device's status block, can have a timeout, and can be history captures
        // (SupportsHistory). True only if every device has them
        public bool EnableBreadboxExtensions()
        {
            bool all = true;

            foreach (var dev in connectedDevices)
                all &= dev.EnableBreadboxExtensions();

            extensions = all;
            return all;
        }

        // The master's extensions, once EnableBreadboxExtensions has found them on every device
        public BreadboxInfo? Breadbox { get { return extensions ? connectedDevices[0].Breadbox : null; } }

        // Every device's firmware build, the master's first; null for one that does not say (before firmware 7.0)
        public string?[] Builds { get { return connectedDevices.Select(d => d.Breadbox?.Build).ToArray(); } }

        // Sets every device's system clock, as LogicAnalyzerDriver.SetSystemClock does one's (I15). If one of them refuses it,
        // all go back to the nominal, as they must not sample at different rates, and it returns false
        public bool SetSystemClock(uint hz)
        {
            if (!extensions || capturing)
                return false;

            if (connectedDevices.All(d => d.SetSystemClock(hz)))
                return true;

            foreach (var dev in connectedDevices)
                dev.SetSystemClock(0);

            return false;
        }

        // Every device's capture timeout (LogicAnalyzerDriver.CaptureTimeoutMs)
        public uint CaptureTimeoutMs
        {
            get { return connectedDevices[0].CaptureTimeoutMs; }
            set
            {
                foreach (var dev in connectedDevices)
                    dev.CaptureTimeoutMs = value;
            }
        }

        // Whether chained history captures (CaptureSession.History) can be taken: every device at protocol 6 (I20)
        public bool SupportsHistory { get { return extensions && connectedDevices.All(d => d.SupportsChainedHistory); } }

        // Whether the last capture started was taken as a chained history capture, asked for or not (ChainedHistoryFits)
        public bool CaptureIsHistory { get { return captureHistory; } }

        // Whether a Complex or Fast capture not asked to be a history capture is taken as one all the same (plan, Phase 1
        // "Progress", step 35). The stock chain offsets its slaves by the master's average trigger lag, and the Complex
        // trigger's loop leaves them -1 to +2 samples out (step 34); a chained history capture lines each slave up on the
        // chain line, which every board records, to within a sample (step 32). It gives the same samples, trigger sample
        // and pre-trigger count, so it is used whenever the extensions allow it and the settings are within its limits:
        // no bursts, the history rate, and the post-trigger samples within the device's wait. Otherwise the stock chain
        bool ChainedHistoryFits(CaptureSession Session, int[] Channels)
        {
            if (Session.History || !SupportsHistory || Session.LoopCount != 0 ||
                (Session.TriggerType != TriggerType.Complex && Session.TriggerType != TriggerType.Fast))
                return false;

            var limits = GetHistoryLimits(Channels);

            return Session.PreTriggerSamples >= limits.MinPreSamples &&
                   Session.PreTriggerSamples <= limits.MaxPreSamples &&
                   Session.PostTriggerSamples >= limits.MinPostSamples &&
                   Session.PostTriggerSamples <= limits.MaxPostSamples &&
                   Session.PreTriggerSamples + Session.PostTriggerSamples <= limits.MaxTotalSamples &&
                   Session.Frequency >= MinFrequency &&
                   Session.Frequency <= GetHistoryMaxFrequency(Channels) &&
                   Session.PostTriggerSamples <= GetHistoryMaxPostSamples(Session.Frequency);
        }

        // A chained history capture's limits: every device's, with the slaves' reserve taken from the pre-trigger samples
        // and from the total (MaxTotalSamples is MinPreSamples + MaxPostSamples)
        public CaptureLimits GetHistoryLimits(int[] Channels)
        {
            var split = SplitChannelsPerDevice(Channels);
            var limits = connectedDevices.Select((dev, idx) => dev.GetHistoryLimits(split[idx])).ToArray();

            return new CaptureLimits
            {
                MinPreSamples = limits.Max(l => l.MinPreSamples),
                MaxPreSamples = limits.Min(l => l.MaxPreSamples) - HistoryChainReserve - HistoryChainLateReserve,
                MinPostSamples = limits.Max(l => l.MinPostSamples),
                MaxPostSamples = limits.Min(l => l.MaxPostSamples) - HistoryChainReserve - HistoryChainLateReserve,
            };
        }

        // A chained history capture's highest rate: the lowest of the devices', each for its own channels
        public int GetHistoryMaxFrequency(int[] Channels)
        {
            var split = SplitChannelsPerDevice(Channels);
            return connectedDevices.Select((dev, idx) => dev.GetHistoryMaxFrequency(split[idx])).Min();
        }

        // The most post-trigger samples a chained history capture at this rate may have: the slaves take
        // HistoryChainLateReserve more
        public int GetHistoryMaxPostSamples(int Frequency)
        {
            return Math.Max(0, connectedDevices.Min(d => d.GetHistoryMaxPostSamples(Frequency)) - HistoryChainLateReserve);
        }

        #endregion

        #region Capture code

        public override CaptureError StartCapture(CaptureSession Session, Action<CaptureEventArgs>? CaptureCompletedHandler = null)
        {
            // The master's trigger program drives the chain line: a Complex or Fast trigger's always, and in a history capture
            // an Edge trigger's too (I20). Blast has none
            if (Session.TriggerType == TriggerType.Blast || (Session.TriggerType == TriggerType.Edge && !Session.History))
                return CaptureError.BadParams;

            if (Session.History && !SupportsHistory)
                return CaptureError.BadParams;

            try
            {
                if (capturing)
                    return CaptureError.Busy;

                // An empty list is bad parameters, not a device fault: Min() below would throw on it (F55)
                if (Session.CaptureChannels == null || Session.CaptureChannels.Length == 0)
                    return CaptureError.BadParams;

                var numChan = Session.CaptureChannels.Select(c => c.ChannelNumber).ToArray();
                bool history = Session.History || ChainedHistoryFits(Session, numChan);

                var captureLimits = history ? GetHistoryLimits(numChan) : GetLimits(numChan);
                var captureMode = GetCaptureMode(numChan);
                int maxFrequency = history ? GetHistoryMaxFrequency(numChan) : MaxFrequency;
                bool edge = Session.TriggerType == TriggerType.Edge;

                if (
                numChan.Min() < 0 ||
                numChan.Max() > ChannelCount - 1 ||
                // An Edge trigger on one of the master's channels; a pattern as the firmware checks it: a Fast pattern has at
                // most 5 bits, at any base, and every pattern ends by channel 16 (F45)
                (edge ? Session.TriggerChannel < 0 || Session.TriggerChannel > connectedDevices[0].ChannelCount - 1 :
                    Session.TriggerBitCount < 1 ||
                    Session.TriggerBitCount > (Session.TriggerType == TriggerType.Complex ? 16 : 5) ||
                    Session.TriggerChannel < 0 ||
                    Session.TriggerChannel > 15 ||
                    Session.TriggerChannel + Session.TriggerBitCount > 16) ||
                Session.PreTriggerSamples < captureLimits.MinPreSamples ||
                Session.PostTriggerSamples < captureLimits.MinPostSamples ||
                Session.PreTriggerSamples > captureLimits.MaxPreSamples ||
                Session.PostTriggerSamples > captureLimits.MaxPostSamples ||
                Session.PreTriggerSamples + Session.PostTriggerSamples > captureLimits.MaxTotalSamples ||
                Session.Frequency < MinFrequency ||
                Session.Frequency > maxFrequency ||
                (history && Session.PostTriggerSamples > GetHistoryMaxPostSamples(Session.Frequency))
                )
                    return CaptureError.BadParams;


                // One list per device, empty for a device with no channels, which is left idle (F48: so there may be fewer
                // channels than devices)
                int[][] channelsPerDevice = SplitChannelsPerDevice(numChan);

                if (channelsPerDevice[0].Length < 1)
                    return CaptureError.BadParams;

                // A slave's Edge capture triggers on the master's trigger output, which it sees as late after the pattern
                // as the master's own capture does: so its window is moved by the master's trigger lag (I20, F46; measured
                // on two chained boards, plan, Phase 1 "Progress", step 32). The master's driver places its own window.
                // A history capture's slaves are lined up afterwards instead (Dev_CaptureCompleted)
                int offset = history ? 0 : connectedDevices[0].TriggerLagSamples(Session.TriggerType, Session.Frequency);

                // The slaves' moved windows must fit too, or a slave refuses its request after the others have started (F47).
                // GetLimits leaves room for them, so this holds within the limits checked above
                if (Session.PreTriggerSamples + offset > captureLimits.MaxPreSamples ||
                    Session.PostTriggerSamples - offset < captureLimits.MinPostSamples)
                    return CaptureError.BadParams;

                tempCapture = new deviceCapture[connectedDevices.Length];

                for (int bc = 0; bc < tempCapture.Length; bc++)
                    tempCapture[bc] = new deviceCapture();

                currentCaptureHandler = CaptureCompletedHandler;
                sourceSession = Session;
                captureHistory = history;

                capturing = true;

                //Start capturing on all devices except master, master will be the last one to start
                for (int buc = 1; buc < channelsPerDevice.Length; buc++)
                {
                    var chan = channelsPerDevice[buc];

                    if (chan.Length == 0)
                    {
                        tempCapture[buc].Completed = true;
                        continue;
                    }

                    var devSes = Session.Clone();

                    devSes.CaptureChannels = new AnalyzerChannel[chan.Length];

                    for(int bChan = 0; bChan < chan.Length; bChan++)
                        devSes.CaptureChannels[bChan] = new AnalyzerChannel { ChannelNumber = chan[bChan] };

                    devSes.TriggerChannel = 24;
                    devSes.TriggerType = TriggerType.Edge;
                    devSes.LoopCount = 0;
                    devSes.MeasureBursts = false;
                    devSes.TriggerInverted = false;
                    devSes.History = history;

                    if (history)
                    {
                        // Triggered by the chain line itself, which it records in every sample and drives none of (I20): the
                        // reserve lets Dev_CaptureCompleted move its samples to line up with the master's
                        devSes.PreTriggerSamples = Session.PreTriggerSamples + HistoryChainReserve;
                        devSes.PostTriggerSamples = Session.PostTriggerSamples + HistoryChainLateReserve;
                    }
                    else
                    {
                        devSes.PreTriggerSamples = Session.PreTriggerSamples + offset;
                        devSes.PostTriggerSamples = Session.PostTriggerSamples - offset;
                    }

                    // The device's result slot (Dev_CaptureCompleted), which is its index: a count of the devices started
                    // put a later device in an idle one's slot, and its own was never completed (F42)
                    connectedDevices[buc].Tag = buc;
                    var err = connectedDevices[buc].StartCapture(devSes);

                    if (err != CaptureError.None)
                    {
                        StopCapture();
                        return err;
                    }
                }

                connectedDevices[0].Tag = 0;
                
                var chanMaster = channelsPerDevice[0];

                var masterSes = Session.Clone();
                masterSes.CaptureChannels = new AnalyzerChannel[chanMaster.Length];
                masterSes.History = history;

                for (int bChan = 0; bChan < chanMaster.Length; bChan++)
                    masterSes.CaptureChannels[bChan] = new AnalyzerChannel { ChannelNumber = chanMaster[bChan] };

                var errMaster = connectedDevices[0].StartCapture(masterSes);

                if (errMaster != CaptureError.None)
                {
                    StopCapture();
                    return errMaster;
                }

                return CaptureError.None;
            }
            catch { return CaptureError.UnexpectedError; }
        }

        public override bool StopCapture()
        {
            if (!capturing)
                return false;

            // All together: each device's stop can wait 2 s for its connection to be reopened, so one after another
            // a 4-device abort took about 8 s (F56)
            Parallel.ForEach(connectedDevices, dev => dev.StopCapture());

            capturing = false;

            return true;
        }

        private void Dev_CaptureCompleted(object? sender, CaptureEventArgs e)
        {
            if (!e.Success)
            {
                lock (locker)
                {
                    if (!capturing)
                        return;

                    // From here on the other devices' ends are ignored
                    capturing = false;
                    tempCapture = null;
                }

                // Not under the lock: a device that has just succeeded waits for it on the thread that its stop waits for
                Parallel.ForEach(connectedDevices, dev => dev.StopCapture());

                // With the device's status and reason, when it has them
                if (currentCaptureHandler != null)
                    currentCaptureHandler(new CaptureEventArgs { Success = false, Session = sourceSession, Status = e.Status, ErrorMessage = e.ErrorMessage });
                else if (CaptureCompleted != null)
                    CaptureCompleted(this, new CaptureEventArgs { Success = false, Session = sourceSession, Status = e.Status, ErrorMessage = e.ErrorMessage });

                return;
            }

            lock (locker)
            {
                if (!capturing)
                    return;

                int idx = (int)((sender as LogicAnalyzerDriver).Tag);

                tempCapture[idx].Session = e.Session;
                tempCapture[idx].Status = e.Status;
                tempCapture[idx].Completed = true;

                if (tempCapture.All(c => c.Completed))
                {
                    var maxChanPerDev = connectedDevices.Min(c => c.ChannelCount);
                    int total = sourceSession.PreTriggerSamples + sourceSession.PostTriggerSamples;

                    // Where each device's samples for the output begin: 0, but for a history capture's slaves (I20). Every
                    // device records the chain line, the master's trigger output: a slave's trigger sample is where it rose
                    // (its TriggerInputOffset, 0), the master's where its own edge or pattern began, TriggerInputOffset
                    // samples before the rise. So a slave's sample j is the master's j - (reserve + its offset - the master's),
                    // and HistoryChainSlaveLateNs later still
                    int[] starts = new int[tempCapture.Length];
                    string? problem = null;

                    if (captureHistory)
                    {
                        int? masterRise = tempCapture[0].Status?.TriggerInputOffset;
                        int late = (int)Math.Round(HistoryChainSlaveLateNs * sourceSession.Frequency / 1e9, MidpointRounding.AwayFromZero);

                        if (masterRise == null || masterRise < 0 || masterRise > HistoryChainReserve)
                            problem = $"The master's samples do not show where its trigger output rose (offset {masterRise?.ToString() ?? "none"})";

                        for (int buc = 1; buc < tempCapture.Length && problem == null; buc++)
                        {
                            if (tempCapture[buc].Session == null)
                                continue;

                            int? rise = tempCapture[buc].Status?.TriggerInputOffset;
                            int samples = tempCapture[buc].Session!.CaptureChannels.FirstOrDefault()?.Samples?.Length ?? 0;

                            if (rise == null || rise < 0)
                                problem = $"Device {buc + 1}'s samples do not show where the chain line rose";
                            else
                            {
                                starts[buc] = HistoryChainReserve + rise.Value - masterRise!.Value + late;

                                if (starts[buc] < 0 || starts[buc] + total > samples)
                                    problem = $"Device {buc + 1}'s samples cannot be lined up with the master's (from {starts[buc]}, of {samples})";
                            }
                        }
                    }

                    if (problem != null)
                    {
                        capturing = false;

                        if (currentCaptureHandler != null)
                            currentCaptureHandler(new CaptureEventArgs { Success = false, Session = sourceSession, Status = tempCapture[0].Status, ErrorMessage = problem });
                        else if (CaptureCompleted != null)
                            CaptureCompleted(this, new CaptureEventArgs { Success = false, Session = sourceSession, Status = tempCapture[0].Status, ErrorMessage = problem });

                        return;
                    }

                    for (int buc = 0; buc < tempCapture.Length; buc++)
                    {
                        if (tempCapture[buc].Session != null)
                        {
                            foreach(var chan in tempCapture[buc].Session.CaptureChannels)
                            {
                                var destChan = sourceSession.CaptureChannels.First(c => c.ChannelNumber == chan.ChannelNumber + buc * maxChanPerDev);

                                destChan.Samples = starts[buc] == 0 && chan.Samples?.Length == total ? chan.Samples : chan.Samples?.AsSpan(starts[buc], total).ToArray();
                            }
                        }
                    }

                    var status = CombinedStatus(starts);

                    // Cleared before the handler runs, so that it can start the next capture (F65)
                    capturing = false;

                    if (currentCaptureHandler != null)
                        currentCaptureHandler(new CaptureEventArgs { Success = true, Session = sourceSession, Status = status });
                    else if (CaptureCompleted != null)
                        CaptureCompleted(this, new CaptureEventArgs { Success = true, Session = sourceSession, Status = status });
                }
            }
        }

        // With the Breadbox extensions, the chained capture's status: the master's, but the CRC matching only if every
        // device's does, the overrun the worst of them, and the valid pre-trigger samples those that are real on every
        // device, counted in the output (a device's trigger sample is its own pre-trigger count, and its output begins at
        // starts[device]). Null without the extensions
        private CaptureStatus? CombinedStatus(int[] starts)
        {
            var master = tempCapture![0].Status;

            if (master == null)
                return null;

            int pre = sourceSession!.PreTriggerSamples;
            long valid = pre;

            for (int buc = 0; buc < tempCapture.Length; buc++)
            {
                var st = tempCapture[buc].Status;

                if (tempCapture[buc].Session == null || st == null)
                    continue;

                master.CrcMatches &= st.CrcMatches;

                if (st.Overrun == OverrunState.Detected || (st.Overrun == OverrunState.Unknown && master.Overrun == OverrunState.None))
                    master.Overrun = st.Overrun;

                valid = Math.Min(valid, (long)pre - st.TriggerIndex + st.ValidPreSamples + starts[buc]);
            }

            master.ValidPreSamples = (uint)Math.Clamp(valid, 0, pre);
            return master;
        }

        #endregion

        #region Bootloader-related functions
        public override bool EnterBootloader()
        {
            try
            {
                if (capturing)
                    return false;

                // Every device is asked, even after one fails: All() stopped at the first, leaving the set split between the
                // bootloader and running firmware (F59)
                bool all = true;

                foreach (var dev in connectedDevices)
                    all &= dev.EnterBootloader();

                return all;
            }
            catch { return false; }
        }
        #endregion

        #region Device information functions
        public override CaptureMode GetCaptureMode(int[] Channels)
        {
            var split = SplitChannelsPerDevice(Channels);
            var maxChannel = split.Select(c => c.DefaultIfEmpty(0).Max()).DefaultIfEmpty(0).Max();
            return maxChannel < 8 ? CaptureMode.Channels_8 : (maxChannel < 16 ? CaptureMode.Channels_16 : CaptureMode.Channels_24);
        }

        private int[][] SplitChannelsPerDevice(int[] Channels)
        {
            List<int[]> channelsPerDevice = new List<int[]>();

            var maxChanPerDev = connectedDevices.Min(c => c.ChannelCount);

            for (int buc = 0; buc < connectedDevices.Length; buc++)
            {
                int firstChan = buc * maxChanPerDev;
                int lastChan = (buc + 1) * maxChanPerDev;

                int[] devChan = Channels.Where(c => c >= firstChan && c < lastChan).Select(c => c - firstChan).ToArray();
                channelsPerDevice.Add(devChan);
            }

            return channelsPerDevice.ToArray();
        }

        public override CaptureLimits GetLimits(int[] Channels)
        {

            var split = SplitChannelsPerDevice(Channels);
            var limits = connectedDevices.Select((dev, idx) => dev.GetLimits(split[idx])).ToArray();

            // Room for the slaves' offset (StartCapture), which moves samples from after their trigger to before it: at most
            // the Complex trigger's lag at the highest rate. So a window within these limits fits every device (F47)
            int offsetReserve = connectedDevices[0].TriggerLagSamples(TriggerType.Complex, MaxFrequency);

            var minimalLimits = new CaptureLimits
            {
                MinPreSamples = limits.Max(l => l.MinPreSamples),
                MaxPreSamples = limits.Min(l => l.MaxPreSamples) - offsetReserve,
                MinPostSamples = limits.Max(l => l.MinPostSamples) + offsetReserve,
                MaxPostSamples = limits.Min(l => l.MaxPostSamples),
            };

            return minimalLimits;
        }
        #endregion

        #region Network-related functions
        public override unsafe bool SendNetworkConfig(string AccesPointName, string Password, string IPAddress, ushort Port)
        {
            return false;
        }
        public override string? GetVoltageStatus()
        {
            return "UNSUPPORTED";
        }
        #endregion

        #region IDisposable implementation
        public override void Dispose()
        {
            foreach (var dev in connectedDevices)
                dev.Dispose();
        }
        #endregion

        class deviceCapture
        {
            public bool Completed { get; set; }
            public CaptureSession? Session { get; set; }
            public CaptureStatus? Status { get; set; }
        }
    }
}
