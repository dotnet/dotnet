// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using Microsoft.DotNet.Vmr;

namespace ChangeValidation;

internal static class Validation
{
    internal static void LogInfo(string message) => Console.WriteLine(message);
    internal static void LogWarning(string message) => Console.WriteLine($"##vso[task.logissue type=warning] {message}");
    internal static void LogError(string message) => Console.WriteLine($"##vso[task.logissue type=error] {message}");

    internal static async Task<int> Main(string[] args)
    {
        var repoRoot = VmrGit.FindRoot(AppContext.BaseDirectory);
        LogInfo($"Repository root: {repoRoot}");

        List<IValidationStep> validationSteps = CreateValidationSteps(repoRoot);
        PrInfo prInfo = await SetupPrInfo(repoRoot);

        return await RunValidationSteps(validationSteps, prInfo) ? 0 : 1;
    }

    private static async Task<bool> RunValidationSteps(List<IValidationStep> validationSteps, PrInfo prInfo)
    {
        int stepCounter = 0;
        int failedSteps = 0;

        foreach (var validationStep in validationSteps)
        {
            stepCounter++;
            Console.WriteLine();
            Console.WriteLine();
            Console.WriteLine($"{stepCounter}. Starting {validationStep.DisplayName}");
            bool validationSuccess = false;
            try
            {
                validationSuccess = await validationStep.Validate(prInfo);
            }
            catch (Exception ex)
            {
                LogError($"{validationStep.DisplayName} was interrupted with an unexpected error.");
                Console.WriteLine(ex);
            }
            if (validationSuccess)
            {
                LogInfo($"{validationStep.DisplayName} succeeded.");
            }
            else
            {
                failedSteps++;
                Console.WriteLine($"{validationStep.DisplayName} failed.");
            }
        }
        if (failedSteps > 0)
        {
            Console.WriteLine();
            Console.WriteLine();
            LogError($"{failedSteps} out of {validationSteps.Count} validation steps have failed.");
            return false;
        }
        else
        {
            LogInfo("All validation steps succeeded!");
            return true;
        }
    }

    private static async Task<PrInfo> SetupPrInfo(string repoPath)
    {
        string? rawTargetBranch = Environment.GetEnvironmentVariable("SYSTEM_PULLREQUEST_TARGETBRANCH");
        string? rawSourceBranch = Environment.GetEnvironmentVariable("SYSTEM_PULLREQUEST_SOURCEBRANCH");

        LogInfo($"Raw environment variables:");
        LogInfo($"  SYSTEM_PULLREQUEST_TARGETBRANCH: {rawTargetBranch}");
        LogInfo($"  SYSTEM_PULLREQUEST_SOURCEBRANCH: {rawSourceBranch}");

        if (string.IsNullOrEmpty(rawTargetBranch))
        {
            throw new ArgumentException("Cannot determine PR target branch.");
        }

        // AzDO may provide the branch as "refs/heads/..." or just the branch name — normalize to "origin/<branch>"
        string targetBranch = rawTargetBranch.StartsWith("refs/heads/")
            ? $"origin/{rawTargetBranch["refs/heads/".Length..]}"
            : $"origin/{rawTargetBranch}";

        LogInfo($"Resolved target branch ref: {targetBranch}");

        // HEAD is the PR ref checked out by the pipeline (source or merge commit).
        // Compute the merge-base between HEAD and the target branch to get only PR changes.
        string mergeBaseCommit = (await VmrGit.RunAsync(repoPath, ["merge-base", "HEAD", targetBranch])).Trim();
        LogInfo($"Merge base commit: {mergeBaseCommit}");

        LogInfo($"Computing diff between {mergeBaseCommit} and HEAD...");
        var diffOutput = await VmrGit.RunAsync(repoPath, ["diff", "--name-only", "-z", mergeBaseCommit, "HEAD"]);

        var changedFiles = diffOutput
            .Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Replace('\\', '/'))
            .ToImmutableList();

        LogInfo($"Found modifications to {changedFiles.Count} file(s) in PR head branch");

        return new PrInfo(targetBranch, changedFiles, mergeBaseCommit);
    }

    private static List<IValidationStep> CreateValidationSteps(string repoRoot)
    {
        return [
            new ToolingFilesValidation(),
            new SubmoduleValidation(repoRoot),
            new ExclusionFileValidation(repoRoot)
            ];
    }
}
