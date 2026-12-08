// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace CreateBaselineUpdatePR;

public sealed record RepositoryFile(string FilePath, string Content);

public enum GitFileOperation
{
    Add,
    Edit,
    Delete,
}

public sealed class GitFile
{
    public GitFile(string filePath, string content, GitFileOperation operation = GitFileOperation.Add)
    {
        FilePath = filePath;
        Content = NormalizeContent(content);
        Operation = operation;
    }

    public string FilePath { get; }
    public string Content { get; }
    public GitFileOperation Operation { get; }

    public static string NormalizeContent(string content)
    {
        content = content.Replace(Environment.NewLine, "\n");
        return content.EndsWith('\n') ? content : content + "\n";
    }
}

public abstract class GitClient : IDisposable
{
    private readonly bool _ownsHttpClient;

    protected GitClient(string repoUri, HttpClient? httpClient = null)
    {
        RepoUri = repoUri;
        HttpClient = httpClient ?? new HttpClient();
        _ownsHttpClient = httpClient is null;
    }

    public string RepoUri { get; }

    protected HttpClient HttpClient { get; }

    public abstract Task<string?> GetLastCommitShaAsync(string branch);
    public abstract Task<IReadOnlyList<RepositoryFile>> GetFilesAtCommitAsync(string commit, string path);
    public abstract Task<int?> FindOpenPullRequestAsync(string headBranch, string targetBranch);
    public abstract Task<bool> DoesBranchExistAsync(string branch);
    public abstract Task CreateBranchAsync(string branch, string targetBranch);
    public abstract Task DeleteBranchAsync(string branch);
    public abstract Task CommitFilesAsync(IReadOnlyList<GitFile> files, string branch, string message);
    public abstract Task<int> CreatePullRequestAsync(string headBranch, string targetBranch, string title, string body);
    public abstract Task UpdatePullRequestAsync(int pullRequestId, string title, string body);
    public abstract string BuildPullRequestHtmlUrl(int pullRequestId);

    public static GitClient Create(string repoUri, string token)
    {
        ArgumentException.ThrowIfNullOrEmpty(repoUri);
        ArgumentException.ThrowIfNullOrEmpty(token);

        if (GitHubGitClient.Matches(repoUri))
        {
            return new GitHubGitClient(repoUri, token);
        }

        if (AzureDevOpsGitClient.Matches(repoUri))
        {
            return new AzureDevOpsGitClient(repoUri, token);
        }

        throw new ArgumentException($"Unsupported repository URL '{repoUri}'.", nameof(repoUri));
    }

    protected static string Escape(string value) => Uri.EscapeDataString(value);

    protected static string EscapePath(string path) =>
        string.Join("/", path.Split('/').Select(Escape));

    protected static string NormalizePath(string path)
    {
        path = path.Replace('\\', '/').Trim('/');
        return path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
    }

    protected static string RequiredString(JsonElement element, string property) =>
        element.GetProperty(property).GetString()
        ?? throw new InvalidOperationException($"The API response did not contain '{property}'.");

    protected async Task<HttpResponseMessage> SendAsync(
        HttpMethod method,
        string uri,
        object? body = null,
        bool allowNotFound = false)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        HttpResponseMessage response = await HttpClient.SendAsync(request);
        if (response.IsSuccessStatusCode || (allowNotFound && response.StatusCode == HttpStatusCode.NotFound))
        {
            return response;
        }

        string detail = await response.Content.ReadAsStringAsync();
        if (detail.Length > 2048)
        {
            detail = detail[..2048];
        }
        HttpStatusCode status = response.StatusCode;
        response.Dispose();
        throw new HttpRequestException($"{method} {uri} failed with {(int)status} ({status}): {detail}", null, status);
    }

    protected async Task<JsonDocument> SendJsonAsync(HttpMethod method, string uri, object? body = null)
    {
        using HttpResponseMessage response = await SendAsync(method, uri, body);
        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
    }

    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            HttpClient.Dispose();
        }
    }
}
