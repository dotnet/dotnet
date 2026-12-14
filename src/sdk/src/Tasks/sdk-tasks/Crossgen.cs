// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable disable

using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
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
    /// assembly that crossgen2 can load for them has the same content. Those are the input's assembly references, the
    /// assemblies that strings in the input's metadata name (see GetAssemblyNameCandidates) and System.Private.CoreLib,
    /// transitively through assembly references, bound by assembly name like crossgen2 binds them.
    /// </remarks>
    public sealed class Crossgen : Task, ICancelableTask
    {
        private const string PlatformAssemblyPathsMetadataName = "PlatformAssemblyPaths";
        private const string SystemModuleName = "System.Private.CoreLib";

        private readonly CancellationTokenSource _cancellation = new();
        private readonly Dictionary<string, string> _fileHashes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, AssemblyMetadata> _assemblies = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, string>> _referenceBindings = new(StringComparer.Ordinal);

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
            AssemblyMetadata inputAssembly = GetAssemblyMetadata(input.Assembly)
                ?? throw new InvalidOperationException($"'{input.Assembly}' is not an assembly.");
            Dictionary<string, string> referenceBindings = GetReferenceBindings(input.ReferenceDirectories);
            var loadableAssemblies = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var pending = new Stack<string>(inputAssembly.References);
            pending.Push(SystemModuleName);

            // A candidate can continue with the bytes that follow the name in its blob, so push every reference name that
            // starts it, except the ones that a longer dotted name continues.
            Dictionary<string, string>.AlternateLookup<ReadOnlySpan<char>> lookup = referenceBindings.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (string candidate in GetAssemblyNameCandidates(input.Assembly))
            {
                for (int length = 1; length <= candidate.Length; length++)
                {
                    if ((length == candidate.Length || candidate[length] != '.') &&
                        lookup.TryGetValue(candidate.AsSpan(0, length), out string referenceName, out _))
                    {
                        pending.Push(referenceName);
                    }
                }
            }

            while (pending.TryPop(out string name))
            {
                // crossgen2 loads the input before the references, so the input's own name binds to the input. Names are
                // compared ignoring case.
                string normalizedName = name.ToUpperInvariant();
                if (string.Equals(name, inputAssembly.Name, StringComparison.OrdinalIgnoreCase) || loadableAssemblies.ContainsKey(normalizedName))
                {
                    continue;
                }

                if (!referenceBindings.TryGetValue(name, out string path))
                {
                    loadableAssemblies.Add(normalizedName, "unresolved");
                    continue;
                }

                loadableAssemblies.Add(normalizedName, GetFileHash(path));
                foreach (string reference in GetAssemblyMetadata(path).References)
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

        // Maps assembly names to the reference files that crossgen2 binds them to. crossgen2 expands its
        // '-r <directory>/*.dll' arguments (the first file with a given file name wins), loads all of these files in order,
        // and binds a name to the first loaded file whose assembly metadata has that name, ignoring case. It skips files
        // that it can't load.
        private Dictionary<string, string> GetReferenceBindings(string[] referenceDirectories)
        {
            string cacheKey = string.Join("\n", referenceDirectories);
            if (_referenceBindings.TryGetValue(cacheKey, out Dictionary<string, string> bindings))
            {
                return bindings;
            }

            var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in referenceDirectories)
            {
                if (!Directory.Exists(directory))
                {
                    continue;
                }

                foreach (string file in Directory.EnumerateFiles(directory, "*.dll"))
                {
                    string path = Path.GetFullPath(file);
                    if (fileNames.Add(Path.GetFileNameWithoutExtension(file)) && GetAssemblyMetadata(path) is AssemblyMetadata assembly)
                    {
                        bindings.TryAdd(assembly.Name, path);
                    }
                }
            }

            _referenceBindings.Add(cacheKey, bindings);
            return bindings;
        }

        // Returns null if the file isn't an assembly.
        private AssemblyMetadata GetAssemblyMetadata(string path)
        {
            if (_assemblies.TryGetValue(path, out AssemblyMetadata assembly))
            {
                return assembly;
            }

            try
            {
                using (FileStream stream = File.OpenRead(path))
                using (var peReader = new PEReader(stream))
                {
                    if (peReader.HasMetadata)
                    {
                        MetadataReader metadata = peReader.GetMetadataReader();
                        if (metadata.IsAssembly)
                        {
                            assembly = new AssemblyMetadata(
                                metadata.GetString(metadata.GetAssemblyDefinition().Name),
                                metadata.AssemblyReferences
                                    .Select(handle => metadata.GetString(metadata.GetAssemblyReference(handle).Name))
                                    .ToArray());
                        }
                    }
                }
            }
            catch (BadImageFormatException)
            {
                // Not an assembly. crossgen2 skips such reference files too.
            }

            _assemblies.Add(path, assembly);
            return assembly;
        }

        // Returns strings in the input's metadata that can name an assembly that crossgen2 loads by name rather than through
        // an assembly reference. crossgen2 reads them only for the assembly it compiles: the assembly names of
        // TypeMapAssemblyTarget attributes, and the assembly part of the assembly-qualified type names in TypeMap,
        // TypeMapAssociation and UnsafeAccessorType attributes and in marshalling descriptors (custom marshalers). The
        // blobs aren't decoded, so the candidates are a superset.
        private static HashSet<string> GetAssemblyNameCandidates(string inputPath)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (FileStream stream = File.OpenRead(inputPath))
            using (var peReader = new PEReader(stream))
            {
                MetadataReader metadata = peReader.GetMetadataReader();
                foreach (CustomAttributeHandle handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
                {
                    CustomAttribute attribute = metadata.GetCustomAttribute(handle);
                    switch (GetAttributeTypeName(metadata, attribute))
                    {
                        case "TypeMapAssemblyTargetAttribute`1":
                            BlobReader value = metadata.GetBlobReader(attribute.Value);
                            if (value.Length > 2 && value.ReadUInt16() == 1 && value.ReadSerializedString() is string target)
                            {
                                names.Add(target.Split(',')[0].Trim());
                            }

                            break;
                        case "TypeMapAttribute`1":
                        case "TypeMapAssociationAttribute`1":
                            AddAssemblyQualifiedNameCandidates(metadata, attribute.Value, names);
                            break;
                    }
                }

                foreach (FieldDefinitionHandle handle in metadata.FieldDefinitions)
                {
                    AddAssemblyQualifiedNameCandidates(metadata, metadata.GetFieldDefinition(handle).GetMarshallingDescriptor(), names);
                }

                for (int row = 1; row <= metadata.GetTableRowCount(TableIndex.Param); row++)
                {
                    Parameter parameter = metadata.GetParameter(MetadataTokens.ParameterHandle(row));
                    AddAssemblyQualifiedNameCandidates(metadata, parameter.GetMarshallingDescriptor(), names);
                    foreach (CustomAttributeHandle handle in parameter.GetCustomAttributes())
                    {
                        CustomAttribute attribute = metadata.GetCustomAttribute(handle);
                        if (GetAttributeTypeName(metadata, attribute) == "UnsafeAccessorTypeAttribute")
                        {
                            AddAssemblyQualifiedNameCandidates(metadata, attribute.Value, names);
                        }
                    }
                }
            }

            return names;
        }

        // Returns the name of the attribute's type, or of its generic type definition.
        private static string GetAttributeTypeName(MetadataReader metadata, CustomAttribute attribute)
        {
            EntityHandle type = attribute.Constructor.Kind switch
            {
                HandleKind.MemberReference => metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent,
                HandleKind.MethodDefinition => metadata.GetMethodDefinition((MethodDefinitionHandle)attribute.Constructor).GetDeclaringType(),
                _ => default,
            };

            if (type.Kind == HandleKind.TypeSpecification)
            {
                BlobReader signature = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)type).Signature);
                if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                {
                    return null;
                }

                signature.ReadSignatureTypeCode();
                type = signature.ReadTypeHandle();
            }

            return type.Kind switch
            {
                HandleKind.TypeReference => metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)type).Name),
                HandleKind.TypeDefinition => metadata.GetString(metadata.GetTypeDefinition((TypeDefinitionHandle)type).Name),
                _ => null,
            };
        }

        // An assembly-qualified type name names its assembly after the first comma: 'Namespace.Type, Assembly, Version=...'.
        private static void AddAssemblyQualifiedNameCandidates(MetadataReader metadata, BlobHandle handle, HashSet<string> names)
        {
            if (handle.IsNil)
            {
                return;
            }

            ReadOnlySpan<byte> blob = metadata.GetBlobContent(handle).AsSpan();
            int comma;
            while ((comma = blob.IndexOf((byte)',')) >= 0)
            {
                blob = blob.Slice(comma + 1).TrimStart((byte)' ');
                int length = 0;
                while (length < blob.Length && IsAssemblyNameByte(blob[length]))
                {
                    length++;
                }

                if (length > 0)
                {
                    names.Add(Encoding.UTF8.GetString(blob.Slice(0, length)));
                }
            }
        }

        // Non-ASCII bytes are part of UTF-8 encoded names.
        private static bool IsAssemblyNameByte(byte value) =>
            value >= 0x80 || char.IsAsciiLetterOrDigit((char)value) || value is (byte)'.' or (byte)'_' or (byte)'-';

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

        private sealed record AssemblyMetadata(string Name, string[] References);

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
