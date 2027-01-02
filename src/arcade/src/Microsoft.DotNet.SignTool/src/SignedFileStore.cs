// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Microsoft.DotNet.SignTool;

/// <summary>
/// Shares signed files between SignTool runs that are active at the same time, such as the runs of the repositories in
/// a VMR build. A run doesn't sign the files that it got from its dependencies. It waits until the runs of those have
/// signed them and uses the signed content, so that all copies of a file are identical.
/// </summary>
/// <remarks>
/// Only the run that created a container is able to sign its content. An installer for example can't be unpacked without
/// the wixpack that was created next to it.
/// The directory contains a list for each run with the files that it signs, and a directory with those that are signed
/// already. When a run fails, whoever started the runs has to create a file named "failed" in the directory to make the
/// other ones stop waiting.
/// </remarks>
internal sealed class SignedFileStore
{
    private readonly string _directory;
    private readonly string _runName;
    private readonly string[] _dependencies;

    // Maps the files that the dependencies sign to the paths of the signed ones. The case of the file names doesn't matter as NuGet
    // changes it when it extracts a package.
    private readonly Dictionary<string, string> _filesOfDependencies = new(StringComparer.OrdinalIgnoreCase);
    private string[] _filesToSign = [];

    /// <param name="directory">Directory that all runs share.</param>
    /// <param name="runName">Unique name of this run.</param>
    /// <param name="dependencies">Names of the runs that sign the inputs of this run, including indirect ones.</param>
    internal SignedFileStore(string directory, string runName, string[] dependencies)
    {
        _directory = directory;
        _runName = runName;
        _dependencies = dependencies;
    }

    /// <summary>
    /// Waits until the dependencies have listed the files that they sign.
    /// </summary>
    internal void LoadFilesOfDependencies()
    {
        foreach (string dependency in _dependencies)
        {
            string listPath = GetListPath(dependency);
            WaitUntil(() => File.Exists(listPath));

            foreach (string relativePath in File.ReadLines(listPath))
            {
                _filesOfDependencies.TryAdd(relativePath, Path.Combine(_directory, dependency, relativePath));
            }
        }
    }

    /// <summary>
    /// Is this a file of a dependency, which that dependency signs?
    /// </summary>
    internal bool IsSignedByDependency(SignedFileContentKey key)
        => _filesOfDependencies.ContainsKey(GetRelativePath(key));

    /// <summary>
    /// Lists the files that this run signs. The runs that depend on this one wait for that.
    /// </summary>
    internal void SetFilesToSign(IEnumerable<FileSignInfo> files)
    {
        _filesToSign = files
            .Where(file => file.SignInfo.ShouldSign && !file.IsSignedByDependency && !file.SignInfo.GeneratesDetachedSignature)
            .Select(file => GetRelativePath(file.FileContentKey))
            .ToArray();

        Directory.CreateDirectory(_directory);
        WriteAtomically(GetListPath(_runName), path => File.WriteAllLines(path, _filesToSign));
    }

    /// <summary>
    /// Makes a file that this run has signed available to the other runs.
    /// </summary>
    internal void Add(FileSignInfo file)
    {
        // Detached signatures are published next to a file. The file itself doesn't change.
        if (file.SignInfo.GeneratesDetachedSignature)
        {
            return;
        }

        string signedFilePath = GetSignedFilePath(GetRelativePath(file.FileContentKey));
        Directory.CreateDirectory(Path.GetDirectoryName(signedFilePath));
        WriteAtomically(signedFilePath, path => File.Copy(file.FullPath, path, overwrite: true));
    }

    /// <summary>
    /// Replaces the content of a file that a dependency signs. Returns false if it isn't signed yet.
    /// </summary>
    internal bool TryUseSignedContent(FileSignInfo file)
    {
        string signedFilePath = _filesOfDependencies[GetRelativePath(file.FileContentKey)];
        if (!File.Exists(signedFilePath))
        {
            return false;
        }

        // Write into the existing file to keep its permissions.
        using FileStream source = File.OpenRead(signedFilePath);
        using FileStream destination = File.Open(file.FullPath, FileMode.Truncate, FileAccess.Write);
        source.CopyTo(destination);
        return true;
    }

    /// <summary>
    /// Waits until a dependency has signed at least one of the given files.
    /// </summary>
    internal void WaitForAny(IEnumerable<FileSignInfo> files)
        => WaitUntil(() => files.Any(file => File.Exists(_filesOfDependencies[GetRelativePath(file.FileContentKey)])));

    /// <summary>
    /// Fails if this run has listed but not signed a file, as other runs might wait for it.
    /// </summary>
    internal void VerifyComplete()
    {
        string[] missingFiles = _filesToSign.Where(file => !File.Exists(GetSignedFilePath(file))).ToArray();
        if (missingFiles.Length > 0)
        {
            throw new InvalidOperationException($"'{_runName}' didn't sign {string.Join(", ", missingFiles)}.");
        }
    }

    private string GetListPath(string runName)
        => Path.Combine(_directory, runName + ".txt");

    private string GetSignedFilePath(string relativePath)
        => Path.Combine(_directory, _runName, relativePath);

    private static string GetRelativePath(SignedFileContentKey key)
        => Path.Combine(key.StringHash, key.FileName);

    /// <summary>
    /// The other runs must not see incomplete files.
    /// </summary>
    private static void WriteAtomically(string path, Action<string> write)
    {
        write(path + ".tmp");
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private void WaitUntil(Func<bool> condition)
    {
        while (!condition())
        {
            if (File.Exists(Path.Combine(_directory, "failed")))
            {
                throw new InvalidOperationException($"'{_runName}' can't be signed because another SignTool run failed.");
            }

            Thread.Sleep(TimeSpan.FromMilliseconds(500));
        }
    }
}
