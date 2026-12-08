// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using CreateBaselineUpdatePR;
using Xunit;

namespace Microsoft.DotNet.VmrTools.Tests;

public class PRCreatorTests
{
    [Fact]
    public async Task CreatesPullRequestWithUpdatedBaseline()
    {
        using var updates = new TestGitRepository();
        updates.WriteFile("UpdatedAlpha.json", "new");
        using var client = new FakeGitClient(new() { ["baselines/Alpha.json"] = "old\n" });

        await new PRCreator(client, Pipelines.License).ExecuteAsync(updatesDirectory: updates.Path);

        Assert.True(client.CreatedPullRequest);
        Assert.Equal("new\n", client.GetFile(client.HeadBranch!, "baselines/Alpha.json"));
        Assert.Equal(GitFileOperation.Edit, Assert.Single(client.CommittedFiles).Operation);
        Assert.False(client.DeletedBranch);
    }

    [Fact]
    public async Task UpdatingExistingPullRequestRemovesStaleHeadFiles()
    {
        using var updates = new TestGitRepository();
        updates.WriteFile("UpdatedAlpha.json", "new");
        using var client = new FakeGitClient(new()
        {
            ["baselines/Alpha.json"] = "old\n",
            ["baselines/Beta.json"] = "target\n"
        })
        {
            ExistingHead = new()
            {
                ["baselines/Alpha.json"] = "stale\n",
                ["baselines/Stale.json"] = "stale\n"
            }
        };

        await new PRCreator(client, Pipelines.License).ExecuteAsync(updatesDirectory: updates.Path);

        Assert.True(client.UpdatedPullRequest);
        Assert.False(client.CreatedPullRequest);
        Assert.Equal("new\n", client.GetFile(client.HeadBranch!, "baselines/Alpha.json"));
        Assert.Equal("target\n", client.GetFile(client.HeadBranch!, "baselines/Beta.json"));
        Assert.Null(client.GetFile(client.HeadBranch!, "baselines/Stale.json"));
        Assert.Contains(client.CommittedFiles, f => f.FilePath == "baselines/Alpha.json" && f.Operation == GitFileOperation.Edit);
        Assert.Contains(client.CommittedFiles, f => f.FilePath == "baselines/Beta.json" && f.Operation == GitFileOperation.Add);
        Assert.Contains(client.CommittedFiles, f => f.FilePath == "baselines/Stale.json" && f.Operation == GitFileOperation.Delete);
    }

    [Fact]
    public async Task NoOpDoesNotCreateABranch()
    {
        using var updates = new TestGitRepository();
        updates.WriteFile("UpdatedAlpha.json", "");
        using var client = new FakeGitClient(new() { ["baselines/Alpha.json"] = "\n" });

        await new PRCreator(client, Pipelines.License).ExecuteAsync(updatesDirectory: updates.Path);

        Assert.False(client.CreatedBranch);
        Assert.Empty(client.CommittedFiles);
        Assert.False(client.CreatedPullRequest);
    }

    [Fact]
    public async Task LookupFailureDoesNotDeleteOrCreateBranches()
    {
        using var updates = new TestGitRepository();
        updates.WriteFile("UpdatedAlpha.json", "new");
        using var client = new FakeGitClient(new() { ["baselines/Alpha.json"] = "old\n" })
        {
            LookupError = new HttpRequestException("lookup failed")
        };

        await Assert.ThrowsAsync<HttpRequestException>(
            () => new PRCreator(client, Pipelines.License).ExecuteAsync(updatesDirectory: updates.Path));

        Assert.False(client.DeletedBranch);
        Assert.False(client.CreatedBranch);
        Assert.Empty(client.CommittedFiles);
    }

    [Fact]
    public async Task DeletesNewBranchWhenTargetAlreadyHasTheCommittedChange()
    {
        using var updates = new TestGitRepository();
        updates.WriteFile("UpdatedAlpha.json", "new");
        using var client = new FakeGitClient(new() { ["baselines/Alpha.json"] = "old\n" });
        client.AfterCommit = files => client.SetFile("main", "baselines/Alpha.json", Assert.Single(files).Content);

        await new PRCreator(client, Pipelines.License).ExecuteAsync(updatesDirectory: updates.Path);

        Assert.True(client.DeletedBranch);
        Assert.False(client.CreatedPullRequest);
    }

    private sealed class FakeGitClient(Dictionary<string, string> targetFiles) : GitClient("https://example.invalid/repo")
    {
        private readonly Dictionary<string, Dictionary<string, string>> _branches = new(StringComparer.Ordinal)
        {
            ["main"] = new(targetFiles, StringComparer.Ordinal)
        };

        public Dictionary<string, string>? ExistingHead { get; init; }
        public Exception? LookupError { get; init; }
        public Action<IReadOnlyList<GitFile>>? AfterCommit { get; set; }
        public string? HeadBranch { get; private set; }
        public bool CreatedBranch { get; private set; }
        public bool DeletedBranch { get; private set; }
        public bool CreatedPullRequest { get; private set; }
        public bool UpdatedPullRequest { get; private set; }
        public List<GitFile> CommittedFiles { get; } = [];

        public string? GetFile(string branch, string path) =>
            _branches[branch].TryGetValue(path, out string? content) ? content : null;

        public void SetFile(string branch, string path, string content) => _branches[branch][path] = content;

        public override Task<string?> GetLastCommitShaAsync(string branch) =>
            Task.FromResult<string?>(_branches.ContainsKey(branch) ? branch : null);

        public override Task<IReadOnlyList<RepositoryFile>> GetFilesAtCommitAsync(string commit, string path)
        {
            string prefix = path.TrimEnd('/') + "/";
            IReadOnlyList<RepositoryFile> files = _branches[commit]
                .Where(file => file.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(file => new RepositoryFile(file.Key, file.Value))
                .ToArray();
            return Task.FromResult(files);
        }

        public override Task<int?> FindOpenPullRequestAsync(string headBranch, string targetBranch)
        {
            HeadBranch = headBranch;
            if (LookupError is not null)
            {
                return Task.FromException<int?>(LookupError);
            }
            if (ExistingHead is null)
            {
                return Task.FromResult<int?>(null);
            }
            _branches[headBranch] = new(ExistingHead, StringComparer.Ordinal);
            return Task.FromResult<int?>(42);
        }

        public override Task<bool> DoesBranchExistAsync(string branch) => Task.FromResult(_branches.ContainsKey(branch));

        public override Task CreateBranchAsync(string branch, string targetBranch)
        {
            CreatedBranch = true;
            _branches.Add(branch, new Dictionary<string, string>(_branches[targetBranch], StringComparer.Ordinal));
            return Task.CompletedTask;
        }

        public override Task DeleteBranchAsync(string branch)
        {
            DeletedBranch = true;
            Assert.True(_branches.Remove(branch));
            return Task.CompletedTask;
        }

        public override Task CommitFilesAsync(IReadOnlyList<GitFile> files, string branch, string message)
        {
            CommittedFiles.AddRange(files);
            foreach (GitFile file in files)
            {
                if (file.Operation == GitFileOperation.Delete)
                {
                    _branches[branch].Remove(file.FilePath);
                }
                else
                {
                    _branches[branch][file.FilePath] = file.Content;
                }
            }
            AfterCommit?.Invoke(files);
            return Task.CompletedTask;
        }

        public override Task<int> CreatePullRequestAsync(string headBranch, string targetBranch, string title, string body)
        {
            CreatedPullRequest = true;
            return Task.FromResult(43);
        }

        public override Task UpdatePullRequestAsync(int pullRequestId, string title, string body)
        {
            UpdatedPullRequest = true;
            return Task.CompletedTask;
        }

        public override string BuildPullRequestHtmlUrl(int pullRequestId) => $"https://example.invalid/pull/{pullRequestId}";
    }
}

internal static class PRCreatorTestExtensions
{
    public static Task ExecuteAsync(this PRCreator creator, string updatesDirectory) =>
        creator.ExecuteAsync("baselines", updatesDirectory, 123, "Update baselines", "main");
}
