using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Ports;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace SharedDriver
{

    public class LogicAnalyzerDriver : AnalyzerDriverBase
    {
        #region Constants and static vars

        // The whole connection string, anchored: a serial port's name can hold a ':' too, as Linux's by-path names do (F53)
        static Regex regAddressPort = new Regex("^([0-9]+\\.[0-9]+\\.[0-9]+\\.[0-9]+)\\:([0-9]+)$");
        static Regex regChan = new Regex("^CHANNELS:([0-9]+)$");
        static Regex regBuf = new Regex("^BUFFER:([0-9]+)$");
        static Regex regFreq = new Regex("^FREQ:([0-9]+)$");
        static Regex regBlast = new Regex("^BLASTFREQ:([0-9]+)$");

        // Every read has a limit (I11). A reply to a command comes at once. A capture's data comes once its trigger has
        // fired, which may be never, so that wait has no limit (see WaitForReply); but from the first byte the rest comes
        // straight after, at USB full speed about 1 MB/s and less over WiFi, so it is given DataTimeoutMarginMs plus its
        // length at MinBytesPerSecond
        const int ReplyTimeoutMs = 10000;
        // What every firmware's ID reply begins with (BOARD_NAME follows)
        const string DeviceNamePrefix = "LOGIC_ANALYZER_";
        const int MinBytesPerSecond = 50_000;
        const int DataTimeoutMarginMs = 5000;
        const int ReplyPollIntervalMs = 10;
        // How long each read that waits for a capture's reply over USB lasts, between looks at whether it was stopped
        const int ReplyWaitSliceMs = 100;
        #endregion

        #region Properties
        public override bool IsCapturing { get { return capturing; } }
        public override bool IsNetwork { get { return isNetwork; } }
        public override string? DeviceVersion { get { return version; } }
        public override int ChannelCount { get { return channelCount; } }
        public override int MaxFrequency { get { return maxFrequency; } }
        public override int BlastFrequency { get { return blastFrequency; } }
        public override int BufferSize { get { return bufferSize; } }
        public override AnalyzerDriverType DriverType
        {
            get
            {
                return isNetwork ?
                    AnalyzerDriverType.Network :
                    AnalyzerDriverType.Serial;
            }
        }
        #endregion

        #region Events
        public override event EventHandler<CaptureEventArgs>? CaptureCompleted;
        #endregion

        #region Variables
        //General data
        bool capturing = false;
        // Whether the capture's reply has been read to the end of its status block: the device is idle then
        volatile bool replyRead = false;
        // The system clock SetSystemClock last set, 0 for the nominal: the device drops it when the port closes
        uint systemClockSet = 0;
        bool isNetwork;
        string? version;
        int channelCount;
        int maxFrequency;
        int blastFrequency;
        int bufferSize;
        string? devAddr;
        ushort devPort;

        //Comms variables. Lines and binary data are both read straight from baseStream (see ReadLine, F60)
        Stream? baseStream;
        SerialPort? sp;
        TcpClient? tcpClient;

        //The capture a read task belongs to. StopCapture moves it on, so that a read task still waiting for a capture
        //that was stopped ends, instead of reading from the port StopCapture reopened (F61)
        int captureGeneration;

        //The task reading the current capture's reply, which StopCapture waits for before it reads the cancel's reply
        Task? readTask;

        //The Breadbox extensions (I10, I12), once EnableBreadboxExtensions has found them: captures are then taken with
        //CMD_BREADBOX_CAPTURE, whose reply ends with a status block
        BreadboxInfo? breadbox;

        const byte CmdBreadboxInfo = 0x40;
        const byte CmdBreadboxCapture = 0x41;
        const byte CmdBreadboxSetClock = 0x42;
        const int BreadboxMinProtocol = 2;      //Version 2: the capture timeout and the status block's flags
        const int BreadboxSetClockProtocol = 3; //Version 3: CMD_BREADBOX_SET_CLOCK (I15), CAPTURE_OPTIONS' flags and history captures (I16)

        //History captures (I16), as the firmware's StartCaptureHistory checks them (LogicAnalyzer_Capture.c): the ring
        //keeps HistoryReserve samples spare, and the post-trigger samples, with HistoryStopMargin more, must come within
        //HistoryMaxPostMicros, which the firmware's trigger interrupt waits for
        const int HistoryReserve = 4096;
        public const int HistoryStopMargin = 1024;
        public const int HistoryMaxPostMicros = 5000;
        const uint CaptureFlagHistory = 0x1;

        //Version 4: CAPTURE_FLAG_FIND_TRIGGER (I21), the device placing an Edge, Complex or Fast trigger where its edge or
        //pattern began in the samples, so that no lag offset is needed (ComposeRequest, TriggerLagSamples)
        const int BreadboxFindTriggerProtocol = 4;
        const uint CaptureFlagFindTrigger = 0x2;

        //Version 5: CAPTURE_FLAG_RLE (I18), the samples sent as runs when that is shorter (BreadboxRunLength). Always asked
        //for when the device has it: it sends whichever is smaller
        const int BreadboxRunLengthProtocol = 5;
        const uint CaptureFlagRunLength = 0x4;

        //Version 6 (I20): a history capture's Edge trigger may be the external trigger input itself (TriggerChannel =
        //ChannelCount, rising), for a chained board, which then drives nothing; and the status block's TriggerInputOffset
        const int BreadboxChainProtocol = 6;

        //Version 7: CAPTURE_FLAG_WIDE_STAMPS (F64), burst stamps of 8 bytes, whose SysTick wraps do not run out at 8 bits, so
        //that a gap of more than 2^32 ticks (10.7 s at 400 MHz) is measured rather than silently wrapped. Always asked for
        //when the device has it
        const int BreadboxWideStampsProtocol = 7;
        const uint CaptureFlagWideStamps = 0x8;

        //Version 8: CAPTURE_FLAG_BURST_EDGES (U1), an edge for each burst (CaptureSession.BurstEdges)
        const int BreadboxBurstEdgesProtocol = 8;
        const uint CaptureFlagBurstEdges = 0x10;

        //The Complex and Fast triggers' lag, as measured on board 1 (plan, Phase 1 "Progress", step 28), in periods of
        //MaxFrequency (two system clock cycles, so that it follows the clock): Complex 23 ns, Fast 16 ns at 400 MHz. The
        //trigger sample most often comes round(lag / sample period + 0.5) samples after the pattern's first, which this
        //offset gives at every rate measured (200 to 10 MS/s): the capture loop tests the trigger once a sample. Used when
        //the device does not find the trigger itself (FindsTrigger), and for chained slaves (TriggerLagSamples)
        const double ComplexTriggerLagPeriods = 4.6;
        const double FastTriggerLagPeriods = 3.2;

        #endregion

        #region Breadbox extensions

        //What the board said of itself, if the extensions are in use; null if not
        public BreadboxInfo? Breadbox { get { return breadbox; } }

        //With the extensions in use: a capture still running this long after it starts, triggered or not, is stopped by
        //the device and fails with Status.TimedOut set (I12). 0: no limit
        public uint CaptureTimeoutMs { get; set; }

        //Asks the board for the Breadbox extensions (CMD_BREADBOX_INFO), and uses them for captures from then on if it has
        //them, at protocol version 2 or later. Firmware without them answers ERR_UNKNOWN_MSG, and nothing changes. Over USB
        //only: the firmware sends the status block only there. Returns whether the extensions are now in use.
        public bool EnableBreadboxExtensions()
        {
            if (isNetwork || capturing || baseStream == null)
                return false;

            try
            {
                OutputPacket pack = new OutputPacket();
                pack.AddByte(CmdBreadboxInfo);
                baseStream.Write(pack.Serialize());
                baseStream.Flush();

                var info = new BreadboxInfo();

                while (true)
                {
                    string line = ReadLine(ReplyTimeoutMs);

                    if (line == "END")
                        break;

                    if (line == "ERR_UNKNOWN_MSG")
                        return false;

                    int colon = line.IndexOf(':');

                    if (colon < 0)
                        return false;

                    string key = line.Substring(0, colon), value = line.Substring(colon + 1);

                    switch (key)
                    {
                        case "PROTOCOL": info.Protocol = int.Parse(value); break;
                        case "SYSCLK": info.SystemClockHz = uint.Parse(value); break;
                        case "SYSCLK_MIN": info.SystemClockMinHz = uint.Parse(value); break;
                        case "SYSCLK_MAX": info.SystemClockMaxHz = uint.Parse(value); break;
                        case "SERIAL": info.Serial = value; break;
                        case "FIRMWARE": info.Firmware = value; break;
                        case "BUILD": info.Build = value; break;
                        case "TEMP": info.TemperatureC = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                        case "CHIP": info.Chip = value; break;
                        case "CHIP_REVISION": info.ChipRevision = int.Parse(value); break;
                        case "ROM_VERSION": info.RomVersion = int.Parse(value); break;
                    }
                }

                if (info.Protocol < BreadboxMinProtocol || info.SystemClockHz == 0)
                    return false;

                breadbox = info;
                return true;
            }
            catch
            {
                return false;
            }
        }

        //Sets the board's system clock, which every sample rate divides (I15): with the extensions at protocol 3 or later,
        //over USB, while no capture runs. hz must be a whole number of kHz from Breadbox.SystemClockMinHz to
        //SystemClockMaxHz that the board's PLL makes exactly (399 MHz, a 4 MHz clock's period then 99.75 samples, can; 398
        //cannot); 0 sets the nominal. Afterwards Breadbox.SystemClockHz, MaxFrequency and BlastFrequency are those of the
        //new clock. The board puts its nominal clock back when the port closes. Returns false if the board refused the
        //clock, which is then unchanged, or if the connection failed.
        public bool SetSystemClock(uint hz)
        {
            if (breadbox == null || breadbox.Protocol < BreadboxSetClockProtocol || isNetwork || capturing || baseStream == null || hz % 1000 != 0)
                return false;

            try
            {
                OutputPacket pack = new OutputPacket();
                pack.AddByte(CmdBreadboxSetClock);
                byte[] khz = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(khz, hz / 1000);
                pack.AddBytes(khz);
                baseStream.Write(pack.Serialize());
                baseStream.Flush();

                string reply = ReadLine(ReplyTimeoutMs);

                if (!reply.StartsWith("CLOCK:"))
                    return false;

                breadbox.SystemClockHz = uint.Parse(reply.Substring(6));
                systemClockSet = hz;
                return ReadRates();
            }
            catch
            {
                return false;
            }
        }

        //Whether history captures (CaptureSession.History, I16) can be taken: the extensions at protocol 3 or later, over USB
        public bool SupportsHistory { get { return breadbox != null && breadbox.Protocol >= BreadboxSetClockProtocol && !isNetwork; } }

        //Whether this board can take part in a chained history capture (I20, MultiAnalyzerDriver): history captures, and
        //the extensions at protocol 6 or later, for the external trigger input and the status block's TriggerInputOffset
        public bool SupportsChainedHistory { get { return SupportsHistory && breadbox!.Protocol >= BreadboxChainProtocol; } }

        //A history capture's channel mode: its samples run from GPIO0, two pins below the first channel, so 8-channel mode
        //holds channels 1-6 (numbers 0-5) and 16-channel mode 1-14 (0-13)
        public CaptureMode GetHistoryCaptureMode(int[] Channels)
        {
            var maxChannel = Channels.DefaultIfEmpty(0).Max();
            return maxChannel < 6 ? CaptureMode.Channels_8 : (maxChannel < 14 ? CaptureMode.Channels_16 : CaptureMode.Channels_24);
        }

        //A history capture's sample limits: any split of the ring less HistoryReserve between pre- and post-trigger samples
        public CaptureLimits GetHistoryLimits(int[] Channels)
        {
            var mode = GetHistoryCaptureMode(Channels);
            int usable = BufferSize / (mode == CaptureMode.Channels_8 ? 1 : (mode == CaptureMode.Channels_16 ? 2 : 4)) - HistoryReserve;

            return new CaptureLimits { MinPreSamples = 0, MaxPreSamples = usable, MinPostSamples = 1, MaxPostSamples = usable };
        }

        //Whether the device is asked to send the samples as runs (I18)
        bool SendsRuns => breadbox != null && breadbox.Protocol >= BreadboxRunLengthProtocol;

        //Whether the device is asked to send 8-byte burst stamps (F64)
        bool SendsWideStamps => breadbox != null && breadbox.Protocol >= BreadboxWideStampsProtocol;

        //Whether a burst capture can ask for an edge for each burst (CaptureSession.BurstEdges, U1)
        public bool SupportsBurstEdges { get { return breadbox != null && breadbox.Protocol >= BreadboxBurstEdgesProtocol && !isNetwork; } }

        //How many samples after a Complex or Fast trigger's pattern began a capture's trigger sample most often comes, at
        //this sample rate: round(lag / sample period + 0.5), the lag being ComplexTriggerLagPeriods or FastTriggerLagPeriods
        //periods of MaxFrequency. It is the lag from the pattern to the trigger output (GPIO0) being seen, so it is the same
        //for a chained board's Edge capture on that output: MultiAnalyzerDriver offsets its slaves by it (I20, F46)
        internal int TriggerLagSamples(TriggerType triggerType, int frequency)
        {
            double samplePeriod = 1000000000.0 / frequency;
            double lagPeriods = triggerType == TriggerType.Fast ? FastTriggerLagPeriods : ComplexTriggerLagPeriods;
            double lag = (1.0 / MaxFrequency) * 1000000000.0 * lagPeriods;

            return (int)Math.Round(lag / samplePeriod + 0.5, MidpointRounding.AwayFromZero);
        }

        //The fewest post-trigger samples this capture can have: the limits' own, or more if its window is moved by the trigger's
        //lag (ComposeRequest), which must leave the device at least one to take. Below that the subtraction wrapped, and stock
        //firmware took some 4.3e9 samples (F39)
        public int GetMinPostSamples(CaptureSession session)
        {
            int[] numChan = session.CaptureChannels.Select(c => c.ChannelNumber).ToArray();

            if (session.History)
                return GetHistoryLimits(numChan).MinPostSamples;

            int minimum = GetLimits(numChan).MinPostSamples;

            if ((session.TriggerType != TriggerType.Complex && session.TriggerType != TriggerType.Fast) || FindsTrigger(session))
                return minimum;

            return Math.Max(minimum, TriggerLagSamples(session.TriggerType, session.Frequency) + 1);
        }

        //Whether the device is asked to find this capture's trigger in its samples (I21): with the extensions at protocol 4 or
        //later, for an Edge, Complex or Fast trigger without bursts (the firmware refuses the flag with bursts or Blast), whose
        //channels are in the samples: the capture mode's 8, 16 or 24 channels from the first, which leaves out the external
        //trigger. Otherwise the lag offset is applied (TriggerLagSamples). A history capture always finds its trigger, and
        //takes no flag for it
        bool FindsTrigger(CaptureSession session)
        {
            if (breadbox == null || breadbox.Protocol < BreadboxFindTriggerProtocol || session.History || session.LoopCount != 0)
                return false;

            if (session.TriggerType != TriggerType.Edge && session.TriggerType != TriggerType.Complex && session.TriggerType != TriggerType.Fast)
                return false;

            var mode = GetCaptureMode(session.CaptureChannels.Select(c => c.ChannelNumber).ToArray());
            int sampleChannels = mode == CaptureMode.Channels_8 ? 8 : (mode == CaptureMode.Channels_16 ? 16 : 24);
            int lastTriggerChannel = session.TriggerChannel + (session.TriggerType == TriggerType.Edge ? 1 : session.TriggerBitCount) - 1;

            return session.TriggerChannel >= 0 && lastTriggerChannel < sampleChannels;
        }

        //A history capture's highest rate, as the firmware's StartCaptureHistory sets it: its ring's DMA keeps up with a
        //32-bit word every second cycle, so 24-channel samples, a word each, go up to MaxFrequency (half the system clock),
        //and 8- and 16-channel ones, packed 4 or 2 to the word (I17), up to BlastFrequency (the system clock)
        public int GetHistoryMaxFrequency(int[] Channels)
        {
            return GetHistoryCaptureMode(Channels) == CaptureMode.Channels_24 ? MaxFrequency : BlastFrequency;
        }

        //The most post-trigger samples a history capture at this rate may have: the firmware waits for them in an interrupt
        public int GetHistoryMaxPostSamples(int Frequency)
        {
            return (int)Math.Max(0, (long)Frequency * HistoryMaxPostMicros / 1000000 - HistoryStopMargin);
        }

        //Asks for the ID again and takes the rates from it, which follow the system clock (I15)
        private bool ReadRates()
        {
            if (baseStream == null)
                return false;

            OutputPacket pack = new OutputPacket();
            pack.AddByte(0);
            baseStream.Write(pack.Serialize());
            baseStream.Flush();

            ReadLine(ReplyTimeoutMs);
            bool ok = GetFrequency(ReadLine(ReplyTimeoutMs)) & GetBlastFrequency(ReadLine(ReplyTimeoutMs));
            ok &= GetBufferSize(ReadLine(ReplyTimeoutMs)) & GetChannelCount(ReadLine(ReplyTimeoutMs));
            return ok;
        }

        #endregion

        public LogicAnalyzerDriver(string ConnectionString)
        {
            if (ConnectionString == null)
                throw new ArgumentNullException(nameof(ConnectionString)); // Its name, not its value (F65)

            // Any failure, a handshake timeout or an IO error as well as a bad reply, closes what was opened: otherwise the
            // port stays open until the GC runs, and a retry is refused access, or the socket holds the device's only
            // client slot (F52)
            try
            {
                // An address and port, not any ':', which /dev/serial/by-path names also have (F53)
                if (regAddressPort.IsMatch(ConnectionString))
                    InitNetwork(ConnectionString);
                else
                    InitSerialPort(ConnectionString, 115200);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        #region Initialization code

        private void InitSerialPort(string SerialPort, int Bauds)
        {
            sp = new SerialPort(SerialPort, Bauds);
            sp.RtsEnable = true;
            sp.DtrEnable = true;
            sp.NewLine = "\n";
            sp.ReadBufferSize = 1024 * 1024;
            sp.WriteBufferSize = 1024 * 1024;

            sp.Open();
            baseStream = SerialReadAhead.Over(sp);

            OutputPacket pack = new OutputPacket();
            pack.AddByte(0);

            baseStream.Write(pack.Serialize());

            version = ReadVersionLine();

            var devVersion = VersionValidator.GetVersion(version);

            if (!devVersion.IsValid)
            {
                Dispose();
                throw new DeviceConnectionException(VersionValidator.GetProblem(devVersion, DeviceVersion));
            }

            var freq = ReadLine(ReplyTimeoutMs);
            if (!GetFrequency(freq))
            {
                Dispose();
                throw new DeviceConnectionException("Invalid device frequency response.");
            }

            var blast = ReadLine(ReplyTimeoutMs);
            if(!GetBlastFrequency(blast))
            {
                Dispose();
                throw new DeviceConnectionException("Invalid blast frequency response.");
            }

            var bufString = ReadLine(ReplyTimeoutMs);
            if (!GetBufferSize(bufString))
            {
                Dispose();
                throw new DeviceConnectionException("Invalid device buffer size response.");
            }

            var chanString = ReadLine(ReplyTimeoutMs);
            if (!GetChannelCount(chanString))
            {
                Dispose();
                throw new DeviceConnectionException("Invalid device channel count response.");
            }

            baseStream.ReadTimeout = Timeout.Infinite;
        }

        private void InitNetwork(string AddressPort)
        {
            var match = regAddressPort.Match(AddressPort);

            if (match == null || !match.Success)
                throw new ArgumentException("Specified address/port is invalid");

            devAddr = match.Groups[1].Value;
            string port = match.Groups[2].Value;

            if (!ushort.TryParse(port, out devPort))
                throw new ArgumentException("Specified address/port is invalid");

            tcpClient = new TcpClient();

            tcpClient.Connect(devAddr, devPort);
            baseStream = tcpClient.GetStream();

            OutputPacket pack = new OutputPacket();
            pack.AddByte(0);

            baseStream.Write(pack.Serialize());

            version = ReadLine(ReplyTimeoutMs);

            var devVersion = VersionValidator.GetVersion(version);

            if (!devVersion.IsValid)
            {
                Dispose();
                throw new DeviceConnectionException(VersionValidator.GetProblem(devVersion, DeviceVersion));
            }

            var freq = ReadLine(ReplyTimeoutMs);
            if (!GetFrequency(freq))
            {
                Dispose();
                throw new DeviceConnectionException("Invalid device frequency response.");
            }

            var blast = ReadLine(ReplyTimeoutMs);
            if (!GetBlastFrequency(blast))
            {
                Dispose();
                throw new DeviceConnectionException("Invalid blast frequency response.");
            }

            var bufString = ReadLine(ReplyTimeoutMs);
            if (!GetBufferSize(bufString))
            {
                Dispose();
                throw new DeviceConnectionException("Invalid device buffer size response.");
            }

            var chanString = ReadLine(ReplyTimeoutMs);
            if (!GetChannelCount(chanString))
            {
                Dispose();
                throw new DeviceConnectionException("Invalid device channel count response.");
            }

            baseStream.ReadTimeout = Timeout.Infinite;

            isNetwork = true;
        }
        private bool GetChannelCount(string? chanString)
        {

            var match = regChan.Match(chanString ?? "");
            if (!match.Success || !match.Groups[1].Success)
                return false;

            var chanStr = match.Groups[1].Value;
            if (!int.TryParse(chanStr, out int chanVal))
                return false;

            channelCount = chanVal;
            return true;
        }
        private bool GetBufferSize(string? bufString)
        {

            var match = regBuf.Match(bufString ?? "");
            if (!match.Success || !match.Groups[1].Success)
                return false;

            var bufStr = match.Groups[1].Value;
            if (!int.TryParse(bufStr, out int bufVal))
                return false;

            bufferSize = bufVal;
            return true;
        }
        private bool GetFrequency(string? freq)
        {

            var match = regFreq.Match(freq ?? "");
            if (!match.Success || !match.Groups[1].Success)
                return false;

            var freqStr = match.Groups[1].Value;
            if (!int.TryParse(freqStr, out int freqVal))
                return false;

            maxFrequency = freqVal;
            return true;
        }
        private bool GetBlastFrequency(string? blast)
        {
            var match = regBlast.Match(blast ?? "");
            if (!match.Success || !match.Groups[1].Success)
                return false;

            var freqStr = match.Groups[1].Value;
            if (!int.TryParse(freqStr, out int freqVal))
                return false;

            blastFrequency = freqVal;
            return true;
        }
        #endregion

        #region Capture code

        public override CaptureError StartCapture(CaptureSession Session, Action<CaptureEventArgs>? CaptureCompletedHandler = null)
        {
            try
            {
                if (capturing)
                    return CaptureError.Busy;

                // No connection: closed, or StopCapture could not restore it (F63)
                if (baseStream == null)
                    return CaptureError.HardwareError;

                // An empty list is bad parameters, not a device fault: ValidateSettings' Min() would throw on it (F55)
                if (Session.CaptureChannels == null || Session.CaptureChannels.Length == 0)
                    return CaptureError.BadParams;

                int requestedSamples = Session.PreTriggerSamples + (Session.PostTriggerSamples * ((byte)Session.LoopCount + 1));

                if (!ValidateSettings(Session, requestedSamples))
                    return CaptureError.BadParams;

                int[] channelNumbers = Session.CaptureChannels.Select(c => c.ChannelNumber).ToArray();
                var mode = Session.History ? GetHistoryCaptureMode(channelNumbers) : GetCaptureMode(channelNumbers);

                var request = ComposeRequest(Session, requestedSamples, mode);

                // With the Breadbox extensions, the same request as CMD_BREADBOX_CAPTURE, and a CAPTURE_OPTIONS after it
                // when there is a timeout or a flag: u16 length, u16 reserved, u32 timeoutMs, then (protocol 3, 12 bytes)
                // u32 flags (LogicAnalyzer_Structs.h)
                bool withStatus = breadbox != null;
                uint flags = (Session.History ? CaptureFlagHistory : 0) | (FindsTrigger(Session) ? CaptureFlagFindTrigger : 0) |
                             (SendsRuns ? CaptureFlagRunLength : 0) | (SendsWideStamps ? CaptureFlagWideStamps : 0) |
                             (Session.BurstEdges && Session.LoopCount != 0 ? CaptureFlagBurstEdges : 0);

                OutputPacket pack = new OutputPacket();
                pack.AddByte(withStatus ? CmdBreadboxCapture : (byte)1);
                pack.AddStruct(request);

                if (withStatus && (CaptureTimeoutMs > 0 || flags != 0))
                {
                    byte[] options = new byte[flags != 0 ? 12 : 8];
                    BinaryPrimitives.WriteUInt16LittleEndian(options, (ushort)options.Length);
                    BinaryPrimitives.WriteUInt32LittleEndian(options.AsSpan(4), CaptureTimeoutMs);

                    if (flags != 0)
                        BinaryPrimitives.WriteUInt32LittleEndian(options.AsSpan(8), flags);

                    pack.AddBytes(options);
                }

                baseStream.Write(pack.Serialize());
                baseStream.Flush();

                var result = ReadLine(ReplyTimeoutMs);

                if (result == "CAPTURE_STARTED")
                {
                    capturing = true;
                    replyRead = false;
                    int generation = Interlocked.Increment(ref captureGeneration);
                    bool runs = withStatus && (flags & CaptureFlagRunLength) != 0;
                    bool wideStamps = withStatus && (flags & CaptureFlagWideStamps) != 0;
                    readTask = Task.Run(() => ReadCapture(Session, requestedSamples, mode, withStatus, runs, wideStamps, generation, CaptureCompletedHandler));
                    return CaptureError.None;
                }
                return CaptureError.HardwareError;
            }
            catch { return CaptureError.HardwareError; }
        }

        private void ReadCapture(CaptureSession Session, int Samples, CaptureMode Mode, bool WithStatus, bool Runs, bool WideStamps, int Generation,
                                 Action<CaptureEventArgs>? CaptureCompletedHandler)
        {
            CaptureStatus? status = null;

            try
            {
                Stream stream = baseStream ?? throw new IOException("The connection is closed");
                SerialPort? port = isNetwork ? null : sp;
                TcpClient? client = isNetwork ? tcpClient : null;

                // Over USB the wait reads the reply's first byte, -1 otherwise
                int firstByte = WaitForReply(stream, port, client, Generation);

                int expectedStamps = Session.LoopCount == 0 || !Session.MeasureBursts ? 0 : Session.LoopCount + 2;
                int bytesPerSample = Mode == CaptureMode.Channels_8 ? 1 : (Mode == CaptureMode.Channels_16 ? 2 : 4);
                int bytesPerStamp = WideStamps ? 8 : 4;

                // The reply has begun, and the rest of it comes straight after: the sample count, the samples, the stamp
                // count, the stamps and, with the extensions, the status block, read by one deadline sized from their
                // length (I11)
                long replyBytes = 4 + (long)Samples * bytesPerSample + 1 + expectedStamps * bytesPerStamp + (WithStatus ? CaptureStatus.Version2Length : 0);
                long deadline = Environment.TickCount64 + DataTimeoutMarginMs + replyBytes * 1000 / MinBytesPerSecond;

                byte[] head = new byte[4];

                if (firstByte >= 0)
                {
                    head[0] = (byte)firstByte;
                    ReadExactly(stream, port, 3, deadline).CopyTo(head, 1);
                }
                else
                    head = ReadExactly(stream, port, 4, deadline);

                uint length = BinaryPrimitives.ReadUInt32LittleEndian(head);

                // With the extensions, a capture stopped by its timeout (I12), or whose samples the device could not place
                // (F2), is sent with no samples and no stamps, and its status block says which
                if (WithStatus && length == 0)
                {
                    ReadExactly(stream, port, 1, deadline);
                    status = ReadStatus(stream, port, deadline);
                    replyRead = true;
                    status.CrcMatches = BreadboxCrc32.Compute(ReadOnlySpan<byte>.Empty) == status.Crc32;

                    throw new InvalidDataException(status.TimedOut ? $"The capture timed out ({CaptureTimeoutMs} ms) before it finished" :
                                                   status.TailUnknown ? "The device could not tell where the samples ended (F2), and sent none" :
                                                   "The device sent no samples");
                }

                // The device says how many samples and stamps it sends; read exactly those, so that a reply that differs
                // from the request fails the capture instead of leaving the read waiting for bytes that never come (F38)
                if (length != Samples)
                    throw new InvalidDataException($"The device sent {length} samples; {Samples} were requested");

                UInt32[] samples = new UInt32[length];

                // The samples and the stamp count byte that follows them. With CAPTURE_FLAG_RLE (I18) an encoding byte comes
                // first, and the samples may come as runs, decoded here into the bytes they stand for
                byte[] sampleBytes;
                byte encoding = Runs ? ReadExactly(stream, port, 1, deadline)[0] : BreadboxRunLength.EncodingRaw;

                if (encoding == BreadboxRunLength.EncodingRuns)
                {
                    int runBytes = (int)BinaryPrimitives.ReadUInt32LittleEndian(ReadExactly(stream, port, 4, deadline));

                    if (runBytes < 0 || runBytes >= (long)length * bytesPerSample)
                        throw new InvalidDataException($"The device sent {runBytes} bytes of sample runs for {length} samples");

                    byte[] decoded = BreadboxRunLength.Decode(ReadExactly(stream, port, runBytes, deadline), (int)length, bytesPerSample);
                    sampleBytes = new byte[decoded.Length + 1];
                    decoded.CopyTo(sampleBytes, 0);
                    sampleBytes[^1] = ReadExactly(stream, port, 1, deadline)[0];
                }
                else if (encoding == BreadboxRunLength.EncodingRaw)
                    sampleBytes = ReadExactly(stream, port, (int)length * bytesPerSample + 1, deadline);
                else
                    throw new InvalidDataException($"The device sent its samples in encoding {encoding}");

                using BinaryReader rdData = new BinaryReader(new MemoryStream(sampleBytes));

                switch (Mode)
                {
                    case CaptureMode.Channels_8:
                        for (int buc = 0; buc < length; buc++)
                            samples[buc] = rdData.ReadByte();
                        break;
                    case CaptureMode.Channels_16:
                        for (int buc = 0; buc < length; buc++)
                            samples[buc] = rdData.ReadUInt16();
                        break;
                    case CaptureMode.Channels_24:
                        for (int buc = 0; buc < length; buc++)
                            samples[buc] = rdData.ReadUInt32();
                        break;
                }

                byte stampLength = rdData.ReadByte();

                // The stamps themselves follow only if there are any: over USB the firmware sends them only when there are
                // more than one, over the network when there are more than none (F35)
                int stampsSent = isNetwork ? stampLength : (stampLength > 1 ? stampLength : 0);

                using BinaryReader rdStamps = new BinaryReader(new MemoryStream(ReadExactly(stream, port, stampsSent * bytesPerStamp, deadline)));
                UInt64[] timestamps = new UInt64[stampsSent];

                for (int buc = 0; buc < stampsSent; buc++)
                    timestamps[buc] = WideStamps ? rdStamps.ReadUInt64() : rdStamps.ReadUInt32();

                if (stampsSent != expectedStamps)
                    throw new InvalidDataException($"The device sent {stampsSent} burst stamps; {expectedStamps} were expected");

                // The status block: what was captured, as the device knows it (I10). The samples must give its CRC, and its
                // counts must be what was sent
                if (WithStatus)
                {
                    status = ReadStatus(stream, port, deadline);
                    replyRead = true;
                    status.CrcMatches = BreadboxCrc32.Compute(sampleBytes.AsSpan(0, sampleBytes.Length - 1)) == status.Crc32;

                    if (!status.CrcMatches)
                        throw new InvalidDataException("The samples received do not give the CRC the device sent");

                    if (status.SampleCount != length || status.StampCount != stampLength)
                        throw new InvalidDataException($"The status block says {status.SampleCount} samples and {status.StampCount} stamps; {length} and {stampLength} were sent");
                }

                // SysTick, which the stamps count, runs at the system clock. Without the extensions the clock is not known,
                // and is taken to be 200 MHz, 5 ns a tick, as before; on a 400 MHz board that doubles every gap (F40)
                double nsPerTick = WithStatus && breadbox != null ? 1e9 / breadbox.SystemClockHz : 5;

                List<BurstInfo> bursts = new List<BurstInfo>();

                //If there are timestamps, we need to adjust them, there can be a jitter up to 1us caused
                //by the device, so we need to adjust the timestamps to be more accurate
                if (timestamps.Length > 0)
                {
                    //First we invert the lower part of the timestamps as systick counts in decreasing order
                    for (int buc = 0; buc < timestamps.Length; buc++)
                    {
                        Debug.WriteLine(timestamps[buc].ToString("X8"));
                        UInt64 tt = timestamps[buc];
                        tt = (tt & ~0x00FFFFFFUL) | (0x00FFFFFF - (tt & 0x00FFFFFF));
                        timestamps[buc] = tt;
                    }

                    //Next we calculate the ns per sample and the ns per burst: from the period the samples were really taken at,
                    //when the status block gives it. The device's divider goes in steps, so that can differ from the one asked
                    //for: 133 MS/s is really 133.333, and with it a burst of 90,000 samples was taken to last 1.7 us too long,
                    //which every gap after it was then short by
                    double nsPerSample = status != null && status.SamplePeriod256 != 0 && status.SystemClockHz != 0 ?
                                         status.SamplePeriod256 * 1e9 / (256.0 * status.SystemClockHz) : 1000000000.0 / Session.Frequency;
                    double ticksPerSample = nsPerSample / nsPerTick;
                    double nsPerBurst = nsPerSample * Session.PostTriggerSamples;

                    //We calculate the ticks per burst, from the ns per tick (see nsPerTick), so we can determine how many
                    //ticks happen per burst
                    double ticksPerBurst = nsPerBurst / nsPerTick;

                    //A 4-byte stamp's wraps are counted in 8 bits, so it rolls over at 2^32 ticks, which is corrected for once
                    //below; an 8-byte stamp does not roll over (F64)
                    ulong stampModulus = WideStamps ? 0UL : 0x100000000UL;

                    for (int buc = 1; buc < timestamps.Length; buc++)
                    {

                        //In case of rollback, we need to adjust the timestamps: by 2^32, the counter's modulus, not 2^32 - 1 (F65)
                        ulong top = timestamps[buc] < timestamps[buc - 1] ? timestamps[buc] + stampModulus : timestamps[buc];

                        //If the difference between the timestamps is less than the ticks per burst, we adjust the timestamps
                        if (top - timestamps[buc - 1] <= ticksPerBurst)
                        {
                            Debug.WriteLine($"Adjusting timestamp {buc}");
                            uint diff = (uint)(ticksPerBurst - (top - timestamps[buc - 1]) + (ticksPerSample * 2));

                            for (int buc2 = buc; buc2 < timestamps.Length; buc2++)
                                timestamps[buc2] += (uint)diff;
                        }
                    }

                    //Finally we calculate the delays between each burst.
                    //First timestamp is a sync timestamp, second timestamp is the end of the initial burst
                    //so they are discarded
                    var delays = new UInt64[timestamps.Length - 2];

                    for (int buc = 2; buc < timestamps.Length; buc++)
                    {
                        //In case of rollback, we need to adjust the timestamps: by 2^32, the counter's modulus, not 2^32 - 1 (F65)
                        ulong top = timestamps[buc] < timestamps[buc - 1] ? timestamps[buc] + stampModulus : timestamps[buc];
                        delays[buc - 2] = (UInt64)Math.Round(((top - timestamps[buc - 1]) - ticksPerBurst) * nsPerTick);
                        Debug.WriteLine(delays[buc - 2]);
                    }

                    for (int buc = 1; buc < timestamps.Length; buc++)
                    {
                        if (buc == 1)
                        {
                            BurstInfo burst = new BurstInfo
                            {
                                BurstSampleStart = Session.PreTriggerSamples,
                                BurstSampleEnd = Session.PreTriggerSamples + Session.PostTriggerSamples,
                                BurstSampleGap = 0,
                                BurstTimeGap = 0
                            };

                            bursts.Add(burst);
                        }
                        else
                        {
                            BurstInfo burst = new BurstInfo
                            {
                                BurstSampleStart = Session.PreTriggerSamples + (Session.PostTriggerSamples * (buc - 1)),
                                BurstSampleEnd = Session.PreTriggerSamples + (Session.PostTriggerSamples * buc),
                                BurstSampleGap = (ulong)(delays[buc - 2] / nsPerSample),
                                BurstTimeGap = (ulong)(delays[buc - 2])
                            };

                            bursts.Add(burst);
                        }
                    }
                    //timestamps = delays;
                }


                Session.Bursts = bursts.ToArray();

                for (int buc = 0; buc < Session.CaptureChannels.Length; buc++)
                    ExtractSamples(Session.CaptureChannels[buc], buc, samples);

                // Stopped while its reply was being read: StopCapture's captures are not reported
                if (Generation != Volatile.Read(ref captureGeneration))
                    return;

                // Before reporting, as below: who hears of it may start the next capture at once, and must not be told Busy
                capturing = false;

                if (CaptureCompletedHandler != null)
                    CaptureCompletedHandler(new CaptureEventArgs { Success = true, Session = Session, Status = status });
                else if (CaptureCompleted != null)
                    CaptureCompleted(this, new CaptureEventArgs { Success = true, Session = Session, Status = status });
            }
            catch (Exception ex)
            {
                // A capture StopCapture stopped is not reported; nor is one it stopped before the next began, whose
                // `capturing` is the next capture's
                if (!capturing || Generation != Volatile.Read(ref captureGeneration))
                    return;

                // Cleared before reporting, or every later capture on this driver would return Busy (F43)
                capturing = false;

                if (CaptureCompletedHandler != null)
                    CaptureCompletedHandler(new CaptureEventArgs { Success = false, Session = Session, Status = status, ErrorMessage = ex.Message });
                else if (CaptureCompleted != null)
                    CaptureCompleted(this, new CaptureEventArgs { Success = false, Session = Session, Status = status, ErrorMessage = ex.Message });
            }
        }

        // Reads a capture's status block: its length first, then the rest, which a later version may have made longer
        private static CaptureStatus ReadStatus(Stream stream, SerialPort? port, long deadline)
        {
            byte[] head = ReadExactly(stream, port, 2, deadline);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(head);

            if (length < CaptureStatus.Version1Length || length > 4096)
                throw new InvalidDataException($"A status block of {length} bytes");

            byte[] block = new byte[length];
            head.CopyTo(block, 0);
            ReadExactly(stream, port, length - 2, deadline).CopyTo(block, 2);

            return CaptureStatus.Parse(block);
        }

        // Waits for a capture's reply to begin. The device sends nothing until its trigger fires, which may be never, so
        // this wait has no limit. It ends when a byte arrives, when the connection is lost (a board unplugged, a socket
        // closed), or when StopCapture moves captureGeneration on, so that the read task does not outlive its capture
        // (F61). Over USB it returns the reply's first byte, which it has read; over the network it returns -1, having
        // only looked, and the reply is all still to be read.
        //
        // Over USB the wait is a read, in slices of ReplyWaitSliceMs, not a poll of BytesToRead: a read must already be
        // waiting when the reply comes. Polled, with no read waiting, the reply's first part gathers in Windows' USB
        // serial driver, and then the reply's last USB packet or two (64 or 128 bytes) are sometimes lost for good: on
        // board 1, a 100,000-byte reply that began at once (a blast on a running clock) lost them in 15 of 150 captures
        // polled, and in none of 150 read (System.IO.Ports both, in a scratch program; plan, Phase 2 step 24). Python's
        // pyserial, which reads, never lost any. A byte read after StopCapture's stop is still returned: the reply has
        // begun, and is read to its end, which keeps the connection in step.
        private int WaitForReply(Stream stream, SerialPort? port, TcpClient? client, int Generation)
        {
            while (true)
            {
                if (Generation != Volatile.Read(ref captureGeneration))
                    throw new OperationCanceledException("The capture was stopped");

                if (port != null)
                {
                    if (!port.IsOpen)
                        throw new IOException("The serial port closed");

                    int b;
                    stream.ReadTimeout = ReplyWaitSliceMs;

                    try
                    {
                        b = stream.ReadByte();
                    }
                    catch (TimeoutException)
                    {
                        continue;
                    }

                    if (b < 0)
                        throw new EndOfStreamException("The connection closed before the reply");

                    return b;
                }
                else if (client != null)
                {
                    if (client.Available > 0)
                        return -1;

                    // Readable with nothing to read: the device closed the connection
                    if (client.Client.Poll(0, SelectMode.SelectRead) && client.Available == 0)
                        throw new IOException("The connection closed");
                }
                else
                    throw new IOException("The connection is closed");

                Thread.Sleep(ReplyPollIntervalMs);
            }
        }

        // Reads exactly Count bytes by the deadline (Environment.TickCount64). A connection closed before they have all
        // come is a failure: the bytes missing would otherwise be taken as zero samples, and the capture reported as a
        // success (F61). So is a transfer that stalls, which would otherwise wait for ever (I11).
        private static byte[] ReadExactly(Stream stream, SerialPort? port, int Count, long deadline)
        {
            byte[] buffer = new byte[Count];
            int pos = 0;

            while (pos < Count)
            {
                if (port != null && !port.IsOpen)
                    throw new IOException($"The serial port closed after {pos} of {Count} bytes");

                stream.ReadTimeout = RemainingMs(deadline, $"{pos} of {Count} bytes");
                int read;

                // The stream's own timeout says only "The operation has timed out."; say how far the transfer got, and
                // what the port holds that the stream did not give (bytes SerialPort buffered itself, F60)
                try
                {
                    read = stream.Read(buffer, pos, Count - pos);
                }
                catch (TimeoutException ex)
                {
                    string waiting = port != null && port.IsOpen ? $", {port.BytesToRead} waiting at the port" : "";
                    throw new TimeoutException($"Timed out after {pos} of {Count} bytes{waiting}", ex);
                }

                if (read == 0)
                    throw new EndOfStreamException($"The connection closed after {pos} of {Count} bytes");

                pos += read;
            }

            return buffer;
        }

        // Reads one line of a reply, byte by byte, straight from the connection, within timeoutMs (Timeout.Infinite: no
        // limit). A StreamReader would read ahead, and keep in its buffer bytes of a capture's binary reply that arrived
        // with the line, where neither WaitForReply nor ReadExactly could see them (F60)
        private string ReadLine(int timeoutMs)
        {
            Stream stream = baseStream ?? throw new IOException("The connection is closed");
            long deadline = timeoutMs == Timeout.Infinite ? long.MaxValue : Environment.TickCount64 + timeoutMs;
            List<byte> line = new List<byte>();

            while (true)
            {
                stream.ReadTimeout = RemainingMs(deadline, "a reply");
                int b = stream.ReadByte();

                if (b < 0)
                    throw new EndOfStreamException("The connection closed in the middle of a reply");

                if (b == '\n')
                    break;

                line.Add((byte)b);
            }

            if (line.Count > 0 && line[line.Count - 1] == '\r')
                line.RemoveAt(line.Count - 1);

            return Encoding.ASCII.GetString(line.ToArray());
        }

        // The first line of the ID reply, which begins with DeviceNamePrefix. If a program before this one quit while the
        // device was sending it a capture, the rest of that capture can come first (the firmware stops that since 2026-12-30;
        // upstream's does not). It is binary, so it can hold line ends, and its last bytes are on the version's own line. If
        // no such line comes, the first one that did is returned, to be reported as what the device said
        private string ReadVersionLine()
        {
            long deadline = Environment.TickCount64 + ReplyTimeoutMs;
            string? first = null;

            while (true)
            {
                string line;

                try
                {
                    line = ReadLine((int)Math.Max(1, deadline - Environment.TickCount64));
                }
                catch (TimeoutException) when (first != null)
                {
                    return first;
                }

                int start = line.LastIndexOf(DeviceNamePrefix, StringComparison.Ordinal);

                if (start >= 0)
                    return line.Substring(start);

                first ??= line;
            }
        }

        // The time left before a deadline, as a stream's ReadTimeout; long.MaxValue is no deadline
        private static int RemainingMs(long deadline, string waitingFor)
        {
            if (deadline == long.MaxValue)
                return Timeout.Infinite;

            long remaining = deadline - Environment.TickCount64;

            if (remaining <= 0)
                throw new TimeoutException($"Timed out waiting for {waitingFor}");

            return (int)Math.Min(remaining, int.MaxValue);
        }

        private void ExtractSamples(AnalyzerChannel channel, int ChannelIndex, UInt32[]? samples)
        {
            if (channel == null || samples == null)
                return;

            //int idx = channel.ChannelNumber;
            byte[] levels = new byte[samples.Length];

            for (int sample = 0; sample < levels.Length; sample++)
                levels[sample] = (byte)((samples[sample] >> ChannelIndex) & 1);

            channel.Samples = levels;
        }

        private CaptureRequest ComposeRequest(CaptureSession session, int requestedSamples, CaptureMode mode)
        {
            // A history capture's trigger is found in its data (I16): its samples are asked for as they are, with no
            // allowance for the trigger's delay (F62)
            if (session.History)
            {
                bool edge = session.TriggerType == TriggerType.Edge;

                CaptureRequest request = new CaptureRequest
                {
                    triggerType = (byte)(session.TriggerType),
                    trigger = (byte)session.TriggerChannel,
                    invertedOrCount = edge ? (session.TriggerInverted ? (byte)1 : (byte)0) : (byte)session.TriggerBitCount,
                    triggerValue = edge ? (UInt16)0 : (UInt16)session.TriggerPattern,
                    channels = new byte[32],
                    channelCount = (byte)session.CaptureChannels.Length,
                    frequency = (uint)session.Frequency,
                    preSamples = (uint)session.PreTriggerSamples,
                    postSamples = (uint)session.PostTriggerSamples,
                    captureMode = (byte)mode
                };

                for (int buc = 0; buc < session.CaptureChannels.Length; buc++)
                    request.channels[buc] = (byte)session.CaptureChannels[buc].ChannelNumber;

                return request;
            }

            if (session.TriggerType == TriggerType.Edge || session.TriggerType == TriggerType.Blast)
            {
                CaptureRequest request = new CaptureRequest
                {
                    triggerType = (byte)(session.TriggerType),
                    trigger = (byte)session.TriggerChannel,
                    invertedOrCount = session.TriggerInverted ? (byte)1 : (byte)0,
                    channels = new byte[32],
                    channelCount = (byte)session.CaptureChannels.Length,
                    frequency = (uint)session.Frequency,
                    preSamples = (uint)session.PreTriggerSamples,
                    postSamples = (uint)session.PostTriggerSamples,
                    loopCount = (byte)session.LoopCount,
                    measure = session.MeasureBursts ? (byte)1 : (byte)0,
                    captureMode = (byte)mode
                };

                for (int buc = 0; buc < session.CaptureChannels.Length; buc++)
                    request.channels[buc] = (byte)session.CaptureChannels[buc].ChannelNumber;

                return request;
            }
            else
            {
                // The window is moved by the trigger's lag (F62), unless the device finds the trigger in its samples (I21),
                // which places it exactly where no fixed offset can
                int offset = FindsTrigger(session) ? 0 : TriggerLagSamples(session.TriggerType, session.Frequency);

                CaptureRequest request = new CaptureRequest
                {
                    triggerType = (byte)(session.TriggerType),
                    trigger = (byte)session.TriggerChannel,
                    invertedOrCount = (byte)session.TriggerBitCount,
                    triggerValue = (UInt16)session.TriggerPattern,
                    channels = new byte[32],
                    channelCount = (byte)session.CaptureChannels.Length,
                    frequency = (uint)session.Frequency,
                    preSamples = (uint)(session.PreTriggerSamples + offset),
                    postSamples = (uint)(session.PostTriggerSamples - offset),
                    captureMode = (byte)mode
                };

                for (int buc = 0; buc < session.CaptureChannels.Length; buc++)
                    request.channels[buc] = (byte)session.CaptureChannels[buc].ChannelNumber;

                return request;
            }
        }

        private bool ValidateSettings(CaptureSession session, int requestedSamples)
        {
            int[] numChan = session.CaptureChannels.Select(c => c.ChannelNumber).ToArray();
            var captureLimits = GetLimits(numChan);

            // A history capture (I16), as the firmware's StartCaptureHistory checks it: an Edge trigger's channel a real
            // channel, or at protocol 6 the external trigger input rising (a chained board's, I20); or a pattern as Complex
            // and Fast take it; the ring less its reserve; up to GetHistoryMaxFrequency; and the post-trigger samples within
            // the firmware's wait
            if (session.History)
            {
                var historyLimits = GetHistoryLimits(numChan);
                bool edge = session.TriggerType == TriggerType.Edge;
                bool external = edge && session.TriggerChannel == ChannelCount && !session.TriggerInverted && SupportsChainedHistory;

                return SupportsHistory &&
                    numChan.Min() >= 0 &&
                    numChan.Max() <= ChannelCount - 1 &&
                    session.TriggerType != TriggerType.Blast &&
                    (edge ? (session.TriggerChannel >= 0 && session.TriggerChannel <= ChannelCount - 1) || external :
                            session.TriggerBitCount >= 1 &&
                            session.TriggerBitCount <= (session.TriggerType == TriggerType.Complex ? 16 : 5) &&
                            session.TriggerChannel >= 0 &&
                            session.TriggerChannel + session.TriggerBitCount <= 16) &&
                    session.LoopCount == 0 &&
                    session.PreTriggerSamples >= historyLimits.MinPreSamples &&
                    // On its own too: a huge count makes the total wrap to a negative one, within any limit
                    session.PreTriggerSamples <= historyLimits.MaxPreSamples &&
                    session.PostTriggerSamples >= historyLimits.MinPostSamples &&
                    requestedSamples <= historyLimits.MaxTotalSamples &&
                    session.PostTriggerSamples <= GetHistoryMaxPostSamples(session.Frequency) &&
                    session.Frequency >= MinFrequency &&
                    session.Frequency <= GetHistoryMaxFrequency(numChan);
            }

            if (session.TriggerType == TriggerType.Edge)
            {
                if (
                    numChan.Min() < 0 ||
                    numChan.Max() > ChannelCount - 1 ||
                    session.TriggerChannel < 0 ||
                    session.TriggerChannel > ChannelCount || //MaxChannel + 1 = ext trigger
                    session.PreTriggerSamples < captureLimits.MinPreSamples ||
                    session.PostTriggerSamples < captureLimits.MinPostSamples ||
                    session.PreTriggerSamples > captureLimits.MaxPreSamples ||
                    session.PostTriggerSamples > captureLimits.MaxPostSamples ||
                    requestedSamples > captureLimits.MaxTotalSamples ||
                    session.Frequency < MinFrequency ||
                    session.Frequency > MaxFrequency ||
                        session.LoopCount > 254 ||
                    // As the firmware checks: measured bursts take LoopCount + 2 stamps, whose count is sent as one byte (F5)
                    (session.MeasureBursts && session.LoopCount > 253) ||
                    (session.BurstEdges && session.LoopCount != 0 && !SupportsBurstEdges)
                    )
                    return false;
            }
            else if (session.TriggerType == TriggerType.Blast)
            {
                if (
                    numChan.Min() < 0 ||
                    numChan.Max() > ChannelCount - 1 ||
                    session.TriggerChannel < 0 ||
                    session.TriggerChannel > ChannelCount || //MaxChannel + 1 = ext trigger
                    session.PreTriggerSamples < 0 ||
                    session.PostTriggerSamples < captureLimits.MinPostSamples ||
                    session.PreTriggerSamples > 0 ||
                    session.PostTriggerSamples > captureLimits.MaxTotalSamples ||
                    requestedSamples > captureLimits.MaxTotalSamples ||
                    session.Frequency < BlastFrequency ||
                    session.Frequency > BlastFrequency ||
                        session.LoopCount != 0
                    )
                    return false;
            }
            else
            {
                if (
                    numChan.Min() < 0 ||
                    numChan.Max() > ChannelCount - 1 ||
                    // As the firmware checks: a Fast pattern has at most 5 bits, at any base, and every pattern ends by
                    // channel 16 (F45)
                    session.TriggerBitCount < 1 ||
                    session.TriggerBitCount > (session.TriggerType == TriggerType.Complex ? 16 : 5) ||
                    session.TriggerChannel < 0 ||
                    session.TriggerChannel > 15 ||
                    session.TriggerChannel + session.TriggerBitCount > 16 ||
                    // The firmware takes no bursts for pattern triggers, and would send pre + post samples where the
                    // read expects pre + post x (LoopCount + 1), so the read would wait forever (F44). MeasureBursts
                    // without bursts expects no stamps, and works
                    session.LoopCount != 0 ||
                    session.PreTriggerSamples < captureLimits.MinPreSamples ||
                    session.PostTriggerSamples < GetMinPostSamples(session) ||
                    session.PreTriggerSamples > captureLimits.MaxPreSamples ||
                    session.PostTriggerSamples > captureLimits.MaxPostSamples ||
                    requestedSamples > captureLimits.MaxTotalSamples ||
                    session.Frequency < MinFrequency ||
                    session.Frequency > MaxFrequency
                    )
                    return false;
            }

            return true;
        }

        public override bool StopCapture()
        {
            if (!capturing)
                return false;

            capturing = false;

            // The read task stops at its next look, rather than waiting on the connection reopened below (F61)
            Interlocked.Increment(ref captureGeneration);

            // With the extensions the device answers a cancel at once with CAPTURE_CANCELLED (I9), so the connection need
            // not be reopened. The read task is let finish first: waiting, it ends at the end of its read's slice; if the
            // capture finished as it was cancelled, it reads that reply to its end, and the device, idle, ignores the cancel
            // byte. It must have finished before the cancel byte is sent, or its waiting read would take the first byte of
            // CAPTURE_CANCELLED. Anything other than CAPTURE_CANCELLED falls back to the reopening below, which leaves the
            // stream clean
            if (breadbox != null && !isNetwork && sp != null)
            {
                try
                {
                    readTask?.Wait(ReplyTimeoutMs);

                    // It had ended by itself, by its timeout say, and the reply is read: there is nothing to cancel, and no
                    // answer would come to wait for
                    if (replyRead)
                        return true;

                    sp.Write(new byte[] { 0xFF }, 0, 1);
                    sp.BaseStream.Flush();

                    if (ReadLine(3000) == "CAPTURE_CANCELLED")
                        return true;
                }
                catch { }
            }

            try
            {
                if (isNetwork)
                {
                    baseStream?.WriteByte(0xff);
                    baseStream?.Flush();
                    Thread.Sleep(2000);
                    tcpClient?.Close();
                    Thread.Sleep(1);
                    tcpClient = new TcpClient();
                    tcpClient.Connect(devAddr, devPort);
                    baseStream = tcpClient.GetStream();
                }
                else
                {
                    if (sp == null)
                        throw new IOException("The serial port is closed");

                    sp.Write(new byte[] { 0xFF }, 0, 1);
                    sp.BaseStream.Flush();
                    Thread.Sleep(2000);
                    sp.Close();
                    Thread.Sleep(1);
                    sp.Open();
                    baseStream = SerialReadAhead.Over(sp);

                    // The device went back to its nominal clock as the port closed; the next capture is to have the one set
                    if (systemClockSet != 0 && !SetSystemClock(systemClockSet))
                        throw new IOException("The device did not take its system clock again");
                }

                return true;
            }
            catch
            {
                // The connection could not be restored. Say so, and keep no stream that later calls would use as if it
                // were open: they fail at once instead, and the device has to be opened again (F63)
                baseStream = null;
                return false;
            }
        }

        #endregion

        #region Bootloader-related functions
        public override bool EnterBootloader()
        {
            try
            {
                if (capturing || baseStream == null)
                    return false;

                OutputPacket pack = new OutputPacket();
                pack.AddByte(4);
                baseStream.Write(pack.Serialize());
                baseStream.Flush();

                var result = ReadLine(ReplyTimeoutMs);

                return result == "RESTARTING_BOOTLOADER";
            }
            catch { return false; }
        }
        #endregion

        #region Network-related functions
        // Four decimal octets, each 0-255, as the device's address field takes them (F68)
        static bool IsIPv4Address(string text)
        {
            var parts = text.Split('.');
            return parts.Length == 4 && parts.All(p => p.Length >= 1 && p.Length <= 3 && p.All(char.IsAsciiDigit) && int.Parse(p) <= 255);
        }

        public override unsafe bool SendNetworkConfig(string AccesPointName, string Password, string IPAddress, ushort Port)
        {
            if (isNetwork || baseStream == null)
                return false;

            // Refused here, for every front end, rather than sent wrong:
            // - longer than the device's fields, less their NUL (33, 64 and 16 bytes): Marshal.Copy below wrote past
            //   the stack NetConfig (F36);
            // - not ASCII: Encoding.ASCII made each such character a '?', and the device then could not join (F54);
            // - an address that is not four decimal octets, which the firmware took as 0.0.0.0 (F68).
            if (AccesPointName == null || Password == null || IPAddress == null ||
                AccesPointName.Length > 32 || Password.Length > 63 || IPAddress.Length > 15 ||
                (AccesPointName + Password + IPAddress).Any(c => c > 0x7F) ||
                !IsIPv4Address(IPAddress))
                return false;

            NetConfig request = new NetConfig { Port = Port };
            byte[] name = Encoding.ASCII.GetBytes(AccesPointName);
            byte[] pass = Encoding.ASCII.GetBytes(Password);
            byte[] addr = Encoding.ASCII.GetBytes(IPAddress);

            Marshal.Copy(name, 0, new IntPtr(request.AccessPointName), name.Length);
            Marshal.Copy(pass, 0, new IntPtr(request.Password), pass.Length);
            Marshal.Copy(addr, 0, new IntPtr(request.IPAddress), addr.Length);

            OutputPacket pack = new OutputPacket();
            pack.AddByte(2);
            pack.AddStruct(request);

            baseStream.Write(pack.Serialize());
            baseStream.Flush();

            var result = ReadLine(5000);

            if (result == "SETTINGS_SAVED")
                return true;

            return false;
        }
        public override string? GetVoltageStatus()
        {
            if (!isNetwork)
                return "UNSUPPORTED";

            if(baseStream == null)
                return "DISCONNECTED";

            // Bounded (F51): a device that stopped answering froze the GUI, which polls this on its UI thread, for good. A
            // timeout or a broken connection gives null, which the GUI shows as no power status, rather than an exception
            // into its timer, which does not catch one
            try
            {
                OutputPacket pack = new OutputPacket();
                pack.AddByte(3);

                baseStream.Write(pack.Serialize());
                baseStream.Flush();

                return ReadLine(ReplyTimeoutMs);
            }
            catch (Exception ex) when (ex is IOException || ex is TimeoutException || ex is ObjectDisposedException)
            {
                return null;
            }
        }
        #endregion

        public bool Blink()
        {
            if (isNetwork)
                return false;

            OutputPacket pack = new OutputPacket();
            pack.AddByte(5);

            baseStream.Write(pack.Serialize());
            baseStream.Flush();

            var result = ReadLine(ReplyTimeoutMs);

            return result == "BLINKON";
        }

        public bool StopBlink()
        {
            if (isNetwork)
                return false;

            OutputPacket pack = new OutputPacket();
            pack.AddByte(6);

            baseStream.Write(pack.Serialize());
            baseStream.Flush();

            var result = ReadLine(ReplyTimeoutMs);

            return result == "BLINKOFF";
        }

        #region IDisposable implementation
        public override void Dispose()
        {
            // A capture still armed is cancelled before the connection closes, with the same byte StopCapture sends, so
            // that the device is not left waiting for a trigger with no host (F37). Over USB the firmware also cancels when
            // the port closes (DTR drops), but over the network nothing else tells it. capturing is left set, so that the
            // read task, failing on the closed port, still reports the capture as failed, as it did before this was added
            // (clearing it would silence that report, as StopCapture does). That report reaches a CaptureCompletedHandler
            // given to StartCapture, but not CaptureCompleted's subscribers: the event is cleared below, as upstream does.
            // The GUI subscribes to the event, so it must not rely on this report; it refuses Forget during a capture (F144).
            if (capturing)
            {
                try
                {
                    baseStream?.WriteByte(0xff);
                    baseStream?.Flush();
                }
                catch { }
            }

            try
            {
                sp.Close();
                sp.Dispose();
            }
            catch { }

            try
            {
                tcpClient.Close();
                tcpClient.Dispose();

            }
            catch { }

            try
            {
                baseStream.Close();
                baseStream.Dispose();
            }
            catch { }

            sp = null;
            baseStream = null;

            CaptureCompleted = null;
        }
        #endregion
    }
}