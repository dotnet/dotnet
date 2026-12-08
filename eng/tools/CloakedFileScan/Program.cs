// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.DotNet.Vmr;

namespace CloakedFileScan;

internal static class Program
{
    private static void LogInfo(string message) => Console.WriteLine(message);
    private static void LogError(string message) => Console.WriteLine($"##vso[task.logissue type=error] {message}");

    internal static async Task<int> Main()
    {
        var vmrPath = VmrGit.FindRoot(AppContext.BaseDirectory);

        LogInfo($"VMR root: {vmrPath}");

        LogInfo("Scanning VMR for cloaked files...");
        var files = await CloakedFileScanner.ScanAsync(vmrPath);

        foreach (var file in files)
        {
            Console.WriteLine(file);
        }

        if (files.Count > 0)
        {
            LogError($"Found {files.Count} cloaked file(s) in the VMR.");
            return 1;
        }

        LogInfo("No cloaked files found.");
        return 0;
    }

}
