// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.DotNet.Vmr;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.FileSystemGlobbing.Abstractions;
using static ChangeValidation.Validation;

namespace ChangeValidation;

internal class ExclusionFileValidation : IValidationStep
{
    private static readonly int maxDisplayedFiles = 20;
    private readonly string _repoRoot;

    public ExclusionFileValidation(string repoRoot)
    {
        _repoRoot = repoRoot;
    }

    public string DisplayName => "Exclusion File Validation";

    public async Task<bool> Validate(PrInfo prInfo)
    {
        LogInfo($"Starting exclusion file validation against target branch: {prInfo.TargetBranch}");
        LogInfo($"VMR path: {_repoRoot}");

        string currentMappings = await File.ReadAllTextAsync(Path.Combine(_repoRoot, VmrMetadata.SourceMappingsPath));
        var newExclusionRules = GetExclusionPatterns(currentMappings);
        LogInfo($"Found {newExclusionRules.Count} exclusion rules from PR head.");

        string originalMappings = await VmrGit.RunAsync(
            _repoRoot, ["show", $"{prInfo.TargetBranch}:{VmrMetadata.SourceMappingsPath}"]);
        var originalExclusionRules = GetExclusionPatterns(originalMappings);
        LogInfo($"Found {originalExclusionRules.Count} exclusion rules from target branch.");

        var newExcludedFiles = FindMatchingFiles(newExclusionRules);
        LogInfo($"Files matching new exclusion rules: {newExcludedFiles.Count}");

        var originalExcludedFiles = FindMatchingFiles(originalExclusionRules);
        LogInfo($"Files matching original exclusion rules: {originalExcludedFiles.Count}");

        var excludedFilesInPr = prInfo.ChangedFiles
            .Where(file => newExcludedFiles.Contains(NormalizePath(file)))
            .ToList();

        var filesMatchingNewExclusionRules = newExcludedFiles
            .Where(file => !originalExcludedFiles.Contains(NormalizePath(file)) && !prInfo.ChangedFiles.Contains(NormalizePath(file)))
            .ToList();

        foreach (var file in excludedFilesInPr.Take(maxDisplayedFiles).ToList())
        {
            LogError($"This PR modifies the file `{file}`, which is part of the excluded files" +
                $" defined in {VmrMetadata.SourceMappingsPath}. If these changes are" +
                $" necessary, please contact @dotnet/product-construction.");
        }

        if (excludedFilesInPr.Count > maxDisplayedFiles)
        {
            LogError($"... {excludedFilesInPr.Count - maxDisplayedFiles} more excluded files detected" +
                $" in the PR (only showing the first {maxDisplayedFiles} files).");
        }

        foreach (var file in filesMatchingNewExclusionRules.Take(maxDisplayedFiles).ToList())
        {
            LogError($"The new exclusion rules defined in {VmrMetadata.SourceMappingsPath} " +
                $"include the VMR file `{file}`. If this file is not needed in the VMR, consider " +
                $"deleting it as part of the PR.");
        }

        if (filesMatchingNewExclusionRules.Count > maxDisplayedFiles)
        {
            LogError($"... {filesMatchingNewExclusionRules.Count - maxDisplayedFiles} more VMR files " +
                $"match the new exclusion rules (only showing the first {maxDisplayedFiles} files). " +
                "Please review the modifications made to exclusion rules");
        }

        return !excludedFilesInPr.Any() && !filesMatchingNewExclusionRules.Any();
    }

    private static List<string> GetExclusionPatterns(string json)
    {
        var exclusionPatterns = VmrMetadata.ParseSourceMappings(json)
            .SelectMany(mapping => GetVmrGlobFromSourceMapping(mapping))
            .Distinct()
            .ToList();

        LogInfo("Successfully parsed exclusion patterns...");
        LogInfo(string.Join(Environment.NewLine, exclusionPatterns));

        return exclusionPatterns;
    }

    private static List<string> GetVmrGlobFromSourceMapping(SourceMapping mapping)
    {
        return mapping.Exclude.Select(exclusion => "src/" + mapping.Name + "/" + NormalizePath(exclusion)).ToList();
    }

    private HashSet<string> FindMatchingFiles(List<string> globPatterns)
    {
        var matcher = new Matcher();

        foreach (var pattern in globPatterns)
        {
            matcher.AddInclude(pattern);
        }

        var directoryInfo = new DirectoryInfo(_repoRoot);
        var directoryWrapper = new DirectoryInfoWrapper(directoryInfo);
        var result = matcher.Execute(directoryWrapper);

        var res = result.Files
            .Select(file => file.Path)
            .ToHashSet();

        return res;
    }

    internal static string NormalizePath(string path)
    {
        return path.Replace('\\', '/');
    }
}
