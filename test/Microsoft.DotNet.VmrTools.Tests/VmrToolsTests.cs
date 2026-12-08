// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Immutable;
using ChangeValidation;
using CloakedFileScan;
using Microsoft.DotNet.Vmr;
using Xunit;

namespace Microsoft.DotNet.VmrTools.Tests;

[CollectionDefinition(nameof(VmrToolsTestCollection), DisableParallelization = true)]
public class VmrToolsTestCollection { }

[Collection(nameof(VmrToolsTestCollection))]
public class VmrToolsTests
{
    [Fact]
    public void SourceMappingsApplyDefaultsAndIgnoreDefaults()
    {
        const string json = """
            {
              // Defaults apply unless the mapping opts out.
              "defaults": { "exclude": ["default/**"] },
              "mappings": [
                { "name": "first", "defaultRemote": "https://example.invalid/first", "exclude": ["local/**"] },
                { "name": "second", "defaultRemote": "https://example.invalid/second", "ignoreDefaults": true },
              ]
            }
            """;

        IReadOnlyList<SourceMapping> mappings = VmrMetadata.ParseSourceMappings(json);
        Assert.Equal(["default/**", "local/**"], mappings[0].Exclude);
        Assert.Empty(mappings[1].Exclude);
        Assert.Throws<InvalidOperationException>(() => VmrMetadata.ParseSourceMappings(
            """{"mappings":[{"name":"missing-remote"}]}"""));
    }

    [Fact]
    public async Task CloakedScanHonorsPreserveAttributesAndIgnoresUntrackedFiles()
    {
        using var repo = new TestGitRepository();
        await repo.InitializeAsync();
        repo.WriteFile("src/source-mappings.json", """
            {
              "mappings": [
                { "name": "example", "defaultRemote": "https://example.invalid/repo", "exclude": ["*.secret"] }
              ]
            }
            """);
        repo.WriteFile("src/example/.gitattributes", "preserved.secret vmr-preserve\n");
        repo.WriteFile("src/example/normal.secret", "tracked\n");
        repo.WriteFile("src/example/a space.secret", "tracked\n");
        repo.WriteFile("src/example/preserved.secret", "tracked\n");
        repo.WriteFile("src/example/normal.txt", "tracked\n");
        await repo.CommitAsync();
        repo.WriteFile("src/example/untracked.secret", "not tracked\n");

        IReadOnlyList<string> files = await CloakedFileScanner.ScanAsync(repo.Path, TestContext.Current.CancellationToken);

        Assert.Equal(["src/example/a space.secret", "src/example/normal.secret"], files);
    }

    [Fact]
    public async Task SubmoduleValidationRequiresMatchingManifestChanges()
    {
        using var repo = new TestGitRepository();
        await repo.InitializeAsync();
        const string manifest = """
            {"submodules":[{"path":"example/dependency","remoteUri":"https://example.invalid/repo","commitSha":"old"}]}
            """;
        repo.WriteFile("src/source-manifest.json", manifest);
        repo.WriteFile("src/example/dependency/file.txt", "old");
        string mergeBase = await repo.CommitAsync();

        repo.WriteFile("src/example/dependency/file.txt", "updated");
        await repo.CommitAsync();
        var validator = new SubmoduleValidation(repo.Path);
        var changedFiles = ImmutableList.Create("src/example/dependency/file.txt");
        var (valid, output) = await RunValidationAsync(validator, new PrInfo(mergeBase, changedFiles, mergeBase));
        Assert.False(valid);
        Assert.Contains("was not updated", output);

        repo.WriteFile("src/source-manifest.json", manifest.Replace("\"old\"", "\"new\""));
        await repo.CommitAsync();
        changedFiles = changedFiles.Add("src/source-manifest.json");
        (valid, _) = await RunValidationAsync(validator, new PrInfo(mergeBase, changedFiles, mergeBase));
        Assert.True(valid);

        repo.WriteFile("src/source-manifest.json", """{"submodules":[]}""");
        await repo.CommitAsync();
        (valid, output) = await RunValidationAsync(validator, new PrInfo(mergeBase, changedFiles, mergeBase));
        Assert.False(valid);
        Assert.Contains("removes the submodule", output);
    }

    [Fact]
    public async Task ExclusionValidationReadsTargetWithoutChangingCheckout()
    {
        using var repo = new TestGitRepository();
        await repo.InitializeAsync();
        const string originalMappings = """
            {"mappings":[{"name":"example","defaultRemote":"https://example.invalid/repo"}]}
            """;
        repo.WriteFile("src/source-mappings.json", originalMappings);
        repo.WriteFile("src/example/file.txt", "tracked");
        string target = await repo.CommitAsync();

        repo.WriteFile("src/source-mappings.json", """
            {"mappings":[{"name":"example","defaultRemote":"https://example.invalid/repo","exclude":["*.txt"]}]}
            """);
        string statusBefore = await repo.GitAsync("status", "--porcelain");
        var validator = new ExclusionFileValidation(repo.Path);
        var prInfo = new PrInfo(target, ImmutableList.Create("src/source-mappings.json"), target);

        var (valid, output) = await RunValidationAsync(validator, prInfo);
        Assert.False(valid);
        Assert.Contains("new exclusion rules", output);
        Assert.Equal(statusBefore, await repo.GitAsync("status", "--porcelain"));
        Assert.Equal(target, (await repo.GitAsync("rev-parse", "HEAD")).Trim());
    }

    private static async Task<(bool Valid, string Output)> RunValidationAsync(IValidationStep validator, PrInfo prInfo)
    {
        TextWriter original = Console.Out;
        using var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            bool valid = await validator.Validate(prInfo);
            return (valid, output.ToString());
        }
        finally
        {
            Console.SetOut(original);
        }
    }
}
