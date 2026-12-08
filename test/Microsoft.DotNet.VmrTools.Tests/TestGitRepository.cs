// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.DotNet.Vmr;

namespace Microsoft.DotNet.VmrTools.Tests;

internal sealed class TestGitRepository : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "vmr-tools-test-" + Guid.NewGuid().ToString("N"));

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(Path);
        await GitAsync("init", "--quiet");
    }

    public void WriteFile(string relativePath, string content)
    {
        string fullPath = System.IO.Path.Combine(Path, relativePath.Replace('/', System.IO.Path.DirectorySeparatorChar));
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    public Task<string> GitAsync(params string[] arguments) => VmrGit.RunAsync(Path, arguments);

    public async Task<string> CommitAsync()
    {
        await GitAsync("add", "--all");
        await GitAsync("-c", "user.name=VMR test", "-c", "user.email=vmr-test@example.invalid",
            "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "Test commit");
        return (await GitAsync("rev-parse", "HEAD")).Trim();
    }

    public void Dispose()
    {
        if (Directory.Exists(Path))
        {
            foreach (string file in Directory.EnumerateFiles(Path, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            }
            Directory.Delete(Path, recursive: true);
        }
    }
}
