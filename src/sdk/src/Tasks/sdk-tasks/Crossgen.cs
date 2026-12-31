// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable disable

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace Microsoft.DotNet.Build.Tasks
{
    /// <summary>
    /// Compiles assemblies to ReadyToRun in place with crossgen2.
    /// </summary>
    /// <remarks>
    /// Assemblies are compiled concurrently into private temporary directories. The results are copied over the
    /// input assemblies only after every compilation has succeeded, so no crossgen2 process reads a reference
    /// assembly while it is being overwritten. Copies of an assembly with the same references are only compiled once.
    /// </remarks>
    public sealed class Crossgen : Task, ICancelableTask
    {
        private readonly CancellationTokenSource _cancellation = new();

        /// <summary>
        /// The assemblies to compile. Each assembly is replaced by its ReadyToRun image. The optional ReferencePaths metadata
        /// lists directories with reference assemblies, which take precedence over <see cref="PlatformAssemblyPaths"/>.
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
            var assemblies = Assemblies
                .Select(a => (Path: Path.GetFullPath(a.ItemSpec), ReferencePaths: a.GetMetadata("ReferencePaths")))
                .DistinctBy(a => a.Path, pathComparer)
                .ToArray();

            foreach ((string assembly, _) in assemblies.Where(a => !File.Exists(a.Path)))
            {
                Log.LogError($"SourceAssembly '{assembly}' does not exist.");
            }

            if (Log.HasLoggedErrors)
            {
                return false;
            }

            // crossgen2 creates the same image for all copies of an assembly that have the same references.
            // Start the largest assemblies first; they take the longest to compile.
            Compilation[] compilations = assemblies
                .GroupBy(a => (Path.GetFileName(a.Path), a.ReferencePaths, FileHasher.ComputeFileHash(a.Path)), a => a.Path)
                .Select(g => new Compilation(g.ToArray(), g.Key.ReferencePaths))
                .OrderByDescending(c => new FileInfo(c.Assembly).Length)
                .ToArray();

            Log.LogMessage(MessageImportance.Normal, $"Compiling {compilations.Length} different assemblies for {assemblies.Length} files.");

            string tempDirPath = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            var results = new CompilationResult[compilations.Length];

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
                    Parallel.ForEachAsync(Enumerable.Range(0, compilations.Length), parallelOptions, async (i, cancellationToken) =>
                        results[i] = await CompileAsync(compilations[i], Path.Combine(tempDirPath, i.ToString(CultureInfo.InvariantCulture)), cancellationToken).ConfigureAwait(false))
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

                // Copy both the ReadyToRun image and its symbols next to the input assemblies.
                foreach (CompilationResult result in results)
                {
                    foreach (string file in Directory.GetFiles(result.OutputDirectory))
                    {
                        foreach (string assembly in result.Compilation.Assemblies)
                        {
                            File.Copy(file, Path.Combine(Path.GetDirectoryName(assembly), Path.GetFileName(file)), overwrite: true);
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

        private async ValueTask<CompilationResult> CompileAsync(Compilation compilation, string outputDirectory, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(outputDirectory);

            var startInfo = new ProcessStartInfo(string.IsNullOrEmpty(CrossgenPath) ? "crossgen2" : CrossgenPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            foreach (string argument in GetArguments(compilation, Path.Combine(outputDirectory, Path.GetFileName(compilation.Assembly))))
            {
                startInfo.ArgumentList.Add(argument);
            }

            string commandLine = $"{startInfo.FileName} {string.Join(" ", startInfo.ArgumentList.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}";

            try
            {
                // Kills crossgen2 when canceled. crossgen2 doesn't start child processes.
                ProcessTextOutput output = await Process.RunAndCaptureTextAsync(startInfo, cancellationToken).ConfigureAwait(false);
                return new CompilationResult(compilation, outputDirectory, commandLine, output.ExitStatus.ExitCode, output.StandardOutput, output.StandardError, StartError: null);
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException)
            {
                return new CompilationResult(compilation, outputDirectory, commandLine, -1, string.Empty, string.Empty, e.Message);
            }
        }

        private IEnumerable<string> GetArguments(Compilation compilation, string outputPath)
        {
            yield return compilation.Assembly;
            yield return "-o";
            yield return outputPath;
            yield return "--targetos";
            yield return TargetOS;
            yield return "--targetarch";
            yield return TargetArchitecture;

            string[] referencePaths = compilation.ReferencePaths.Split(';', StringSplitOptions.RemoveEmptyEntries);
            foreach (string referencePath in referencePaths.Concat((PlatformAssemblyPaths ?? []).Select(p => p.ItemSpec)))
            {
                yield return "-r";
                yield return $"{referencePath}{Path.DirectorySeparatorChar}*.dll";
            }

            yield return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "--pdb" : "--perfmap";
        }

        private void LogResult(CompilationResult result)
        {
            Log.LogCommandLine(MessageImportance.Normal, result.CommandLine);

            if (result.StartError != null)
            {
                Log.LogError($"Failed to start crossgen2 for '{result.Compilation.Assembly}': {result.StartError}");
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
                Log.LogError($"crossgen2 exited with code {result.ExitCode} while compiling '{result.Compilation.Assembly}'.");
            }
        }

        private static string[] SplitLines(string text) => text.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);

        /// <param name="Assemblies">The copies of the assembly. Only the first one is compiled.</param>
        private sealed record Compilation(string[] Assemblies, string ReferencePaths)
        {
            public string Assembly => Assemblies[0];
        }

        private sealed record CompilationResult(
            Compilation Compilation,
            string OutputDirectory,
            string CommandLine,
            int ExitCode,
            string StandardOutput,
            string StandardError,
            string StartError);
    }
}
