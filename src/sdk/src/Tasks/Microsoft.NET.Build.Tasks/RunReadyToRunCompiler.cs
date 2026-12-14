// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// This task is replicated in dotnet/runtime at src/tasks/Crossgen2Tasks/RunReadyToRunCompiler.cs.
// Keep both copies synchronized.

#nullable disable

using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using ThreadingTask = System.Threading.Tasks.Task;

namespace Microsoft.NET.Build.Tasks
{
    public class RunReadyToRunCompiler : ToolTask
    {
        public ITaskItem CrossgenTool { get; set; }
        public ITaskItem Crossgen2Tool { get; set; }

        /// <summary>
        /// The entry to compile. Either this or <see cref="CompilationEntries"/> must be specified.
        /// </summary>
        public ITaskItem CompilationEntry { get; set; }

        /// <summary>
        /// Entries to compile with concurrently running compiler processes. When specified,
        /// <see cref="CompilationEntry"/> is ignored.
        /// </summary>
        public ITaskItem[] CompilationEntries { get; set; }

        /// <summary>
        /// The maximum number of compiler processes to run concurrently for <see cref="CompilationEntries"/>.
        /// Zero or a negative value means the number of processors. The build engine can grant fewer cores.
        /// The entries are compiled one at a time if one of them creates a composite image.
        /// </summary>
        public int MaxParallelism { get; set; }

        [Required]
        public ITaskItem[] ImplementationAssemblyReferences { get; set; }
        public ITaskItem[] ReadyToRunCompositeBuildReferences { get; set; }
        public ITaskItem[] ReadyToRunCompositeBuildInput { get; set; }
        public ITaskItem[] ReadyToRunCompositeUnrootedBuildInput { get; set; }
        public bool ShowCompilerWarnings { get; set; }
        public bool UseCrossgen2 { get; set; }
        public string Crossgen2ExtraCommandLineArgs { get; set; }
        public string Crossgen2CompositeExtraCommandLineArgs { get; set; }
        public ITaskItem[] Crossgen2PgoFiles { get; set; }
        public string Crossgen2ContainerFormat { get; set; }

        [Output]
        public bool WarningsDetected { get; set; }

        /// <summary>
        /// The entries of <see cref="CompilationEntries"/> whose compiler process exited with a non-zero exit code.
        /// </summary>
        [Output]
        public ITaskItem[] FailedCompilationEntries { get; set; }

        private readonly List<RunReadyToRunCompiler> _runningCompilers = new();
        private volatile bool _canceled;

        private bool _emitSymbols;
        private string _inputAssembly;
        private string _outputR2RImage;
        private string _outputPDBImage;
        private string _createPDBCommand;
        private bool _createCompositeImage;
        private int _crossgen2Parallelism;
        private bool _partialCompile;
        private string _r2rHeaderSymbolName;

        private bool IsPdbCompilation => !string.IsNullOrEmpty(_createPDBCommand);
        private bool ActuallyUseCrossgen2 => UseCrossgen2 && !IsPdbCompilation;

        private string DotNetHostPath => Crossgen2Tool?.GetMetadata(MetadataKeys.DotNetHostPath);

        private bool Crossgen2IsVersion5
        {
            get
            {
                string version5 = Crossgen2Tool?.GetMetadata(MetadataKeys.IsVersion5);
                return !string.IsNullOrEmpty(version5) && bool.Parse(version5);
            }
        }

        protected override string ToolName
        {
            get
            {
                if (ActuallyUseCrossgen2)
                {
                    string hostPath = DotNetHostPath;
                    if (!string.IsNullOrEmpty(hostPath))
                    {
                        return hostPath;
                    }
                    return Crossgen2Tool.ItemSpec;
                }
                return CrossgenTool.ItemSpec;
            }
        }

        protected override string GenerateFullPathToTool() => ToolName;

        private string DiaSymReader => CrossgenTool.GetMetadata(MetadataKeys.DiaSymReader);

        public RunReadyToRunCompiler()
        {
            LogStandardErrorAsError = true;
        }

        public override bool Execute()
        {
            if (CompilationEntries != null)
            {
                return ExecuteCompilationEntries();
            }

            // Returning false without logging an error makes MSBuild report that the task failed.
            return CompilationEntry != null && base.Execute();
        }

        public override void Cancel()
        {
            lock (_runningCompilers)
            {
                _canceled = true;
                foreach (RunReadyToRunCompiler compiler in _runningCompilers)
                {
                    compiler.Cancel();
                }
            }

            base.Cancel();
        }

        private bool ExecuteCompilationEntries()
        {
            WarningsDetected = false;
            FailedCompilationEntries = Array.Empty<ITaskItem>();

            if (CompilationEntries.Length == 0)
            {
                return true;
            }

            // A composite image contains many assemblies and needs all of crossgen2's threads rather than a share of them, so
            // compile one entry at a time when one of them creates a composite image.
            int parallelism = CompilationEntries.Any(CreatesCompositeImage)
                ? 1
                : Math.Min(MaxParallelism > 0 ? MaxParallelism : Environment.ProcessorCount, CompilationEntries.Length);

            if (parallelism == 1)
            {
                return RunCompilers(parallelism, crossgen2Parallelism: 0);
            }

            // The concurrent compilations share a thread budget: the thread count the user passed to crossgen2 for each
            // compilation, or else crossgen2's default thread count (or one thread per compilation if that's more). Ask the
            // engine for that many cores so that the compilations don't oversubscribe the machine while other projects build,
            // and limit the compilations and their threads to the granted cores. The first request never blocks and grants
            // at least one core.
            int userParallelism = GetUserCrossgen2Parallelism();
            int threadBudget = userParallelism > 0
                ? parallelism * userParallelism
                : Math.Max(parallelism, DefaultCrossgen2Parallelism);
            var coreProvider = BuildEngine as IBuildEngine9;
            int acquiredCores = 0;
            if (coreProvider != null)
            {
                try
                {
                    acquiredCores = coreProvider.RequestCores(threadBudget);
                    threadBudget = Math.Max(1, acquiredCores);
                }
                catch (Exception e) when (e is NotImplementedException || e is NotSupportedException)
                {
                    // Out-of-proc task hosts may not support resource management.
                    coreProvider = null;
                }
            }

            int crossgen2Parallelism = 0;
            if (userParallelism > 0)
            {
                // Keep the user's thread count and run as many compilations as the budget allows, but at least one.
                parallelism = Math.Max(1, Math.Min(parallelism, threadBudget / userParallelism));
            }
            else
            {
                // Split the budget evenly; a running compiler can't use threads that free up when other compilations finish.
                parallelism = Math.Min(parallelism, threadBudget);
                crossgen2Parallelism = threadBudget / parallelism;
            }

            // Return the cores that the compilations won't use.
            int unusedCores = acquiredCores - parallelism * (userParallelism > 0 ? userParallelism : crossgen2Parallelism);
            if (unusedCores > 0)
            {
                coreProvider.ReleaseCores(unusedCores);
                acquiredCores -= unusedCores;
            }

            try
            {
                return RunCompilers(parallelism, crossgen2Parallelism);
            }
            finally
            {
                if (acquiredCores > 0)
                {
                    coreProvider.ReleaseCores(acquiredCores);
                }
            }
        }

        // crossgen2Parallelism is the thread count of each compilation, or 0 for crossgen2's default.
        private bool RunCompilers(int parallelism, int crossgen2Parallelism)
        {
            // Start the largest inputs first. Each compilation only gets a share of the threads, so a large input that starts
            // last would keep compiling with few threads after the others finished.
            var pendingEntries = new ConcurrentQueue<ITaskItem>(CompilationEntries.OrderByDescending(GetInputFileSize));
            var failedEntries = new List<ITaskItem>();
            var engineSnapshot = new BufferingBuildEngine(BuildEngine);
            bool success = true;
            ExceptionDispatchInfo firstException = null;

            using (var completedCompilations = new BlockingCollection<CompilationResult>())
            {
                var workers = new ThreadingTask[parallelism];
                for (int i = 0; i < workers.Length; i++)
                {
                    workers[i] = ThreadingTask.Factory.StartNew(
                        () => CompileEntries(pendingEntries, crossgen2Parallelism, engineSnapshot, completedCompilations),
                        CancellationToken.None,
                        TaskCreationOptions.LongRunning,
                        TaskScheduler.Default);
                }

                ThreadingTask.Factory.ContinueWhenAll(workers, _ => completedCompilations.CompleteAdding(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);

                // Forward the buffered events of each compilation from this thread, as the build engine
                // isn't guaranteed to support logging from other threads.
                foreach (CompilationResult result in completedCompilations.GetConsumingEnumerable())
                {
                    bool warningsPromotedToErrors = result.Events.Replay(BuildEngine);

                    if (result.Exception != null)
                    {
                        firstException ??= result.Exception;
                        continue;
                    }

                    // Like a serial compilation, treat warnings promoted to errors (e.g. by -warnAsError) as a failure.
                    success &= result.Succeeded && !warningsPromotedToErrors;
                    WarningsDetected |= result.Compiler.WarningsDetected;
                    if (result.Compiler.ExitCode != 0 || warningsPromotedToErrors)
                    {
                        failedEntries.Add(result.Compiler.CompilationEntry);
                    }
                }
            }

            firstException?.Throw();

            FailedCompilationEntries = failedEntries.ToArray();
            return success && !_canceled;
        }

        private void CompileEntries(ConcurrentQueue<ITaskItem> pendingEntries, int crossgen2Parallelism, IBuildEngine engineSnapshot, BlockingCollection<CompilationResult> completedCompilations)
        {
            while (!_canceled && pendingEntries.TryDequeue(out ITaskItem entry))
            {
                var events = new BufferingBuildEngine(engineSnapshot);
                RunReadyToRunCompiler compiler = CreateCompiler(entry, events);
                compiler._crossgen2Parallelism = crossgen2Parallelism;
                var result = new CompilationResult(compiler, events);

                lock (_runningCompilers)
                {
                    if (_canceled)
                    {
                        return;
                    }

                    _runningCompilers.Add(compiler);
                }

                try
                {
                    result.Succeeded = compiler.Execute();
                }
                catch (Exception e)
                {
                    result.Exception = ExceptionDispatchInfo.Capture(e);
                }
                finally
                {
                    lock (_runningCompilers)
                    {
                        _runningCompilers.Remove(compiler);
                    }

                    completedCompilations.Add(result);
                }
            }
        }

        // Mirrors crossgen2's default thread count.
        private static int DefaultCrossgen2Parallelism => Math.Min(Environment.Is64BitProcess ? 24 : 4, Environment.ProcessorCount);

        // Returns the thread count that Crossgen2ExtraCommandLineArgs pass to crossgen2, or 0 if they don't set one. crossgen2 reads
        // each argument from its own response file line and accepts '--parallelism:N', '--parallelism=N', or '--parallelism'
        // followed by 'N'. Crossgen2CompositeExtraCommandLineArgs only apply to composite images, which compile one at a time.
        private int GetUserCrossgen2Parallelism()
        {
            const string ParallelismOption = "--parallelism";
            string[] args = Crossgen2ExtraCommandLineArgs?.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();
            int parallelism = 0;
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i].Trim();
                if (!arg.StartsWith(ParallelismOption, StringComparison.Ordinal))
                {
                    continue;
                }

                string value;
                if (arg.Length == ParallelismOption.Length)
                {
                    value = i + 1 < args.Length ? args[++i].Trim() : null;
                }
                else if (arg[ParallelismOption.Length] == ':' || arg[ParallelismOption.Length] == '=')
                {
                    value = arg.Substring(ParallelismOption.Length + 1);
                }
                else
                {
                    continue;
                }

                // Budget for crossgen2's default if the value isn't a thread count.
                parallelism = int.TryParse(value, out int threads) && threads > 0 ? threads : DefaultCrossgen2Parallelism;
            }

            return parallelism;
        }

        private static bool CreatesCompositeImage(ITaskItem entry)
            => string.Equals(entry.GetMetadata(MetadataKeys.CreateCompositeImage), "true", StringComparison.OrdinalIgnoreCase);

        private static long GetInputFileSize(ITaskItem entry)
        {
            var file = new FileInfo(entry.ItemSpec);
            return file.Exists ? file.Length : 0;
        }

        private RunReadyToRunCompiler CreateCompiler(ITaskItem entry, IBuildEngine buildEngine) => new()
        {
            BuildEngine = buildEngine,
            HostObject = HostObject,
            CompilationEntry = entry,
            CrossgenTool = CrossgenTool,
            Crossgen2Tool = Crossgen2Tool,
            ImplementationAssemblyReferences = ImplementationAssemblyReferences,
            ReadyToRunCompositeBuildReferences = ReadyToRunCompositeBuildReferences,
            ReadyToRunCompositeBuildInput = ReadyToRunCompositeBuildInput,
            ReadyToRunCompositeUnrootedBuildInput = ReadyToRunCompositeUnrootedBuildInput,
            ShowCompilerWarnings = ShowCompilerWarnings,
            UseCrossgen2 = UseCrossgen2,
            Crossgen2ExtraCommandLineArgs = Crossgen2ExtraCommandLineArgs,
            Crossgen2CompositeExtraCommandLineArgs = Crossgen2CompositeExtraCommandLineArgs,
            Crossgen2PgoFiles = Crossgen2PgoFiles,
            Crossgen2ContainerFormat = Crossgen2ContainerFormat,
            EchoOff = EchoOff,
            EnvironmentVariables = EnvironmentVariables,
            LogStandardErrorAsError = LogStandardErrorAsError,
            StandardErrorImportance = StandardErrorImportance,
            StandardOutputImportance = StandardOutputImportance,
            Timeout = Timeout,
            ToolPath = ToolPath,
        };

        private sealed class CompilationResult
        {
            public CompilationResult(RunReadyToRunCompiler compiler, BufferingBuildEngine events)
            {
                Compiler = compiler;
                Events = events;
            }

            public RunReadyToRunCompiler Compiler { get; }
            public BufferingBuildEngine Events { get; }
            public bool Succeeded { get; set; }
            public ExceptionDispatchInfo Exception { get; set; }
        }

        /// <summary>
        /// Records the events logged by a compilation so they can be forwarded to the build engine later.
        /// </summary>
        private sealed class BufferingBuildEngine : IBuildEngine
        {
            private readonly List<BuildEventArgs> _events = new();

            public BufferingBuildEngine(IBuildEngine buildEngine)
            {
                ContinueOnError = buildEngine.ContinueOnError;
                LineNumberOfTaskNode = buildEngine.LineNumberOfTaskNode;
                ColumnNumberOfTaskNode = buildEngine.ColumnNumberOfTaskNode;
                ProjectFileOfTaskNode = buildEngine.ProjectFileOfTaskNode;
            }

            public bool ContinueOnError { get; }
            public int LineNumberOfTaskNode { get; }
            public int ColumnNumberOfTaskNode { get; }
            public string ProjectFileOfTaskNode { get; }

            public bool BuildProjectFile(string projectFileName, string[] targetNames, System.Collections.IDictionary globalProperties, System.Collections.IDictionary targetOutputs)
                => throw new NotSupportedException();

            public void LogCustomEvent(CustomBuildEventArgs e) => Add(e);
            public void LogErrorEvent(BuildErrorEventArgs e) => Add(e);
            public void LogMessageEvent(BuildMessageEventArgs e) => Add(e);
            public void LogWarningEvent(BuildWarningEventArgs e) => Add(e);

            /// <summary>
            /// Forwards the recorded events and returns whether any warnings were logged as errors.
            /// </summary>
            public bool Replay(IBuildEngine buildEngine)
            {
                bool warningsPromotedToErrors = false;
                lock (_events)
                {
                    foreach (BuildEventArgs e in _events)
                    {
                        switch (e)
                        {
                            case BuildErrorEventArgs error:
                                buildEngine.LogErrorEvent(error);
                                break;
                            // Compilations log through this buffer, which isn't an IBuildEngine8, so apply the
                            // WarningsAsErrors handling of TaskLoggingHelper.LogWarning here.
                            case BuildWarningEventArgs warning when buildEngine is IBuildEngine8 engine8 && engine8.ShouldTreatWarningAsError(warning.Code):
                                buildEngine.LogErrorEvent(new BuildErrorEventArgs(
                                    warning.Subcategory,
                                    warning.Code,
                                    warning.File,
                                    warning.LineNumber,
                                    warning.ColumnNumber,
                                    warning.EndLineNumber,
                                    warning.EndColumnNumber,
                                    warning.Message,
                                    warning.HelpKeyword,
                                    warning.SenderName,
                                    warning.Timestamp));
                                warningsPromotedToErrors = true;
                                break;
                            case BuildWarningEventArgs warning:
                                buildEngine.LogWarningEvent(warning);
                                break;
                            case BuildMessageEventArgs message:
                                buildEngine.LogMessageEvent(message);
                                break;
                            case CustomBuildEventArgs custom:
                                buildEngine.LogCustomEvent(custom);
                                break;
                        }
                    }
                }

                return warningsPromotedToErrors;
            }

            private void Add(BuildEventArgs e)
            {
                lock (_events)
                {
                    _events.Add(e);
                }
            }
        }

        protected override bool ValidateParameters()
        {
            string emitSymbolsMetadata = CompilationEntry.GetMetadata(MetadataKeys.EmitSymbols);
            _emitSymbols = !string.IsNullOrEmpty(emitSymbolsMetadata) && bool.Parse(emitSymbolsMetadata);
            _createPDBCommand = CompilationEntry.GetMetadata(MetadataKeys.CreatePDBCommand);
            string createCompositeImageMetadata = CompilationEntry.GetMetadata(MetadataKeys.CreateCompositeImage);
            _createCompositeImage = !string.IsNullOrEmpty(createCompositeImageMetadata) && bool.Parse(createCompositeImageMetadata);
            string partialCompilationMetadata = CompilationEntry.GetMetadata(MetadataKeys.PartialCompile);
            _partialCompile = !string.IsNullOrEmpty(partialCompilationMetadata) && bool.Parse(partialCompilationMetadata);

            if (IsPdbCompilation && CrossgenTool == null)
            {
                // PDB compilation is a step specific to Crossgen1 and 5.0 Crossgen2
                // which didn't support PDB generation. 6.0  Crossgen2 produces symbols
                // directly during native compilation.
                Log.LogError(Strings.CrossgenToolMissingInPDBCompilationMode);
                return false;
            }

            if (ActuallyUseCrossgen2)
            {
                if (Crossgen2Tool == null)
                {
                    Log.LogError(Strings.Crossgen2ToolMissingWhenUseCrossgen2IsSet);
                    return false;
                }
                if (!File.Exists(Crossgen2Tool.ItemSpec))
                {
                    Log.LogError(Strings.Crossgen2ToolExecutableNotFound, Crossgen2Tool.ItemSpec);
                    return false;
                }
                string hostPath = DotNetHostPath;
                if (!string.IsNullOrEmpty(hostPath) && !File.Exists(hostPath))
                {
                    Log.LogError(Strings.DotNetHostExecutableNotFound, hostPath);
                    return false;
                }
                string jitPath = Crossgen2Tool.GetMetadata(MetadataKeys.JitPath);
                if (!string.IsNullOrEmpty(jitPath))
                {
                    if (!File.Exists(jitPath))
                    {
                        Log.LogError(Strings.JitLibraryNotFound, jitPath);
                        return false;
                    }
                }
                else if (Crossgen2IsVersion5)
                {
                    // We expect JitPath to be set for .NET 5 and {TargetOS, TargetArch} to be set for .NET 6 and later
                    Log.LogError(Strings.Crossgen2MissingRequiredMetadata, MetadataKeys.JitPath);
                    return false;
                }
                else
                {
                    // For smooth switchover we accept both JitPath and TargetOS / TargetArch in .NET 6 Crossgen2
                    if (string.IsNullOrEmpty(Crossgen2Tool.GetMetadata(MetadataKeys.TargetOS)))
                    {
                        Log.LogError(Strings.Crossgen2MissingRequiredMetadata, MetadataKeys.TargetOS);
                        return false;
                    }
                    if (string.IsNullOrEmpty(Crossgen2Tool.GetMetadata(MetadataKeys.TargetArch)))
                    {
                        Log.LogError(Strings.Crossgen2MissingRequiredMetadata, MetadataKeys.TargetArch);
                        return false;
                    }
                }
            }
            else
            {
                if (CrossgenTool == null)
                {
                    Log.LogError(Strings.CrossgenToolMissingWhenUseCrossgen2IsNotSet);
                    return false;
                }
                if (!File.Exists(CrossgenTool.ItemSpec))
                {
                    Log.LogError(Strings.CrossgenToolExecutableNotFound, CrossgenTool.ItemSpec);
                    return false;
                }
                if (!File.Exists(CrossgenTool.GetMetadata(MetadataKeys.JitPath)))
                {
                    Log.LogError(Strings.JitLibraryNotFound, MetadataKeys.JitPath);
                    return false;
                }
            }

            _outputPDBImage = CompilationEntry.GetMetadata(MetadataKeys.OutputPDBImage);

            if (IsPdbCompilation)
            {
                _outputR2RImage = CompilationEntry.ItemSpec;

                if (!string.IsNullOrEmpty(DiaSymReader) && !File.Exists(DiaSymReader))
                {
                    Log.LogError(Strings.DiaSymReaderLibraryNotFound, DiaSymReader);
                    return false;
                }

                // R2R image has to be created before emitting native symbols (crossgen needs this as an input argument)
                if (string.IsNullOrEmpty(_outputPDBImage))
                {
                    Log.LogError(Strings.MissingOutputPDBImagePath);
                }

                if (!File.Exists(_outputR2RImage))
                {
                    Log.LogError(Strings.PDBGeneratorInputExecutableNotFound, _outputR2RImage);
                    return false;
                }
            }
            else
            {
                _outputR2RImage = CompilationEntry.GetMetadata(MetadataKeys.OutputR2RImage);

                if (!_createCompositeImage)
                {
                    _inputAssembly = CompilationEntry.ItemSpec;
                    if (!File.Exists(_inputAssembly))
                    {
                        Log.LogError(Strings.InputAssemblyNotFound, _inputAssembly);
                        return false;
                    }
                }
                else
                {
                    _inputAssembly = "CompositeImage";
                }

                if (string.IsNullOrEmpty(_outputR2RImage))
                {
                    Log.LogError(Strings.MissingOutputR2RImageFileName);
                    return false;
                }

                if (_emitSymbols && string.IsNullOrEmpty(_outputPDBImage))
                {
                    Log.LogError(Strings.MissingOutputPDBImagePath);
                }

                _r2rHeaderSymbolName = CompilationEntry.GetMetadata(MetadataKeys.R2RHeaderSymbolName);
            }

            return true;
        }

        private string GetAssemblyReferencesCommands()
        {
            StringBuilder result = new();

            var references = _createCompositeImage ? ReadyToRunCompositeBuildReferences : ImplementationAssemblyReferences;

            if (references != null)
            {
                foreach (var reference in (_createCompositeImage ? ReadyToRunCompositeBuildReferences : ImplementationAssemblyReferences))
                {
                    // When generating PDBs, we must not add a reference to the IL version of the R2R image for which we're trying to generate a PDB
                    if (IsPdbCompilation && string.Equals(Path.GetFileName(reference.ItemSpec), Path.GetFileName(_outputR2RImage), StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (UseCrossgen2 && !IsPdbCompilation)
                    {
                        result.AppendLine($"-r:\"{reference.ItemSpec}\"");
                    }
                    else
                    {
                        result.AppendLine($"-r \"{reference.ItemSpec}\"");
                    }
                }
            }

            return result.ToString();
        }

        protected override string GenerateCommandLineCommands()
        {
            if (ActuallyUseCrossgen2 && !string.IsNullOrEmpty(DotNetHostPath))
            {
                return $"\"{Crossgen2Tool.ItemSpec}\"";
            }
            return null;
        }

        protected override string GenerateResponseFileCommands()
        {
            // Crossgen2 5.0 doesn't support PDB generation so Crossgen1 is used for that purpose.
            if (ActuallyUseCrossgen2)
            {
                return GenerateCrossgen2ResponseFile();
            }
            else
            {
                return GenerateCrossgenResponseFile();
            }
        }

        private string GenerateCrossgenResponseFile()
        {
            StringBuilder result = new();

            result.AppendLine("/nologo");

            if (IsPdbCompilation)
            {
                result.Append(GetAssemblyReferencesCommands());

                if (!string.IsNullOrEmpty(DiaSymReader))
                {
                    result.AppendLine($"/DiasymreaderPath \"{DiaSymReader}\"");
                }

                result.AppendLine(_createPDBCommand);
                result.AppendLine($"\"{_outputR2RImage}\"");
            }
            else
            {
                result.AppendLine("/MissingDependenciesOK");
                result.AppendLine($"/JITPath \"{CrossgenTool.GetMetadata(MetadataKeys.JitPath)}\"");
                result.Append(GetAssemblyReferencesCommands());
                result.AppendLine($"/out \"{_outputR2RImage}\"");
                result.AppendLine($"\"{_inputAssembly}\"");
            }

            return result.ToString();
        }

        private string GenerateCrossgen2ResponseFile()
        {
            StringBuilder result = new();

            string jitPath = Crossgen2Tool.GetMetadata(MetadataKeys.JitPath);
            if (!string.IsNullOrEmpty(jitPath))
            {
                result.AppendLine($"--jitpath:\"{jitPath}\"");
            }
            else
            {
                result.AppendLine($"--targetos:{Crossgen2Tool.GetMetadata(MetadataKeys.TargetOS)}");
                result.AppendLine($"--targetarch:{Crossgen2Tool.GetMetadata(MetadataKeys.TargetArch)}");
            }

            result.AppendLine("-O");

            // 5.0 Crossgen2 doesn't support PDB generation.
            if (!Crossgen2IsVersion5 && _emitSymbols)
            {
                if (Crossgen2Tool.GetMetadata(MetadataKeys.TargetOS) == "windows")
                {
                    result.AppendLine("--pdb");
                    result.AppendLine($"--pdb-path:{Path.GetDirectoryName(_outputPDBImage)}");
                }
                else
                {
                    result.AppendLine("--perfmap");
                    result.AppendLine($"--perfmap-path:{Path.GetDirectoryName(_outputPDBImage)}");

                    string perfmapFormatVersion = Crossgen2Tool.GetMetadata(MetadataKeys.PerfmapFormatVersion);
                    if (!string.IsNullOrEmpty(perfmapFormatVersion))
                    {
                        result.AppendLine($"--perfmap-format-version:{perfmapFormatVersion}");
                    }
                }
            }

            if (Crossgen2PgoFiles != null)
            {
                foreach (var mibc in Crossgen2PgoFiles)
                {
                    result.AppendLine($"-m:\"{mibc.ItemSpec}\"");
                }
            }

            if (!string.IsNullOrEmpty(Crossgen2ContainerFormat))
            {
                result.AppendLine($"--obj-format:{Crossgen2ContainerFormat}");
            }

            if (_crossgen2Parallelism > 0)
            {
                result.AppendLine($"--parallelism:{_crossgen2Parallelism}");
            }

            if (!string.IsNullOrEmpty(Crossgen2ExtraCommandLineArgs))
            {
                foreach (string extraArg in Crossgen2ExtraCommandLineArgs.Split([';'], StringSplitOptions.RemoveEmptyEntries))
                {
                    result.AppendLine(extraArg);
                }
            }

            // Arguments that are only valid for full composite builds (e.g. --strip-il-bodies).
            // These arguments will not be applied to any assemblies that have been excluded from the composite image.
            if (_createCompositeImage && !_partialCompile
                && !string.IsNullOrEmpty(Crossgen2CompositeExtraCommandLineArgs))
            {
                foreach (string extraArg in Crossgen2CompositeExtraCommandLineArgs.Split([';'], StringSplitOptions.RemoveEmptyEntries))
                {
                    result.AppendLine(extraArg);
                }
            }

            if (_partialCompile)
            {
                result.AppendLine("--partial");
            }

            // Emit --composite for composite images, or for non-PE container formats that can only
            // carry metadata in a composite manifest. The wasm container format wraps a per-assembly
            // manifest, so it does not require (and must not be forced into) composite compilation.
            if (_createCompositeImage || (!string.IsNullOrEmpty(Crossgen2ContainerFormat) && Crossgen2ContainerFormat != "pe" && Crossgen2ContainerFormat != "wasm"))
            {
                result.AppendLine("--composite");

                if (!string.IsNullOrEmpty(_r2rHeaderSymbolName))
                {
                    result.AppendLine($"--rtr-header-symbol-name:{_r2rHeaderSymbolName}");
                }
            }

            if (_createCompositeImage)
            {
                // Crossgen2 v5 only supported compilation with --inputbubble specified
                if (Crossgen2IsVersion5)
                    result.AppendLine("--inputbubble");

                result.AppendLine($"--out:\"{_outputR2RImage}\"");

                result.Append(GetAssemblyReferencesCommands());

                // Note: do not add double quotes around the input assembly, even if the file path contains spaces. The command line
                // parsing logic will append this string to the working directory if it's a relative path, so any double quotes will result in errors.
                foreach (var reference in ReadyToRunCompositeBuildInput)
                {
                    result.AppendLine(reference.ItemSpec);
                }

                if (ReadyToRunCompositeUnrootedBuildInput != null)
                {
                    foreach (var unrooted in ReadyToRunCompositeUnrootedBuildInput)
                    {
                        result.AppendLine($"-u:\"{unrooted.ItemSpec}\"");
                    }
                }
            }
            else
            {
                result.Append(GetAssemblyReferencesCommands());
                result.AppendLine($"--out:\"{_outputR2RImage}\"");

                // Note: do not add double quotes around the input assembly, even if the file path contains spaces. The command line
                // parsing logic will append this string to the working directory if it's a relative path, so any double quotes will result in errors.
                result.AppendLine($"{_inputAssembly}");
            }

            return result.ToString();
        }

        protected override int ExecuteTool(string pathToTool, string responseFileCommands, string commandLineCommands)
        {
            // Ensure output sub-directories exists - Crossgen does not create directories for output files. Any relative path used with the
            // '/out' parameter has to have an existing directory.
            Directory.CreateDirectory(Path.GetDirectoryName(_outputR2RImage));

            WarningsDetected = false;

            return base.ExecuteTool(pathToTool, responseFileCommands, commandLineCommands);
        }

        protected override void LogEventsFromTextOutput(string singleLine, MessageImportance messageImportance)
        {
            if (!ShowCompilerWarnings && singleLine.IndexOf("warning:", StringComparison.OrdinalIgnoreCase) != -1)
            {
                Log.LogMessage(MessageImportance.Normal, singleLine);
                WarningsDetected = true;
            }
            else
            {
                base.LogEventsFromTextOutput(singleLine, messageImportance);
            }
        }
    }
}
