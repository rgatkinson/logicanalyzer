using LogicAnalyzer.SigrokDecoderBridge;
using Python.Runtime;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Resources;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SigrokDecoderBridge
{
    internal static class SigrokPythonEngine
    {
        public static string BasePath
        {
            get
            {
                return Path.GetFullPath(Path.GetDirectoryName(typeof(SigrokPythonEngine).GetTypeInfo().Assembly.Location) ?? ".");
            }
        }

        public static string DecoderPath
        {
            get
            {
                return Path.Combine(BasePath, "decoders");
            }
        }

        // Per-user folder (the one AppSettingsManager uses) for the log and sigrokdecode.py, because the working
        // directory and the install folder can be read-only (F167)
        public static string DataPath
        {
            get
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify), "LogicAnalyzer");
                Directory.CreateDirectory(path);
                return path;
            }
        }

        internal static string LogFilePath
        {
            get
            {
                return Path.Combine(DataPath, "PythonInitLog.txt");
            }
        }

        // Python versions pythonnet 3.2.1 can load (U6); a newer one fails in PythonEngine.Initialize (F171)
        const int MinSupportedMinorVersion = 10;
        const int MaxSupportedMinorVersion = 14;

        static bool initialized = false;

        // The UI thread's Python state while it does not hold Python's lock (F177)
        static IntPtr threadState;

        public static bool EnsureInitialized()
        {
            if (!initialized)
            {
                try
                {
                    Log("Initializing python system...");

                    string? pythonPath = "";

                    string cfgFile = Path.Combine(BasePath, "python.cfg");
                    if (File.Exists(cfgFile))
                    {
                        Log("Reading python path from config file...");
                        // Trim: editors add a final newline, which would make the DLL load fail (F173)
                        pythonPath = File.ReadAllText(cfgFile).Trim();
                        Log($"Stablished path: {pythonPath}");
                    }
                    else
                    {
                        Log("Initializing python installation detection...");
                        PythonInstallation py = new PythonInstallation("python");
                        PythonInstallation py3 = new PythonInstallation("python3");

                        var candidates = new List<PythonInstallation> { py, py3 };

                        // On Windows the py launcher is often the only thing on the PATH (F172)
                        if (OperatingSystem.IsWindows())
                            candidates.Add(new PythonInstallation("py", "-3"));

                        var validInstallations = candidates.Where(p => p.Success && p.MajorVersion == 3).ToArray();

                        Log("Valid installations found: " + validInstallations.Length);

                        if (validInstallations.Length > 0)
                        {
                            // Prefer versions pythonnet can load over a newer one it cannot (F171)
                            var selectedVersion = validInstallations
                                .OrderByDescending(p => p.MinorVersion >= MinSupportedMinorVersion && p.MinorVersion <= MaxSupportedMinorVersion)
                                .ThenByDescending(p => p.MinorVersion).First();
                            pythonPath = selectedVersion.Path;
                            Log($"Selected version: {selectedVersion.MajorVersion}.{selectedVersion.MinorVersion}");
                            Log($"Stablished path: {selectedVersion.Path}");
                        }
                        else
                        {
                            Log("No valid python installation found, aborting startup.");
                            return false;
                        }

                    }

                    if (string.IsNullOrWhiteSpace(pythonPath))
                    {
                        Log("Python library not found, aborting startup.");
                        return false;
                    }

                    Log($"Initializing decoders...");
                    //Ensure the decode script is in place

                    var info = Assembly.GetExecutingAssembly().GetName();
                    var name = info.Name;
                    using var stream = Assembly
                        .GetExecutingAssembly()
                        .GetManifestResourceStream($"LogicAnalyzer.SigrokDecoderBridge.sigrokdecode.py")!;
                    // Written to the per-user folder, not the decoders folder, which can be read-only (F167)
                    using var output = File.Create(Path.Combine(DataPath, "sigrokdecode.py"));
                    stream.CopyTo(output);


                    Runtime.PythonDLL = pythonPath;


                    PythonEngine.Initialize();

                    dynamic os = Py.Import("os");
                    dynamic sys = Py.Import("sys");
                    // Prepend, as libsigrokdecode does, so an installed package of the same name cannot shadow a decoder (F175)
                    sys.path.insert(0, DecoderPath);
                    // Ahead of the decoders folder, so a stale sigrokdecode.py left there by an older version is not used (F167)
                    sys.path.insert(0, DataPath);

                    // Initialize leaves this thread, the UI's, holding Python's lock (the GIL), and a decoding on another thread
                    // would wait for it for ever. From here on every use of Python takes it, with Py.GIL() (F177)
                    threadState = PythonEngine.BeginAllowThreads();

                    initialized = true;

                    Log($"Python initialization completed.");

                    return true;
                }
                catch(Exception ex) 
                {
                    Log($"Error initializing python engine: {ex.Message} - {ex.StackTrace}");

                    if (ex.InnerException != null)
                        Log($"Inner exception: {ex.InnerException.Message} - {ex.InnerException.StackTrace}");

                    return false;
                }
            }

            return true;
        }

        internal static void Log(string message)
        {
            // Logged to the per-user folder, and a logging failure must not stop the engine from starting (F167)
            try
            {
                File.AppendAllText(LogFilePath, $"{DateTime.Now.ToShortDateString()} {DateTime.Now.ToShortTimeString()} -> {message}" + Environment.NewLine);
            }
            catch { }
        }

        // On the thread that called EnsureInitialized, and with no decoding running, which would hold Python's lock
        public static void EnsureDestroyed()
        {
            if (!initialized)
                return;

            initialized = false;
            PythonEngine.EndAllowThreads(threadState);
            PythonEngine.Shutdown();
        }

    }
}
