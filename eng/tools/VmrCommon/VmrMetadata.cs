// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json;

namespace Microsoft.DotNet.Vmr;

public sealed record SourceMapping(string Name, IReadOnlyList<string> Exclude);

public sealed record Submodule(string Path, string RemoteUri, string CommitSha);

public static class VmrMetadata
{
    public const string SourceMappingsPath = "src/source-mappings.json";
    public const string SourceManifestPath = "src/source-manifest.json";

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        AllowTrailingCommas = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static IReadOnlyList<SourceMapping> ParseSourceMappings(string json)
    {
        var file = JsonSerializer.Deserialize<SourceMappingFile>(json, s_jsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize source-mappings.json.");

        return file.Mappings.Select(mapping =>
        {
            if (string.IsNullOrEmpty(mapping.Name) || string.IsNullOrEmpty(mapping.DefaultRemote))
            {
                throw new InvalidOperationException("Each source mapping must have a name and a defaultRemote.");
            }

            IEnumerable<string> exclusions = mapping.Exclude ?? [];
            if (!mapping.IgnoreDefaults)
            {
                exclusions = (file.Defaults.Exclude ?? []).Concat(exclusions);
            }

            return new SourceMapping(mapping.Name, exclusions.ToArray());
        }).ToArray();
    }

    public static IReadOnlyList<Submodule> ParseSubmodules(string json)
    {
        var file = JsonSerializer.Deserialize<SourceManifestFile>(json, s_jsonOptions)
            ?? throw new InvalidOperationException("Failed to deserialize source-manifest.json.");

        if (file.Submodules.Any(submodule =>
            string.IsNullOrEmpty(submodule.Path)
            || string.IsNullOrEmpty(submodule.RemoteUri)
            || string.IsNullOrEmpty(submodule.CommitSha)))
        {
            throw new InvalidOperationException("Each submodule must have a path, remoteUri, and commitSha.");
        }

        return file.Submodules;
    }

    private sealed class SourceMappingFile
    {
        public SourceMappingSetting Defaults { get; set; } = new();
        public List<SourceMappingSetting> Mappings { get; set; } = [];
    }

    private sealed class SourceMappingSetting
    {
        public string? Name { get; set; }
        public string? DefaultRemote { get; set; }
        public string[]? Exclude { get; set; }
        public bool IgnoreDefaults { get; set; }
    }

    private sealed class SourceManifestFile
    {
        public List<Submodule> Submodules { get; set; } = [];
    }
}
