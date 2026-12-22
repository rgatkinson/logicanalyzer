using CommandLine;
using SharedDriver;
using System.Runtime.CompilerServices;
using Terminal.Gui;
using TerminalCapture;
using TerminalCapture.Classes;

if(args.Length == 0)
{
    // Its result, not always 0 (F107)
    return await RunTerminalCapture(new TerminalOptions());
}

return await Parser.Default.ParseArguments<CaptureOptions, TerminalOptions>(args)
        .MapResult(
            (CaptureOptions opts) => Capture(opts),
            (TerminalOptions opts) => RunTerminalCapture(opts),
            errs => Task.FromResult<int>(-1)
            );

static async Task<int> Capture(CaptureOptions opts)
{

    var ext = System.IO.Path.GetExtension(opts.OutputFile).ToLower();

    if(ext != ".lac" && ext != ".csv")
    {
        Console.WriteLine("Unsupported output format, only LogicAnalyzer captures (.lac) or comma sepparated values (.csv) files are supported.");
        return 1;
    }

    bool exportCsv = ext == ".csv";

    var settings = FileOperations.LoadSession(opts.SettingsFile);

    if(settings == null)
    {
        Console.WriteLine("Invalid settings file.");
        return 1;
    }

    try
    {

        LogicAnalyzerDriver driver = new LogicAnalyzerDriver(opts.SerialPort);
        // The Breadbox extensions, if the device has them: the capture then ends without the stock path's waits (U7)
        driver.EnableBreadboxExtensions();
        TaskCompletionSource<bool> tcs = new TaskCompletionSource<bool>();

        driver.CaptureCompleted += (s, e) =>
        {
            // A failed capture, or a file not written, is a failure, with a non-zero exit code (F95)
            if (!e.Success)
            {
                Console.WriteLine($"Capture failed: {e.ErrorMessage ?? "unknown error"}.");
                tcs.TrySetResult(false);
                return;
            }

            bool saved;

            if (exportCsv)
            {
                saved = FileOperations.SaveCSV(e.Session, opts.OutputFile);
            }
            else
            {
                saved = FileOperations.SaveLAC(e.Session, opts.OutputFile);
            }
            driver.Dispose();

            if (!saved)
            {
                Console.WriteLine($"Could not write {opts.OutputFile}.");
                tcs.TrySetResult(false);
                return;
            }

            Console.WriteLine("Capture completed.");
            tcs.TrySetResult(true);
        };

        // Cancelled, so that the default termination does not race the abort below, which now always fails the run; and
        // TrySetResult, as a completion may have set the result first (F108)
        ConsoleCancelEventHandler cancelHandler = (s, e) =>
        {
            e.Cancel = true;
            driver.StopCapture();
            Console.WriteLine("Capture aborted.");
            tcs.TrySetResult(false);
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            // A capture the driver refuses never completes, and the run would wait forever (F94)
            var startError = driver.StartCapture(settings);

            if (startError != CaptureError.None)
            {
                Console.WriteLine($"Could not start the capture ({startError}).");
                driver.Dispose();
                return 1;
            }

            Console.WriteLine("Capture started, press Ctrl+C to stop.");

            if (!await tcs.Task)
            {
                driver.Dispose();
                return 1;
            }
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }

        driver.Dispose();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Error capturing data: {ex.Message}");
        return 1;

    }
    return 0;
}

static async Task<int> RunTerminalCapture(TerminalOptions options)
{
    // Shutdown on every path, or an exception left the terminal in TUI (alternate-screen) mode; and before the error is
    // written, so that it is visible (F107)
    Exception? error = null;

    try
    {
        Terminal.Gui.Application.ForceDriver = options.Driver;
        Application.Run<MainWindow>().Dispose();
    }
    catch(Exception ex)
    {
        error = ex;
    }
    finally
    {
        Application.Shutdown();
    }

    if (error != null)
    {
        Console.WriteLine($"Error running terminal capture: {error.Message}");
        return -1;
    }

    return 0;
}