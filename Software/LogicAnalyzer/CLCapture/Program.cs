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

Regex regAddressPort = new Regex("[0-9]+\\.[0-9]+\\.[0-9]+\\.[0-9]+\\:[0-9]+");
Regex regAddress = new Regex("[0-9]+\\.[0-9]+\\.[0-9]+\\.[0-9]+");
LogicAnalyzerDriver? driver = null;

TaskCompletionSource<CaptureEventArgs> captureCompletedTask;

Console.CancelKeyPress += Console_CancelKeyPress;

return await Parser.Default.ParseArguments<CLCaptureOptions, CLNetworkOptions>(args)
        .MapResult(
            async (CLCaptureOptions opts) => await Capture(opts),
            async (CLNetworkOptions opts) => Configure(opts),
            // Help and version are not failures (F73)
            errs => Task.FromResult(errs.IsHelp() || errs.IsVersion() ? 0 : -1)
            );

async Task<int> Capture(CLCaptureOptions opts)
{
    bool isNetworkAddress = regAddressPort.IsMatch(opts.AddressPort);
    var ports = SerialPort.GetPortNames();

    if (!isNetworkAddress && !ports.Any(p => p.ToLower() == opts.AddressPort.ToLower()))
    {
        Console.WriteLine("Cannot find specified serial port or address has an incorrect format.");
        return -1;
    }

    if(string.IsNullOrWhiteSpace(opts.OutputFile))
    {
        Console.WriteLine("Output file not specified.");
        return -1;
    }

    string ext = Path.GetExtension(opts.OutputFile).ToLower();

    if (ext != ".csv" && ext != ".lac")
    {
        Console.WriteLine("Unsupported output file type. Must be .csv or .lac.");
        return -1;
    }

    // Before capturing, not after: a path that cannot be written used to crash the tool once the data had been taken (F66)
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

    CLChannel[]? channels;

    try
    {

        channels = opts.Channels?.Split(",", StringSplitOptions.RemoveEmptyEntries).Select(c => new CLChannel(c)).ToArray();

        if (channels == null || channels.Any(c => c.ChannelNumber < 1 || c.ChannelNumber > 24))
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

    CaptureSession session = new CaptureSession();
    session.Frequency = opts.SamplingFrequency;
    session.PreTriggerSamples = opts.PreSamples;
    session.PostTriggerSamples = opts.PostSamples;
    session.CaptureChannels = channels.OrderBy(c => c.ChannelNumber).Select(c => new AnalyzerChannel { ChannelNumber = c.ChannelNumber - 1, ChannelName = c.ChannelName }).ToArray();
    session.LoopCount = opts.BurstCount > 1 ? opts.BurstCount - 1 : 0;
    session.MeasureBursts = opts.MeasureBurst;
    session.TriggerType = trigger.TriggerType;
    session.TriggerChannel = trigger.Channel - 1;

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

    try
    {
        driver = new LogicAnalyzerDriver(opts.AddressPort);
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

    var limits = driver.GetLimits(session.CaptureChannels.Select(c => c.ChannelNumber).ToArray());

    if (session.TriggerType == TriggerType.Blast)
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

        if (session.TotalSamples > limits.MaxTotalSamples)
        {
            driver.Dispose();
            Console.WriteLine($"Requested total samples exceed device's capabilities ({limits.MaxTotalSamples}).");
            return -1;
        }
    }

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

    if (!result.Success)
    {
        Console.WriteLine("Error capturing data.");
        return -1;
    }

    Console.WriteLine("Capture complete, writing output file(s)...");

    // Checked before capturing, but the disk can still refuse: report it rather than crash (F66)
    try
    {
        await WriteOutput(session, opts.OutputFile);
    }
    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
    {
        Console.WriteLine($"Could not write the output: {ex.Message}");
        return -1;
    }

    Console.WriteLine("Done.");

    return 0;
}

async Task WriteOutput(CaptureSession session, string outputFile)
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
}

async Task WriteLAC(CaptureSession session, string outputFile)
{
    var content = JsonConvert.SerializeObject(new ExportedCapture { Settings = session });
    await File.WriteAllTextAsync(outputFile, content);
}

async Task WriteCSV(CaptureSession session, string outputFile)
{
    var file = File.Create(outputFile);
    StreamWriter sw = new StreamWriter(file);

    sw.WriteLine(String.Join(',', session.CaptureChannels.Select(c => c.ChannelName).ToArray()));

    StringBuilder sb = new StringBuilder();

    for (int sample = 0; sample < session.TotalSamples; sample++)
    {
        sb.Clear();

        for (int buc = 0; buc < session.CaptureChannels.Length; buc++)
        {
            if (session.CaptureChannels[buc].Samples?[sample] == 1)
                sb.Append("1,");
            else
                sb.Append("0,");
        }
        sb.Remove(sb.Length - 1, 1);
        await sw.WriteLineAsync(sb.ToString());
    }

    sw.Close();
    sw.Dispose();
    file.Close();
    file.Dispose();

    if (session.Bursts != null && session.Bursts.Length > 0)
    {
        var outBursts = Path.Combine(Path.GetDirectoryName(outputFile) ?? "", Path.GetFileNameWithoutExtension(outputFile) + "_bursts.csv");
        file = File.Create(outBursts);

        sw = new StreamWriter(file);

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

    if (opts.AccessPoint.Length > 32)
    {
        Console.WriteLine("Invalid access point name.");
        return -1;
    }

    if (opts.Password.Length > 63)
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