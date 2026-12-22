// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Sdk.TestFramework;
using Microsoft.VisualStudio.Shell;
using Moq;
using NuGet.Commands;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.LibraryModel;
using NuGet.PackageManagement;
using NuGet.PackageManagement.PowerShellCmdlets;
using NuGet.PackageManagement.VisualStudio;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.ProjectManagement;
using NuGet.ProjectManagement.Projects;
using NuGet.ProjectModel;
using NuGet.Protocol.Core.Types;
using NuGet.Test.Utility;
using NuGet.Versioning;
using NuGet.VisualStudio;
using Test.Utility;
using Xunit;

namespace NuGetConsole.Host.PowerShell.Test
{
    [Collection(MockedVS.Collection)]
    public class PackageInitScriptCommandTests : IAsyncServiceProvider, IDisposable
    {
        private const string FeatureEnvironmentVariable = "NUGET_CONTROL_POWERSHELL_SCRIPT_EXECUTION";
        private readonly string? _originalFeatureEnvironmentVariable;
        private readonly Mock<IComponentModel> _componentModel = new Mock<IComponentModel>();
        private readonly Mock<IVsSolutionManager> _solutionManager = new Mock<IVsSolutionManager>();

        public PackageInitScriptCommandTests(GlobalServiceProvider globalServiceProvider)
        {
            _originalFeatureEnvironmentVariable = Environment.GetEnvironmentVariable(FeatureEnvironmentVariable);
            Environment.SetEnvironmentVariable(FeatureEnvironmentVariable, "1");
            globalServiceProvider.Reset();
            _solutionManager.SetupGet(manager => manager.IsSolutionOpen).Returns(true);
            _solutionManager.Setup(manager => manager.IsSolutionAvailableAsync()).ReturnsAsync(true);
            _componentModel.Setup(model => model.GetService<IVsSolutionManager>()).Returns(_solutionManager.Object);
            _componentModel.Setup(model => model.GetService<ISourceControlManagerProvider>()).Returns(Mock.Of<ISourceControlManagerProvider>());
            _componentModel.Setup(model => model.GetService<ICommonOperations>()).Returns(Mock.Of<ICommonOperations>());
            _componentModel.Setup(model => model.GetService<IPackageRestoreManager>()).Returns(Mock.Of<IPackageRestoreManager>());
            _componentModel.Setup(model => model.GetService<IDeleteOnRestartManager>()).Returns(Mock.Of<IDeleteOnRestartManager>());
            _componentModel.Setup(model => model.GetService<IRestoreProgressReporter>()).Returns(Mock.Of<IRestoreProgressReporter>());
            var visitedScripts = new HashSet<PackageIdentity>(PackageIdentityComparer.Default);
            var scriptExecutor = new Mock<IScriptExecutor>();
            scriptExecutor.Setup(executor => executor.TryMarkVisited(
                    It.IsAny<PackageIdentity>(), It.IsAny<PackageInitPS1State>()))
                .Returns((PackageIdentity identity, PackageInitPS1State state) => visitedScripts.Add(identity));
            _componentModel.Setup(model => model.GetService<IScriptExecutor>()).Returns(scriptExecutor.Object);
            globalServiceProvider.AddService(typeof(SComponentModel), _componentModel.Object);
            ServiceLocator.InitializePackageServiceProvider(this);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(FeatureEnvironmentVariable, _originalFeatureEnvironmentVariable);
        }

        [Theory]
        [InlineData("")]
        [InlineData(".")]
        [InlineData("packages\\Root.1.0.0")]
        [InlineData("C:")]
        [InlineData("C:packages\\Root.1.0.0")]
        [InlineData("\\packages\\Root.1.0.0")]
        [InlineData("/packages/Root.1.0.0")]
        public void PowerShellPackageInitScript_RelativeInstallPath_Throws(string installPath)
        {
            var identity = new PackageIdentity("Root", NuGetVersion.Parse("1.0.0"));

            var exception = Assert.Throws<ArgumentException>(() => new PowerShellPackageInitScript(identity, installPath));

            exception.ParamName.Should().Be("installPath");
        }

        [Theory]
        [InlineData(@"C:\packages\Root.1.0.0", @"C:\packages\Root.1.0.0\tools\init.ps1")]
        [InlineData(@"C:/packages/Root.1.0.0", @"C:\packages\Root.1.0.0\tools\init.ps1")]
        [InlineData(@"\\server\share\Root.1.0.0", @"\\server\share\Root.1.0.0\tools\init.ps1")]
        public void PowerShellPackageInitScript_FullyQualifiedInstallPath_ReturnsAbsoluteScriptPath(
            string installPath, string expectedScriptPath)
        {
            var identity = new PackageIdentity("Root", NuGetVersion.Parse("1.0.0"));

            var script = new PowerShellPackageInitScript(identity, installPath);

            script.FullName.Should().Be(expectedScriptPath);
        }

        [Theory]
        [InlineData("Get-PackageInitScript", null)]
        [InlineData("Import-PackageInitScript", null)]
        [InlineData("Get-PackageInitScript", "0")]
        [InlineData("Import-PackageInitScript", "0")]
        [InlineData("Import-PackageInitScript -FullName @()", "0")]
        [InlineData("@() | Import-PackageInitScript", "0")]
        public async Task PackageInitScriptCommands_FeatureDisabled_ThrowAsync(string command, string? featureValue)
        {
            Environment.SetEnvironmentVariable(FeatureEnvironmentVariable, featureValue);
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            var exception = Assert.Throws<CmdletInvocationException>(() => fixture.InvokeScript(command));

            exception.ErrorRecord.FullyQualifiedErrorId.Should().StartWith("NuGetPackageInitScriptFeatureDisabled");
            fixture.InvokeScript("$null -eq $global:InitOrder").Single().BaseObject.Should().Be(true);
        }

        [Fact]
        public async Task GetPackageInitScript_ReturnsOrderedUniqueScriptsWithoutExecutingAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            var results = fixture.InvokeScript("Get-PackageInitScript");

            fixture.Errors.Should().BeEmpty();
            var scripts = results.Select(result => (PowerShellPackageInitScript)result.BaseObject).ToList();
            scripts.Select(script => script.Id).Should().Equal("Dependency", "Root");
            scripts.Select(script => script.Version).Should().OnlyContain(version => version == NuGetVersion.Parse("1.0.0"));
            scripts.Select(script => script.FullName).Should().Equal(
                ScriptPath(context, "Dependency"), ScriptPath(context, "Root"));
            fixture.InvokeScript("$null -eq $global:InitOrder").Single().BaseObject.Should().Be(true);
        }

        [Theory]
        [InlineData("Dep|", new[] { "Dependency@1.0.0" })]
        [InlineData("Root,Dep|", new[] { "Root,Dependency@1.0.0" })]
        [InlineData("Root@1.0.0,Dep|", new[] { "Root@1.0.0,Dependency@1.0.0" })]
        [InlineData("Root@1.0.0,Root,dep|", new[] { "Root@1.0.0,Root,Dependency@1.0.0" })]
        [InlineData("Root,|", new[] { "Root,Dependency@1.0.0", "Root,Root@1.0.0" })]
        [InlineData("Root, |", new[] { "Root, Dependency@1.0.0", "Root, Root@1.0.0" })]
        [InlineData("Root, Missing|", new string[0])]
        [InlineData("Root,Missing|", new string[0])]
        [InlineData("Root, Dep|", new[] { "Root, Dependency@1.0.0" })]
        [InlineData("Root,  dep|", new[] { "Root,  Dependency@1.0.0" })]
        [InlineData("Root,\tDep|", new[] { "Root,\tDependency@1.0.0" })]
        [InlineData("Root@1.0.0, Root,Dep|", new[] { "Root@1.0.0, Root,Dependency@1.0.0" })]
        [InlineData("Root, Dep|,Root", new[] { "Root, Dependency@1.0.0,Root" })]
        [InlineData("Ro|, Dependency", new[] { "Root@1.0.0, Dependency" })]
        [InlineData("'Root', Dep|", new[] { "'Root', Dependency@1.0.0" })]
        [InlineData("\"Root\",Dep|", new[] { "\"Root\",Dependency@1.0.0" })]
        [InlineData("Root , Dep|", new[] { "Root , Dependency@1.0.0" })]
        [InlineData("Root ,Dep|", new[] { "Root ,Dependency@1.0.0" })]
        [InlineData("'Root' , Dep|", new[] { "'Root' , Dependency@1.0.0" })]
        [InlineData("Root, 'Dep|'", new[] { "Root, 'Dependency@1.0.0'" })]
        [InlineData("Root,'Dep|',Root", new[] { "Root,'Dependency@1.0.0',Root" })]
        [InlineData("Root, \"Dep|\"", new[] { "Root, \"Dependency@1.0.0\"" })]
        [InlineData("'Ro|' , Dependency", new[] { "'Root@1.0.0' , Dependency" })]
        [InlineData("'Root', 'Dep|", new[] { "'Root', 'Dependency@1.0.0'" })]
        [InlineData("Root, 'Dep'|", new[] { "Root, 'Dependency@1.0.0'" })]
        public async Task PackageInitScript_TabCompletionPreservesPrecedingSelectorsAsync(string selectors, string[] expected)
        {
            await VerifyPackageInitScriptTabCompletionAsync("Get-PackageInitScript", selectors, expected);
        }

        [Fact]
        public async Task ImportPackageInitScript_TabCompletionPreservesPrecedingSelectorsAsync()
        {
            await VerifyPackageInitScriptTabCompletionAsync(
                "Import-PackageInitScript",
                "Root,Dep|",
                new[] { "Root,Dependency@1.0.0" });
        }

        private async Task VerifyPackageInitScriptTabCompletionAsync(string cmdlet, string selectors, string[] expected)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);
            var modulePath = Path.Combine(AppContext.BaseDirectory, "Scripts", "nuget.psm1");
            fixture.InvokeScript($"Import-Module '{modulePath.Replace("'", "''")}'");
            fixture.Errors.Should().BeEmpty();
            var tabExpansion = new Mock<ITabExpansion>();
            tabExpansion.Setup(expansion => expansion.GetExpansionsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string line, string lastWord, CancellationToken token) =>
                {
                    var results = fixture.InvokeScript(
                        $"NugetTabExpansion '{line.Replace("'", "''")}' '{lastWord.Replace("'", "''")}'");
                    fixture.Errors.Should().BeEmpty();
                    if (expected.Length == 0)
                    {
                        results.Should().ContainSingle().Which.Should().BeNull();
                        return Task.FromResult(new string[1]);
                    }
                    return Task.FromResult(results.Select(result => (string)result.BaseObject).ToArray());
                });
            var commandExpansion = new NuGetConsole.Host.CommandExpansion(tabExpansion.Object);
            var command = cmdlet + " -Packages " + selectors;
            var cursor = command.IndexOf('|');
            command = command.Replace("|", "");

            var expansion = await commandExpansion.GetExpansionsAsync(command, cursor, CancellationToken.None);

            fixture.InvokeScript("$null -eq $global:InitOrder").Single().BaseObject.Should().Be(true);
            if (expected.Length == 0)
            {
                expansion.Should().BeNull();
                return;
            }

            expansion.Should().NotBeNull();
            expansion.Expansions.Select(candidate =>
                command.Substring(0, expansion.Start) + candidate + command.Substring(expansion.Start + expansion.Length))
                .Should().Equal(expected.Select(result => cmdlet + " -Packages " + result));
            foreach (var result in expected)
            {
                fixture.InvokeScript(cmdlet + " -Packages " + result);
                fixture.Errors.Should().BeEmpty();
            }
        }

        [Theory]
        [InlineData("root", "Root")]
        [InlineData("Dependency@1.0", "Dependency")]
        public async Task GetPackageInitScript_SelectsPackagesAsync(string selector, string expected)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            var results = fixture.InvokeScript($"Get-PackageInitScript -Packages '{selector}'");

            fixture.Errors.Should().BeEmpty();
            results.Select(result => ((PowerShellPackageInitScript)result.BaseObject).Id).Should().Equal(expected);
            fixture.InvokeScript("$null -eq $global:InitOrder").Single().BaseObject.Should().Be(true);
        }

        [Fact]
        public async Task GetPackageInitScript_SelectsPackagesInDependencyOrderWithoutDuplicatesAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            var results = fixture.InvokeScript("Get-PackageInitScript -Packages Root,Dependency,root");

            fixture.Errors.Should().BeEmpty();
            results.Select(result => ((PowerShellPackageInitScript)result.BaseObject).Id).Should().Equal("Dependency", "Root");
        }

        [Theory]
        [InlineData("Missing")]
        [InlineData("Root@2.0.0")]
        public async Task GetPackageInitScript_UnknownPackageProducesErrorAsync(string selector)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            fixture.InvokeScript($"Get-PackageInitScript -Packages '{selector}'").Should().BeEmpty();

            fixture.Errors.Should().ContainSingle().Which.FullyQualifiedErrorId.Should().StartWith("NuGetPackageInitScriptNotFound");
        }

        [Theory]
        [InlineData("Import-PackageInitScript", new[] { "Dependency", "Root" })]
        [InlineData("Import-PackageInitScript -Packages Root", new[] { "Root" })]
        [InlineData("Import-PackageInitScript (Get-PackageInitScript)", new[] { "Dependency", "Root" })]
        [InlineData("Get-PackageInitScript | Import-PackageInitScript", new[] { "Dependency", "Root" })]
        public async Task ImportPackageInitScript_ImportsInDependencyOrderAsync(string command, string[] expected)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            fixture.InvokeScript(command);
            fixture.Errors.Should().BeEmpty();
            fixture.InvokeScript("$global:InitOrder").Select(result => result.BaseObject).Should().Equal(expected);
            fixture.InvokeScript("Get-InitGreeting").Single().BaseObject.Should().Be("hello");
        }

        [Fact]
        public async Task ImportPackageInitScript_ReversedDuplicateInputRunsOnceInDependencyOrderAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            fixture.InvokeScript("$scripts = @(Get-PackageInitScript); $scripts[1],$scripts[0],$scripts[1] | Import-PackageInitScript");

            fixture.Errors.Should().BeEmpty();
            fixture.InvokeScript("$global:InitOrder").Select(result => result.BaseObject).Should().Equal("Dependency", "Root");
        }

        [Fact]
        public async Task ImportPackageInitScript_RepeatedInvocationSkipsScriptsAlreadyRunAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            fixture.InvokeScript("Import-PackageInitScript");
            fixture.Errors.Should().BeEmpty();

            var verboseMessages = fixture.InvokeScript(
                "Import-PackageInitScript -Verbose 4>&1 | ForEach-Object { $_.Message }");
            fixture.Errors.Should().BeEmpty();

            fixture.InvokeScript("$global:InitOrder").Select(result => result.BaseObject)
                .Should().Equal("Dependency", "Root");
            verboseMessages.Select(result => result.BaseObject).Should().Equal(
                string.Format(
                    NuGet.PackageManagement.PowerShellCmdlets.Resources.Cmdlet_SkippingScript,
                    ScriptPath(context, "Dependency")),
                string.Format(
                    NuGet.PackageManagement.PowerShellCmdlets.Resources.Cmdlet_SkippingScript,
                    ScriptPath(context, "Root")));
        }

        [Theory]
        [InlineData("Import-PackageInitScript $null")]
        [InlineData("Import-PackageInitScript @()")]
        [InlineData("@() | Import-PackageInitScript")]
        [InlineData("$null | Import-PackageInitScript")]
        public async Task ImportPackageInitScript_EmptyInputDoesNothingAsync(string command)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            fixture.InvokeScript(command);

            fixture.Errors.Should().BeEmpty();
            fixture.InvokeScript("$null -eq $global:InitOrder").Single().BaseObject.Should().Be(true);
        }

        [Theory]
        [InlineData("tools\\install.ps1")]
        [InlineData("tools\\uninstall.ps1")]
        [InlineData("tools\\net45\\init.ps1")]
        [InlineData("tools\\init.ps1.bak")]
        [InlineData("other\\init.ps1")]
        public async Task ImportPackageInitScript_RejectsOtherFilesAsync(string relativePath)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);
            var path = Path.Combine(context.PackagesV2, "Root.1.0.0", relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "$global:UnexpectedScript = $true");

            fixture.InvokeScript($"Import-PackageInitScript '{Escape(path)}'");

            fixture.Errors.Should().ContainSingle().Which.FullyQualifiedErrorId.Should().StartWith("NuGetInvalidPackageInitScript");
            fixture.InvokeScript("($null -eq $global:InitOrder) -and ($null -eq $global:UnexpectedScript)")
                .Single().BaseObject.Should().Be(true);
        }

        [Theory]
        [InlineData("MissingDrive:\\tools\\init.ps1")]
        [InlineData("MissingProvider::tools\\init.ps1")]
        [InlineData("Env:\\PATH")]
        public async Task ImportPackageInitScript_InvalidPathDoesNotPreventValidImportsAsync(string invalidPath)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            fixture.InvokeScript(
                $"@('{Escape(invalidPath)}'; Get-PackageInitScript) | Import-PackageInitScript -ErrorAction Continue");

            fixture.Errors.Should().ContainSingle().Which.FullyQualifiedErrorId.Should().StartWith("NuGetInvalidPackageInitScript");
            fixture.InvokeScript("$global:InitOrder").Select(result => result.BaseObject).Should().Equal("Dependency", "Root");
        }

        [Fact]
        public async Task ImportPackageInitScript_RejectsUninstalledInitScriptAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);
            var path = Path.Combine(context.WorkingDirectory, "tools", "init.ps1");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "throw 'must not run'");

            fixture.InvokeScript($"Import-PackageInitScript '{Escape(path)}'");

            fixture.Errors.Should().ContainSingle().Which.FullyQualifiedErrorId.Should().StartWith("NuGetInvalidPackageInitScript");
        }

        [Theory]
        [InlineData("Missing")]
        [InlineData("Root@2.0.0")]
        [InlineData("Root@invalid")]
        [InlineData("@1.0.0")]
        public async Task ImportPackageInitScript_InvalidPackageProducesErrorAsync(string selector)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            fixture.InvokeScript($"Import-PackageInitScript -Packages '{selector}'");

            fixture.Errors.Should().ContainSingle();
            fixture.InvokeScript("$null -eq $global:InitOrder").Single().BaseObject.Should().Be(true);
        }

        [Theory]
        [InlineData("Get-PackageInitScript", "Root@")]
        [InlineData("Get-PackageInitScript", "Root@invalid")]
        [InlineData("Get-PackageInitScript", "@1.0.0")]
        [InlineData("Import-PackageInitScript", "Root@")]
        [InlineData("Import-PackageInitScript", "Root@invalid")]
        [InlineData("Import-PackageInitScript", "@1.0.0")]
        public async Task PackageInitScript_InvalidSelectorPreservesParserExceptionAsync(string command, string selector)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);
            var expected = Assert.Throws<ArgumentException>(() => PackageIdentity.Parse(selector));

            fixture.InvokeScript($"{command} -Packages '{selector}'");

            var error = fixture.Errors.Should().ContainSingle().Which;
            error.FullyQualifiedErrorId.Should().StartWith("NuGetPackageInitScriptNotFound");
            error.Exception.InnerException.Should().BeOfType<ArgumentException>()
                .Which.Message.Should().Be(expected.Message);
        }

        [Fact]
        public async Task ImportPackageInitScript_ParameterSetsAreExclusiveAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            Action invoke = () => fixture.InvokeScript(
                $"Import-PackageInitScript '{Escape(ScriptPath(context, "Root"))}' -Packages Root");

            invoke.Should().Throw<ParameterBindingException>();
            fixture.InvokeScript("$null -eq $global:InitOrder").Single().BaseObject.Should().Be(true);
        }

        [Theory]
        [InlineData("")]
        [InlineData(" -ErrorAction Stop")]
        public async Task ImportPackageInitScript_ScriptFailureRunsRemainingScriptsBeforeReportingErrorAsync(string options)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            File.WriteAllText(ScriptPath(context, "Dependency"),
                "$global:InitOrder += @('Dependency'); throw 'dependency init failed'");
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            var results = fixture.InvokeScript(
                $"try {{ Import-PackageInitScript{options}; 'unexpected success' }} catch {{ $_ }}");

            var error = results.Should().ContainSingle().Which.BaseObject.Should().BeOfType<ErrorRecord>().Subject;
            error.Exception.Message.Should().Contain("dependency init failed");
            error.FullyQualifiedErrorId.Should().Contain(nameof(ImportPackageInitScriptCommand));
            fixture.InvokeScript("$global:InitOrder").Select(result => result.BaseObject).Should().Equal("Dependency", "Root");
            fixture.InvokeScript("Get-InitGreeting").Single().BaseObject.Should().Be("hello");
            fixture.InvokeScript("Test-Path variable:__pc_args").Single().BaseObject.Should().Be(false);

            fixture.InvokeScript("Import-PackageInitScript");
            fixture.Errors.Should().BeEmpty();
            fixture.InvokeScript("$global:InitOrder").Select(result => result.BaseObject).Should().Equal("Dependency", "Root");
        }

        [Fact]
        public async Task ImportPackageInitScript_MultipleScriptFailuresReportsAllErrorsAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            File.WriteAllText(ScriptPath(context, "Dependency"),
                "$global:InitOrder += @('Dependency'); throw 'dependency init failed'");
            File.WriteAllText(ScriptPath(context, "Root"),
                "$global:InitOrder += @('Root'); throw 'root init failed'");
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            var results = fixture.InvokeScript("try { Import-PackageInitScript; 'unexpected success' } catch { $_ }");

            var error = results.Should().ContainSingle().Which.BaseObject.Should().BeOfType<ErrorRecord>().Subject;
            error.Exception.Message.Should().Contain("dependency init failed").And.Contain("root init failed");
        }

        [Fact]
        public async Task ImportPackageInitScript_AddsToolsPathToSessionPathAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);
            var toolsPath = Path.GetDirectoryName(ScriptPath(context, "Root"))!;

            fixture.InvokeScript("Import-PackageInitScript -Packages Root");

            fixture.Errors.Should().BeEmpty();
            ((string)fixture.InvokeScript("$env:PATH").Single().BaseObject).Split(Path.PathSeparator).Should().Contain(toolsPath);
            (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator).Should().NotContain(toolsPath);
        }

        [Theory]
        [InlineData(3)]
        [InlineData(4)]
        public async Task GetPackageInitScript_PackageReferenceUsesGlobalAndFallbackFoldersAsync(int assetsFileVersion)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            var root = new SimpleTestPackageContext("Root", "1.0.0");
            root.AddFile("tools/init.ps1", "$global:InitOrder += @('Root')");
            var dependency = new SimpleTestPackageContext("Dependency", "1.0.0");
            dependency.AddFile("tools/init.ps1", "$global:InitOrder += @('Dependency')");
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(context.UserPackagesFolder, PackageSaveMode.Defaultv3, root);
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(context.FallbackFolder, PackageSaveMode.Defaultv3, dependency);
            var lockFile = new LockFile
            {
                Version = assetsFileVersion,
                PackageSpec = new PackageSpec(new[]
                {
                    new TargetFrameworkInformation
                    {
                        FrameworkName = NuGetFramework.Parse("net10.0"),
                        TargetAlias = "net10.0"
                    }
                }),
                PackageFolders = new[]
                {
                    new LockFileItem(context.UserPackagesFolder),
                    new LockFileItem(context.FallbackFolder)
                },
                Libraries = new[]
                {
                    new LockFileLibrary { Name = root.Id, Version = NuGetVersion.Parse(root.Version), Type = LibraryType.Package },
                    new LockFileLibrary { Name = dependency.Id, Version = NuGetVersion.Parse(dependency.Version), Type = LibraryType.Package }
                },
                Targets = new[]
                {
                    new LockFileTarget
                    {
                        TargetFramework = NuGetFramework.Parse("net10.0"),
                        TargetAlias = "net10.0",
                        Name = "net10.0",
                        Libraries = new[]
                        {
                            new LockFileTargetLibrary
                            {
                                Name = root.Id, Version = NuGetVersion.Parse(root.Version), Type = LibraryType.Package,
                                Dependencies = new[] { new PackageDependency(dependency.Id, VersionRange.Parse("1.0.0")) }
                            },
                            new LockFileTargetLibrary { Name = dependency.Id, Version = NuGetVersion.Parse(dependency.Version), Type = LibraryType.Package }
                        }
                    }
                }
            };
            var assetsFile = Path.Combine(context.SolutionRoot, "project.assets.json");
            new LockFileFormat().Write(assetsFile, lockFile);
            var logger = new TestLogger();
            new LockFileFormat().Read(assetsFile, logger).Libraries.Should().HaveCount(2, logger.ShowErrors());
            var project = new Mock<BuildIntegratedNuGetProject>();
            project.Setup(project => project.GetAssetsFilePathOrNullAsync()).ReturnsAsync(assetsFile);
            _solutionManager.Setup(manager => manager.GetNuGetProjectsAsync()).ReturnsAsync(new[] { project.Object });
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            var scripts = fixture.InvokeScript("Get-PackageInitScript")
                .Select(result => (PowerShellPackageInitScript)result.BaseObject).ToList();

            fixture.Errors.Should().BeEmpty();
            project.Verify(project => project.GetAssetsFilePathOrNullAsync(), Times.Once);
            File.Exists(Path.Combine(context.UserPackagesFolder, "root", "1.0.0", "tools", "init.ps1")).Should().BeTrue();
            File.Exists(Path.Combine(context.FallbackFolder, "dependency", "1.0.0", "tools", "init.ps1")).Should().BeTrue();
            scripts.Select(script => script.FullName).Should().Equal(
                Path.Combine(context.FallbackFolder, "dependency", "1.0.0", "tools", "init.ps1"),
                Path.Combine(context.UserPackagesFolder, "root", "1.0.0", "tools", "init.ps1"));
            fixture.InvokeScript("$null -eq $global:InitOrder").Single().BaseObject.Should().Be(true);
            fixture.InvokeScript("Get-PackageInitScript | Import-PackageInitScript");
            fixture.Errors.Should().BeEmpty();
            fixture.InvokeScript("$global:InitOrder").Select(result => result.BaseObject).Should().Equal("Dependency", "Root");
        }

        [Theory]
        [InlineData("Get-PackageInitScript")]
        [InlineData("Get-PackageInitScript -Packages Root")]
        [InlineData("Get-PackageInitScript -Packages root,Root@2.0.0,Root")]
        public async Task GetPackageInitScript_MultipleVersionsListsAllMatchingScriptsAsync(string command)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            var first = new SimpleTestPackageContext("Root", "1.0.0");
            var second = new SimpleTestPackageContext("Root", "2.0.0");
            second.AddFile("tools/init.ps1", "throw 'must not run'");
            await SimpleTestPackageUtility.CreateFolderFeedPackagesConfigAsync(context.PackagesV2, second);
            SetInstalledPackages(first, second, new SimpleTestPackageContext("Dependency", "1.0.0"));
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            var matches = fixture.InvokeScript(command)
                .Select(result => (PowerShellPackageInitScript)result.BaseObject).ToList();

            fixture.Errors.Should().BeEmpty();
            matches.Should().HaveCount(command == "Get-PackageInitScript" ? 3 : 2);
            var rootScripts = matches.Where(script => script.Id == "Root").ToList();
            rootScripts.Select(script => script.Version).Should().BeEquivalentTo(
                new[] { NuGetVersion.Parse("1.0.0"), NuGetVersion.Parse("2.0.0") });
            rootScripts.Select(script => script.FullName).Should().BeEquivalentTo(
                ScriptPath(context, "Root"),
                Path.Combine(context.PackagesV2, "Root.2.0.0", "tools", "init.ps1"));
            var results = fixture.InvokeScript("Get-PackageInitScript -Packages Root@2.0.0");
            fixture.Errors.Should().BeEmpty();
            var script = (PowerShellPackageInitScript)results.Single().BaseObject;
            script.Version.Should().Be(NuGetVersion.Parse("2.0.0"));
            fixture.InvokeScript("$null -eq $global:InitOrder").Single().BaseObject.Should().Be(true);
        }

        [Theory]
        [InlineData("Import-PackageInitScript", new[] { "Dependency", "Root" })]
        [InlineData("Import-PackageInitScript -Packages Root@2.0.0", new string[0])]
        public async Task ImportPackageInitScript_MultipleVersionsImportsMatchingScriptsAsync(string command, string[] expectedInitOrder)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            var first = new SimpleTestPackageContext("Root", "1.0.0");
            var second = new SimpleTestPackageContext("Root", "2.0.0");
            second.AddFile("tools/init.ps1", "$global:ImportedVersion = '2.0.0'");
            await SimpleTestPackageUtility.CreateFolderFeedPackagesConfigAsync(context.PackagesV2, second);
            SetInstalledPackages(first, second, new SimpleTestPackageContext("Dependency", "1.0.0"));
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            fixture.InvokeScript(command);

            fixture.Errors.Should().BeEmpty();
            if (expectedInitOrder.Length == 0)
            {
                fixture.InvokeScript("$null -eq $global:InitOrder").Single().BaseObject.Should().Be(true);
            }
            else
            {
                fixture.InvokeScript("$global:InitOrder").Select(result => result.BaseObject).Should().Equal(expectedInitOrder);
            }
            fixture.InvokeScript("$global:ImportedVersion").Single().BaseObject.Should().Be("2.0.0");
        }

        [Fact]
        public async Task ImportPackageInitScript_RelativePathsResolveFromPowerShellLocationAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            fixture.InvokeScript($"Set-Location -LiteralPath '{Escape(context.PackagesV2)}'; Import-PackageInitScript '.\\Root.1.0.0\\tools\\init.ps1'");

            fixture.Errors.Should().BeEmpty();
            fixture.InvokeScript("$global:InitOrder").Single().BaseObject.Should().Be("Root");
        }

        [Fact]
        public async Task ImportPackageInitScript_ErrorActionStopPreventsExecutionAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            Action invoke = () => fixture.InvokeScript(
                "@(Get-PackageInitScript; 'not-an-installed-script') | Import-PackageInitScript -ErrorAction Stop");

            invoke.Should().Throw<RuntimeException>();
            fixture.InvokeScript("$null -eq $global:InitOrder").Single().BaseObject.Should().Be(true);
        }

        [Theory]
        [InlineData("Get-PackageInitScript")]
        [InlineData("Import-PackageInitScript")]
        public async Task PackageInitScript_NoInstalledScriptsIsNoOpAsync(string command)
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            SetInstalledPackages();
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            fixture.InvokeScript(command).Should().BeEmpty();

            fixture.Errors.Should().BeEmpty();
        }

        [Fact]
        public async Task ImportPackageInitScript_ReceivesLegacyArgumentsAndReturnsOutputAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            File.WriteAllText(ScriptPath(context, "Root"),
                "param($installPath, $toolsPath, $package, $project) $installPath; $toolsPath; $package.Id; $package.Version; $null -eq $project");
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            var results = fixture.InvokeScript("Import-PackageInitScript -Packages Root");

            fixture.Errors.Should().BeEmpty();
            results.Select(result => result.BaseObject).Should().Equal(
                Path.GetDirectoryName(Path.GetDirectoryName(ScriptPath(context, "Root"))!)!,
                Path.GetDirectoryName(ScriptPath(context, "Root"))!,
                "Root", "1.0.0", true);
        }

        [Fact]
        public async Task GetPackageInitScript_NoSolutionProducesErrorAsync()
        {
            using var context = new SimpleTestPathContext();
            await SetupPackagesAsync(context);
            _solutionManager.SetupGet(manager => manager.IsSolutionOpen).Returns(false);
            using var fixture = new CmdletRunspaceFixture(context.PackageSource);

            Action invoke = () => fixture.InvokeScript("Get-PackageInitScript");

            invoke.Should().Throw<RuntimeException>();
        }

        private async Task SetupPackagesAsync(SimpleTestPathContext context)
        {
            var dependency = new SimpleTestPackageContext("Dependency", "1.0.0");
            dependency.AddFile("tools/init.ps1", "$global:InitOrder += @('Dependency')");
            var root = new SimpleTestPackageContext("Root", "1.0.0");
            root.Dependencies.Add(dependency);
            root.AddFile("tools/init.ps1",
                "$global:InitOrder += @('Root'); function global:Get-InitGreeting { 'hello' }");
            root.AddFile("tools/install.ps1", "throw 'install script must not run'");
            root.AddFile("tools/uninstall.ps1", "throw 'uninstall script must not run'");
            var noScript = new SimpleTestPackageContext("NoScript", "1.0.0");
            noScript.AddFile("tools/net45/init.ps1", "throw 'framework-specific init must not run'");
            await SimpleTestPackageUtility.CreateFolderFeedPackagesConfigAsync(context.PackagesV2, root, dependency, noScript);

            var settings = Settings.LoadDefaultSettings(context.WorkingDirectory);
            settings.AddOrUpdate("config", new AddItem("repositoryPath", context.PackagesV2));
            _componentModel.Setup(model => model.GetService<ISettings>()).Returns(settings);
            _componentModel.Setup(model => model.GetService<ISourceRepositoryProvider>()).Returns(
                TestSourceRepositoryUtility.CreateSourceRepositoryProvider(new PackageSource(context.PackageSource)));
            _solutionManager.SetupGet(manager => manager.SolutionDirectory).Returns(context.SolutionRoot);
            _solutionManager.Setup(manager => manager.GetSolutionDirectoryAsync()).ReturnsAsync(context.SolutionRoot);
            SetInstalledPackages(root, dependency, noScript);
        }

        private void SetInstalledPackages(params SimpleTestPackageContext[] packages)
        {
            var project = new Mock<NuGetProject>(new Dictionary<string, object>
            {
                { NuGetProjectMetadataKeys.Name, "TestProject" },
                { NuGetProjectMetadataKeys.TargetFramework, NuGetFramework.AnyFramework }
            });
            project.Setup(project => project.GetInstalledPackagesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(packages.Select(package =>
                    new PackageReference(new PackageIdentity(package.Id, NuGetVersion.Parse(package.Version)), NuGetFramework.AnyFramework)));
            // The same package referenced by multiple projects must only be discovered once.
            _solutionManager.Setup(manager => manager.GetNuGetProjectsAsync()).ReturnsAsync(new[] { project.Object, project.Object });
        }

        private static string ScriptPath(SimpleTestPathContext context, string id) =>
            Path.Combine(context.PackagesV2, id + ".1.0.0", "tools", "init.ps1");

        private static string Escape(string path) => path.Replace("'", "''");

        public Task<object?> GetServiceAsync(Type serviceType) => Task.FromResult<object?>(null);
    }
}
