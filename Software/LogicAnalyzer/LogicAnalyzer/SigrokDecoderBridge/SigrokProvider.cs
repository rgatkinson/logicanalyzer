using LogicAnalyzer.Classes;
using LogicAnalyzer.Controls;
using LogicAnalyzer.SigrokDecoderBridge;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Python.Runtime;
using SharedDriver;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;

namespace SigrokDecoderBridge
{
    public class SigrokProvider : IDisposable
    {
        private Dictionary<string, IEnumerable<SigrokOutputValue>>? currentInputs; //= new Dictionary<string, IEnumerable<SigrokOutputValue>>();
        private Dictionary<string, IEnumerable<SigrokOutputValue>>? currentOutputs; //= new Dictionary<string, IEnumerable<SigrokOutputValue>>();

        private SigrokDecoderBase[]? decoders;

        public SigrokDecoderBase[] Decoders 
        {
            get 
            {
                if (decoders == null)
                {
                    // Cache a failure as an empty list, so callers such as the decoder filter do not recompile and
                    // throw on every access; the first caller still sees the exception (F166)
                    try
                    {
                        decoders = GetDecoders();
                    }
                    catch
                    {
                        decoders = new SigrokDecoderBase[0];
                        throw;
                    }
                }

                return decoders.ToArray();
            }
        }

        private SigrokDecoderBase[] GetDecoders()
        {
            List<string> classTemplates = new List<string>();
            
            var dirs = Directory.GetDirectories(SigrokPythonEngine.DecoderPath);

            HashSet<string> classNames = new HashSet<string>();

            foreach (var dir in dirs)
            {
                if ((Directory.GetFiles(dir, "pd.py")?.Length ?? 0) > 0)
                {
                    // The module name is the whole folder name. A name with a dot (e.g. uart.bak) cannot be imported as a
                    // module, and GetFileNameWithoutExtension turned it into a duplicate of another decoder (F166)
                    string moduleName = Path.GetFileName(dir);

                    if (moduleName.Contains('.'))
                    {
                        SigrokPythonEngine.Log($"Skipping decoder folder {moduleName}: not a valid module name.");
                        continue;
                    }

                    // Sanitised names can collide (e.g. xy2-100 and xy2100), so make each class name unique (F166)
                    string className = Regex.Replace(moduleName, "[^a-zA-Z0-9_]+", "");
                    string uniqueName = className;

                    for (int suffix = 2; !classNames.Add(uniqueName); suffix++)
                        uniqueName = $"{className}_{suffix}";

                    string decoderCode = string.Format(CodeTemplates.DecoderTemplate, uniqueName, SymbolDisplay.FormatLiteral(moduleName, true));
                    classTemplates.Add(decoderCode);
                }
            }

            string moduleCode = string.Format(CodeTemplates.ModuleTemplate, string.Join("\r\n", classTemplates));

            var options = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);

            var parsedSyntaxTree = SyntaxFactory.ParseSyntaxTree(moduleCode, options);

            var assemblyPath = Path.GetDirectoryName(typeof(object).Assembly.Location);

            var references = new MetadataReference[]
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Console).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(System.Runtime.AssemblyTargetedPatchBandAttribute).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Microsoft.CSharp.RuntimeBinder.CSharpArgumentInfo).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(SigrokProvider).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(SigrokDecoderBase).Assembly.Location),
                MetadataReference.CreateFromFile(Path.Combine(assemblyPath, "mscorlib.dll")),
                MetadataReference.CreateFromFile(Path.Combine(assemblyPath, "System.dll")),
                MetadataReference.CreateFromFile(Path.Combine(assemblyPath, "System.Core.dll")),
                MetadataReference.CreateFromFile(Path.Combine(assemblyPath, "System.Runtime.dll")),
            };

            var compilation = CSharpCompilation.Create("Analyzers.dll",
                new[] { parsedSyntaxTree },
                references: references,
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: OptimizationLevel.Release,
                    assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default));

            MemoryStream ms = new MemoryStream();

            var result = compilation.Emit(ms);

            if (!result.Success)
                throw new InvalidDataException();

            ms.Seek(0, SeekOrigin.Begin);

            var assembly = Assembly.Load(ms.ToArray());
            var types = assembly.GetTypes();

            List<SigrokDecoderBase> loadedAnalyzers = new List<SigrokDecoderBase>();

            foreach (var type in types)
            {
                try
                {
                    var analyzer = Activator.CreateInstance(type) as SigrokDecoderBase;

                    if (analyzer != null)// && analyzer.IsBaseAnalyzer)
                    {
                        analyzer.provider = this;
                        loadedAnalyzers.Add(analyzer);
                    }
                    else
                        analyzer?.Dispose();
                }
                catch (Exception ex)
                {
                    // Log why a decoder did not load, instead of dropping it silently (F175)
                    var cause = ex is TargetInvocationException && ex.InnerException != null ? ex.InnerException : ex;
                    SigrokPythonEngine.Log($"Cannot load decoder {type.Name}: {cause.Message}");
                }
            }

            return loadedAnalyzers.ToArray();
        }

        public SigrokProvider()
        {
            if(!SigrokPythonEngine.EnsureInitialized())
                throw new Exception("Python engine could not be initialized");
        }

        public SigrokDecoderBase? GetDecoder(string DecoderName)
        {
            return Decoders.FirstOrDefault(t => t.DecoderName == DecoderName);
        }

        internal IEnumerable<SigrokOutputValue>? GetInput(string InputName)
        { 

            if(currentInputs == null || !currentInputs.ContainsKey(InputName))
                return null;

            return currentInputs[InputName];

            /*
            if(!sessionOutputs.ContainsKey(OutputName))
                return null;

            return sessionOutputs[OutputName];*/
        }

        internal void AddOutput(string OutputName, IEnumerable<SigrokOutputValue> Output)
        {
            if (currentOutputs == null)
                currentOutputs = new Dictionary<string, IEnumerable<SigrokOutputValue>>();
            
            currentOutputs[OutputName] = Output;
        }

        // Runs on any thread, but one call at a time: the decoders and this class keep a run's state. Channels, their samples and
        // Tree must not change meanwhile. Throws OperationCanceledException if Cancellation is cancelled (F177)
        public Dictionary<string, SigrokAnnotation[]>? Execute(int SampleRate, AnalyzerChannel[]? Channels, SigrokDecodingTree Tree, List<string>? Errors = null, CancellationToken Cancellation = default)
        {

            if(Channels == null || Tree.Branches.Count == 0)
                return null;

            Dictionary<string, IEnumerable<SigrokOutputValue>> voidInputs = new Dictionary<string, IEnumerable<SigrokOutputValue>>();
            Dictionary<string, SigrokAnnotation[]> result = new Dictionary<string, SigrokAnnotation[]>();

            foreach (var branch in Tree.Branches)
            {
                ExecuteDecodingBranch(branch, SampleRate, Channels, voidInputs, result, Errors, Cancellation);
            }

            return result;
        }

        private void ExecuteDecodingBranch(SigrokDecodingBranch branch, int sampleRate, AnalyzerChannel[]? channels, Dictionary<string, IEnumerable<SigrokOutputValue>> Inputs, Dictionary<string, SigrokAnnotation[]> Results, List<string>? Errors, CancellationToken Cancellation)
        {
            if(!branch.Decoder.ValidateOptions(branch.Options, branch.Channels, channels))
                return;

            currentInputs = Inputs;
            currentOutputs = null;

            SigrokAnnotation[]? result;

            // A failing decoder must not stop the other decoders: report its error and skip its children, which would
            // have read its output (F170)
            try
            {
                result = branch.Decoder.ExecuteAnalysis(sampleRate, branch.Options, branch.Channels, channels, Cancellation);
            }
            catch (Exception ex)
            {
                // Not an error to report, nor is one that being cancelled part way led the decoder to
                Cancellation.ThrowIfCancellationRequested();

                string message;

                using (Py.GIL())
                    message = ex is PythonException pyEx ? $"{pyEx.Type.Name}: {pyEx.Message}" : ex.Message;

                Errors?.Add($"{branch.Name}: {message}");
                SigrokPythonEngine.Log($"Decoder {branch.Name} failed: {message}");
                return;
            }

            if(result != null)
                Results[branch.Name] = result;

            var newOutputs = Inputs;

            if(currentOutputs != null)
                newOutputs = MergeOutputs(newOutputs, currentOutputs);

            foreach(var child in branch.Children)
            {
                ExecuteDecodingBranch(child, sampleRate, channels, newOutputs, Results, Errors, Cancellation);
            }
        }

        private Dictionary<string, IEnumerable<SigrokOutputValue>> MergeOutputs(Dictionary<string, IEnumerable<SigrokOutputValue>> OldInputs, Dictionary<string, IEnumerable<SigrokOutputValue>> NewInputs)
        {
            if (NewInputs == null)
                return OldInputs;

            var dict = new Dictionary<string, IEnumerable<SigrokOutputValue>>();

            foreach(var item in NewInputs)
                dict.Add(item.Key, item.Value);

            foreach (var item in OldInputs)
            {
                if (!dict.ContainsKey(item.Key))
                    dict[item.Key] = item.Value;
            }

            return dict;
        }
        
        public void Dispose()
        {
            AppContext.SetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", true);
            SigrokPythonEngine.EnsureDestroyed();
            AppContext.SetSwitch("System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization", false);
        }
    }
}
