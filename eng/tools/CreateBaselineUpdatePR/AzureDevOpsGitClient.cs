// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace CreateBaselineUpdatePR;

public sealed class AzureDevOpsGitClient : GitClient
{
    private const string EmptyObjectId = "0000000000000000000000000000000000000000";
    private readonly string _account;
    private readonly string _project;
    private readonly string _repo;
    private readonly string _apiRoot;

    public AzureDevOpsGitClient(string repoUri, string token, HttpClient? httpClient = null)
        : base(repoUri, httpClient)
    {
        if (!Matches(repoUri))
        {
            throw new ArgumentException($"Invalid Azure DevOps repository URL '{repoUri}'.", nameof(repoUri));
        }

        var uri = new Uri(repoUri);
        string[] segments = uri.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase)
            && segments.Length == 4 && segments[2] == "_git")
        {
            (_account, _project, _repo) = (segments[0], segments[1], segments[3]);
        }
        else if (uri.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase)
            && segments.Length == 3 && segments[1] == "_git")
        {
            (_account, _project, _repo) = (uri.Host[..^".visualstudio.com".Length], segments[0], segments[2]);
        }
        else
        {
            throw new ArgumentException($"Invalid Azure DevOps repository URL '{repoUri}'.", nameof(repoUri));
        }
        if (string.IsNullOrEmpty(_account) || string.IsNullOrEmpty(_project) || string.IsNullOrEmpty(_repo))
        {
            throw new ArgumentException($"Invalid Azure DevOps repository URL '{repoUri}'.", nameof(repoUri));
        }

        _apiRoot = $"https://dev.azure.com/{Escape(_account)}/{Escape(_project)}/_apis/git/repositories/{Escape(_repo)}";
        string[] tokenParts = token.Split('.');
        bool isJwt = tokenParts.Length == 3 && tokenParts.All(part =>
            part.Length > 0 && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
        HttpClient.DefaultRequestHeaders.Authorization = isJwt
            ? new AuthenticationHeaderValue("Bearer", token)
            : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($":{token}")));
        HttpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public static bool Matches(string repoUri) =>
        Uri.TryCreate(repoUri, UriKind.Absolute, out Uri? uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase));

    public override async Task<string?> GetLastCommitShaAsync(string branch)
    {
        string fullName = $"refs/heads/{branch}";
        string? continuationToken = null;
        do
        {
            string uri = $"{_apiRoot}/refs?filter={Escape($"heads/{branch}")}&$top=1000&api-version=7.1";
            if (continuationToken is not null)
            {
                uri += $"&continuationToken={Escape(continuationToken)}";
            }

            using HttpResponseMessage response = await SendAsync(HttpMethod.Get, uri);
            using JsonDocument document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
            foreach (JsonElement reference in document.RootElement.GetProperty("value").EnumerateArray())
            {
                if (RequiredString(reference, "name") == fullName)
                {
                    return RequiredString(reference, "objectId");
                }
            }
            continuationToken = response.Headers.TryGetValues("x-ms-continuationtoken", out IEnumerable<string>? values)
                ? values.FirstOrDefault()
                : null;
        } while (!string.IsNullOrEmpty(continuationToken));

        return null;
    }

    public override async Task<IReadOnlyList<RepositoryFile>> GetFilesAtCommitAsync(string commit, string path)
    {
        path = NormalizePath(path);
        string version = $"versionDescriptor.version={Escape(commit)}&versionDescriptor.versionType=commit";
        string uri = $"{_apiRoot}/items?scopePath={Escape("/" + path)}&recursionLevel=Full&{version}&api-version=7.1";
        using HttpResponseMessage response = await SendAsync(HttpMethod.Get, uri, allowNotFound: true);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return [];
        }

        using JsonDocument document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        string[] files = document.RootElement.GetProperty("value").EnumerateArray()
            .Where(item => RequiredString(item, "gitObjectType") == "blob")
            .Select(item => RequiredString(item, "path"))
            .ToArray();

        return await Task.WhenAll(files.Select(async file =>
        {
            string fileUri = $"{_apiRoot}/items?path={Escape(file)}&{version}&includeContent=true&$format=json&api-version=7.1";
            using JsonDocument item = await SendJsonAsync(HttpMethod.Get, fileUri);
            string content = RequiredString(item.RootElement, "content");
            return new RepositoryFile(file.TrimStart('/'), GitFile.NormalizeContent(content));
        }));
    }

    public override async Task<int?> FindOpenPullRequestAsync(string headBranch, string targetBranch)
    {
        for (int skip = 0; ; skip += 100)
        {
            string uri = $"{_apiRoot}/pullrequests?searchCriteria.status=active" +
                $"&searchCriteria.sourceRefName={Escape($"refs/heads/{headBranch}")}" +
                $"&searchCriteria.targetRefName={Escape($"refs/heads/{targetBranch}")}" +
                $"&$top=100&$skip={skip}&api-version=7.1";
            using JsonDocument document = await SendJsonAsync(HttpMethod.Get, uri);
            JsonElement.ArrayEnumerator pullRequests = document.RootElement.GetProperty("value").EnumerateArray();
            int count = 0;
            foreach (JsonElement pullRequest in pullRequests)
            {
                count++;
                if (RequiredString(pullRequest, "sourceRefName") == $"refs/heads/{headBranch}"
                    && RequiredString(pullRequest, "targetRefName") == $"refs/heads/{targetBranch}")
                {
                    return pullRequest.GetProperty("pullRequestId").GetInt32();
                }
            }
            if (count < 100)
            {
                return null;
            }
        }
    }

    public override async Task<bool> DoesBranchExistAsync(string branch) =>
        await GetLastCommitShaAsync(branch) is not null;

    public override async Task CreateBranchAsync(string branch, string targetBranch)
    {
        string sha = await GetLastCommitShaAsync(targetBranch)
            ?? throw new InvalidOperationException($"Could not resolve target branch '{targetBranch}' in {RepoUri}.");
        await UpdateRefAsync(branch, EmptyObjectId, sha);
    }

    public override async Task DeleteBranchAsync(string branch)
    {
        string sha = await GetLastCommitShaAsync(branch)
            ?? throw new InvalidOperationException($"Could not resolve branch '{branch}' in {RepoUri}.");
        await UpdateRefAsync(branch, sha, EmptyObjectId);
    }

    private async Task UpdateRefAsync(string branch, string oldSha, string newSha)
    {
        using JsonDocument document = await SendJsonAsync(HttpMethod.Post, $"{_apiRoot}/refs?api-version=7.1",
            new[] { new { name = $"refs/heads/{branch}", oldObjectId = oldSha, newObjectId = newSha } });
        JsonElement result = document.RootElement.GetProperty("value").EnumerateArray().Single();
        string status = RequiredString(result, "updateStatus");
        if (!result.GetProperty("success").GetBoolean() || status != "succeeded")
        {
            throw new InvalidOperationException($"Updating branch '{branch}' failed: {status}.");
        }
    }

    public override async Task CommitFilesAsync(IReadOnlyList<GitFile> files, string branch, string message)
    {
        string parentSha = await GetLastCommitShaAsync(branch)
            ?? throw new InvalidOperationException($"Could not resolve branch '{branch}' in {RepoUri}.");
        object[] changes = await Task.WhenAll(files.Select(async file =>
        {
            string changeType;
            if (file.Operation == GitFileOperation.Delete)
            {
                changeType = "delete";
            }
            else if (file.Operation is GitFileOperation.Add or GitFileOperation.Edit)
            {
                string uri = $"{_apiRoot}/items?path={Escape("/" + file.FilePath)}" +
                    $"&versionDescriptor.version={Escape(parentSha)}&versionDescriptor.versionType=commit&$format=json&api-version=7.1";
                using HttpResponseMessage response = await SendAsync(HttpMethod.Get, uri, allowNotFound: true);
                changeType = response.StatusCode == HttpStatusCode.NotFound ? "add" : "edit";
            }
            else
            {
                throw new ArgumentOutOfRangeException(nameof(file.Operation), file.Operation, "Unsupported file operation.");
            }

            return file.Operation == GitFileOperation.Delete
                ? (object)new { changeType, item = new { path = "/" + file.FilePath } }
                : new
                {
                    changeType,
                    item = new { path = "/" + file.FilePath },
                    newContent = new { content = file.Content, contentType = "rawtext" }
                };
        }));

        using JsonDocument _ = await SendJsonAsync(HttpMethod.Post, $"{_apiRoot}/pushes?api-version=7.1", new
        {
            refUpdates = new[] { new { name = $"refs/heads/{branch}", oldObjectId = parentSha } },
            commits = new[] { new { comment = message, changes } }
        });
    }

    public override async Task<int> CreatePullRequestAsync(string headBranch, string targetBranch, string title, string body)
    {
        using JsonDocument document = await SendJsonAsync(HttpMethod.Post, $"{_apiRoot}/pullrequests?api-version=7.1",
            new { sourceRefName = $"refs/heads/{headBranch}", targetRefName = $"refs/heads/{targetBranch}", title, description = body });
        return document.RootElement.GetProperty("pullRequestId").GetInt32();
    }

    public override async Task UpdatePullRequestAsync(int pullRequestId, string title, string body)
    {
        using JsonDocument _ = await SendJsonAsync(HttpMethod.Patch,
            $"{_apiRoot}/pullrequests/{pullRequestId}?api-version=7.1", new { title, description = body });
    }

    public override string BuildPullRequestHtmlUrl(int pullRequestId) =>
        $"https://dev.azure.com/{Escape(_account)}/{Escape(_project)}/_git/{Escape(_repo)}/pullrequest/{pullRequestId}";
}
