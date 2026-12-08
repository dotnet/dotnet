// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Text;
using System.Text.Json;
using CreateBaselineUpdatePR;
using Xunit;

namespace Microsoft.DotNet.VmrTools.Tests;

public class GitClientTests
{
    [Fact]
    public async Task GitHubReadsTruncatedTreesWithoutLosingFiles()
    {
        var handler = new RecordingHttpHandler(request => request.Uri.AbsolutePath switch
        {
            "/repos/owner/repo/git/commits/commit" => RecordingHttpHandler.Json("""{"tree":{"sha":"root"}}"""),
            "/repos/owner/repo/git/trees/root" => RecordingHttpHandler.Json(
                """{"truncated":false,"tree":[{"path":"baselines","sha":"baselines","type":"tree"}]}"""),
            "/repos/owner/repo/git/trees/baselines" when request.Uri.Query.Contains("recursive=1") =>
                RecordingHttpHandler.Json("""{"truncated":true,"tree":[]}"""),
            "/repos/owner/repo/git/trees/baselines" => RecordingHttpHandler.Json(
                """{"truncated":false,"tree":[{"path":"one.json","sha":"one","type":"blob"},{"path":"nested","sha":"nested","type":"tree"}]}"""),
            "/repos/owner/repo/git/trees/nested" => RecordingHttpHandler.Json(
                """{"truncated":false,"tree":[{"path":"two.json","sha":"two","type":"blob"}]}"""),
            "/repos/owner/repo/git/blobs/one" => RecordingHttpHandler.Json("""{"encoding":"base64","content":"b25l"}"""),
            "/repos/owner/repo/git/blobs/two" => RecordingHttpHandler.Json("""{"encoding":"base64","content":"dHdvCg=="}"""),
            _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {request.Uri}")
        });
        using var httpClient = new HttpClient(handler);
        using var client = new GitHubGitClient("https://github.com/owner/repo", "test-token", httpClient);

        IReadOnlyList<RepositoryFile> files = await client.GetFilesAtCommitAsync("commit", "baselines");

        Assert.Contains(new RepositoryFile("baselines/one.json", "one"), files);
        Assert.Contains(new RepositoryFile("baselines/nested/two.json", "two\n"), files);
        Assert.All(handler.Requests, request => Assert.Equal("Bearer", request.AuthenticationScheme));
    }

    [Fact]
    public async Task GitHubCommitsAdditionsAndDeletionsWithAFastForwardUpdate()
    {
        var handler = new RecordingHttpHandler(request => (request.Method.Method, request.Uri.AbsolutePath) switch
        {
            ("GET", "/repos/owner/repo/git/ref/heads/update") =>
                RecordingHttpHandler.Json("""{"object":{"sha":"parent"}}"""),
            ("GET", "/repos/owner/repo/git/commits/parent") =>
                RecordingHttpHandler.Json("""{"tree":{"sha":"base-tree"}}"""),
            ("POST", "/repos/owner/repo/git/trees") => RecordingHttpHandler.Json("""{"sha":"new-tree"}"""),
            ("POST", "/repos/owner/repo/git/commits") => RecordingHttpHandler.Json("""{"sha":"new-commit"}"""),
            ("PATCH", "/repos/owner/repo/git/refs/heads/update") => RecordingHttpHandler.Json("{}"),
            _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {request.Uri}")
        });
        using var httpClient = new HttpClient(handler);
        using var client = new GitHubGitClient("https://github.com/owner/repo", "test-token", httpClient);

        await client.CommitFilesAsync(
            [new GitFile("baselines/new.txt", "content"), new GitFile("baselines/old.txt", "", GitFileOperation.Delete)],
            "update", "Update baselines");

        using JsonDocument tree = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/git/trees")).Body!);
        Assert.Equal("base-tree", tree.RootElement.GetProperty("base_tree").GetString());
        JsonElement[] changes = tree.RootElement.GetProperty("tree").EnumerateArray().ToArray();
        Assert.Equal("content\n", changes[0].GetProperty("content").GetString());
        Assert.Equal(JsonValueKind.Null, changes[1].GetProperty("sha").ValueKind);

        using JsonDocument commit = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/git/commits")).Body!);
        Assert.Equal("parent", commit.RootElement.GetProperty("parents")[0].GetString());
        using JsonDocument update = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Patch).Body!);
        Assert.Equal("new-commit", update.RootElement.GetProperty("sha").GetString());
        Assert.False(update.RootElement.GetProperty("force").GetBoolean());
    }

    [Fact]
    public async Task GitHubPullRequestLookupFailuresAreNotTreatedAsMissing()
    {
        var handler = new RecordingHttpHandler(_ => RecordingHttpHandler.Json(
            """{"message":"rate limited"}""", HttpStatusCode.Forbidden));
        using var httpClient = new HttpClient(handler);
        using var client = new GitHubGitClient("https://github.com/owner/repo", "test-token", httpClient);

        HttpRequestException error = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.FindOpenPullRequestAsync("head", "main"));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    [Fact]
    public async Task GitHubFindsAndUpdatesPullRequestsByBothBranches()
    {
        var handler = new RecordingHttpHandler(request => request.Method.Method switch
        {
            "GET" => RecordingHttpHandler.Json("""[{"number":42,"base":{"ref":"main"}}]"""),
            "POST" => RecordingHttpHandler.Json("""{"number":43}"""),
            "PATCH" => RecordingHttpHandler.Json("{}"),
            _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {request.Uri}")
        });
        using var httpClient = new HttpClient(handler);
        using var client = new GitHubGitClient("https://github.com/owner/repo", "test-token", httpClient);

        Assert.Equal(42, await client.FindOpenPullRequestAsync("update", "main"));
        Assert.Equal(43, await client.CreatePullRequestAsync("update", "main", "Title", "Body"));
        await client.UpdatePullRequestAsync(42, "Updated title", "Updated body");

        string query = Uri.UnescapeDataString(handler.Requests.Single(r => r.Method == HttpMethod.Get).Uri.Query);
        Assert.Contains("head=owner:update", query);
        Assert.Contains("base=main", query);
        using JsonDocument create = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post).Body!);
        Assert.Equal("update", create.RootElement.GetProperty("head").GetString());
        Assert.Equal("main", create.RootElement.GetProperty("base").GetString());
        using JsonDocument update = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Patch).Body!);
        Assert.Equal("Updated title", update.RootElement.GetProperty("title").GetString());
        Assert.Equal("Updated body", update.RootElement.GetProperty("body").GetString());
    }

    [Theory]
    [InlineData("test-pat", "Basic")]
    [InlineData("header.payload.signature", "Bearer")]
    public async Task AzureDevOpsSupportsPatAndEntraTokens(string token, string scheme)
    {
        var handler = new RecordingHttpHandler(_ => RecordingHttpHandler.Json("""{"value":[]}"""));
        using var httpClient = new HttpClient(handler);
        using var client = new AzureDevOpsGitClient("https://dev.azure.com/org/project/_git/repo", token, httpClient);

        Assert.Null(await client.GetLastCommitShaAsync("main"));

        RecordedRequest request = Assert.Single(handler.Requests);
        Assert.Equal(scheme, request.AuthenticationScheme);
        Assert.Equal(scheme == "Basic" ? Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + token)) : token,
            request.AuthenticationParameter);
    }

    [Fact]
    public async Task AzureDevOpsFindsTheExactBranchAcrossPages()
    {
        var handler = new RecordingHttpHandler(request =>
        {
            if (!request.Uri.Query.Contains("continuationToken", StringComparison.Ordinal))
            {
                HttpResponseMessage first = RecordingHttpHandler.Json(
                    """{"value":[{"name":"refs/heads/main-extra","objectId":"other"}]}""");
                first.Headers.Add("x-ms-continuationtoken", "next+page");
                return first;
            }
            return RecordingHttpHandler.Json("""{"value":[{"name":"refs/heads/main","objectId":"sha"}]}""");
        });
        using var httpClient = new HttpClient(handler);
        using var client = new AzureDevOpsGitClient("https://dev.azure.com/org/project/_git/repo", "test-pat", httpClient);

        Assert.Equal("sha", await client.GetLastCommitShaAsync("main"));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task AzureDevOpsReportsRejectedRefUpdates()
    {
        var handler = new RecordingHttpHandler(request => request.Method == HttpMethod.Get
            ? RecordingHttpHandler.Json("""{"value":[{"name":"refs/heads/main","objectId":"base-sha"}]}""")
            : RecordingHttpHandler.Json("""{"value":[{"success":false,"updateStatus":"staleOldObjectId"}]}"""));
        using var httpClient = new HttpClient(handler);
        using var client = new AzureDevOpsGitClient("https://dev.azure.com/org/project/_git/repo", "test-pat", httpClient);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.CreateBranchAsync("update", "main"));
        Assert.Contains("staleOldObjectId", error.Message);

        using JsonDocument body = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post).Body!);
        Assert.Equal("refs/heads/update", body.RootElement[0].GetProperty("name").GetString());
        Assert.Equal("base-sha", body.RootElement[0].GetProperty("newObjectId").GetString());
    }

    [Fact]
    public async Task AzureDevOpsReadsFilesAtTheRequestedCommit()
    {
        var handler = new RecordingHttpHandler(request => request.Uri.Query.Contains("scopePath", StringComparison.Ordinal)
            ? RecordingHttpHandler.Json(
                """{"value":[{"path":"/baselines","gitObjectType":"tree"},{"path":"/baselines/file.json","gitObjectType":"blob"}]}""")
            : RecordingHttpHandler.Json("""{"content":"baseline"}"""));
        using var httpClient = new HttpClient(handler);
        using var client = new AzureDevOpsGitClient("https://org.visualstudio.com/project/_git/repo", "test-pat", httpClient);

        IReadOnlyList<RepositoryFile> files = await client.GetFilesAtCommitAsync("commit", "baselines");

        Assert.Equal(new RepositoryFile("baselines/file.json", "baseline\n"), Assert.Single(files));
        Assert.All(handler.Requests, request => Assert.Contains("versionDescriptor.version=commit", request.Uri.Query));
        Assert.Equal("https://dev.azure.com/org/project/_git/repo/pullrequest/12", client.BuildPullRequestHtmlUrl(12));
    }

    [Fact]
    public async Task AzureDevOpsPushesAddEditAndDeleteChanges()
    {
        var handler = new RecordingHttpHandler(request =>
        {
            if (request.Uri.AbsolutePath.EndsWith("/refs"))
            {
                return RecordingHttpHandler.Json("""{"value":[{"name":"refs/heads/update","objectId":"parent"}]}""");
            }
            if (request.Uri.AbsolutePath.EndsWith("/items"))
            {
                return request.Uri.Query.Contains("new.txt", StringComparison.Ordinal)
                    ? RecordingHttpHandler.Json("{}", HttpStatusCode.NotFound)
                    : RecordingHttpHandler.Json("{}");
            }
            return RecordingHttpHandler.Json("{}");
        });
        using var httpClient = new HttpClient(handler);
        using var client = new AzureDevOpsGitClient("https://dev.azure.com/org/project/_git/repo", "test-pat", httpClient);

        await client.CommitFilesAsync(
            [
                new GitFile("new.txt", "new", GitFileOperation.Edit),
                new GitFile("existing.txt", "edited", GitFileOperation.Add),
                new GitFile("old.txt", "", GitFileOperation.Delete)
            ],
            "update", "Update baselines");

        using JsonDocument push = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post).Body!);
        Assert.Equal("parent", push.RootElement.GetProperty("refUpdates")[0].GetProperty("oldObjectId").GetString());
        JsonElement[] changes = push.RootElement.GetProperty("commits")[0].GetProperty("changes").EnumerateArray().ToArray();
        Assert.Equal(["add", "edit", "delete"], changes.Select(c => c.GetProperty("changeType").GetString()!).ToArray());
        Assert.Equal("edited\n", changes[1].GetProperty("newContent").GetProperty("content").GetString());
        Assert.False(changes[2].TryGetProperty("newContent", out _));
        Assert.All(handler.Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/items")),
            request => Assert.Contains("versionDescriptor.version=parent", request.Uri.Query));
    }

    [Fact]
    public async Task AzureDevOpsFindsAndUpdatesPullRequestsByBothBranches()
    {
        var handler = new RecordingHttpHandler(request => request.Method.Method switch
        {
            "GET" => RecordingHttpHandler.Json(
                """{"value":[{"pullRequestId":42,"sourceRefName":"refs/heads/update","targetRefName":"refs/heads/main"}]}"""),
            "POST" => RecordingHttpHandler.Json("""{"pullRequestId":43}"""),
            "PATCH" => RecordingHttpHandler.Json("{}"),
            _ => throw new InvalidOperationException($"Unexpected request: {request.Method} {request.Uri}")
        });
        using var httpClient = new HttpClient(handler);
        using var client = new AzureDevOpsGitClient("https://dev.azure.com/org/project/_git/repo", "test-pat", httpClient);

        Assert.Equal(42, await client.FindOpenPullRequestAsync("update", "main"));
        Assert.Equal(43, await client.CreatePullRequestAsync("update", "main", "Title", "Body"));
        await client.UpdatePullRequestAsync(42, "Updated title", "Updated body");

        using JsonDocument create = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Post).Body!);
        Assert.Equal("refs/heads/update", create.RootElement.GetProperty("sourceRefName").GetString());
        Assert.Equal("refs/heads/main", create.RootElement.GetProperty("targetRefName").GetString());
        using JsonDocument update = JsonDocument.Parse(handler.Requests.Single(r => r.Method == HttpMethod.Patch).Body!);
        Assert.Equal("Updated title", update.RootElement.GetProperty("title").GetString());
        Assert.Equal("Updated body", update.RootElement.GetProperty("description").GetString());
    }
}
