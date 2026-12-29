// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using TestUtilities;
using Xunit;

namespace Microsoft.DotNet.SourceBuild.Tests;

internal partial class DotNetHelper
{
    private static readonly object s_lockObj = new();

    public static string DotNetPath { get; } = Path.Combine(Config.DotNetDirectory, "dotnet");
    public static string PackagesDirectory { get; } = Path.Combine(Directory.GetCurrentDirectory(), "packages");
    public static string ProjectsDirectory { get; } = Path.Combine(Directory.GetCurrentDirectory(), $"projects-{DateTime.Now:yyyyMMddHHmmssffff}");
    public static string NuGetConfigPath { get; } = Path.Combine(ProjectsDirectory, "NuGet.Config");
    private static string EmbedFileInBinlogTargetsPath { get; } = Path.Combine(BaselineHelper.GetAssetsDirectory(), "EmbedFileInBinlog.targets");
    private const string PackageSourceCredentialsElementName = "packageSourceCredentials";

    [GeneratedRegex(
        $@"<{PackageSourceCredentialsElementName}\b[^>]*>.*?(</{PackageSourceCredentialsElementName}>|$)",
        RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex PackageSourceCredentialsRegex { get; }

    // Sanitized copy of NuGetConfigPath with any packageSourceCredentials element removed.
    // This is what we embed in binlogs so that CI feed credentials are never leaked.
    private static Lazy<string> SanitizedNuGetConfigPathLazy { get; } = new(() =>
    {
        string destPath = NuGetConfigPath + ".sanitized";
        SanitizeNuGetConfig(NuGetConfigPath, destPath);
        return destPath;
    });

    private ITestOutputHelper OutputHelper { get; }
    public bool IsMonoRuntime { get; }

    public DotNetHelper(ITestOutputHelper outputHelper)
    {
        OutputHelper = outputHelper;

        lock (s_lockObj)
        {
            IsMonoRuntime = DetermineIsMonoRuntime(Config.DotNetDirectory);

            if (!Directory.Exists(ProjectsDirectory))
            {
                Directory.CreateDirectory(ProjectsDirectory);
                InitNugetConfig();

                // Isolate test environment by creating an empty global.json so that the repo root one is never considered.
                File.WriteAllText(Path.Combine(ProjectsDirectory, "global.json"), "{}");

                // Same for build.proj, because "dotnet new" evaluates the nearest project above the output directory.
                // The repo root one uses an SDK from a NuGet package. To find it, NuGet queries all feeds and launches the
                // credential provider on internal builds, which can outlive "dotnet new" and cause the test to hang.
                // See https://github.com/NuGet/Home/issues/15163
                File.WriteAllText(Path.Combine(ProjectsDirectory, "build.proj"), "<Project />");
            }

            if (!Directory.Exists(PackagesDirectory))
            {
                Directory.CreateDirectory(PackagesDirectory);
            }
        }
    }

    private static void InitNugetConfig()
    {
        bool useCustomPackages = !string.IsNullOrEmpty(Config.CustomPackagesPath);
        string nugetConfigPrefix = useCustomPackages ? "custom" : "default";
        File.Copy(
            Path.Combine(BaselineHelper.GetAssetsDirectory(), $"{nugetConfigPrefix}.NuGet.Config"),
            NuGetConfigPath);

        if (useCustomPackages)
        {
            // This package feed is optional.  You can use an alternative feed of dependency packages which can be 
            // required in sandboxed scenarios where public feeds need to be avoided.
            if (!Directory.Exists(Config.CustomPackagesPath))
            {
                throw new ArgumentException($"Specified CustomPackagesPath '{Config.CustomPackagesPath}' does not exist.");
            }

            string nugetConfig = File.ReadAllText(NuGetConfigPath)
                .Replace("CUSTOM_PACKAGE_FEED", Config.CustomPackagesPath);
            File.WriteAllText(NuGetConfigPath, nugetConfig);
        }
    }

    public void ExecuteCmd(string args, string? workingDirectory = null, Action<Process>? processConfigCallback = null,
        int? expectedExitCode = 0, int millisecondTimeout = ExecuteHelper.DefaultTimeoutMilliseconds,
        Action<Process, ProcessOutputLine>? outputLineCallback = null)
    {
        (Process Process, string StdOut, string StdErr) executeResult = ExecuteHelper.ExecuteProcess(
            DotNetPath,
            args,
            OutputHelper,
            configureCallback: (process) => configureProcess(process, workingDirectory ?? ProjectsDirectory),
            millisecondTimeout: millisecondTimeout,
            outputLineCallback: outputLineCallback);

        if (expectedExitCode != null)
        {
            ExecuteHelper.ValidateExitCode(executeResult, (int)expectedExitCode);
        }

        void configureProcess(Process process, string workingDirectory)
        {
            ConfigureProcess(process, workingDirectory);

            processConfigCallback?.Invoke(process);
        }
    }

    public static void ConfigureProcess(Process process, string workingDirectory)
    {
        process.StartInfo.WorkingDirectory = workingDirectory;

        process.StartInfo.EnvironmentVariables["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        process.StartInfo.EnvironmentVariables["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        process.StartInfo.EnvironmentVariables["DOTNET_ROOT"] = Config.DotNetDirectory;
        process.StartInfo.EnvironmentVariables["NUGET_PACKAGES"] = PackagesDirectory;
        process.StartInfo.EnvironmentVariables["PATH"] = $"{Config.DotNetDirectory}:{Environment.GetEnvironmentVariable("PATH")}";
        // Don't use the repo infrastructure
        process.StartInfo.EnvironmentVariables["ImportDirectoryBuildProps"] = "false";
        process.StartInfo.EnvironmentVariables["ImportDirectoryBuildTargets"] = "false";
        process.StartInfo.EnvironmentVariables["ImportDirectoryPackagesProps"] = "false";
    }

    public void ExecuteBuild(string projectName)
    {
        string options = GetRestoreAdditionalProjectSourcesPropertyOption() ?? string.Empty;
        ExecuteCmd($"build {options} {GetBinLogOption(projectName, "build")}", GetProjectDirectory(projectName),
            millisecondTimeout: ExecuteHelper.LongRunningTimeoutMilliseconds);
    }

    /// <summary>
    /// Create a new .NET project and return the path to the created project folder.
    /// </summary>
    public string ExecuteNew(string projectType, string name, string? language = null, string? customArgs = null)
    {
        string projectDirectory = GetProjectDirectory(name);
        string options = $"--name {name} --output {projectDirectory}";
        if (language != null)
        {
            options += $" --language \"{language}\"";
        }
        if (string.IsNullOrEmpty(customArgs))
        {
            options += $" {customArgs}";
        }

        ExecuteCmd($"new {projectType} {options}", millisecondTimeout: ExecuteHelper.LongRunningTimeoutMilliseconds);

        return projectDirectory;
    }

    public void ExecutePublish(string projectName, DotNetTemplate template, bool? selfContained = null, string? rid = null)
    {
        string options = GetRestoreAdditionalProjectSourcesPropertyOption() ?? string.Empty;
        string binlogDifferentiator = string.Empty;

        if (selfContained.HasValue)
        {
            options += $" --self-contained {selfContained.Value.ToString().ToLowerInvariant()}";
            if (selfContained.Value)
            {
                binlogDifferentiator += "self-contained";
                if (!string.IsNullOrEmpty(rid))
                {
                    options += $" -r {rid}";
                    binlogDifferentiator += $"-{rid}";
                }
            }
        }

        string projDir = GetProjectDirectory(projectName);
        string publishDir = Path.Combine(projDir, "bin", "publish");

        ExecuteCmd(
            $"publish {options} {GetBinLogOption(projectName, "publish", binlogDifferentiator)} -o {publishDir}",
            projDir,
            millisecondTimeout: ExecuteHelper.LongRunningTimeoutMilliseconds);

        if (template == DotNetTemplate.Console)
        {
            ExecuteCmd($"{projectName}.dll", publishDir, expectedExitCode: 0);
        }
        else if (template == DotNetTemplate.ClassLib || template == DotNetTemplate.BlazorWasm)
        {
            // Can't run the published output of classlib (no entrypoint) or WASM (needs a server)
        }
        // Assume it is a web-based template
        else
        {
            ExecuteWebDll(projectName, publishDir, template);
        }
    }

    public void ExecuteRunWeb(string projectName, DotNetTemplate template)
    {
        int expectedExitCode = 143; // Expected exit code of a process terminated by `kill -s TERM`

        ExecuteWeb(
            projectName,
            $"run --no-launch-profile {GetBinLogOption(projectName, "run")}",
            GetProjectDirectory(projectName),
            template,
            expectedExitCode);
    }

    public void ExecuteWebDll(string projectName, string workingDirectory, DotNetTemplate template) =>
        ExecuteWeb(projectName, $"{projectName}.dll", workingDirectory, template, expectedExitCode: 0);

    private void ExecuteWeb(string projectName, string args, string workingDirectory, DotNetTemplate template, int expectedExitCode)
    {
        WebAppValidator validator = new(OutputHelper, template);
        ExecuteCmd(
            args,
            workingDirectory,
            processConfigCallback: validator.Configure,
            expectedExitCode: expectedExitCode,
            millisecondTimeout: 30000,
            outputLineCallback: validator.Validate);
        Assert.True(validator.IsValidated);
        if (validator.ValidationException is not null)
        {
            throw validator.ValidationException;
        }
    }

    private static string? GetRestoreAdditionalProjectSourcesPropertyOption() =>
        $"/p:RestoreAdditionalProjectSources={Config.RestoreAdditionalProjectSources?.Replace(";", "%3B")}";

    private static string GetBinLogOption(string projectName, string command, string? differentiator = null)
    {
        string fileName = $"{projectName}-{command}";
        if (!string.IsNullOrEmpty(differentiator))
        {
            fileName += $"-{differentiator}";
        }

        // Embed a sanitized copy of the test's NuGet.Config in the binlog
        return $"/bl:{Path.Combine(Config.LogsDirectory, $"{fileName}.binlog")}"
            + $" /p:\"CustomAfterMicrosoftCommonTargets={EmbedFileInBinlogTargetsPath}\""
            + $" /p:\"CustomAfterMicrosoftCommonCrossTargetingTargets={EmbedFileInBinlogTargetsPath}\""
            + $" /p:\"EmbedFileInBinlogPath={SanitizedNuGetConfigPathLazy.Value}\"";
    }

    /// <summary>
    /// Writes a copy of <paramref name="sourcePath"/> to <paramref name="destPath"/> with any
    /// <c>packageSourceCredentials</c> element removed and replaced by a comment placeholder.
    /// </summary>
    private static void SanitizeNuGetConfig(string sourcePath, string destPath)
    {
        const string PlaceholderComment = $"{PackageSourceCredentialsElementName} removed for binlog embedding";

        string content = File.ReadAllText(sourcePath);
        string sanitized = PackageSourceCredentialsRegex.Replace(
            content,
            "<!-- " + PlaceholderComment + " -->");
        File.WriteAllText(destPath, sanitized);
    }

    private static bool DetermineIsMonoRuntime(string dotnetRoot)
    {
        string sharedFrameworkRoot = Path.Combine(dotnetRoot, "shared", "Microsoft.NETCore.App");
        if (!Directory.Exists(sharedFrameworkRoot))
        {
            return false;
        }

        string? version = Directory.GetDirectories(sharedFrameworkRoot).FirstOrDefault();
        if (version is null)
        {
            return false;
        }

        string sharedFramework = Path.Combine(sharedFrameworkRoot, version);

        // Check the presence of one of the mono header files.
        return File.Exists(Path.Combine(sharedFramework, "mono-gc.h"));
    }

    private static string GetProjectDirectory(string projectName) => Path.Combine(ProjectsDirectory, projectName);

    private class WebAppValidator
    {
        private readonly ITestOutputHelper _outputHelper;
        private readonly DotNetTemplate _template;

        public WebAppValidator(ITestOutputHelper outputHelper, DotNetTemplate template)
        {
            _outputHelper = outputHelper;
            _template = template;
        }

        public bool IsValidated { get; set; }
        public Exception? ValidationException { get; set; }

        private static int GetAvailablePort()
        {
            TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private readonly int _port = GetAvailablePort();

        public void Configure(Process process) =>
            process.StartInfo.EnvironmentVariables.Add("ASPNETCORE_HTTP_PORTS", _port.ToString());

        public void Validate(Process process, ProcessOutputLine line)
        {
            try
            {
                if (line.Content.Contains("Application started. Press Ctrl+C to shut down."))
                {
                    _outputHelper.WriteLine("Detected app has started. Sending web request to validate...");

                    // This runs on the thread that reads the app's output, so bound it well below ExecuteWeb's timeout.
                    using HttpClient httpClient = new() { Timeout = TimeSpan.FromSeconds(15) };
                    string url = $"http://localhost:{_port}";
                    if (_template == DotNetTemplate.WebApi)
                    {
                        url += "/WeatherForecast";
                    }

                    using HttpResponseMessage resultMsg = httpClient.GetAsync(new Uri(url)).Result;
                    _outputHelper.WriteLine($"Status code returned: {resultMsg.StatusCode}");
                    resultMsg.EnsureSuccessStatusCode();
                    IsValidated = true;

                    ExecuteHelper.ExecuteProcessValidateExitCode("kill", $"-s TERM {process.Id}", _outputHelper);
                }
            }
            catch (Exception ex)
            {
                ValidationException = ex;
            }
        }
    }
}
