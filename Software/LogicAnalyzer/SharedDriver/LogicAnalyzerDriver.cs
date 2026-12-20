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

        static Regex regAddressPort = new Regex("([0-9]+\\.[0-9]+\\.[0-9]+\\.[0-9]+)\\:([0-9]+)");
        static Regex regChan = new Regex("^CHANNELS:([0-9]+)$");
        static Regex regBuf = new Regex("^BUFFER:([0-9]+)$");
        static Regex regFreq = new Regex("^FREQ:([0-9]+)$");
        static Regex regBlast = new Regex("^BLASTFREQ:([0-9]+)$");

        // Every read has a limit (I11). A reply to a command comes at once. A capture's data comes once its trigger has
        // fired, which may be never, so that wait has no limit (see WaitForReply); but from the first byte the rest comes
        // straight after, at USB full speed about 1 MB/s and less over WiFi, so it is given DataTimeoutMarginMs plus its
        // length at MinBytesPerSecond
        const int ReplyTimeoutMs = 10000;
        const int MinBytesPerSecond = 50_000;
        const int DataTimeoutMarginMs = 5000;
        const int ReplyPollIntervalMs = 10;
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
        const int BreadboxMinProtocol = 2;      //Version 2: the capture timeout and the status block's flags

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
                        case "SERIAL": info.Serial = value; break;
                        case "TEMP": info.TemperatureC = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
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

        #endregion

        public LogicAnalyzerDriver(string ConnectionString)
        {
            if (ConnectionString == null)
                throw new ArgumentNullException(ConnectionString);

            // Any failure, a handshake timeout or an IO error as well as a bad reply, closes what was opened: otherwise the
            // port stays open until the GC runs, and a retry is refused access, or the socket holds the device's only
            // client slot (F52)
            try
            {
                if (ConnectionString.IndexOf(":") != -1)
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
            baseStream = sp.BaseStream;

            OutputPacket pack = new OutputPacket();
            pack.AddByte(0);

            baseStream.Write(pack.Serialize());

            version = ReadLine(ReplyTimeoutMs);

            var devVersion = VersionValidator.GetVersion(version);

            if (!devVersion.IsValid)
            {
                Dispose();
                throw new DeviceConnectionException($"Invalid device version {DeviceVersion}, minimum supported version: V{VersionValidator.MAJOR_VERSION}_{VersionValidator.MINOR_VERSION}");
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
                throw new DeviceConnectionException($"Invalid device version {DeviceVersion}, minimum supported version: V{VersionValidator.MAJOR_VERSION}_{VersionValidator.MINOR_VERSION}");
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

                var mode = GetCaptureMode(Session.CaptureChannels.Select(c => c.ChannelNumber).ToArray());

                var request = ComposeRequest(Session, requestedSamples, mode);

                // With the Breadbox extensions, the same request as CMD_BREADBOX_CAPTURE, and a CAPTURE_OPTIONS after it
                // when there is a timeout: u16 length (8), u16 reserved, u32 timeoutMs (LogicAnalyzer_Structs.h)
                bool withStatus = breadbox != null;

                OutputPacket pack = new OutputPacket();
                pack.AddByte(withStatus ? CmdBreadboxCapture : (byte)1);
                pack.AddStruct(request);

                if (withStatus && CaptureTimeoutMs > 0)
                {
                    byte[] options = new byte[8];
                    BinaryPrimitives.WriteUInt16LittleEndian(options, 8);
                    BinaryPrimitives.WriteUInt32LittleEndian(options.AsSpan(4), CaptureTimeoutMs);
                    pack.AddBytes(options);
                }

                baseStream.Write(pack.Serialize());
                baseStream.Flush();

                var result = ReadLine(ReplyTimeoutMs);

                if (result == "CAPTURE_STARTED")
                {
                    capturing = true;
                    int generation = Interlocked.Increment(ref captureGeneration);
                    readTask = Task.Run(() => ReadCapture(Session, requestedSamples, mode, withStatus, generation, CaptureCompletedHandler));
                    return CaptureError.None;
                }
                return CaptureError.HardwareError;
            }
            catch { return CaptureError.HardwareError; }
        }

        private void ReadCapture(CaptureSession Session, int Samples, CaptureMode Mode, bool WithStatus, int Generation, Action<CaptureEventArgs>? CaptureCompletedHandler)
        {
            CaptureStatus? status = null;

            try
            {
                Stream stream = baseStream ?? throw new IOException("The connection is closed");
                SerialPort? port = isNetwork ? null : sp;
                TcpClient? client = isNetwork ? tcpClient : null;

                WaitForReply(port, client, Generation);

                int expectedStamps = Session.LoopCount == 0 || !Session.MeasureBursts ? 0 : Session.LoopCount + 2;
                int bytesPerSample = Mode == CaptureMode.Channels_8 ? 1 : (Mode == CaptureMode.Channels_16 ? 2 : 4);

                // The reply has begun, and the rest of it comes straight after: the sample count, the samples, the stamp
                // count, the stamps and, with the extensions, the status block, read by one deadline sized from their
                // length (I11)
                long replyBytes = 4 + (long)Samples * bytesPerSample + 1 + expectedStamps * 4 + (WithStatus ? CaptureStatus.Version2Length : 0);
                long deadline = Environment.TickCount64 + DataTimeoutMarginMs + replyBytes * 1000 / MinBytesPerSecond;

                uint length = BinaryPrimitives.ReadUInt32LittleEndian(ReadExactly(stream, port, 4, deadline));

                // With the extensions, a capture stopped by its timeout (I12), or whose samples the device could not place
                // (F2), is sent with no samples and no stamps, and its status block says which
                if (WithStatus && length == 0)
                {
                    ReadExactly(stream, port, 1, deadline);
                    status = ReadStatus(stream, port, deadline);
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

                // The samples and the stamp count byte that follows them
                byte[] sampleBytes = ReadExactly(stream, port, (int)length * bytesPerSample + 1, deadline);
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

                using BinaryReader rdStamps = new BinaryReader(new MemoryStream(ReadExactly(stream, port, stampsSent * 4, deadline)));
                UInt64[] timestamps = new UInt64[stampsSent];

                for (int buc = 0; buc < stampsSent; buc++)
                    timestamps[buc] = rdStamps.ReadUInt32();

                if (stampsSent != expectedStamps)
                    throw new InvalidDataException($"The device sent {stampsSent} burst stamps; {expectedStamps} were expected");

                // The status block: what was captured, as the device knows it (I10). The samples must give its CRC, and its
                // counts must be what was sent
                if (WithStatus)
                {
                    status = ReadStatus(stream, port, deadline);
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
                        tt = (tt & 0xFF000000) | (0x00FFFFFF - (tt & 0x00FFFFFF));
                        timestamps[buc] = tt;
                    }

                    //Next we calculate the ns per sample and the ns per burst
                    double nsPerSample = 1000000000.0 / Session.Frequency;
                    double ticksPerSample = nsPerSample / nsPerTick;
                    double nsPerBurst = nsPerSample * Session.PostTriggerSamples;

                    //We calculate the ticks per burst, from the ns per tick (see nsPerTick), so we can determine how many
                    //ticks happen per burst
                    double ticksPerBurst = nsPerBurst / nsPerTick;

                    for (int buc = 1; buc < timestamps.Length; buc++)
                    {

                        //In case of rollback, we need to adjust the timestamps
                        ulong top = timestamps[buc] < timestamps[buc - 1] ? timestamps[buc] + 0xFFFFFFFF : timestamps[buc];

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
                        //In case of rollback, we need to adjust the timestamps
                        ulong top = timestamps[buc] < timestamps[buc - 1] ? timestamps[buc] + 0xFFFFFFFF : timestamps[buc];
                        delays[buc - 2] = (UInt64)(((top - timestamps[buc - 1]) - ticksPerBurst) * nsPerTick);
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

                if (CaptureCompletedHandler != null)
                    CaptureCompletedHandler(new CaptureEventArgs { Success = true, Session = Session, Status = status });
                else if (CaptureCompleted != null)
                    CaptureCompleted(this, new CaptureEventArgs { Success = true, Session = Session, Status = status });

                capturing = false;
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
        // (F61). It looks without reading, so that no byte of the reply is taken before ReadExactly reads it.
        private void WaitForReply(SerialPort? port, TcpClient? client, int Generation)
        {
            while (true)
            {
                if (Generation != Volatile.Read(ref captureGeneration))
                    throw new OperationCanceledException("The capture was stopped");

                if (port != null)
                {
                    if (!port.IsOpen)
                        throw new IOException("The serial port closed");

                    if (port.BytesToRead > 0)
                        return;
                }
                else if (client != null)
                {
                    if (client.Available > 0)
                        return;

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
                int read = stream.Read(buffer, pos, Count - pos);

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
            UInt32 mask = (UInt32)1 << ChannelIndex;
            channel.Samples = samples.Select(s => (s & mask) != 0 ? (byte)1 : (byte)0).ToArray();
        }

        private CaptureRequest ComposeRequest(CaptureSession session, int requestedSamples, CaptureMode mode)
        {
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
                double samplePeriod = 1000000000.0 / session.Frequency;
                double delay = session.TriggerType == TriggerType.Fast ? TriggerDelays.FastTriggerDelay : TriggerDelays.ComplexTriggerDelay;
                double delayPeriod = (1.0 / MaxFrequency) * 1000000000.0 * delay;
                int offset = (int)(Math.Round((delayPeriod / samplePeriod) + 0.3, 0));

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
                        session.LoopCount > 254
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
                    session.PostTriggerSamples < captureLimits.MinPostSamples ||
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
            // not be reopened. The read task is let finish first: waiting, it ends at its next look; if the capture
            // finished as it was cancelled, it reads that reply to its end, and the device, idle, ignores the cancel byte.
            // Anything other than CAPTURE_CANCELLED falls back to the reopening below, which leaves the stream clean
            if (breadbox != null && !isNetwork && sp != null)
            {
                try
                {
                    sp.Write(new byte[] { 0xFF }, 0, 1);
                    sp.BaseStream.Flush();
                    readTask?.Wait(ReplyTimeoutMs);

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
                    baseStream = sp.BaseStream;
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
        public override unsafe bool SendNetworkConfig(string AccesPointName, string Password, string IPAddress, ushort Port)
        {
            if (isNetwork || baseStream == null)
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

            OutputPacket pack = new OutputPacket();
            pack.AddByte(3);

            baseStream.Write(pack.Serialize());
            baseStream.Flush();

            // Unlimited, as before: a timeout here would throw into the GUI's timer, which does not catch it. F51 (WiFi,
            // Decision 5) is to bound it and move it off the UI thread together
            var result = ReadLine(Timeout.Infinite);

            return result;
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
            // (clearing it would silence that report, as StopCapture does). The GUI's capture-completed handler is what
            // re-enables its controls when Forget closes the device mid-capture.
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