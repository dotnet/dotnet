// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.SignCheck.Logging;
using Microsoft.SignCheck.Verification;
using Xunit;

namespace Microsoft.DotNet.SignCheckLibrary.Tests;

public class SignatureVerificationManagerTests
{
    [Fact]
    public void VerifyFilesReportsResultsInInputOrder()
    {
        string directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(directory);

        try
        {
            // The files are verified concurrently, largest first. Alternate between small and large files, and list each
            // of them three times, once with a different path. Tarballs are opened exclusively, so the same one must not
            // be verified twice at a time.
            string[] files = Enumerable.Range(0, 64)
                .Select(i => CreateArchive(directory, $"archive{i}", contentSize: i % 2 == 0 ? 1_000 : 1_000_000))
                .SelectMany(file => new[] { file, file, Path.Combine(directory, ".", Path.GetFileName(file)) })
                .ToArray();

            Log log = new(logFile: null, errorFile: null, resultsFile: null, LogVerbosity.Normal, consoleOutput: false);
            SignatureVerificationManager manager = new(new Exclusions(), log, SignatureVerificationOptions.VerifyRecursive);

            List<SignatureVerificationResult> results = manager.VerifyFiles(files).ToList();

            Assert.Equal(files.Select(Path.GetFullPath), results.Select(result => result.FullPath));
            Assert.All(results, result => Assert.Equal(
                $"{result.Filename}/{Path.GetFileNameWithoutExtension(result.Filename)}.txt",
                Assert.Single(result.NestedResults).VirtualPath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateArchive(string directory, string name, int contentSize)
    {
        string path = Path.Combine(directory, $"{name}.tar");

        using TarWriter writer = new(File.Create(path));
        writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, $"{name}.txt")
        {
            DataStream = new MemoryStream(RandomNumberGenerator.GetBytes(contentSize))
        });

        return path;
    }
}
