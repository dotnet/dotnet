// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace CreateBaselineUpdatePR;

public sealed class GitHubGitClient : GitClient
{
    private readonly string _owner;
    private readonly string _repo;
    private readonly string _apiRoot;

    public GitHubGitClient(string repoUri, string token, HttpClient? httpClient = null)
        : base(repoUri, httpClient)
    {
        if (!Matches(repoUri))
        {
            throw new ArgumentException($"Invalid GitHub repository URL '{repoUri}'.", nameof(repoUri));
        }

        string[] segments = new Uri(repoUri).AbsolutePath.Trim('/').Split('/');
        if (segments.Length != 2 || segments.Any(string.IsNullOrEmpty))
        {
            throw new ArgumentException($"Invalid GitHub repository URL '{repoUri}'.", nameof(repoUri));
        }

        _owner = Uri.UnescapeDataString(segments[0]);
        _repo = Uri.UnescapeDataString(segments[1]);
        if (_repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            _repo = _repo[..^4];
        }
        _apiRoot = $"https://api.github.com/repos/{Escape(_owner)}/{Escape(_repo)}";

        HttpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("dotnet-baseline-updater");
        HttpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        HttpClient.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    public static bool Matches(string repoUri) =>
        Uri.TryCreate(repoUri, UriKind.Absolute, out Uri? uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase);

    public override async Task<string?> GetLastCommitShaAsync(string branch)
    {
        using HttpResponseMessage response = await SendAsync(
            HttpMethod.Get, $"{_apiRoot}/git/ref/heads/{EscapePath(branch)}", allowNotFound: true);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        using JsonDocument document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync());
        return RequiredString(document.RootElement.GetProperty("object"), "sha");
    }

    public override async Task<IReadOnlyList<RepositoryFile>> GetFilesAtCommitAsync(string commit, string path)
    {
        path = NormalizePath(path);
        using JsonDocument commitDocument = await SendJsonAsync(HttpMethod.Get, $"{_apiRoot}/git/commits/{Escape(commit)}");
        string treeSha = RequiredString(commitDocument.RootElement.GetProperty("tree"), "sha");

        foreach (string segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var entries = await GetTreeEntriesAsync(treeSha, recursive: false);
            TreeEntry? entry = entries.Entries.FirstOrDefault(e => e.Path == segment && e.Type == "tree");
            if (entry is null)
            {
                return [];
            }
            treeSha = entry.Sha;
        }

        List<TreeEntry> files = await GetFilesInTreeAsync(treeSha, "");
        return await Task.WhenAll(files.Select(async file =>
        {
            using JsonDocument blob = await SendJsonAsync(HttpMethod.Get, $"{_apiRoot}/git/blobs/{Escape(file.Sha)}");
            if (RequiredString(blob.RootElement, "encoding") != "base64")
            {
                throw new InvalidOperationException($"Unexpected GitHub blob encoding for '{file.Path}'.");
            }

            string content = Encoding.UTF8.GetString(Convert.FromBase64String(RequiredString(blob.RootElement, "content")));
            string filePath = path.Length == 0 ? file.Path : $"{path}/{file.Path}";
            return new RepositoryFile(filePath, content);
        }));
    }

    private async Task<List<TreeEntry>> GetFilesInTreeAsync(string treeSha, string prefix)
    {
        var result = await GetTreeEntriesAsync(treeSha, recursive: true);
        if (!result.Truncated)
        {
            return result.Entries
                .Where(entry => entry.Type == "blob")
                .Select(entry => entry with { Path = prefix + entry.Path })
                .ToList();
        }

        result = await GetTreeEntriesAsync(treeSha, recursive: false);
        var files = new List<TreeEntry>();
        foreach (TreeEntry entry in result.Entries)
        {
            if (entry.Type == "blob")
            {
                files.Add(entry with { Path = prefix + entry.Path });
            }
            else if (entry.Type == "tree")
            {
                files.AddRange(await GetFilesInTreeAsync(entry.Sha, $"{prefix}{entry.Path}/"));
            }
        }
        return files;
    }

    private async Task<(List<TreeEntry> Entries, bool Truncated)> GetTreeEntriesAsync(string treeSha, bool recursive)
    {
        string suffix = recursive ? "?recursive=1" : "";
        using JsonDocument document = await SendJsonAsync(HttpMethod.Get, $"{_apiRoot}/git/trees/{Escape(treeSha)}{suffix}");
        JsonElement root = document.RootElement;
        bool truncated = root.TryGetProperty("truncated", out JsonElement truncatedElement) && truncatedElement.GetBoolean();
        if (truncated && !recursive)
        {
            throw new InvalidOperationException($"GitHub returned a truncated tree for '{treeSha}'.");
        }

        var entries = root.GetProperty("tree").EnumerateArray()
            .Select(entry => new TreeEntry(
                RequiredString(entry, "path"),
                RequiredString(entry, "sha"),
                RequiredString(entry, "type")))
            .ToList();
        return (entries, truncated);
    }

    public override async Task<int?> FindOpenPullRequestAsync(string headBranch, string targetBranch)
    {
        for (int page = 1; ; page++)
        {
            string uri = $"{_apiRoot}/pulls?state=open&head={Escape($"{_owner}:{headBranch}")}" +
                $"&base={Escape(targetBranch)}&per_page=100&page={page}";
            using JsonDocument document = await SendJsonAsync(HttpMethod.Get, uri);
            JsonElement.ArrayEnumerator pullRequests = document.RootElement.EnumerateArray();
            int count = 0;
            foreach (JsonElement pullRequest in pullRequests)
            {
                count++;
                if (RequiredString(pullRequest.GetProperty("base"), "ref") == targetBranch)
                {
                    return pullRequest.GetProperty("number").GetInt32();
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
        using JsonDocument _ = await SendJsonAsync(HttpMethod.Post, $"{_apiRoot}/git/refs",
            new { @ref = $"refs/heads/{branch}", sha });
    }

    public override async Task DeleteBranchAsync(string branch)
    {
        using HttpResponseMessage _ = await SendAsync(HttpMethod.Delete, $"{_apiRoot}/git/refs/heads/{EscapePath(branch)}");
    }

    public override async Task CommitFilesAsync(IReadOnlyList<GitFile> files, string branch, string message)
    {
        string parentSha = await GetLastCommitShaAsync(branch)
            ?? throw new InvalidOperationException($"Could not resolve branch '{branch}' in {RepoUri}.");
        using JsonDocument parent = await SendJsonAsync(HttpMethod.Get, $"{_apiRoot}/git/commits/{Escape(parentSha)}");
        string baseTree = RequiredString(parent.RootElement.GetProperty("tree"), "sha");

        object[] treeItems = files.Select(file => file.Operation == GitFileOperation.Delete
            ? (object)new { path = file.FilePath, mode = "100644", type = "blob", sha = (string?)null }
            : new { path = file.FilePath, mode = "100644", type = "blob", content = file.Content }).ToArray();
        using JsonDocument tree = await SendJsonAsync(HttpMethod.Post, $"{_apiRoot}/git/trees",
            new { base_tree = baseTree, tree = treeItems });
        string treeSha = RequiredString(tree.RootElement, "sha");

        using JsonDocument commit = await SendJsonAsync(HttpMethod.Post, $"{_apiRoot}/git/commits",
            new { message, tree = treeSha, parents = new[] { parentSha } });
        string commitSha = RequiredString(commit.RootElement, "sha");
        using JsonDocument _ = await SendJsonAsync(HttpMethod.Patch, $"{_apiRoot}/git/refs/heads/{EscapePath(branch)}",
            new { sha = commitSha, force = false });
    }

    public override async Task<int> CreatePullRequestAsync(string headBranch, string targetBranch, string title, string body)
    {
        using JsonDocument document = await SendJsonAsync(HttpMethod.Post, $"{_apiRoot}/pulls",
            new { head = headBranch, @base = targetBranch, title, body });
        return document.RootElement.GetProperty("number").GetInt32();
    }

    public override async Task UpdatePullRequestAsync(int pullRequestId, string title, string body)
    {
        using JsonDocument _ = await SendJsonAsync(HttpMethod.Patch, $"{_apiRoot}/pulls/{pullRequestId}",
            new { title, body });
    }

    public override string BuildPullRequestHtmlUrl(int pullRequestId) =>
        $"https://github.com/{Escape(_owner)}/{Escape(_repo)}/pull/{pullRequestId}";

    private sealed record TreeEntry(string Path, string Sha, string Type);
}
