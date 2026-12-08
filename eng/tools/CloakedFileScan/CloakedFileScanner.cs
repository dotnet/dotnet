// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.DotNet.Vmr;

namespace CloakedFileScan;

public static class CloakedFileScanner
{
    private const string EmptyTree = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";

    public static async Task<IReadOnlyList<string>> ScanAsync(
        string repositoryPath,
        CancellationToken cancellationToken = default)
    {
        string mappingsJson = await File.ReadAllTextAsync(
            Path.Combine(repositoryPath, VmrMetadata.SourceMappingsPath), cancellationToken);
        var mappings = VmrMetadata.ParseSourceMappings(mappingsJson);

        var scans = mappings.Where(mapping => mapping.Exclude.Count > 0).Select(async mapping =>
        {
            List<string> arguments = ["diff", "--name-only", "-z", EmptyTree, "--"];
            arguments.AddRange(mapping.Exclude.Select(exclusion =>
                $":(attr:!vmr-preserve)src/{mapping.Name}/{exclusion.Replace('\\', '/')}"));

            string output = await VmrGit.RunAsync(repositoryPath, arguments, cancellationToken);
            return output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        });

        return (await Task.WhenAll(scans))
            .SelectMany(files => files)
            .OrderBy(file => file, StringComparer.Ordinal)
            .ToArray();
    }
}
