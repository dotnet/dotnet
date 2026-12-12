// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable disable

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

namespace Microsoft.DotNet.Build.Tasks
{
    /// <summary>
    /// Compiles assemblies to ReadyToRun in place with crossgen2.
    /// </summary>
    /// <remarks>
    /// Assemblies are compiled concurrently into private temporary directories. The results are copied over the
    /// input assemblies only after every compilation has succeeded, so no crossgen2 process reads a reference
    /// assembly while it is being overwritten.
    ///
    /// Assemblies whose compilations would be identical are compiled only once, and the result is copied to each
    /// of them. Two compilations are identical when the input files have the same name and content and every
    /// assembly that crossgen2 can load for them (the input's assembly references, transitively, plus
    /// System.Private.CoreLib, resolved like crossgen2 resolves them) has the same content.
    /// </remarks>
    public sealed class Crossgen : Task, ICancelableTask
    {
        private const string PlatformAssemblyPathsMetadataName = "PlatformAssemblyPaths";
        private const string SystemModuleName = "System.Private.CoreLib";

        private readonly CancellationTokenSource _cancellation = new();
        private readonly Dictionary<string, string> _fileHashes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string[]> _assemblyReferences = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, string>> _referenceFileMaps = new(StringComparer.Ordinal);

        /// <summary>
        /// The assemblies to compile. Each assembly is replaced by its ReadyToRun image. The optional
        /// <c>PlatformAssemblyPaths</c> metadata (a semicolon-separated list of directories) overrides
        /// <see cref="PlatformAssemblyPaths"/> for that assembly.
        /// </summary>
        [Required]
        public ITaskItem[] Assemblies { get; set; }

        [Required]
        public string TargetArchitecture { get; set; }

        [Required]
        public string TargetOS { get; set; }

        public string CrossgenPath { get; set; }

        public bool CreateSymbols { get; set; }

        public ITaskItem[] PlatformAssemblyPaths { get; set; }

        /// <summary>
        /// The maximum number of concurrent crossgen2 processes. Defaults to the processor count.
        /// </summary>
        public int MaxParallelism { get; set; }

        public void Cancel() => _cancellation.Cancel();

        public override bool Execute()
        {
            StringComparer pathComparer = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var seenAssemblies = new HashSet<string>(pathComparer);
            var inputs = new List<CompilationInput>();
            foreach (ITaskItem item in Assemblies)
            {
                string assembly = Path.GetFullPath(item.ItemSpec);
                if (seenAssemblies.Add(assembly))
                {
                    inputs.Add(new CompilationInput(assembly, GetReferenceDirectories(item)));
                }
            }

            foreach (CompilationInput input in inputs.Where(i => !File.Exists(i.Assembly)))
            {
                Log.LogError($"SourceAssembly '{input.Assembly}' does not exist.");
            }

            if (Log.HasLoggedErrors)
            {
                return false;
            }

            // Compile one assembly per group of identical compilations; start the largest assemblies first because
            // they take the longest to compile.
            List<CompilationInput>[] groups = GroupIdenticalCompilations(inputs)
                .OrderByDescending(g => new FileInfo(g[0].Assembly).Length)
                .ToArray();

            foreach (List<CompilationInput> group in groups.Where(g => g.Count > 1))
            {
                foreach (CompilationInput duplicate in group.Skip(1))
                {
                    Log.LogMessage(MessageImportance.Normal, $"'{duplicate.Assembly}' reuses the ReadyToRun image compiled from the identical '{group[0].Assembly}'.");
                }
            }

            string tempDirPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            var results = new CompilationResult[groups.Length];

            try
            {
                var parallelOptions = new ParallelOptions
                {
                    MaxDegreeOfParallelism = MaxParallelism > 0 ? MaxParallelism : Environment.ProcessorCount,
                    CancellationToken = _cancellation.Token,
                };

                try
                {
                    // ForEachAsync takes the assemblies one at a time and in order, so the largest ones start first.
                    Parallel.ForEachAsync(Enumerable.Range(0, groups.Length), parallelOptions, async (i, cancellationToken) =>
                        results[i] = await CompileAsync(groups[i][0], Path.Combine(tempDirPath, i.ToString(CultureInfo.InvariantCulture)), cancellationToken).ConfigureAwait(false))
                        .GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    return false;
                }

                foreach (CompilationResult result in results)
                {
                    LogResult(result);
                }

                // Don't touch the inputs if the build was canceled after all compilations finished.
                if (Log.HasLoggedErrors || _cancellation.IsCancellationRequested)
                {
                    return false;
                }

                // Copy both the ReadyToRun image and its symbols next to each input assembly of the group.
                for (int i = 0; i < groups.Length; i++)
                {
                    string[] outputs = Directory.GetFiles(results[i].OutputDirectory);
                    foreach (CompilationInput input in groups[i])
                    {
                        string destination = Path.GetDirectoryName(input.Assembly);
                        foreach (string file in outputs)
                        {
                            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
                        }
                    }
                }

                return true;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDirPath))
                    {
                        Directory.Delete(tempDirPath, recursive: true);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.LogMessage(MessageImportance.Low, $"Failed to delete temporary directory '{tempDirPath}': {e.Message}");
                }
            }
        }

        private string[] GetReferenceDirectories(ITaskItem assembly)
        {
            string metadata = assembly.GetMetadata(PlatformAssemblyPathsMetadataName);
            if (!string.IsNullOrEmpty(metadata))
            {
                return metadata.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }

            return PlatformAssemblyPaths?.Select(p => p.ItemSpec).ToArray() ?? [];
        }

        private List<List<CompilationInput>> GroupIdenticalCompilations(List<CompilationInput> inputs)
        {
            var groups = new List<List<CompilationInput>>();
            var groupsByKey = new Dictionary<string, List<CompilationInput>>(StringComparer.Ordinal);
            foreach (CompilationInput input in inputs)
            {
                string key;
                try
                {
                    key = GetCompilationKey(input);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
                {
                    Log.LogMessage(MessageImportance.Low, $"Compiling '{input.Assembly}' separately because its compilation inputs couldn't be identified: {e.Message}");
                    groups.Add([input]);
                    continue;
                }

                if (!groupsByKey.TryGetValue(key, out List<CompilationInput> group))
                {
                    groupsByKey.Add(key, group = []);
                    groups.Add(group);
                }

                group.Add(input);
            }

            return groups;
        }

        // Identifies everything that determines crossgen2's output for the input: the input's name and content, and the
        // content of every assembly crossgen2 can load while compiling it.
        private string GetCompilationKey(CompilationInput input)
        {
            Dictionary<string, string> referenceFiles = GetReferenceFileMap(input.ReferenceDirectories);
            string inputName = Path.GetFileNameWithoutExtension(input.Assembly);
            var loadableAssemblies = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var pending = new Stack<string>(GetAssemblyReferences(input.Assembly));
            pending.Push(SystemModuleName);

            while (pending.TryPop(out string name))
            {
                // crossgen2 resolves the input's own name to the input and other names to the references, ignoring case.
                string normalizedName = name.ToUpperInvariant();
                if (string.Equals(name, inputName, StringComparison.OrdinalIgnoreCase) || loadableAssemblies.ContainsKey(normalizedName))
                {
                    continue;
                }

                if (!referenceFiles.TryGetValue(name, out string path))
                {
                    loadableAssemblies.Add(normalizedName, "unresolved");
                    continue;
                }

                loadableAssemblies.Add(normalizedName, GetFileHash(path));
                foreach (string reference in GetAssemblyReferences(path))
                {
                    pending.Push(reference);
                }
            }

            var key = new StringBuilder();
            key.Append(Path.GetFileName(input.Assembly)).Append('|').Append(GetFileHash(input.Assembly));
            foreach (KeyValuePair<string, string> assembly in loadableAssemblies)
            {
                key.Append('|').Append(assembly.Key).Append('=').Append(assembly.Value);
            }

            return key.ToString();
        }

        // Mirrors how crossgen2 expands its '-r <directory>/*.dll' arguments: the first file with a given simple name wins.
        private Dictionary<string, string> GetReferenceFileMap(string[] referenceDirectories)
        {
            string cacheKey = string.Join("\n", referenceDirectories);
            if (_referenceFileMaps.TryGetValue(cacheKey, out Dictionary<string, string> map))
            {
                return map;
            }

            map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in referenceDirectories)
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                foreach (string file in Directory.EnumerateFiles(directory, "*.dll"))
                {
                    map.TryAdd(Path.GetFileNameWithoutExtension(file), Path.GetFullPath(file));
                }
            }

            _referenceFileMaps.Add(cacheKey, map);
            return map;
        }

        private string[] GetAssemblyReferences(string path)
        {
            if (_assemblyReferences.TryGetValue(path, out string[] references))
            {
                return references;
            }

            using (FileStream stream = File.OpenRead(path))
            using (var peReader = new PEReader(stream))
            {
                if (peReader.HasMetadata)
                {
                    MetadataReader metadata = peReader.GetMetadataReader();
                    references = metadata.AssemblyReferences
                        .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
                        .ToArray();
                }
                else
                {
                    references = [];
                }
            }

            _assemblyReferences.Add(path, references);
            return references;
        }

        private string GetFileHash(string path)
        {
            if (!_fileHashes.TryGetValue(path, out string hash))
            {
                _fileHashes.Add(path, hash = FileHasher.ComputeFileHash(path));
            }

            return hash;
        }

        private async ValueTask<CompilationResult> CompileAsync(CompilationInput input, string outputDirectory, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(outputDirectory);
            string assembly = input.Assembly;

            var startInfo = new ProcessStartInfo(string.IsNullOrEmpty(CrossgenPath) ? "crossgen2" : CrossgenPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            foreach (string argument in GetArguments(assembly, Path.Combine(outputDirectory, Path.GetFileName(assembly)), input.ReferenceDirectories))
            {
                startInfo.ArgumentList.Add(argument);
            }

            string commandLine = $"{startInfo.FileName} {string.Join(" ", startInfo.ArgumentList.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}";

            try
            {
                // Kills crossgen2 when canceled. crossgen2 doesn't start child processes.
                ProcessTextOutput output = await Process.RunAndCaptureTextAsync(startInfo, cancellationToken).ConfigureAwait(false);
                return new CompilationResult(assembly, outputDirectory, commandLine, output.ExitStatus.ExitCode, output.StandardOutput, output.StandardError, StartError: null);
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException)
            {
                return new CompilationResult(assembly, outputDirectory, commandLine, -1, string.Empty, string.Empty, e.Message);
            }
        }

        private IEnumerable<string> GetArguments(string sourceAssembly, string outputPath, string[] referenceDirectories)
        {
            yield return sourceAssembly;
            yield return "-o";
            yield return outputPath;
            yield return "--targetos";
            yield return TargetOS;
            yield return "--targetarch";
            yield return TargetArchitecture;

            foreach (string referenceDirectory in referenceDirectories)
            {
                yield return "-r";
                yield return $"{referenceDirectory}{Path.DirectorySeparatorChar}*.dll";
            }

            yield return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "--pdb" : "--perfmap";
        }

        private void LogResult(CompilationResult result)
        {
            Log.LogCommandLine(MessageImportance.Normal, result.CommandLine);

            if (result.StartError != null)
            {
                Log.LogError($"Failed to start crossgen2 for '{result.Assembly}': {result.StartError}");
                return;
            }

            // Crossgen's error and warning formatting is inconsistent, so stderr lines are logged as errors and
            // stdout lines as messages, without canonical error parsing. Crossgen warnings are not actionable.
            foreach (string line in SplitLines(result.StandardOutput))
            {
                Log.LogMessage(MessageImportance.Normal, line);
            }

            bool loggedError = false;
            foreach (string line in SplitLines(result.StandardError))
            {
                Log.LogError(line);
                loggedError = true;
            }

            if (result.ExitCode != 0 && !loggedError)
            {
                Log.LogError($"crossgen2 exited with code {result.ExitCode} while compiling '{result.Assembly}'.");
            }
        }

        private static string[] SplitLines(string text) => text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);

        private sealed record CompilationInput(string Assembly, string[] ReferenceDirectories);

        private sealed record CompilationResult(
            string Assembly,
            string OutputDirectory,
            string CommandLine,
            int ExitCode,
            string StandardOutput,
            string StandardError,
            string StartError);
    }
}
