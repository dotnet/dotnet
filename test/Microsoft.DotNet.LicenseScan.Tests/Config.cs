// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;

namespace Microsoft.DotNet.LicenseScan.Tests;

internal static class Config
{
    private const string ConfigSwitchPrefix = "Microsoft.DotNet.LicenseScan.Tests.";

    public static string LogsDirectory => (string?)AppContext.GetData(ConfigSwitchPrefix + nameof(LogsDirectory))
        ?? throw new InvalidOperationException("Logs directory must be specified");
    public static string? LicenseScanPath => (string?)AppContext.GetData(ConfigSwitchPrefix + nameof(LicenseScanPath));
    public static string? LicenseScanIgnorePatterns => (string?)AppContext.GetData(ConfigSwitchPrefix + nameof(LicenseScanIgnorePatterns));
    public static int? LicenseScanProcessCount =>
        int.TryParse((string?)AppContext.GetData(ConfigSwitchPrefix + nameof(LicenseScanProcessCount)), out int processCount) ? processCount : null;
}
