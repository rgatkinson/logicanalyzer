using CLCapture;
using CommandLine;
using Newtonsoft.Json;
using SharedDriver;
using System.IO.Ports;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.Channels;

// Anchored, and each octet 0-255: unanchored, they let junk such as '1.2.3.4:5000' through as an address (F68)
Regex regAddressPort = new Regex("^(25[0-5]|2[0-4][0-9]|1?[0-9]?[0-9])(\\.(25[0-5]|2[0-4][0-9]|1?[0-9]?[0-9])){3}\\:[0-9]+$");
Regex regAddress = new Regex("^(25[0-5]|2[0-4][0-9]|1?[0-9]?[0-9])(\\.(25[0-5]|2[0-4][0-9]|1?[0-9]?[0-9])){3}$");
// The capture's driver: a LogicAnalyzerDriver, or for chained devices a MultiAnalyzerDriver (I20)
AnalyzerDriverBase? driver = null;

TaskCompletionSource<CaptureEventArgs> captureCompletedTask;

Console.CancelKeyPress += Console_CancelKeyPress;

return await Parser.Default.ParseArguments<CLCaptureOptions, CLNetworkOptions, CLListOptions>(args)
        .MapResult(
            async (CLCaptureOptions opts) => await Capture(opts),
            async (CLNetworkOptions opts) => Configure(opts),
            async (CLListOptions opts) => List(opts),
            // Help and version are not failures (F73)
            errs => Task.FromResult(errs.IsHelp() || errs.IsVersion() ? 0 : -1)
            );

async Task<int> Capture(CLCaptureOptions opts)
{
    bool isNetworkAddress = regAddressPort.IsMatch(opts.AddressPort);
    var ports = SerialPort.GetPortNames();

    // Chained devices (I20): their serial ports, the master first, captured through MultiAnalyzerDriver
    string[] chainPorts = opts.AddressPort.Split(",", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    bool chained = chainPorts.Length > 1;

    if (chained)
    {
        if (chainPorts.Length > 5)
        {
            Console.WriteLine("At most 5 devices can be chained.");
            return -1;
        }

        var missing = chainPorts.Where(c => !ports.Any(p => p.ToLower() == c.ToLower())).ToArray();

        if (missing.Length > 0)
        {
            Console.WriteLine($"Cannot find the serial port(s) {string.Join(", ", missing)}; chained devices are given by their serial ports.");
            return -1;
        }
    }
    else if (!isNetworkAddress && !ports.Any(p => p.ToLower() == opts.AddressPort.ToLower()))
    {
        Console.WriteLine("Cannot find specified serial port or address has an incorrect format.");
        return -1;
    }

    if(string.IsNullOrWhiteSpace(opts.OutputFile))
    {
        Console.WriteLine("Output file not specified.");
        return -1;
    }

    bool toFile = opts.OutputFile != "-";
    bool many = opts.OnRequest || opts.Repeat != 0;
    string ext = Path.GetExtension(opts.OutputFile).ToLower();

    if (toFile && ext != ".csv" && ext != ".lac" && ext != ".vcd")
    {
        Console.WriteLine("Unsupported output file type. Must be .csv, .lac or .vcd.");
        return -1;
    }

    // The changes are given in the summary only
    if (!toFile)
        opts.Json = true;

    if (opts.Repeat < 0 || (opts.OnRequest && opts.Repeat != 0))
    {
        Console.WriteLine("--repeat takes the number of captures, and not together with --on-request.");
        return -1;
    }

    if (opts.OnRequest && opts.TimeoutMs == 0)
    {
        Console.WriteLine("--on-request needs --timeout, so that a trigger that never comes cannot hold it up.");
        return -1;
    }

    if (many && toFile && !Path.GetFileName(opts.OutputFile).Contains("{n}"))
    {
        Console.WriteLine("With --on-request and --repeat the output file's name needs {n}, where each capture's number goes; or give - for no file.");
        return -1;
    }

    // Before capturing, not after: a path that cannot be written used to crash the tool once the data had been taken (F66)
    if (toFile)
    {
        try
        {
            string fullPath = Path.GetFullPath(opts.OutputFile);
            string? folder = Path.GetDirectoryName(fullPath);

            if (folder != null && !Directory.Exists(folder))
            {
                Console.WriteLine($"The output file's folder does not exist: {folder}");
                return -1;
            }

            if (Directory.Exists(fullPath))
            {
                Console.WriteLine($"The output file is a folder: {fullPath}");
                return -1;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Invalid output file name: {ex.Message}");
            return -1;
        }
    }

    CLChannel[]? channels;

    try
    {

        channels = opts.Channels?.Split(",", StringSplitOptions.RemoveEmptyEntries).Select(c => new CLChannel(c)).ToArray();

        // Commas alone leave an empty list
        if (channels == null || channels.Length == 0)
        {
            Console.WriteLine("No capture channels specified.");
            return -1;
        }

        // 24 a device, chained devices numbered on from the master's (MultiAnalyzerDriver)
        if (channels.Any(c => c.ChannelNumber < 1 || c.ChannelNumber > 24 * chainPorts.Length))
        {
            Console.WriteLine("Specified capture channels out of range.");
            return -1;
        }

        // Samples are packed by position in the list, so a channel listed twice pushed another out of the capture
        // mode's width, and its data read as zeros (F69)
        var repeated = channels.GroupBy(c => c.ChannelNumber).Where(g => g.Count() > 1).Select(g => g.Key).ToArray();

        if (repeated.Length > 0)
        {
            Console.WriteLine($"Channels listed more than once: {string.Join(", ", repeated)}.");
            return -1;
        }

    }
    catch (Exception ex)
    {
        Console.WriteLine(ex.Message);
        return -1;
    }

    // Parsed here rather than by the command line parser, which would report any error only as a bad format (F73)
    CLTrigger trigger;

    try
    {
        trigger = new CLTrigger(opts.Trigger ?? "");
    }
    catch (ArgumentException ex)
    {
        Console.WriteLine($"Invalid trigger definition: {ex.Message}");
        return -1;
    }

    if (trigger.Value == null)
    {
        Console.WriteLine("Invalid trigger definition: no Value.");
        return -1;
    }

    // Every condition the driver refuses a request on is checked here, so that its BadParams, which cannot say why,
    // is not what the user sees (F70)
    switch (trigger.TriggerType)
    {
        case TriggerType.Edge:
        case TriggerType.Blast:

            if (trigger.Channel < 1 || trigger.Channel > 24)
            {
                Console.WriteLine("Trigger channel out of range.");
                return -1;
            }

            // Exactly one digit: anything but "0" used to be taken as a rising edge (F72)
            if (trigger.Value != "0" && trigger.Value != "1")
            {
                Console.WriteLine("An Edge or Blast trigger's Value is 1 (rising edge) or 0 (falling edge).");
                return -1;
            }

            break;

        case TriggerType.Fast:

            if (trigger.Channel < 1)
            {
                Console.WriteLine("Trigger channel out of range.");
                return -1;
            }

            if (trigger.Value.Length > 5)
            {
                Console.WriteLine("Fast trigger only supports up to 5 channels.");
                return -1;
            }

            if (trigger.Value.Length + trigger.Channel > 17)
            {
                Console.WriteLine("Fast trigger can only be used with the first 16 channels.");
                return -1;
            }

            break;

        case TriggerType.Complex:

            if (trigger.Channel < 1)
            {
                Console.WriteLine("Trigger channel out of range.");
                return -1;
            }

            if (trigger.Value.Length > 16)
            {
                Console.WriteLine("Complex trigger only supports up to 16 channels.");
                return -1;
            }

            if (trigger.Value.Length + trigger.Channel > 17)
            {
                Console.WriteLine("Complex trigger can only be used with the first 16 channels.");
                return -1;
            }

            break;

        default:

            Console.WriteLine($"Unknown trigger type {trigger.TriggerType}.");
            return -1;
    }

    if ((trigger.TriggerType == TriggerType.Fast || trigger.TriggerType == TriggerType.Complex) && opts.BurstCount > 1)
    {
        Console.WriteLine("Fast and Complex captures cannot be taken in bursts.");
        return -1;
    }

    if (opts.BurstCount > 255)
    {
        Console.WriteLine("At most 255 bursts can be captured.");
        return -1;
    }

    // The device counts the stamps, one more than the bursts, in one byte
    if (opts.MeasureBurst && opts.BurstCount > 254)
    {
        Console.WriteLine("At most 254 bursts can be measured (-m).");
        return -1;
    }

    if (opts.BurstEdges && opts.BurstCount < 2)
    {
        Console.WriteLine("--burst-edges is for a capture in bursts (-b).");
        return -1;
    }

    // MultiAnalyzerDriver's conditions (I20): the master's trigger starts every device, through its trigger output, which
    // only a Complex or Fast trigger drives, or in a history capture an Edge trigger too; and no bursts
    if (chained)
    {
        string? problem = null;

        if (!opts.History && trigger.TriggerType != TriggerType.Complex && trigger.TriggerType != TriggerType.Fast)
            problem = "A chained capture takes a Complex or Fast trigger, on the master's channels 1-16 (a history capture an Edge trigger too).";
        else if (opts.History && trigger.TriggerType == TriggerType.Blast)
            problem = "A chained history capture takes an Edge, Complex or Fast trigger on the master's channels.";
        else if (opts.BurstCount > 1)
            problem = "A chained capture cannot be taken in bursts.";

        if (problem != null)
        {
            Console.WriteLine(problem);
            return -1;
        }
    }

    CaptureSession session = new CaptureSession();
    session.Frequency = opts.SamplingFrequency;
    session.PreTriggerSamples = opts.PreSamples;
    session.PostTriggerSamples = opts.PostSamples;
    session.CaptureChannels = channels.OrderBy(c => c.ChannelNumber).Select(c => new AnalyzerChannel { ChannelNumber = c.ChannelNumber - 1, ChannelName = c.ChannelName }).ToArray();
    session.LoopCount = opts.BurstCount > 1 ? opts.BurstCount - 1 : 0;
    session.MeasureBursts = opts.MeasureBurst;
    session.BurstEdges = opts.BurstEdges;
    session.TriggerType = trigger.TriggerType;
    session.TriggerChannel = trigger.Channel - 1;
    session.History = opts.History;

    if (session.TriggerType == TriggerType.Edge || session.TriggerType == TriggerType.Blast)
    {
        session.TriggerInverted = trigger.Value == "0";
    }
    else
    {
        session.TriggerBitCount = trigger.Value.Length;
        session.TriggerPattern = 0;

        for (int buc = 0; buc < trigger.Value.Length; buc++)
        {
            if (trigger.Value[buc] == '1')
                session.TriggerPattern |= (UInt16)(1 << buc);
        }
    }

    Console.WriteLine($"Opening logic analyzer in {opts.AddressPort}...");

    // The driver as what it is, for the Breadbox extensions: the single device's, or the chained devices' (I20)
    LogicAnalyzerDriver? single = null;
    MultiAnalyzerDriver? multi = null;

    try
    {
        if (chained)
            driver = multi = new MultiAnalyzerDriver(chainPorts);
        else
            driver = single = new LogicAnalyzerDriver(opts.AddressPort);
    }
    catch (Exception ex)
    {
        // With the driver's reason, such as a firmware version too old (F73)
        Console.WriteLine($"Error detecting Logic Analyzer in port/address {opts.AddressPort}: {ex.Message}");
        return -1;
    }

    Console.WriteLine($"Connected to device {driver.DeviceVersion} in port/address {opts.AddressPort}");
    Console.WriteLine($"Device max. frequency: {driver.MaxFrequency}");
    Console.WriteLine($"Device max. channels: {driver.ChannelCount}");
    Console.WriteLine($"Device buffer size: {driver.BufferSize}");

    // The Breadbox extensions, if the device has them (I13): the capture then ends with the device's status block, and can
    // have a timeout. Over USB only; --stock keeps to the stock protocol. Chained, every device must have them, and the
    // master's are shown (I20)
    string deviceVersion = driver.DeviceVersion ?? "";
    BreadboxInfo? breadboxInfo = null;

    if (!opts.Stock && !isNetworkAddress)
    {
        if (single != null && single.EnableBreadboxExtensions())
            breadboxInfo = single.Breadbox;
        else if (multi != null && multi.EnableBreadboxExtensions())
            breadboxInfo = multi.Breadbox;
    }

    if (breadboxInfo != null)
        Console.WriteLine($"Breadbox extensions: protocol {breadboxInfo.Protocol}, system clock {breadboxInfo.SystemClockHz} Hz, serial {breadboxInfo.Serial}" +
                          (breadboxInfo.Chip != null ? $", {breadboxInfo.Chip} stepping {breadboxInfo.Stepping}" : "") +
                          $", firmware {breadboxInfo.Firmware ?? "before 7.0"}{(breadboxInfo.Build != null ? $" build {breadboxInfo.Build}" : "")}");

    if (breadboxInfo != null && multi != null && multi.Builds.Distinct().Count() > 1)
        Console.WriteLine($"Warning: the devices have different firmware builds: {string.Join(", ", multi.Builds.Select(b => b ?? "before 7.0"))}.");

    if (opts.TimeoutMs > 0)
    {
        if (breadboxInfo == null)
        {
            driver.Dispose();
            Console.WriteLine("A capture timeout needs the device's Breadbox extensions, which are not in use.");
            return -1;
        }

        if (multi != null)
            multi.CaptureTimeoutMs = opts.TimeoutMs;
        else
            single!.CaptureTimeoutMs = opts.TimeoutMs;
    }

    // An edge for each burst (U1), which the driver refuses without the extensions; chained devices take no bursts
    if (opts.BurstEdges && !single!.SupportsBurstEdges)
    {
        driver.Dispose();
        Console.WriteLine("--burst-edges needs the device's Breadbox extensions at protocol 8 or later, which are not in use.");
        return -1;
    }

    // A system clock other than the nominal (I15): set before the rates are checked, since they follow it
    if (opts.SystemClockHz > 0)
    {
        if (breadboxInfo == null || breadboxInfo.Protocol < 3)
        {
            driver.Dispose();
            Console.WriteLine("Setting the system clock needs the device's Breadbox extensions at protocol 3 or later, which are not in use.");
            return -1;
        }

        if (!(multi != null ? multi.SetSystemClock(opts.SystemClockHz) : single!.SetSystemClock(opts.SystemClockHz)))
        {
            driver.Dispose();
            Console.WriteLine($"{(multi != null ? "One of the devices" : "The device")} did not set its system clock to {opts.SystemClockHz} Hz: it takes {breadboxInfo.SystemClockMinHz}-{breadboxInfo.SystemClockMaxHz} Hz, in whole kHz its PLL makes exactly.");
            return -1;
        }

        Console.WriteLine($"System clock set to {breadboxInfo.SystemClockHz} Hz{(multi != null ? " on every device" : $": blast rate {driver.BlastFrequency}")}, highest other rate {driver.MaxFrequency}");
    }

    int[] channelNumbers = session.CaptureChannels.Select(c => c.ChannelNumber).ToArray();
    // A history capture's conditions, from the single device's driver or the chained devices' (I20)
    bool supportsHistory = multi != null ? multi.SupportsHistory : single!.SupportsHistory;
    Func<int[], CaptureLimits> historyLimits = multi != null ? multi.GetHistoryLimits : single!.GetHistoryLimits;
    Func<int[], int> historyMaxFrequency = multi != null ? multi.GetHistoryMaxFrequency : single!.GetHistoryMaxFrequency;
    Func<int, int> historyMaxPostSamples = multi != null ? multi.GetHistoryMaxPostSamples : single!.GetHistoryMaxPostSamples;
    var limits = opts.History ? historyLimits(channelNumbers) : driver.GetLimits(channelNumbers);

    if (opts.History)
    {
        // A history capture (I16): the driver's conditions (LogicAnalyzerDriver.ValidateSettings), each with its message
        string? problem = null;
        int maxPost = historyMaxPostSamples(opts.SamplingFrequency);

        if (!supportsHistory)
            problem = chained ? "Chained history captures need every device's Breadbox extensions at protocol 6 or later, over USB, which are not in use." :
                                "History captures need the device's Breadbox extensions at protocol 3 or later, over USB, which are not in use.";
        else if (session.TriggerType == TriggerType.Blast)
            problem = "A history capture takes an Edge, Complex or Fast trigger, not Blast.";
        else if (session.TriggerType == TriggerType.Edge && session.TriggerChannel > driver.ChannelCount - 1)
            problem = $"A history capture's Edge trigger must be on a channel (1-{driver.ChannelCount}), not the external trigger.";
        else if (session.LoopCount != 0)
            problem = "History captures cannot be taken in bursts.";
        else if (opts.SamplingFrequency > historyMaxFrequency(channelNumbers) || opts.SamplingFrequency < driver.MinFrequency)
            problem = $"Requested sampling frequency out of the device's history capture range for these channels " +
                      $"({driver.MinFrequency}-{historyMaxFrequency(channelNumbers)}; above {driver.MaxFrequency}, channels 1-14 only).";
        // The pre-trigger samples on their own too: a huge count makes the total wrap to a negative one, within any limit
        else if (session.PostTriggerSamples < limits.MinPostSamples || session.PreTriggerSamples > limits.MaxPreSamples ||
                 session.TotalSamples > limits.MaxTotalSamples)
            problem = $"A history capture of these channels takes at least {limits.MinPostSamples} post-trigger samples and at most {limits.MaxTotalSamples} in all.";
        else if (session.PostTriggerSamples > maxPost)
            problem = $"At {opts.SamplingFrequency} samples/s a history capture takes at most {Math.Max(0, maxPost)} post-trigger samples (the device waits up to 5 ms for them).";

        if (problem != null)
        {
            driver.Dispose();
            Console.WriteLine(problem);
            return -1;
        }
    }
    else if (session.TriggerType == TriggerType.Blast)
    {
        // Blast mode samples at one rate only, the device's blast frequency, and only after the trigger: no pre-trigger
        // samples and no bursts. These are the driver's own conditions (LogicAnalyzerDriver.ValidateSettings).
        if (opts.SamplingFrequency != driver.BlastFrequency)
        {
            driver.Dispose();
            Console.WriteLine($"Blast captures must sample at the device's blast frequency ({driver.BlastFrequency}).");
            return -1;
        }

        if (session.PreTriggerSamples != 0)
        {
            driver.Dispose();
            Console.WriteLine("Blast captures take no pre-trigger samples: specify 0.");
            return -1;
        }

        if (session.PostTriggerSamples > limits.MaxTotalSamples || session.PostTriggerSamples < limits.MinPostSamples)
        {
            driver.Dispose();
            Console.WriteLine($"Requested post-trigger samples out of device's capabilities ({limits.MinPostSamples}-{limits.MaxTotalSamples}).");
            return -1;
        }

        if (session.LoopCount != 0)
        {
            driver.Dispose();
            Console.WriteLine("Blast captures cannot be taken in bursts.");
            return -1;
        }
    }
    else
    {
        if (opts.SamplingFrequency > driver.MaxFrequency || opts.SamplingFrequency < driver.MinFrequency)
        {
            driver.Dispose();
            Console.WriteLine($"Requested sampling frequency out of device's capabilities ({driver.MinFrequency}-{driver.MaxFrequency}).");
            return -1;
        }

        if (session.PreTriggerSamples > limits.MaxPreSamples || session.PreTriggerSamples < limits.MinPreSamples)
        {
            driver.Dispose();
            Console.WriteLine($"Requested pre-trigger samples out of device's capabilities ({limits.MinPreSamples}-{limits.MaxPreSamples}).");
            return -1;
        }

        if (session.PostTriggerSamples > limits.MaxPostSamples || session.PostTriggerSamples < limits.MinPostSamples)
        {
            driver.Dispose();
            Console.WriteLine($"Requested post-trigger samples out of device's capabilities ({limits.MinPostSamples}-{limits.MaxPostSamples}).");
            return -1;
        }

        // A chain's limits already leave room for the trigger's lag
        if (single != null && session.PostTriggerSamples < single.GetMinPostSamples(session))
        {
            int minimum = single.GetMinPostSamples(session);
            driver.Dispose();
            Console.WriteLine($"At {session.Frequency} samples/s this trigger takes at least {minimum} post-trigger samples: the capture is moved by the trigger's lag.");
            return -1;
        }

        if (session.TotalSamples > limits.MaxTotalSamples)
        {
            driver.Dispose();
            Console.WriteLine($"Requested total samples exceed device's capabilities ({limits.MaxTotalSamples}).");
            return -1;
        }
    }

    if (many)
        return await CaptureMany(opts, session, deviceVersion, breadboxInfo, multi);

    // Asynchronous continuations: the rest of this method must not run on the driver's read thread, before that thread
    // has cleared its `capturing` (F75)
    captureCompletedTask = new TaskCompletionSource<CaptureEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);

    Console.WriteLine("Starting capture...");
    var resStart = driver.StartCapture(session, CaptureFinished);

    if (resStart != CaptureError.None)
    {
        switch (resStart)
        {
            case CaptureError.Busy:
                Console.WriteLine("Device is busy, stop the capture before starting a new one.");
                return -1;
            case CaptureError.BadParams:
                // Everything the driver checks is checked above (F70), so this is a case neither foresaw
                Console.WriteLine("Specified parameters are incorrect for this device. Its limits for these channels:");
                Console.WriteLine($"    -Frequency: {driver.MinFrequency}-{driver.MaxFrequency} ({driver.BlastFrequency} in blast mode)");
                Console.WriteLine($"    -PreSamples: {limits.MinPreSamples}-{limits.MaxPreSamples} (0 in blast mode)");
                Console.WriteLine($"    -PostSamples: {limits.MinPostSamples}-{limits.MaxPostSamples}");
                Console.WriteLine($"    -Total samples: {limits.MaxTotalSamples}");
                return -1;
            case CaptureError.HardwareError:
                Console.WriteLine("Device reported error starting capture. Restart the device and try again.");
                return -1;
            case CaptureError.UnexpectedError:
                Console.WriteLine("Unexpected error. Restart the device and try again.");
                return -1;
        }
    }

    var result = await captureCompletedTask.Task;

    driver?.Dispose();
    driver = null;

    var status = result.Status;

    // The device's trigger index can differ from the output's: for Complex and Fast triggers the driver asks for a few
    // more pre-trigger samples, its estimate of the trigger path's delay, so that the output's trigger sample, at the
    // pre-trigger count, is where the pattern appeared
    if (status != null)
        Console.WriteLine($"Status: {status.SampleRateHz:0.###} samples/s ({session.Frequency} requested), the device's trigger at its sample {status.TriggerIndex} " +
                          $"with {status.ValidPreSamples} real samples before it, overrun {status.Overrun.ToString().ToLower()}, " +
                          $"{(status.TemperatureC is double t ? $"{t:0.00} C, " : "")}armed {status.ArmedMicros} us, CRC {(status.CrcMatches ? "matches" : "does not match")}");

    if (!result.Success)
    {
        Console.WriteLine($"Error capturing data{(result.ErrorMessage != null ? ": " + result.ErrorMessage : ".")}");

        if (opts.Json)
            Console.WriteLine(CaptureSummary(opts, session, deviceVersion, breadboxInfo, multi?.CaptureIsHistory ?? session.History, result, null));

        return -1;
    }

    // Otherwise nothing but the count above says so, and in the file they look like samples of a quiet signal
    int fill = FillSamples(session, status);

    if (fill > 0)
        Console.WriteLine($"Warning: the first {fill} sample{(fill == 1 ? " was" : "s were")} never taken, as the trigger came too early. " +
                          (!toFile ? "The changes begin after them." : ext == ".vcd" ? "The file shows x (unknown) there." : "The file has filler there, which looks like a steady signal."));

    Console.WriteLine(toFile ? "Capture complete, writing output file(s)..." : "Capture complete.");

    // Checked before capturing, but the disk can still refuse: report it rather than crash (F66)
    try
    {
        if (toFile)
            await WriteOutput(session, opts.OutputFile, status, deviceVersion);
    }
    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
    {
        Console.WriteLine($"Could not write the output: {ex.Message}");

        if (opts.Json)
            Console.WriteLine(CaptureSummary(opts, session, deviceVersion, breadboxInfo, multi?.CaptureIsHistory ?? session.History, result, $"Could not write the output: {ex.Message}"));

        return -1;
    }

    Console.WriteLine("Done.");

    if (opts.Json)
        Console.WriteLine(CaptureSummary(opts, session, deviceVersion, breadboxInfo, multi?.CaptureIsHistory ?? session.History, result, null));

    return 0;
}

// Captures on one connection, for --on-request and --repeat: the same one each time. Each is answered with its JSON summary, a
// line and nothing else, whether it succeeded or not, and the next can follow. Ends with an error only if no more can be taken
async Task<int> CaptureMany(CLCaptureOptions opts, CaptureSession session, string deviceVersion, BreadboxInfo? breadboxInfo, MultiAnalyzerDriver? multi)
{
    int number = 0;
    bool lost = false;

    while (!lost && (opts.OnRequest || number < opts.Repeat))
    {
        if (opts.OnRequest)
        {
            string? request = await Console.In.ReadLineAsync();

            if (request == null)
                break;

            if (request.Trim() != "" && request.Trim() != "capture")
            {
                Console.WriteLine(JsonConvert.SerializeObject(new { success = false, error = $"Unknown request: {request.Trim()}. An empty line or the word capture takes one." }));
                continue;
            }
        }

        number++;
        string? outputFile = opts.OutputFile == "-" ? null : opts.OutputFile!.Replace("{n}", number.ToString());
        string? writeError = null;
        CaptureEventArgs result;

        // The last capture's, which chained devices would copy
        foreach (var channel in session.CaptureChannels)
            channel.Samples = null;

        session.Bursts = null;
        captureCompletedTask = new TaskCompletionSource<CaptureEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = driver!.StartCapture(session, CaptureFinished);

        if (started == CaptureError.None)
            result = await captureCompletedTask.Task;
        else
        {
            // The settings were checked, and the last capture has ended: so the connection is gone, or the device will not capture
            result = new CaptureEventArgs { Success = false, Session = session, ErrorMessage = $"The capture could not be started ({started})" };
            lost = true;
        }

        if (result.Success && outputFile != null)
        {
            try
            {
                await WriteOutput(session, outputFile, result.Status, deviceVersion);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                writeError = $"Could not write the output: {ex.Message}";
            }
        }

        Console.WriteLine(CaptureSummary(opts, session, deviceVersion, breadboxInfo, multi?.CaptureIsHistory ?? session.History, result, writeError, number, outputFile));
    }

    driver?.Dispose();
    driver = null;
    return lost ? -1 : 0;
}

// Each channel's changes, for the summary: its level at the first sample taken, and the samples from which it has another, each
// time the opposite. Samples never taken (FillSamples) are left out. By channel number, as asked for
Dictionary<string, object> Changes(CaptureSession session, int firstSample)
{
    var changes = new Dictionary<string, object>();

    foreach (var channel in session.CaptureChannels)
    {
        ReadOnlySpan<byte> samples = channel.Samples;
        var at = new List<int>();
        byte first = firstSample < samples.Length ? samples[firstSample] : (byte)0;
        byte level = first;

        for (int position = firstSample; position < samples.Length;)
        {
            int same = samples.Slice(position).IndexOfAnyExcept(level);

            if (same < 0)
                break;

            position += same;
            level = samples[position];
            at.Add(position);
        }

        changes[(channel.ChannelNumber + 1).ToString()] = new { first = (int)first, at };
    }

    return changes;
}

// How many of the output's first samples were never taken, because the trigger came before all the pre-trigger samples asked
// for were there: they are fill. 0 without a status block, as nothing then tells
int FillSamples(CaptureSession session, CaptureStatus? status)
{
    return status == null ? 0 : (int)Math.Clamp((long)status.TriggerIndex - status.ValidPreSamples, 0, session.PreTriggerSamples);
}

// The one-line JSON summary of a capture (--json, I13): what was asked for, what was captured and, with the Breadbox
// extensions, what the device's status block says. Always the last line of the output
string CaptureSummary(CLCaptureOptions opts, CaptureSession session, string deviceVersion, BreadboxInfo? info, bool history, CaptureEventArgs result,
                      string? writeError, int? number = null, string? outputFile = null)
{
    var status = result.Status;
    bool toFile = opts.OutputFile != "-";

    var summary = new Dictionary<string, object?>
    {
        ["success"] = result.Success && writeError == null,
        ["error"] = writeError ?? (result.Success ? null : result.ErrorMessage ?? "Error capturing data"),
        ["port"] = opts.AddressPort,
        ["device"] = deviceVersion,
        ["protocol"] = info != null ? $"breadbox {info.Protocol}" : "stock",
        ["serial"] = info?.Serial,
        ["chip"] = info?.Chip,
        ["stepping"] = info?.Stepping,
        // Which sources the firmware is built from; the master's, chained. Null before firmware 7.0
        ["build"] = info?.Build,
        ["output"] = result.Success && toFile ? Path.GetFullPath(outputFile ?? opts.OutputFile!) : null,
        ["channels"] = session.CaptureChannels.Select(c => c.ChannelNumber + 1).ToArray(),
        ["requested_rate_hz"] = session.Frequency,
        ["pre_samples"] = session.PreTriggerSamples,
        ["post_samples"] = session.PostTriggerSamples,
        // Whether it was taken as a history capture: asked for (--history), or, chained, chosen by the driver because the
        // settings allowed it (MultiAnalyzerDriver.CaptureIsHistory)
        ["history"] = history,
        ["burst_edges"] = session.BurstEdges,
        ["samples"] = result.Success ? session.TotalSamples : 0,
        // Where the output puts the trigger: the pre-trigger count (see the status line in Capture)
        ["trigger_index"] = result.Success ? session.PreTriggerSamples : null,
    };

    if (status != null)
    {
        summary["device_trigger_index"] = result.Success ? status.TriggerIndex : null;
        summary["sample_rate_hz"] = status.SampleRateHz;
        summary["system_clock_hz"] = status.SystemClockHz;
        summary["sample_period_256"] = status.SamplePeriod256;
        summary["valid_pre_samples"] = status.ValidPreSamples;
        summary["overrun"] = status.Overrun.ToString().ToLower();
        summary["temperature_c"] = status.TemperatureC;
        summary["armed_us"] = status.ArmedMicros;
        summary["crc32"] = status.Crc32.ToString("X8");
        summary["crc_matches"] = status.CrcMatches;
        summary["timed_out"] = status.TimedOut;
        summary["tail_unknown"] = status.TailUnknown;
        summary["trigger_not_found"] = status.TriggerNotFound;
    }

    if (result.Success && session.Bursts != null && session.Bursts.Length > 0)
        summary["bursts"] = session.Bursts.Select(b => new { start = b.BurstSampleStart, end = b.BurstSampleEnd, gap_samples = b.BurstSampleGap, gap_ns = b.BurstTimeGap }).ToArray();

    // Of --on-request and --repeat, from 1
    if (number != null)
        summary["capture"] = number;

    if (result.Success && !toFile)
    {
        int firstSample = FillSamples(session, status);
        summary["first_sample"] = firstSample;
        summary["changes"] = Changes(session, firstSample);
    }

    return JsonConvert.SerializeObject(summary, Formatting.None);
}

async Task WriteOutput(CaptureSession session, string outputFile, CaptureStatus? status, string deviceVersion)
{
    string ext = Path.GetExtension(outputFile).ToLower();

    if (ext == ".csv")
    {
        await WriteCSV(session, outputFile);
    }
    else if (ext == ".lac")
    {
        await WriteLAC(session, outputFile);
    }
    else if (ext == ".vcd")
    {
        await WriteVCD(session, outputFile, status, deviceVersion);
    }
}

// A Value Change Dump (I13), as Surfer and GTKWave read it: each channel's changes on a time scale in picoseconds, from 0
// at the first sample. The sample period is the device's actual one when the status block gives it (the divider can make
// it differ from the period requested), otherwise the period requested. Measured bursts are placed on one timeline, each
// after the gap measured before it; bursts not measured are joined end to end, as their gaps are not known. Samples never
// taken (FillSamples) are x, unknown, on every channel
async Task WriteVCD(CaptureSession session, string outputFile, CaptureStatus? status, string deviceVersion)
{
    double periodPs = status != null && status.SamplePeriod256 != 0 && status.SystemClockHz != 0 ?
        status.SamplePeriod256 * 1e12 / (256.0 * status.SystemClockHz) : 1e12 / session.Frequency;

    // Each burst after the first starts later by its measured gap, in ps, from its first sample on
    var gapStarts = (session.Bursts ?? Array.Empty<BurstInfo>()).Skip(1)
        .Select(b => (start: b.BurstSampleStart, gapPs: (double)b.BurstTimeGap * 1000.0)).OrderBy(g => g.start).ToArray();

    var channels = session.CaptureChannels;
    int total = session.TotalSamples;
    int fill = FillSamples(session, status);

    // One printable character per channel, as VCD identifiers ('!' to '~': 94, more than the 24 channels)
    string Id(int index) => ((char)('!' + index)).ToString();
    string Name(AnalyzerChannel c) => string.IsNullOrWhiteSpace(c.ChannelName) ? $"CH{c.ChannelNumber + 1}" : c.ChannelName.Replace(' ', '_');

    using var sw = new StreamWriter(outputFile, false, new UTF8Encoding(false));
    sw.NewLine = "\n";

    sw.WriteLine($"$date {DateTime.Now:yyyy-MM-dd HH:mm:ss} $end");
    sw.WriteLine($"$version CLCapture $end");
    sw.WriteLine($"$comment device {deviceVersion}; {(status != null ? $"{status.SampleRateHz:0.###} samples/s (the device's actual rate)" : $"{session.Frequency} samples/s (requested)")}; " +
                 $"sample period {periodPs:0.###} ps; trigger at sample {session.PreTriggerSamples}, time {session.PreTriggerSamples * periodPs:0} ps" +
                 $"{(session.LoopCount > 0 ? (gapStarts.Length > 0 ? $"; {session.LoopCount + 1} bursts, placed by their measured gaps" : $"; {session.LoopCount + 1} bursts, gaps not measured: joined end to end") : "")}" +
                 $"{(fill > 0 ? $"; the first {fill} samples were never taken, and are x" : "")} $end");
    sw.WriteLine("$timescale 1 ps $end");
    sw.WriteLine("$scope module logic_analyzer $end");

    for (int c = 0; c < channels.Length; c++)
        sw.WriteLine($"$var wire 1 {Id(c)} {Name(channels[c])} $end");

    sw.WriteLine("$upscope $end");
    sw.WriteLine("$enddefinitions $end");

    byte[] last = new byte[channels.Length];
    double offsetPs = 0;
    int nextGap = 0;
    var line = new StringBuilder();

    if (fill > 0)
        await sw.WriteAsync($"#0\n$dumpvars\n{string.Concat(Enumerable.Range(0, channels.Length).Select(c => $"x{Id(c)}\n"))}$end\n");

    // The first sample taken gives every channel's level
    for (int s = fill; s < total; s++)
    {
        while (nextGap < gapStarts.Length && gapStarts[nextGap].start <= s)
            offsetPs += gapStarts[nextGap++].gapPs;

        line.Clear();

        for (int c = 0; c < channels.Length; c++)
        {
            byte v = channels[c].Samples?[s] ?? 0;

            if (s == fill || v != last[c])
            {
                line.Append(v == 1 ? '1' : '0').Append(Id(c)).Append('\n');
                last[c] = v;
            }
        }

        if (line.Length == 0)
            continue;

        long t = (long)Math.Round(s * periodPs + offsetPs);

        if (s == 0)
        {
            await sw.WriteAsync($"#0\n$dumpvars\n{line}$end\n");
        }
        else
        {
            await sw.WriteAsync($"#{t}\n{line}");
        }
    }

    // The end of the last sample, so that a viewer shows it for its whole period
    await sw.WriteAsync($"#{(long)Math.Round(total * periodPs + offsetPs)}\n");
}

async Task WriteLAC(CaptureSession session, string outputFile)
{
    var content = JsonConvert.SerializeObject(new ExportedCapture { Settings = session });
    await File.WriteAllTextAsync(outputFile, content);
}

async Task WriteCSV(CaptureSession session, string outputFile)
{
    using (var samplesFile = File.Create(outputFile))
    {
        await samplesFile.WriteAsync(Encoding.UTF8.GetBytes(String.Join(',', session.CaptureChannels.Select(c => c.ChannelName)) + Environment.NewLine));

        // The lines are alike but for the levels, so blocks of them are filled in, a channel at a time. As text, line by line,
        // a full capture's whole run took 206 ms instead of 141 (8 channels, 2026-12-30)
        const int BlockLines = 4096;
        byte[] lineEnd = Encoding.ASCII.GetBytes(Environment.NewLine);
        int lineLength = 2 * session.CaptureChannels.Length - 1 + lineEnd.Length;
        byte[] lines = new byte[BlockLines * lineLength];
        Array.Fill(lines, (byte)',');

        for (int line = 0; line < BlockLines; line++)
            lineEnd.CopyTo(lines, (line + 1) * lineLength - lineEnd.Length);

        for (int first = 0; first < session.TotalSamples; first += BlockLines)
        {
            int count = Math.Min(BlockLines, session.TotalSamples - first);

            for (int buc = 0; buc < session.CaptureChannels.Length; buc++)
            {
                byte[]? samples = session.CaptureChannels[buc].Samples;

                for (int line = 0, at = 2 * buc; line < count; line++, at += lineLength)
                    lines[at] = samples?[first + line] == 1 ? (byte)'1' : (byte)'0';
            }

            await samplesFile.WriteAsync(lines.AsMemory(0, count * lineLength));
        }
    }

    if (session.Bursts != null && session.Bursts.Length > 0)
    {
        var outBursts = Path.Combine(Path.GetDirectoryName(outputFile) ?? "", Path.GetFileNameWithoutExtension(outputFile) + "_bursts.csv");
        var file = File.Create(outBursts);

        var sw = new StreamWriter(file);

        sw.WriteLine("Start,End,SampleGap,TimeGap");

        foreach (var burst in session.Bursts)
        {
            await sw.WriteLineAsync($"{burst.BurstSampleStart},{burst.BurstSampleEnd},{burst.BurstSampleGap},{burst.BurstTimeGap}");
        }

        sw.Close();
        sw.Dispose();
        file.Close();
        file.Dispose();
    }

}

int Configure(CLNetworkOptions opts)
{
    var ports = SerialPort.GetPortNames();

    if (!ports.Any(p => p.ToLower() == opts.SerialPort.ToLower()))
    {
        Console.WriteLine("Cannot find specified serial port.");
        return -1;
    }

    // ASCII only: the device stores bytes, and any other character arrived as '?' (F54)
    if (opts.AccessPoint.Length > 32 || opts.AccessPoint.Any(c => c > 0x7F))
    {
        Console.WriteLine("Invalid access point name.");
        return -1;
    }

    if (opts.Password.Length > 63 || opts.Password.Any(c => c > 0x7F))
    {
        Console.WriteLine("Invalid password.");
        return -1;
    }

    if (!regAddress.IsMatch(opts.Address))
    {
        Console.WriteLine("Invalid IP address.");
        return -1;
    }

    if (opts.Port < 1)
    {
        Console.WriteLine("Invalid TCP port.");
        return -1;
    }

    

    Console.WriteLine($"Opening logic analyzer in port {opts.SerialPort}...");

    try
    {
        driver = new LogicAnalyzerDriver(opts.SerialPort);
    }
    catch
    {
        Console.WriteLine($"Error detecting Logic Analyzer in port {opts.SerialPort}");
        return -1;
    }

    Console.WriteLine($"Connected to device {driver.DeviceVersion} in port {opts.SerialPort}");

    if (driver.DeviceVersion == null || !driver.DeviceVersion.Contains("WIFI"))
    {
        Console.WriteLine($"Device does not support WiFi. Aborting operation.");
        driver.Dispose();
        return -1;
    }

    // The reply can time out (F66)
    bool result;

    try
    {
        result = driver.SendNetworkConfig(opts.AccessPoint, opts.Password, opts.Address, opts.Port);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Error updating the network settings: {ex.Message}");
        driver.Dispose();
        return -1;
    }

    if (!result)
    {
        Console.WriteLine("Error updating the network settings, restart the device and try again.");
        driver.Dispose();
        return -1;
    }

    driver.Dispose();
    Console.WriteLine("Done.");

    return 0;
}

// The `list` verb (I13): each analyser DeviceDetector finds, with the ID it gives when opened. A board that cannot be
// opened (in use by another program, or not answering) is listed with the reason instead of an ID
int List(CLListOptions opts)
{
    var boards = new List<ListedBoard>();

    foreach (var device in DeviceDetector.Detect().OrderBy(d => d.PortName))
    {
        var board = new ListedBoard { Port = device.PortName, SerialNumber = device.SerialNumber };

        try
        {
            using var listed = new LogicAnalyzerDriver(device.PortName);
            board.Version = listed.DeviceVersion;
            board.Channels = listed.ChannelCount;
            board.MaxFrequency = listed.MaxFrequency;
            board.BlastFrequency = listed.BlastFrequency;
            board.BufferSize = listed.BufferSize;

            // For its history captures, if it has them
            listed.EnableBreadboxExtensions();
            board.Build = listed.Breadbox?.Build;
            board.Modes = ListedMode.Of(listed);
        }
        catch (Exception ex)
        {
            board.Error = ex.Message;
        }

        boards.Add(board);
    }

    if (opts.Json)
        Console.WriteLine(JsonConvert.SerializeObject(boards, Formatting.Indented, new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore }));
    else if (boards.Count == 0)
        Console.WriteLine("No logic analysers found.");
    else
        foreach (var board in boards)
            Console.WriteLine($"{board.Port,-14} {board.SerialNumber,-18} {board.Version ?? "(" + board.Error + ")"}{(board.Build != null ? " build " + board.Build : "")}");

    return 0;
}

void CaptureFinished(CaptureEventArgs e)
{
    captureCompletedTask.TrySetResult(e);
}

void Console_CancelKeyPress(object? sender, ConsoleCancelEventArgs e)
{
    if (driver != null)
    {
        try
        {
            driver.StopCapture();
            driver.Dispose();
        }
        catch { }
        driver = null;
    }
}

class ExportedCapture
{
    public required CaptureSession Settings { get; set; }
}

class ListedBoard
{
    // Which kind of analyzer this is, for a client that uses others too: DSView's DSCapture, for DSLogics, has the same
    // list with "dslogic"
    public string Kind { get; set; } = "pico";
    public string? Port { get; set; }
    public string? SerialNumber { get; set; }
    public string? Version { get; set; }
    // Which sources its firmware is built from; not there before firmware 7.0
    public string? Build { get; set; }
    public int? Channels { get; set; }
    public int? MaxFrequency { get; set; }
    public int? BlastFrequency { get; set; }
    public int? BufferSize { get; set; }
    public ListedMode[]? Modes { get; set; }
    public string? Error { get; set; }
}