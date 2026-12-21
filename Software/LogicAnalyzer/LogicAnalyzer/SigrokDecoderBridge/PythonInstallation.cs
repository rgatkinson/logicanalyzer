using SigrokDecoderBridge;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace LogicAnalyzer.SigrokDecoderBridge
{
    public class PythonInstallation
    {

        // base_exec_prefix, not exec_prefix: in a venv exec_prefix is the venv, which has no DLL (F172)
        const string winPyScript = @"import sys;
import os.path as op;
ver = str(sys.version_info.major) + str(sys.version_info.minor);
path = sys.base_exec_prefix;
print(op.join(path, 'Python' + ver + '.dll'));";

        // Also try the versioned soname (INSTSONAME) and the multiarch folder: LDLIBRARY (libpythonX.Y.so) only
        // exists with the -dev package. A static library (.a) cannot be loaded, so it is never offered (F172)
        const string linuxPyScript = @"import os.path as op;
try:
    from distutils import sysconfig;
except:
    import sysconfig;
v = sysconfig.get_config_vars();
dirs = [v.get('LIBDIR'), v.get('LIBPL'), op.join(v.get('LIBDIR') or '', v.get('MULTIARCH') or '')];
names = [v.get('LDLIBRARY'), v.get('INSTSONAME')];
fpaths = [op.join(d, n) for n in names for d in dirs if d and n and not n.endswith('.a')];
print(list(filter(op.exists, fpaths))[0])";

        // base_exec_prefix, not exec_prefix: in a venv exec_prefix is the venv, which has no library (F172)
        const string macPyScript = @"import sys;
import os.path as op;
ver = str(sys.version_info.major) + '.' + str(sys.version_info.minor);
path = sys.base_exec_prefix;
print(op.join(path, 'lib/libpython' + ver + '.dylib'));";

        // Arguments placed before -c, e.g. "-3" for the Windows py launcher (F172)
        readonly string interpreterArguments;

        public string InterpreterName { get; }
        public string? Version { get; }
        public int MajorVersion { get; set; }
        public int MinorVersion { get; set; }
        public string? Path { get; }
        public bool Success { get; }

        public PythonInstallation(string InterpreterName, string InterpreterArguments = "")
        {
            Log(InterpreterName, "Initializing Python Installation Detection...");

            this.InterpreterName = InterpreterName;
            this.interpreterArguments = InterpreterArguments;

            this.Version = GetPythonVersion(InterpreterName, interpreterArguments);

            if (string.IsNullOrWhiteSpace(Version))
            {
                Log(InterpreterName, "Python version not found, aborting.");
                this.Path = "";
                this.Success = false;
                return;
            }
            else
            {
                Log(InterpreterName, $"Python version found: {Version}");

                int part;

                if (int.TryParse(Version[0].ToString(), out part))
                {
                    this.MajorVersion = part;
                }

                if (int.TryParse(Version.Substring(1), out part))
                {
                    this.MinorVersion = part;
                }

                Log(InterpreterName, $"Python version parsed: {MajorVersion}.{MinorVersion}");
            }

            this.Path = GetPythonPath(InterpreterName, interpreterArguments);

            if(string.IsNullOrWhiteSpace(Path))
            {
                Log(InterpreterName, "Cannot retrieve Python library path, aborting.");
                this.Success = false;
                return;
            }
            // The scripts build the path without checking it (Windows, Mac), so a missing library was reported as success (F172)
            else if (!File.Exists(Path))
            {
                Log(InterpreterName, $"Python library not found at {Path}, aborting.");
                this.Success = false;
                return;
            }
            else
            {
                Log(InterpreterName, $"Python path found: {Path}");
                this.Success = true;
            }

        }

        private static string? RunPythonScript(string exec, string arguments, string script)
        {
            try
            {
                ProcessStartInfo sInfo = new ProcessStartInfo(exec, $"{arguments} -c \"{script}\"");

                sInfo.RedirectStandardOutput = true;
                sInfo.UseShellExecute = false;
                sInfo.CreateNoWindow = true;

                var proc = Process.Start(sInfo);

                if (proc == null)
                    return null;

                // Read before waiting: waiting first can deadlock if the output fills the pipe (F172)
                var result = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();
                return result?.Trim();
            }
            catch { return null; }
        }

        private static string? GetPythonVersion(string PythonExecutable, string Arguments)
        {
            try
            {
                ProcessStartInfo sInfo = new ProcessStartInfo(PythonExecutable, $"{Arguments} -c \"import sys; ver = str(sys.version_info.major) + str(sys.version_info.minor); print(ver)\"");

                sInfo.RedirectStandardOutput = true;
                sInfo.UseShellExecute = false;
                sInfo.CreateNoWindow = true;

                var proc = Process.Start(sInfo);

                if (proc == null)
                    return null;

                // Read before waiting: waiting first can deadlock if the output fills the pipe (F172)
                var result = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();
                return result?.Trim();
            }
            catch { return null; }
        }

        private static string? GetPythonPath(string PythonExecutable, string Arguments)
        {
            if (System.OperatingSystem.IsLinux())
            {
                Log(PythonExecutable, "PythonExecutable, Finding python library on Mac/Linux...");
                var res = RunPythonScript(PythonExecutable, Arguments, linuxPyScript);

                Log(PythonExecutable, $"PythonExecutable, Script output: {res}");

                if (res == null)
                {
                    Log(PythonExecutable, "Python library not found, aborting.");
                    return null;
                }

                var path = res.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

                Log(PythonExecutable, $"Final python path: {path}");

                return path;
            }
            else if (System.OperatingSystem.IsMacOS())
            {
                Log(PythonExecutable, "Finding python library on Mac...");
                var res = RunPythonScript(PythonExecutable, Arguments, macPyScript);

                Log(PythonExecutable, $"Script output: {res}");

                if (res == null)
                {
                    Log(PythonExecutable, "Python library not found, aborting.");
                    return null;
                }

                var path = res.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

                Log(PythonExecutable, $"Final python path: {path}");

                return path;
            }
            else if (System.OperatingSystem.IsWindows())
            {
                Log(PythonExecutable, "Finding python library on Windows...");
                var res = RunPythonScript(PythonExecutable, Arguments, winPyScript);

                Log(PythonExecutable, $"Script output: {res}");

                if (res == null)
                {
                    Log(PythonExecutable, "Python library not found, aborting.");
                    return null;
                }

                var path = res.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

                Log(PythonExecutable, $"Final python path: {path}");

                return path;
            }
            else
            {
                Log(PythonExecutable, "Unknown operating system, aborting.");
                return null;
            }
        }

        private static void Log(string interpreter, string message)
        {
            // Logged to the per-user folder, and a logging failure must not abort detection (F167)
            try
            {
                File.AppendAllText(SigrokPythonEngine.LogFilePath, $"{DateTime.Now.ToShortDateString()} {DateTime.Now.ToShortTimeString()} -> Target Interpreter: {interpreter},  {message}" + Environment.NewLine);
            }
            catch { }
        }

    }
}
