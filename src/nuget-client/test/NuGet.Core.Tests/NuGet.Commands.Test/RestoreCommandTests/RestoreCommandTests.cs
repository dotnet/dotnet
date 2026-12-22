// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable disable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Internal.NuGet.Testing.SignedPackages;
using Moq;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.DependencyResolver;
using NuGet.Frameworks;
using NuGet.LibraryModel;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Packaging.Signing;
using NuGet.ProjectModel;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Protocol.Test;
using NuGet.Repositories;
using NuGet.RuntimeModel;
using NuGet.Test.Utility;
using NuGet.Versioning;
using Test.Utility;
using Test.Utility.Commands;
using Test.Utility.ProjectManagement;
using Xunit;

namespace NuGet.Commands.Test.RestoreCommandTests
{
    [Collection(nameof(NotThreadSafeResourceCollection))]
    public class RestoreCommandTests
    {
        private static SignedPackageVerifierSettings DefaultSettings = SignedPackageVerifierSettings.GetDefault(TestEnvironmentVariableReader.EmptyInstance);

        [Fact]
        public async Task RestoreCommand_WithAnalyzerAssetsEnabled_WritesIdentifiedAnalyzerAssetsAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                await result.CommitAsync(logger, CancellationToken.None);

                var targetLibrary = GetAnalyzerTargetLibrary(result.LockFile, package.Id);
                var analyzerAssets = GetAnalyzerAssetPaths(targetLibrary);

                Assert.Equal(
                    new[]
                    {
                        "analyzers/dotnet/NeutralAnalyzer.dll",
                        "analyzers/dotnet/cs/CSharpAnalyzer.dll",
                        "analyzers/dotnet/foo/UnknownFolderAnalyzer.dll",
                        "analyzers/dotnet/fs/FSharpAnalyzer.dll",
                        "analyzers/dotnet/vb/VisualBasicAnalyzer.dll",
                    },
                    analyzerAssets);

                var assetsFile = File.ReadAllText(result.LockFilePath);
                assetsFile.Should().Contain(@"""analyzers"": {");

                // Each analyzer carries the codeLanguage derived from its path ("any" when language-agnostic),
                // mirroring how content files carry codeLanguage metadata.
                AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/NeutralAnalyzer.dll", codeLanguage: "any");
                AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/cs/CSharpAnalyzer.dll", codeLanguage: "cs");
                AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/foo/UnknownFolderAnalyzer.dll", codeLanguage: "any");
                AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/fs/FSharpAnalyzer.dll", codeLanguage: "fs");
                AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/vb/VisualBasicAnalyzer.dll", codeLanguage: "vb");

                assetsFile.Should().Contain(@"""codeLanguage"": ""cs""");
                assetsFile.Should().Contain(@"""codeLanguage"": ""any""");
            }
        }

        [Fact]
        public async Task RestoreCommand_WithAnalyzerAssetsEnabled_HonorsAnalyzersForAllFrameworksAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                // Analyzer assets are a project-wide opt-in. In a multi-targeted project, when the project
                // opts in, analyzers are honored for every target framework.
                var net80 = new TargetFrameworkInformation
                {
                    FrameworkName = NuGetFramework.Parse("net8.0"),
                    Dependencies = [CreateAnalyzerPackageDependency(package.Id, LibraryIncludeFlags.All, suppressParent: null)],
                };
                var net90 = new TargetFrameworkInformation
                {
                    FrameworkName = NuGetFramework.Parse("net9.0"),
                    Dependencies = [CreateAnalyzerPackageDependency(package.Id, LibraryIncludeFlags.All, suppressParent: null)],
                };

                var packageSpec = PackageReferenceSpecBuilder.Create("AnalyzerProject", projectDirectory)
                    .WithTargetFrameworks([net80, net90])
                    .Build()
                    .WithTestRestoreMetadata();
                packageSpec.RestoreMetadata.RestoreEnableAnalyzerAssets = true;

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                await result.CommitAsync(logger, CancellationToken.None);

                var net80Library = result.LockFile.GetTarget(NuGetFramework.Parse("net8.0"), runtimeIdentifier: null)
                    .Libraries.Single(library => library.Name == package.Id);
                var net90Library = result.LockFile.GetTarget(NuGetFramework.Parse("net9.0"), runtimeIdentifier: null)
                    .Libraries.Single(library => library.Name == package.Id);

                AssertAnalyzerAssetsSelected(net80Library);
                AssertAnalyzerAssetsSelected(net90Library);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithAnalyzerAssetsEnabled_EmitsAnalyzerAssetsTelemetryAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);

                // Set up telemetry capture *after* package creation, which also emits telemetry.
                var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
                var telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
                telemetryService
                    .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                    .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));
                TelemetryActivity.NuGetTelemetryService = telemetryService.Object;

                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));
                projectInformationEvent["AnalyzerAssets.Enabled"].Should().Be(true);
                // The analyzer package's analyzers all apply, so nothing is excluded.
                projectInformationEvent["AnalyzerAssets.Excluded"].Should().Be(false);
                projectInformationEvent["AnalyzerAssets.PackagesWithAnalyzers.Count"].Should().Be(1);
                projectInformationEvent["AnalyzerAssets.PackagesWithExcludedAnalyzers.Count"].Should().Be(0);
                projectInformationEvent["AnalyzerAssets.ExcludedByPrivateAssets.Count"].Should().Be(0);
                projectInformationEvent["AnalyzerAssets.ExcludedByExcludeAssets.Count"].Should().Be(0);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithAnalyzerAssetsDisabled_StillEmitsAnalyzerAssetsTelemetryAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: false);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);

                // Set up telemetry capture *after* package creation, which also emits telemetry.
                var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
                var telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
                telemetryService
                    .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                    .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));
                TelemetryActivity.NuGetTelemetryService = telemetryService.Object;

                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));
                // The feature is off, but the blast-radius data is still reported so the impact of enabling
                // it by default can be measured. Nothing is filtered here.
                projectInformationEvent["AnalyzerAssets.Enabled"].Should().Be(false);
                projectInformationEvent["AnalyzerAssets.PackagesWithAnalyzers.Count"].Should().Be(1);
                projectInformationEvent["AnalyzerAssets.Excluded"].Should().Be(false);
                projectInformationEvent["AnalyzerAssets.PackagesWithExcludedAnalyzers.Count"].Should().Be(0);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithExcludeAssetsAnalyzers_EmitsExcludedByExcludeAssetsTelemetryAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true,
                    includeType: LibraryIncludeFlags.All & ~LibraryIncludeFlags.Analyzers);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);

                var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
                var telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
                telemetryService
                    .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                    .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));
                TelemetryActivity.NuGetTelemetryService = telemetryService.Object;

                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));
                // ExcludeAssets="analyzers" on the project's own reference filters the package's analyzers.
                projectInformationEvent["AnalyzerAssets.Excluded"].Should().Be(true);
                projectInformationEvent["AnalyzerAssets.PackagesWithAnalyzers.Count"].Should().Be(1);
                projectInformationEvent["AnalyzerAssets.PackagesWithExcludedAnalyzers.Count"].Should().Be(1);
                projectInformationEvent["AnalyzerAssets.ExcludedByExcludeAssets.Count"].Should().Be(1);
                projectInformationEvent["AnalyzerAssets.ExcludedByPrivateAssets.Count"].Should().Be(0);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithPrivateAssetsAnalyzersOnTransitiveProjectReference_EmitsExcludedByPrivateAssetsTelemetryAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var libraryDirectory = Path.Combine(pathContext.SolutionRoot, "Library");
                Directory.CreateDirectory(libraryDirectory);

                var appDirectory = Path.Combine(pathContext.SolutionRoot, "App");
                Directory.CreateDirectory(appDirectory);

                var librarySpec = CreateAnalyzerPackageSpec(
                    libraryDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true,
                    suppressParent: LibraryIncludeFlags.Analyzers,
                    projectName: "Library");

                var appSpec = CreateAnalyzerProjectSpec(
                        "App",
                        appDirectory,
                        ImmutableArray<LibraryDependency>.Empty,
                        restoreEnableAnalyzerAssets: true)
                    .WithTestProjectReference(librarySpec);

                var libraryLogger = new TestLogger();
                var libraryRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, libraryLogger, librarySpec);
                var libraryRestoreCommand = new RestoreCommand(libraryRequest);

                // Restore the library first; only the app restore telemetry is captured below.
                var libraryResult = await libraryRestoreCommand.ExecuteAsync();
                libraryResult.Success.Should().BeTrue(because: libraryLogger.ShowMessages());

                var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
                var telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
                telemetryService
                    .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                    .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));
                TelemetryActivity.NuGetTelemetryService = telemetryService.Object;

                var appLogger = new TestLogger();
                var appRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, appLogger, appSpec, librarySpec);
                var appRestoreCommand = new RestoreCommand(appRequest);

                // Act
                var appResult = await appRestoreCommand.ExecuteAsync();

                // Assert
                appResult.Success.Should().BeTrue(because: appLogger.ShowMessages());

                var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));
                // The analyzers flow transitively through the Library project reference, where PrivateAssets="analyzers"
                // (the default) suppresses them for the consuming App.
                projectInformationEvent["AnalyzerAssets.Excluded"].Should().Be(true);
                projectInformationEvent["AnalyzerAssets.PackagesWithAnalyzers.Count"].Should().Be(1);
                projectInformationEvent["AnalyzerAssets.PackagesWithExcludedAnalyzers.Count"].Should().Be(1);
                projectInformationEvent["AnalyzerAssets.ExcludedByPrivateAssets.Count"].Should().Be(1);
                projectInformationEvent["AnalyzerAssets.ExcludedByExcludeAssets.Count"].Should().Be(0);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithCSharpSourceGeneratorAnalyzerDll_WritesAnalyzerAssetAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                package.AddFile("analyzers/dotnet/cs/SourceGenerator.dll");
                package.AddFile("analyzers/dotnet/vb/VisualBasicSourceGenerator.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                var targetLibrary = GetAnalyzerTargetLibrary(result.LockFile, package.Id);

                Assert.Equal(
                    new[]
                    {
                        "analyzers/dotnet/NeutralAnalyzer.dll",
                        "analyzers/dotnet/cs/CSharpAnalyzer.dll",
                        "analyzers/dotnet/cs/SourceGenerator.dll",
                        "analyzers/dotnet/foo/UnknownFolderAnalyzer.dll",
                        "analyzers/dotnet/fs/FSharpAnalyzer.dll",
                        "analyzers/dotnet/vb/VisualBasicAnalyzer.dll",
                        "analyzers/dotnet/vb/VisualBasicSourceGenerator.dll",
                    },
                    GetAnalyzerAssetPaths(targetLibrary));
            }
        }

        [Fact]
        public async Task RestoreCommand_WithAnalyzerAssetsDisabled_DoesNotWriteAnalyzerAssetsAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: false);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                await result.CommitAsync(logger, CancellationToken.None);

                var targetLibrary = GetAnalyzerTargetLibrary(result.LockFile, package.Id);
                Assert.Empty(targetLibrary.AnalyzerAssets);

                var assetsFile = File.ReadAllText(result.LockFilePath);
                assetsFile.Should().NotContain(@"""analyzers"": {");
            }
        }

        [Fact]
        public async Task RestoreCommand_WithExcludeAssetsAnalyzers_WritesAnalyzerAssetsPlaceholderAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true,
                    includeType: LibraryIncludeFlags.All & ~LibraryIncludeFlags.Analyzers);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                await result.CommitAsync(logger, CancellationToken.None);

                var targetLibrary = GetAnalyzerTargetLibrary(result.LockFile, package.Id);
                AssertAnalyzerAssetsExcluded(targetLibrary);

                var assetsFile = File.ReadAllText(result.LockFilePath);
                assetsFile.Should().Contain(@"""analyzers"": {");
                assetsFile.Should().Contain(@"""analyzers/dotnet/_._"": {}");
                assetsFile.Should().NotContain(@"""analyzers/dotnet/NeutralAnalyzer.dll"": {}");
                assetsFile.Should().NotContain(@"""analyzers/dotnet/cs/CSharpAnalyzer.dll"": {}");
            }
        }

        [Fact]
        public async Task RestoreCommand_WithIncludeAssetsCompileAndRuntime_WritesAnalyzerAssetsPlaceholderAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true,
                    includeType: LibraryIncludeFlags.Compile | LibraryIncludeFlags.Runtime);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                await result.CommitAsync(logger, CancellationToken.None);

                var targetLibrary = GetAnalyzerTargetLibrary(result.LockFile, package.Id);
                AssertAnalyzerAssetsExcluded(targetLibrary);

                var assetsFile = File.ReadAllText(result.LockFilePath);
                assetsFile.Should().Contain(@"""analyzers"": {");
                assetsFile.Should().Contain(@"""analyzers/dotnet/_._"": {}");
                assetsFile.Should().NotContain(@"""analyzers/dotnet/NeutralAnalyzer.dll"": {}");
                assetsFile.Should().NotContain(@"""analyzers/dotnet/cs/CSharpAnalyzer.dll"": {}");
            }
        }

        [Fact]
        public async Task RestoreCommand_WithPrivateAssetsAnalyzersOnTransitiveProjectReference_DoesNotFlowAnalyzerAssetsAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var libraryDirectory = Path.Combine(pathContext.SolutionRoot, "Library");
                Directory.CreateDirectory(libraryDirectory);

                var appDirectory = Path.Combine(pathContext.SolutionRoot, "App");
                Directory.CreateDirectory(appDirectory);

                var librarySpec = CreateAnalyzerPackageSpec(
                    libraryDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true,
                    suppressParent: LibraryIncludeFlags.Analyzers,
                    projectName: "Library");

                var appSpec = CreateAnalyzerProjectSpec(
                        "App",
                        appDirectory,
                        ImmutableArray<LibraryDependency>.Empty,
                        restoreEnableAnalyzerAssets: true)
                    .WithTestProjectReference(librarySpec);

                var libraryLogger = new TestLogger();
                var libraryRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, libraryLogger, librarySpec);
                var libraryRestoreCommand = new RestoreCommand(libraryRequest);

                var appLogger = new TestLogger();
                var appRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, appLogger, appSpec, librarySpec);
                var appRestoreCommand = new RestoreCommand(appRequest);

                // Act
                var libraryResult = await libraryRestoreCommand.ExecuteAsync();
                var appResult = await appRestoreCommand.ExecuteAsync();

                // Assert
                libraryResult.Success.Should().BeTrue(because: libraryLogger.ShowMessages());
                appResult.Success.Should().BeTrue(because: appLogger.ShowMessages());

                var libraryTargetLibrary = GetAnalyzerTargetLibrary(libraryResult.LockFile, package.Id);
                AssertAnalyzerAssetsSelected(libraryTargetLibrary);

                var appTargetLibrary = GetAnalyzerTargetLibrary(appResult.LockFile, package.Id);
                AssertAnalyzerAssetsExcluded(appTargetLibrary);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithTransitiveAnalyzerPackage_WritesTransitiveAnalyzerAssetsAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var parentPackage = CreateAnalyzerPackageContext("ParentPackage");
                var transitivePackage = CreateAnalyzerPackageContext("TransitiveAnalyzerPackage");
                parentPackage.Dependencies.Add(transitivePackage);

                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, parentPackage);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, transitivePackage);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    parentPackage.Id,
                    restoreEnableAnalyzerAssets: true);

                var logger = new TestLogger();
                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                var parentTargetLibrary = GetAnalyzerTargetLibrary(result.LockFile, parentPackage.Id);
                AssertAnalyzerAssetsSelected(parentTargetLibrary);

                var transitiveTargetLibrary = GetAnalyzerTargetLibrary(result.LockFile, transitivePackage.Id);
                AssertAnalyzerAssetsSelected(transitiveTargetLibrary);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithExcludeAssetsAnalyzersOnTransitivePackage_WritesPlaceholdersAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var parentPackage = CreateAnalyzerPackageContext("ParentPackage");
                var transitivePackage = CreateAnalyzerPackageContext("TransitiveAnalyzerPackage");
                parentPackage.Dependencies.Add(transitivePackage);

                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, parentPackage);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, transitivePackage);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    parentPackage.Id,
                    restoreEnableAnalyzerAssets: true,
                    includeType: LibraryIncludeFlags.All & ~LibraryIncludeFlags.Analyzers);

                var logger = new TestLogger();
                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                var parentTargetLibrary = GetAnalyzerTargetLibrary(result.LockFile, parentPackage.Id);
                AssertAnalyzerAssetsExcluded(parentTargetLibrary);

                var transitiveTargetLibrary = GetAnalyzerTargetLibrary(result.LockFile, transitivePackage.Id);
                AssertAnalyzerAssetsExcluded(transitiveTargetLibrary);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithAnalyzerPackageThroughProjectReference_DoesNotFlowAnalyzerAssetsAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var libraryDirectory = Path.Combine(pathContext.SolutionRoot, "Library");
                Directory.CreateDirectory(libraryDirectory);

                var appDirectory = Path.Combine(pathContext.SolutionRoot, "App");
                Directory.CreateDirectory(appDirectory);

                var librarySpec = CreateAnalyzerPackageSpec(
                    libraryDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true,
                    projectName: "Library");

                var appSpec = CreateAnalyzerProjectSpec(
                        "App",
                        appDirectory,
                        ImmutableArray<LibraryDependency>.Empty,
                        restoreEnableAnalyzerAssets: true)
                    .WithTestProjectReference(librarySpec);

                var libraryLogger = new TestLogger();
                var libraryRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, libraryLogger, librarySpec);
                var libraryRestoreCommand = new RestoreCommand(libraryRequest);

                var appLogger = new TestLogger();
                var appRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, appLogger, appSpec, librarySpec);
                var appRestoreCommand = new RestoreCommand(appRequest);

                // Act
                var libraryResult = await libraryRestoreCommand.ExecuteAsync();
                var appResult = await appRestoreCommand.ExecuteAsync();

                // Assert
                libraryResult.Success.Should().BeTrue(because: libraryLogger.ShowMessages());
                appResult.Success.Should().BeTrue(because: appLogger.ShowMessages());

                var libraryTargetLibrary = GetAnalyzerTargetLibrary(libraryResult.LockFile, package.Id);
                AssertAnalyzerAssetsSelected(libraryTargetLibrary);

                var appTargetLibrary = GetAnalyzerTargetLibrary(appResult.LockFile, package.Id);
                AssertAnalyzerAssetsExcluded(appTargetLibrary);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithProjectReferencePrivateAssetsWithoutAnalyzers_FlowsAnalyzerAssetsAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var libraryDirectory = Path.Combine(pathContext.SolutionRoot, "Library");
                Directory.CreateDirectory(libraryDirectory);

                var appDirectory = Path.Combine(pathContext.SolutionRoot, "App");
                Directory.CreateDirectory(appDirectory);

                var nonAnalyzerPrivateAssets = LibraryIncludeFlags.Build | LibraryIncludeFlags.ContentFiles;
                var librarySpec = CreateAnalyzerPackageSpec(
                    libraryDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true,
                    suppressParent: nonAnalyzerPrivateAssets,
                    projectName: "Library");

                var appSpec = CreateAnalyzerProjectSpec(
                        "App",
                        appDirectory,
                        ImmutableArray<LibraryDependency>.Empty,
                        restoreEnableAnalyzerAssets: true)
                    .WithTestProjectReference(librarySpec, nonAnalyzerPrivateAssets);

                var libraryLogger = new TestLogger();
                var libraryRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, libraryLogger, librarySpec);
                var libraryRestoreCommand = new RestoreCommand(libraryRequest);

                var appLogger = new TestLogger();
                var appRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, appLogger, appSpec, librarySpec);
                var appRestoreCommand = new RestoreCommand(appRequest);

                // Act
                var libraryResult = await libraryRestoreCommand.ExecuteAsync();
                var appResult = await appRestoreCommand.ExecuteAsync();

                // Assert
                libraryResult.Success.Should().BeTrue(because: libraryLogger.ShowMessages());
                appResult.Success.Should().BeTrue(because: appLogger.ShowMessages());

                var libraryTargetLibrary = GetAnalyzerTargetLibrary(libraryResult.LockFile, package.Id);
                AssertAnalyzerAssetsSelected(libraryTargetLibrary);

                var appTargetLibrary = GetAnalyzerTargetLibrary(appResult.LockFile, package.Id);
                AssertAnalyzerAssetsSelected(appTargetLibrary);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithProjectReferencePackageExcludeAssetsAnalyzers_WritesPlaceholdersAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var libraryDirectory = Path.Combine(pathContext.SolutionRoot, "Library");
                Directory.CreateDirectory(libraryDirectory);

                var appDirectory = Path.Combine(pathContext.SolutionRoot, "App");
                Directory.CreateDirectory(appDirectory);

                var librarySpec = CreateAnalyzerPackageSpec(
                    libraryDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true,
                    includeType: LibraryIncludeFlags.All & ~LibraryIncludeFlags.Analyzers,
                    projectName: "Library");

                var appSpec = CreateAnalyzerProjectSpec(
                        "App",
                        appDirectory,
                        ImmutableArray<LibraryDependency>.Empty,
                        restoreEnableAnalyzerAssets: true)
                    .WithTestProjectReference(librarySpec);

                var libraryLogger = new TestLogger();
                var libraryRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, libraryLogger, librarySpec);
                var libraryRestoreCommand = new RestoreCommand(libraryRequest);

                var appLogger = new TestLogger();
                var appRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, appLogger, appSpec, librarySpec);
                var appRestoreCommand = new RestoreCommand(appRequest);

                // Act
                var libraryResult = await libraryRestoreCommand.ExecuteAsync();
                var appResult = await appRestoreCommand.ExecuteAsync();

                // Assert
                libraryResult.Success.Should().BeTrue(because: libraryLogger.ShowMessages());
                appResult.Success.Should().BeTrue(because: appLogger.ShowMessages());

                var libraryTargetLibrary = GetAnalyzerTargetLibrary(libraryResult.LockFile, package.Id);
                AssertAnalyzerAssetsExcluded(libraryTargetLibrary);

                var appTargetLibrary = GetAnalyzerTargetLibrary(appResult.LockFile, package.Id);
                AssertAnalyzerAssetsExcluded(appTargetLibrary);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithCompilerVersionAnalyzers_FlowsCompilerApiVersionMetadataAcrossProjectReferenceAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var package = new SimpleTestPackageContext("CompilerAnalyzerPackage")
                {
                    UseDefaultRuntimeAssemblies = false,
                };
                package.AddFile("analyzers/dotnet/cs/CSharpAnalyzer.dll");
                package.AddFile("analyzers/dotnet/roslyn4.0/cs/RoslynAnalyzer.dll");
                package.AddFile("lib/netstandard2.0/Package.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var libraryDirectory = Path.Combine(pathContext.SolutionRoot, "Library");
                Directory.CreateDirectory(libraryDirectory);

                var appDirectory = Path.Combine(pathContext.SolutionRoot, "App");
                Directory.CreateDirectory(appDirectory);

                // PrivateAssets without analyzers so the analyzers flow across the project reference.
                var nonAnalyzerPrivateAssets = LibraryIncludeFlags.Build | LibraryIncludeFlags.ContentFiles;
                var librarySpec = CreateAnalyzerPackageSpec(
                    libraryDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true,
                    suppressParent: nonAnalyzerPrivateAssets,
                    projectName: "Library");

                var appSpec = CreateAnalyzerProjectSpec(
                        "App",
                        appDirectory,
                        ImmutableArray<LibraryDependency>.Empty,
                        restoreEnableAnalyzerAssets: true)
                    .WithTestProjectReference(librarySpec, nonAnalyzerPrivateAssets);

                var libraryLogger = new TestLogger();
                var libraryRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, libraryLogger, librarySpec);
                var libraryRestoreCommand = new RestoreCommand(libraryRequest);

                var appLogger = new TestLogger();
                var appRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, appLogger, appSpec, librarySpec);
                var appRestoreCommand = new RestoreCommand(appRequest);

                // Act
                var libraryResult = await libraryRestoreCommand.ExecuteAsync();
                var appResult = await appRestoreCommand.ExecuteAsync();

                // Assert
                libraryResult.Success.Should().BeTrue(because: libraryLogger.ShowMessages());
                appResult.Success.Should().BeTrue(because: appLogger.ShowMessages());

                // The compiler-version metadata is preserved on the analyzers that flow into the consuming project.
                var appTargetLibrary = GetAnalyzerTargetLibrary(appResult.LockFile, package.Id);
                Assert.Equal(
                    new[]
                    {
                        "analyzers/dotnet/cs/CSharpAnalyzer.dll",
                        "analyzers/dotnet/roslyn4.0/cs/RoslynAnalyzer.dll",
                    },
                    GetAnalyzerAssetPaths(appTargetLibrary));
                AssertAnalyzerMetadata(appTargetLibrary, "analyzers/dotnet/cs/CSharpAnalyzer.dll", codeLanguage: "cs");
                AssertAnalyzerMetadata(appTargetLibrary, "analyzers/dotnet/roslyn4.0/cs/RoslynAnalyzer.dll", codeLanguage: "cs", compilerApiVersion: "roslyn4.0");
            }
        }

        [Fact]
        public async Task RestoreCommand_WithThreeHopProjectReferenceChain_FlowsAnalyzerAssetsToRootAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                // App -> Library2 -> Library1 -> analyzer package
                var package = CreateAnalyzerPackageContext("AnalyzerPackage");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var library1Directory = Path.Combine(pathContext.SolutionRoot, "Library1");
                var library2Directory = Path.Combine(pathContext.SolutionRoot, "Library2");
                var appDirectory = Path.Combine(pathContext.SolutionRoot, "App");
                Directory.CreateDirectory(library1Directory);
                Directory.CreateDirectory(library2Directory);
                Directory.CreateDirectory(appDirectory);

                // PrivateAssets without analyzers at every hop so the analyzers flow all the way to the root.
                var nonAnalyzerPrivateAssets = LibraryIncludeFlags.Build | LibraryIncludeFlags.ContentFiles;

                var library1Spec = CreateAnalyzerPackageSpec(
                    library1Directory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true,
                    suppressParent: nonAnalyzerPrivateAssets,
                    projectName: "Library1");

                var library2Spec = CreateAnalyzerProjectSpec(
                        "Library2",
                        library2Directory,
                        ImmutableArray<LibraryDependency>.Empty,
                        restoreEnableAnalyzerAssets: true)
                    .WithTestProjectReference(library1Spec, nonAnalyzerPrivateAssets);

                var appSpec = CreateAnalyzerProjectSpec(
                        "App",
                        appDirectory,
                        ImmutableArray<LibraryDependency>.Empty,
                        restoreEnableAnalyzerAssets: true)
                    .WithTestProjectReference(library2Spec, nonAnalyzerPrivateAssets);

                var appLogger = new TestLogger();
                var appRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, appLogger, appSpec, library2Spec, library1Spec);
                var appRestoreCommand = new RestoreCommand(appRequest);

                // Act
                var appResult = await appRestoreCommand.ExecuteAsync();

                // Assert
                appResult.Success.Should().BeTrue(because: appLogger.ShowMessages());

                // The analyzer package is a 3-hop transitive dependency; its analyzers (with metadata) reach the root.
                var appTargetLibrary = GetAnalyzerTargetLibrary(appResult.LockFile, package.Id);
                AssertAnalyzerAssetsSelected(appTargetLibrary);
            }
        }

        [Fact]
        public async Task RestoreCommand_WithAnalyzerTargetFrameworkAndArchitectureSegments_WritesIdentifiedAnalyzerAssetsAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = new SimpleTestPackageContext("AnalyzerPackage")
                {
                    UseDefaultRuntimeAssemblies = false,
                };
                package.AddFile("analyzers/dotnet8.0/TargetFrameworkAnalyzer.dll");
                package.AddFile("analyzers/dotnet8.0/cs/TargetFrameworkCSharpAnalyzer.dll");
                package.AddFile("analyzers/dotnet8.0/x64/TargetFrameworkArchitectureAnalyzer.dll");
                package.AddFile("analyzers/dotnet8.0/x64/cs/TargetFrameworkArchitectureCSharpAnalyzer.dll");
                package.AddFile("analyzers/dotnet/roslyn4.0/cs/CompilerApiVersionCSharpAnalyzer.dll");
                package.AddFile("analyzers/dotnet/x64/ArchitectureAnalyzer.dll");
                package.AddFile("analyzers/dotnet/x64/cs/ArchitectureCSharpAnalyzer.dll");
                package.AddFile("analyzers/dotnet/x64/vb/ArchitectureVisualBasicAnalyzer.dll");
                package.AddFile("analyzers/dotnet8.x/InvalidTargetFrameworkAnalyzer.dll");
                package.AddFile("analyzers/dotnet/foo/InvalidArchitectureAnalyzer.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                var targetLibrary = GetAnalyzerTargetLibrary(result.LockFile, package.Id);

                Assert.Equal(
                    new[]
                    {
                        "analyzers/dotnet/foo/InvalidArchitectureAnalyzer.dll",
                        "analyzers/dotnet/roslyn4.0/cs/CompilerApiVersionCSharpAnalyzer.dll",
                        "analyzers/dotnet/x64/ArchitectureAnalyzer.dll",
                        "analyzers/dotnet/x64/cs/ArchitectureCSharpAnalyzer.dll",
                        "analyzers/dotnet/x64/vb/ArchitectureVisualBasicAnalyzer.dll",
                        "analyzers/dotnet8.0/TargetFrameworkAnalyzer.dll",
                        "analyzers/dotnet8.0/cs/TargetFrameworkCSharpAnalyzer.dll",
                        "analyzers/dotnet8.0/x64/TargetFrameworkArchitectureAnalyzer.dll",
                        "analyzers/dotnet8.0/x64/cs/TargetFrameworkArchitectureCSharpAnalyzer.dll",
                        "analyzers/dotnet8.x/InvalidTargetFrameworkAnalyzer.dll",
                    },
                    GetAnalyzerAssetPaths(targetLibrary));

                // The compiler version ('roslynX.Y') and language segments are captured as metadata.
                AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/roslyn4.0/cs/CompilerApiVersionCSharpAnalyzer.dll", codeLanguage: "cs", compilerApiVersion: "roslyn4.0");
                AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/x64/cs/ArchitectureCSharpAnalyzer.dll", codeLanguage: "cs");
                AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/x64/vb/ArchitectureVisualBasicAnalyzer.dll", codeLanguage: "vb");
                AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/foo/InvalidArchitectureAnalyzer.dll", codeLanguage: "any");
                AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet8.0/TargetFrameworkAnalyzer.dll", codeLanguage: "any");
            }
        }

        [Fact]
        public async Task RestoreCommand_WithAnalyzerTargetOmitted_WritesIdentifiedAnalyzerAssetsAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = new SimpleTestPackageContext("AnalyzerPackage")
                {
                    UseDefaultRuntimeAssemblies = false,
                };
                package.AddFile("analyzers/NeutralAnalyzer.dll");
                package.AddFile("analyzers/x64/ArchitectureAnalyzer.dll");
                package.AddFile("analyzers/x64/cs/ArchitectureCSharpAnalyzer.dll");
                package.AddFile("analyzers/cs/CSharpAnalyzer.dll");
                package.AddFile("analyzers/vb/VisualBasicAnalyzer.dll");
                package.AddFile("analyzers/cs/CSharpAnalyzer.resources.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                var targetLibrary = GetAnalyzerTargetLibrary(result.LockFile, package.Id);

                Assert.Equal(
                    new[]
                    {
                        "analyzers/NeutralAnalyzer.dll",
                        "analyzers/cs/CSharpAnalyzer.dll",
                        "analyzers/vb/VisualBasicAnalyzer.dll",
                        "analyzers/x64/ArchitectureAnalyzer.dll",
                        "analyzers/x64/cs/ArchitectureCSharpAnalyzer.dll",
                    },
                    GetAnalyzerAssetPaths(targetLibrary));
            }
        }

        [Fact]
        public async Task RestoreCommand_WithDeeplyNestedAnalyzers_WritesAllAnalyzerAssetsRegardlessOfDepthAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = new SimpleTestPackageContext("AnalyzerPackage")
                {
                    UseDefaultRuntimeAssemblies = false,
                };
                package.AddFile("analyzers/dotnet/cs/Analyzer.dll");
                package.AddFile("analyzers/dotnet/roslyn4.0/x64/cs/nested/TooDeepAnalyzer.dll");
                package.AddFile("analyzers/a/b/c/d/e/f/g/VeryDeepAnalyzer.dll");
                package.AddFile("analyzers/dotnet/cs/nested/Localized.resources.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                var targetLibrary = GetAnalyzerTargetLibrary(result.LockFile, package.Id);

                // All analyzer assemblies are included at any depth (matching the SDK), while satellite
                // '.resources.dll' assemblies are excluded.
                Assert.Equal(
                    new[]
                    {
                        "analyzers/a/b/c/d/e/f/g/VeryDeepAnalyzer.dll",
                        "analyzers/dotnet/cs/Analyzer.dll",
                        "analyzers/dotnet/roslyn4.0/x64/cs/nested/TooDeepAnalyzer.dll",
                    },
                    GetAnalyzerAssetPaths(targetLibrary));
            }
        }

        [Fact]
        public async Task RestoreCommand_WithAnalyzerLikePathsOutsideAnalyzersFolder_AreNotSelectedAsync()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var package = new SimpleTestPackageContext("AnalyzerPackage")
                {
                    UseDefaultRuntimeAssemblies = false,
                };
                // Only assemblies under the 'analyzers/' directory are analyzers. A root-level 'analyzers.dll'
                // and an unrelated 'analyzersfoo/' directory must not be mistaken for analyzer assets.
                package.AddFile("analyzers.dll");
                package.AddFile("analyzersfoo/NotAnAnalyzer.dll");
                package.AddFile("analyzers/dotnet/cs/RealAnalyzer.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, "AnalyzerProject");
                Directory.CreateDirectory(projectDirectory);

                var packageSpec = CreateAnalyzerPackageSpec(
                    projectDirectory,
                    package.Id,
                    restoreEnableAnalyzerAssets: true);

                var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
                var restoreCommand = new RestoreCommand(request);

                // Act
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                result.Success.Should().BeTrue(because: logger.ShowMessages());

                var targetLibrary = GetAnalyzerTargetLibrary(result.LockFile, package.Id);

                Assert.Equal(
                    new[]
                    {
                        "analyzers/dotnet/cs/RealAnalyzer.dll",
                    },
                    GetAnalyzerAssetPaths(targetLibrary));
            }
        }

        [Fact]
        public async Task RestoreCommand_VerifyRuntimeSpecificAssetsAreNotIncludedForCompile_RuntimeOnlyAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""netstandard1.5"": {
                    ""dependencies"": {
                        ""packageA"": ""1.0.0""
                    }
                }
              },
              ""runtimes"": {
                ""win7-x64"": {}
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                var packageAContext = new SimpleTestPackageContext("packageA");
                packageAContext.AddFile("runtimes/win7-x64/lib/netstandard1.5/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                var targetLib = lockFile.GetTarget(NuGetFramework.Parse("netstandard1.5"), "win7-x64")
                    .Libraries
                    .Single(library => library.Name == "packageA");

                // Assert
                Assert.True(result.Success);
                Assert.Equal(0, targetLib.CompileTimeAssemblies.Count);
                Assert.Equal("runtimes/win7-x64/lib/netstandard1.5/a.dll", targetLib.RuntimeAssemblies.Single());
            }
        }

        [Fact]
        public async Task RestoreCommand_VerifyRuntimeSpecificAssetsAreNotIncludedForCompile_RuntimeAndRefAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""netstandard1.5"": {
                    ""dependencies"": {
                        ""packageA"": ""1.0.0""
                    }
                }
              },
              ""runtimes"": {
                ""win7-x64"": {}
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                var packageAContext = new SimpleTestPackageContext("packageA");
                packageAContext.AddFile("ref/netstandard1.5/a.dll");
                packageAContext.AddFile("runtimes/win7-x64/lib/netstandard1.5/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                var targetLib = lockFile.GetTarget(NuGetFramework.Parse("netstandard1.5"), "win7-x64")
                    .Libraries
                    .Single(library => library.Name == "packageA");

                // Assert
                Assert.True(result.Success);
                Assert.Equal("ref/netstandard1.5/a.dll", targetLib.CompileTimeAssemblies.Single());
                Assert.Equal("runtimes/win7-x64/lib/netstandard1.5/a.dll", targetLib.RuntimeAssemblies.Single());
            }
        }

        [Fact]
        public async Task RestoreCommand_CompileAssetsWithBothRefAndLib_VerifyRefWinsAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""netstandard1.5"": {
                    ""dependencies"": {
                        ""packageA"": ""1.0.0""
                    }
                }
              },
              ""runtimes"": {
                ""win7-x64"": {}
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                var packageAContext = new SimpleTestPackageContext("packageA");
                packageAContext.AddFile("ref/netstandard1.5/a.dll");
                packageAContext.AddFile("lib/netstandard1.5/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                var targetLib = lockFile.GetTarget(NuGetFramework.Parse("netstandard1.5"), "win7-x64")
                    .Libraries
                    .Single(library => library.Name == "packageA");

                var compile = targetLib.CompileTimeAssemblies.OrderBy(s => s).ToArray();

                // Assert
                Assert.True(result.Success);
                Assert.Equal(1, compile.Length);
                Assert.Equal("ref/netstandard1.5/a.dll", compile[0]);
                Assert.Equal("lib/netstandard1.5/a.dll", targetLib.RuntimeAssemblies.Single());
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RestoreCommand_ObservesLowercaseFlagAsync(bool isLowercase)
        {
            // Arrange
            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var sourceDir = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var projectDir = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                sourceDir.Create();
                projectDir.Create();

                var resolver = new VersionFolderPathResolver(packagesDir.FullName, isLowercase);

                var sources = new List<SourceRepository>
                {
                    Repository.Factory.GetCoreV3(sourceDir.FullName)
                };

                var projectJson = @"
                {
                  ""frameworks"": {
                    ""netstandard1.0"": {
                      ""dependencies"": {
                        ""PackageA"": ""1.0.0-Beta""
                      }
                    }
                  }
                }";

                File.WriteAllText(Path.Combine(projectDir.FullName, "project.json"), projectJson);

                var specPath = Path.Combine(projectDir.FullName, "project.json");
                var spec = JsonPackageSpecReader.GetPackageSpec(projectJson, "project1", specPath).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(
                    spec,
                    sources,
                    packagesDir.FullName,
                    Enumerable.Empty<string>(),
                    logger)
                {
                    IsLowercasePackagesDirectory = isLowercase
                };
                request.LockFilePath = Path.Combine(projectDir.FullName, "project.lock.json");

                var packageId = "PackageA";
                var packageVersion = "1.0.0-Beta";
                var packageAContext = new SimpleTestPackageContext(packageId, packageVersion);
                packageAContext.AddFile("lib/netstandard1.0/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(sourceDir.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;

                // Assert
                Assert.True(result.Success);

                var library = lockFile
                    .Libraries
                    .FirstOrDefault(l => l.Name == packageId && l.Version.ToNormalizedString() == packageVersion);

                Assert.NotNull(library);
                Assert.Equal(
                    PathUtility.GetPathWithForwardSlashes(resolver.GetPackageDirectory(packageId, library.Version)),
                    library.Path);
                Assert.True(File.Exists(resolver.GetPackageFilePath(packageId, library.Version)));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RestoreCommand_WhenSwitchingBetweenLowercaseSettings_LockFileAlwaysRespectsLatestSettingAsync(bool isLowercase)
        {
            // Arrange
            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var sourceDir = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var projectDir = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                sourceDir.Create();
                projectDir.Create();

                var resolverA = new VersionFolderPathResolver(packagesDir.FullName, !isLowercase);
                var resolverB = new VersionFolderPathResolver(packagesDir.FullName, isLowercase);

                var sources = new List<SourceRepository>
                {
                    Repository.Factory.GetCoreV3(sourceDir.FullName)
                };

                var projectJson = @"
                {
                  ""frameworks"": {
                    ""netstandard1.0"": {
                      ""dependencies"": {
                        ""PackageA"": ""1.0.0-Beta""
                      }
                    }
                  }
                }";

                File.WriteAllText(Path.Combine(projectDir.FullName, "project.json"), projectJson);

                var specPath = Path.Combine(projectDir.FullName, "project.json");
                var spec = JsonPackageSpecReader.GetPackageSpec(projectJson, "project1", specPath).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var lockFilePath = Path.Combine(projectDir.FullName, "project.lock.json");
                var lockFileFormat = new LockFileFormat();

                var packageId = "PackageA";
                var packageVersion = "1.0.0-Beta";
                var packageAContext = new SimpleTestPackageContext(packageId, packageVersion);
                packageAContext.AddFile("lib/netstandard1.0/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(sourceDir.FullName, packageAContext);

                // Act
                // Execute the first restore with the opposite lowercase setting.
                var requestA = new TestRestoreRequest(
                    spec,
                    sources,
                    packagesDir.FullName,
                    Enumerable.Empty<string>(),
                    logger)
                {
                    LockFilePath = lockFilePath,
                    IsLowercasePackagesDirectory = !isLowercase,
                    AllowNoOp = false,
                };
                var commandA = new RestoreCommand(requestA);
                var resultA = await commandA.ExecuteAsync();
                await resultA.CommitAsync(logger, CancellationToken.None);

                // Execute the second restore with the request lowercase setting.
                var requestB = new TestRestoreRequest(
                    spec,
                    sources,
                    packagesDir.FullName,
                    Enumerable.Empty<string>(),
                    logger)
                {
                    LockFilePath = lockFilePath,
                    IsLowercasePackagesDirectory = isLowercase,
                    ExistingLockFile = lockFileFormat.Read(lockFilePath),
                    AllowNoOp = false,
                };
                var commandB = new RestoreCommand(requestB);
                var resultB = await commandB.ExecuteAsync();
                await resultB.CommitAsync(logger, CancellationToken.None);

                // Assert
                // Commands should have succeeded.
                Assert.True(resultA.Success);
                Assert.True(resultB.Success);

                // The lock file library path should match the requested case.
                var libraryA = resultA
                    .LockFile
                    .Libraries
                    .FirstOrDefault(l => l.Name == packageId && l.Version.ToNormalizedString() == packageVersion);
                Assert.NotNull(libraryA);
                Assert.Equal(
                    PathUtility.GetPathWithForwardSlashes(resolverA.GetPackageDirectory(packageId, libraryA.Version)),
                    libraryA.Path);
                Assert.True(File.Exists(resolverA.GetPackageFilePath(packageId, libraryA.Version)));

                var libraryB = resultB
                    .LockFile
                    .Libraries
                    .FirstOrDefault(l => l.Name == packageId && l.Version.ToNormalizedString() == packageVersion);
                Assert.NotNull(libraryB);
                Assert.Equal(
                    PathUtility.GetPathWithForwardSlashes(resolverB.GetPackageDirectory(packageId, libraryB.Version)),
                    libraryB.Path);
                Assert.True(File.Exists(resolverB.GetPackageFilePath(packageId, libraryB.Version)));

                // The lock file on disk should match the second restore's library.
                var diskLockFile = lockFileFormat.Read(lockFilePath);
                var lockFileLibrary = diskLockFile
                    .Libraries
                    .FirstOrDefault(l => l.Name == packageId && l.Version.ToNormalizedString() == packageVersion);
                Assert.NotNull(lockFileLibrary);
                Assert.Equal(
                    PathUtility.GetPathWithForwardSlashes(resolverB.GetPackageDirectory(packageId, libraryB.Version)),
                    libraryB.Path);
                Assert.Equal(libraryB, lockFileLibrary);
            }
        }

        [Fact]
        public async Task RestoreCommand_ProjectJsonProjectType_LogsNU1016ErrorAsync()
        {
            // Arrange

            // An empty JSON object is used because only the file existing matters, not the JSON content.
            var project1Json = @"
            {
            }";

            using SimpleTestPathContext pathContext = new SimpleTestPathContext();
            string projectName = "project1";

            var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
            Directory.CreateDirectory(projectPath);
            var projectJsonPath = Path.Combine(projectPath, "project.json");
            File.WriteAllText(projectJsonPath, project1Json);

            var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, projectName, projectJsonPath).WithTestRestoreMetadata();
            spec1.RestoreMetadata.ProjectStyle = ProjectStyle.ProjectJson;

            var logger = new TestLogger();
            var request = new TestRestoreRequest(spec1, sources: Enumerable.Empty<PackageSource>(), packagesDirectory: projectPath, logger)
            {
                LockFilePath = Path.Combine(projectPath, "project.lock.json")
            };

            // Act
            var command = new RestoreCommand(request);
            var result = await command.ExecuteAsync();
            await result.CommitAsync(logger, CancellationToken.None);

            // Assert
            result.Success.Should().BeFalse();
            result.LockFile.LogMessages.Count.Should().BeGreaterThanOrEqualTo(1);

            IAssetsLogMessage resultLogMessage = result.LockFile.LogMessages.SingleOrDefault(logMessage => logMessage.Code == NuGetLogCode.NU1016);
            resultLogMessage.Level.Should().Be(LogLevel.Error);
            resultLogMessage.Message.Should().Be(Strings.Error_ProjectJson_Deprecated);
        }

        [Fact]
        public async Task RestoreCommand_FileUriV3FolderAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            // Both TxMs reference packageA, but they are different types.
            // Verify that the reference does not show up under libraries.
            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""netstandard1.3"": {
                    ""dependencies"": {
                        ""packageA"": ""4.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(UriUtility.CreateSourceUri(packageSource.FullName).AbsoluteUri));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    packageSource.FullName,
                    new PackageIdentity("packageA", NuGetVersion.Parse("4.0.0")));

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                // Assert
                Assert.True(result.Success);
                Assert.Equal(1, lockFile.Libraries.Count);
            }
        }

        [Fact]
        public async Task RestoreCommand_FileUriV2FolderAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            // Both TxMs reference packageA, but they are different types.
            // Verify that the reference does not show up under libraries.
            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""netstandard1.3"": {
                    ""dependencies"": {
                        ""packageA"": ""4.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(UriUtility.CreateSourceUri(packageSource.FullName).AbsoluteUri));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, "packageA", "4.0.0");

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                // Assert
                Assert.True(result.Success);
                Assert.Equal(1, lockFile.Libraries.Count);
            }
        }

        [Fact]
        public async Task RestoreCommand_FindInV2FolderWithDifferentCasingAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            // Both TxMs reference packageA, but they are different types.
            // Verify that the reference does not show up under libraries.
            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""netstandard1.3"": {
                    ""dependencies"": {
                        ""PACKAGEA"": ""4.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, "packageA", "4.0.0");

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                // Assert
                Assert.True(result.Success);
                Assert.Equal(1, lockFile.Libraries.Count);
            }
        }

        [Fact]
        public async Task RestoreCommand_ReferenceWithSameNameDifferentCasingAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            // Both TxMs reference packageA, but they are different types.
            // Verify that the reference does not show up under libraries.
            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""netstandard1.3"": {
                    ""dependencies"": {
                        ""packageA"": ""4.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "PROJECT1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "PROJECT1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                var aContext = new SimpleTestPackageContext()
                {
                    Id = "packageA",
                    Version = "4.0.0"
                };

                aContext.Dependencies.Add(new SimpleTestPackageContext("proJect1"));

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, "projeCt1", "4.0.0");

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                // Assert
                // Verify no stack overflows from circular dependencies
                Assert.False(result.Success);
            }
        }

        [Fact]
        public async Task RestoreCommand_ImportsWithHigherVersion_NoFallbackAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""netstandard1.3"": {
                    ""imports"": [ ""netstandard1.5"" ],
                    ""dependencies"": {
                        ""packageA"": ""1.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                var packageAContext = new SimpleTestPackageContext("packageA");
                packageAContext.AddFile("lib/netstandard1.0/a.dll");
                packageAContext.AddFile("lib/netstandard1.5/a.dll");
                packageAContext.AddFile("lib/net46/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                var targetLib = lockFile.GetTarget(NuGetFramework.Parse("netstandard1.3"), null)
                    .Libraries
                    .Single(library => library.Name == "packageA");

                var compile = targetLib.CompileTimeAssemblies.Single();

                // Assert
                Assert.True(result.Success);
                Assert.Equal("lib/netstandard1.0/a.dll", compile.Path);
            }
        }

        [Fact]
        public async Task RestoreCommand_ImportsWithHigherVersion_FallbackAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""netstandard1.3"": {
                    ""imports"": [ ""netstandard1.5"" ],
                    ""dependencies"": {
                        ""packageA"": ""1.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                var packageAContext = new SimpleTestPackageContext("packageA");
                packageAContext.AddFile("lib/netstandard1.5/a.dll");
                packageAContext.AddFile("lib/netstandard1.6/a.dll");
                packageAContext.AddFile("lib/net46/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                var targetLib = lockFile.GetTarget(NuGetFramework.Parse("netstandard1.3"), null)
                    .Libraries
                    .Single(library => library.Name == "packageA");

                var compile = targetLib.CompileTimeAssemblies.Single();

                // Assert
                Assert.True(result.Success);
                Assert.Equal("lib/netstandard1.5/a.dll", compile.Path);
            }
        }

        [Fact]
        public async Task RestoreCommand_ImportsWithHigherVersion_MultiFallbackAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""netstandard1.0"": {
                    ""imports"": [ ""netstandard1.1"", ""netstandard1.2"", ""dnxcore50""  ],
                    ""dependencies"": {
                        ""packageA"": ""1.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                var packageAContext = new SimpleTestPackageContext("packageA");
                packageAContext.AddFile("lib/netstandard1.2/a.dll");
                packageAContext.AddFile("lib/netstandard1.5/a.dll");
                packageAContext.AddFile("lib/net46/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                var targetLib = lockFile.GetTarget(NuGetFramework.Parse("netstandard1.0"), null)
                    .Libraries
                    .Single(library => library.Name == "packageA");

                var compile = targetLib.CompileTimeAssemblies.Single();

                // Assert
                Assert.True(result.Success);
                Assert.Equal("lib/netstandard1.2/a.dll", compile.Path);
            }
        }

        [Fact]
        public async Task RestoreCommand_ImportsNoMatchAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""netstandard1.0"": {
                    ""imports"": [ ""netstandard1.1"", ""netstandard1.2""  ],
                    ""dependencies"": {
                        ""packageA"": ""1.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                var packageAContext = new SimpleTestPackageContext("packageA");
                packageAContext.AddFile("lib/netstandard1.5/a.dll");
                packageAContext.AddFile("lib/netstandard1.6/a.dll");
                packageAContext.AddFile("lib/net46/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                var targetLib = lockFile.GetTarget(NuGetFramework.Parse("netstandard1.0"), null)
                                    .Libraries
                                    .Single(library => library.Name == "packageA");

                var compileItems = targetLib.CompileTimeAssemblies;

                // Assert
                Assert.False(result.Success);
                Assert.Equal(0, compileItems.Count);
            }
        }

        [PlatformFact(Platform.Windows)]
        public async Task RestoreCommand_InvalidSignedPackageAsync_FailsAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""net46"": {
                    ""dependencies"": {
                        ""packageA"": ""1.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();

                var signedPackageVerifier = new Mock<IPackageSignatureVerifier>(MockBehavior.Strict);

                signedPackageVerifier.Setup(x => x.VerifySignaturesAsync(
                    It.IsAny<ISignedPackageReader>(),
                    It.Is<SignedPackageVerifierSettings>(s => SigningTestUtility.AreVerifierSettingsEqual(s, DefaultSettings)),
                    It.IsAny<CancellationToken>(),
                    It.IsAny<Guid>())).
                    ReturnsAsync(new VerifySignaturesResult(isValid: false, isSigned: true));

                var clientPolicyContext = ClientPolicyContext.GetClientPolicy(NullSettings.Instance, logger);
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, clientPolicyContext, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json"),
                    SignedPackageVerifier = signedPackageVerifier.Object
                };

                var packageAContext = new SimpleTestPackageContext("packageA");
                packageAContext.AddFile("lib/net46/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();

                // Assert
                Assert.False(result.Success);
            }
        }

        [PlatformFact(Platform.Darwin)]
        public async Task RestoreCommand_InvalidSignedPackageAsync_SuccessAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""net46"": {
                    ""dependencies"": {
                        ""packageA"": ""1.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                PackageSpec spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();

                var signedPackageVerifier = new Mock<IPackageSignatureVerifier>(MockBehavior.Strict);

                signedPackageVerifier.Setup(x => x.VerifySignaturesAsync(
                    It.IsAny<ISignedPackageReader>(),
                    It.Is<SignedPackageVerifierSettings>(s => SigningTestUtility.AreVerifierSettingsEqual(s, DefaultSettings)),
                    It.IsAny<CancellationToken>(),
                    It.IsAny<Guid>())).
                    ReturnsAsync(new VerifySignaturesResult(isValid: false, isSigned: true));

                ClientPolicyContext clientPolicyContext = ClientPolicyContext.GetClientPolicy(NullSettings.Instance, logger);
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, clientPolicyContext, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json"),
                    SignedPackageVerifier = signedPackageVerifier.Object
                };

                var packageAContext = new SimpleTestPackageContext("packageA");
                packageAContext.AddFile("lib/net46/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                RestoreResult result = await command.ExecuteAsync();

                // Assert
                Assert.True(result.Success);
            }
        }

        [Fact]
        public async Task RestoreCommand_SignedPackageAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""net46"": {
                    ""dependencies"": {
                        ""packageA"": ""1.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();

                var signedPackageVerifier = new Mock<IPackageSignatureVerifier>(MockBehavior.Strict);

                signedPackageVerifier.Setup(x => x.VerifySignaturesAsync(
                    It.IsAny<ISignedPackageReader>(),
                    It.Is<SignedPackageVerifierSettings>(s => SigningTestUtility.AreVerifierSettingsEqual(s, DefaultSettings)),
                    It.IsAny<CancellationToken>(),
                    It.IsAny<Guid>())).
                    ReturnsAsync(new VerifySignaturesResult(isValid: true, isSigned: true));

                var clientPolicyContext = ClientPolicyContext.GetClientPolicy(NullSettings.Instance, logger);
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, clientPolicyContext, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json"),
                    SignedPackageVerifier = signedPackageVerifier.Object
                };

                var packageAContext = new SimpleTestPackageContext("packageA");
                packageAContext.AddFile("lib/net46/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();

                // Assert
                Assert.True(result.Success);
            }
        }

        [Fact]
        public async Task RestoreCommand_PathInPackageLibraryAsync()
        {
            // Arrange
            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();

                var sources = new List<PackageSource>
                {
                    new PackageSource(packageSource.FullName)
                };

                var project1Json = @"
                {
                  ""frameworks"": {
                    ""netstandard1.0"": {
                      ""dependencies"": {
                        ""packageA"": ""1.0.0""
                      }
                    }
                  }
                }";

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                var packageAContext = new SimpleTestPackageContext("packageA");
                packageAContext.AddFile("lib/netstandard1.0/a.dll");

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, packageAContext);

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;

                // Assert
                Assert.True(result.Success);
                var library = lockFile.Libraries.FirstOrDefault(l => l.Name == "packageA");
                Assert.NotNull(library);
                Assert.Equal("packagea/1.0.0", library.Path);
            }
        }

        [Fact]
        public async Task RestoreCommand_PackageWithSameNameAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0-*"",
              ""frameworks"": {
                ""net45"": {
                  ""dependencies"": {
                    ""project1"": { ""version"": ""1.0.0"", ""target"": ""package"" }
                  }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, "project1", "1.0.0");

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                // Assert
                Assert.False(result.Success);
                Assert.Contains(logger.ErrorMessages, s => s.Contains("Cycle detected"));
            }
        }

        [Fact]
        public async Task RestoreCommand_PackageAndReferenceWithSameNameAndVersionAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            // Both TxMs reference packageA, but they are different types.
            // Verify that the reference does not show up under libraries.
            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""net45"": {
                    ""frameworkAssemblies"": {
                         ""packageA"": ""4.0.0""
                    }
                },
                ""netstandard1.3"": {
                    ""dependencies"": {
                        ""packageA"": ""4.0.0""
                    }
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                await SimpleTestPackageUtility.CreateFullPackageAsync(packageSource.FullName, "packageA", "4.0.0");

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                // Assert
                Assert.True(result.Success);
                Assert.Equal(1, lockFile.Libraries.Count);
            }
        }

        [Fact]
        public async Task RestoreCommand_RestoreProjectWithNoDependenciesAsync()
        {
            // Arrange
            var sources = new List<PackageSource>();

            var project1Json = @"
            {
              ""version"": ""1.0.0"",
              ""description"": """",
              ""authors"": [ ""author"" ],
              ""tags"": [ """" ],
              ""projectUrl"": """",
              ""licenseUrl"": """",
              ""frameworks"": {
                ""net45"": {
                }
              }
            }";

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                File.WriteAllText(Path.Combine(project1.FullName, "project.json"), project1Json);

                var specPath1 = Path.Combine(project1.FullName, "project.json");
                var spec1 = JsonPackageSpecReader.GetPackageSpec(project1Json, "project1", specPath1).WithTestRestoreMetadata();

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    LockFilePath = Path.Combine(project1.FullName, "project.lock.json")
                };

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                // Assert
                Assert.True(result.Success);
                Assert.Equal(0, lockFile.Libraries.Count);
            }
        }

        [Theory]
        [InlineData(false, 1)]
        [InlineData(true, 0)]
        public async Task RestoreCommand_MinimalProjectWithAdditionalMessages_LogsMessagesAndWritesAssetsFile(bool hideWarningsAndErrors, int expectedErrorCount)
        {
            // Arrange
            var sources = new List<PackageSource>();

            using (var workingDir = TestDirectory.Create())
            {
                var packagesDir = new DirectoryInfo(Path.Combine(workingDir, "globalPackages"));
                var packageSource = new DirectoryInfo(Path.Combine(workingDir, "packageSource"));
                var project1 = new DirectoryInfo(Path.Combine(workingDir, "projects", "project1"));
                var project1Obj = new DirectoryInfo(Path.Combine(project1.FullName, "obj"));
                packagesDir.Create();
                packageSource.Create();
                project1.Create();
                sources.Add(new PackageSource(packageSource.FullName));

                var dgspec1 = DependencyGraphSpecTestUtilities.CreateMinimalDependencyGraphSpec(Path.Combine(project1.FullName, "project1.csproj"), project1Obj.FullName);
                var spec1 = dgspec1.Projects[0];
                spec1.RestoreSettings = new ProjectRestoreSettings() { HideWarningsAndErrors = hideWarningsAndErrors };

                var logger = new TestLogger();
                var request = new TestRestoreRequest(spec1, sources, packagesDir.FullName, logger)
                {
                    DependencyGraphSpec = dgspec1,
                    AllowNoOp = true,
                    AdditionalMessages = new List<IAssetsLogMessage>()
                    {
                        new AssetsLogMessage(LogLevel.Error, NuGetLogCode.NU1105, "Test error")
                    }
                };

                // Act
                var command = new RestoreCommand(request);
                var result = await command.ExecuteAsync();
                var lockFile = result.LockFile;
                await result.CommitAsync(logger, CancellationToken.None);

                // Assert
                Assert.False(result.Success);
                Assert.Equal(1, lockFile.LogMessages.Count);
                Assert.Equal(expectedErrorCount, logger.ErrorMessages.Count);
                if (!hideWarningsAndErrors)
                {
                    Assert.Contains(logger.ErrorMessages, message => message.Contains("NU1105") && message.Contains("Test error"));
                }

                var secondLogger = new TestLogger();
                var secondRequest = new TestRestoreRequest(spec1, sources, packagesDir.FullName, secondLogger)
                {
                    DependencyGraphSpec = dgspec1,
                    AllowNoOp = true,
                    AdditionalMessages = request.AdditionalMessages
                };
                var secondResult = await new RestoreCommand(secondRequest).ExecuteAsync();

                Assert.False(secondResult.Success);
                Assert.Equal(expectedErrorCount, secondLogger.ErrorMessages.Count);
                Assert.Equal(1, secondResult.LockFile.LogMessages.Count);
            }
        }

        [Fact]
        public async Task ExecuteAsync_CentralPackageManagementEnabled_WhenPackageReferencesHaveVersion_LogsAnError()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var projectName = "TestProject";
                var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
                var outputPath = Path.Combine(projectPath, "obj");
                var dependencyBar = new LibraryDependency(new LibraryRange("bar", VersionRange.Parse("3.0.0"), LibraryDependencyTarget.All),
                        LibraryIncludeFlags.All,
                        LibraryIncludeFlags.All,
                        noWarn: [],
                        autoReferenced: false,
                        generatePathProperty: true,
                        versionCentrallyManaged: false,
                        LibraryDependencyReferenceType.Direct,
                        aliases: null,
                        versionOverride: null);

                var centralVersionFoo = new CentralPackageVersion("foo", VersionRange.Parse("1.0.0"));
                var centralVersionBar = new CentralPackageVersion("bar", VersionRange.Parse("2.0.0"));

                var tfi = CreateTargetFrameworkInformation([dependencyBar], new List<CentralPackageVersion>() { centralVersionFoo, centralVersionBar });
                var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>() { tfi });
                packageSpec.RestoreMetadata = new ProjectRestoreMetadata()
                {
                    ProjectUniqueName = projectName,
                    CentralPackageVersionsEnabled = true,
                    ProjectStyle = ProjectStyle.PackageReference,
                    OutputPath = outputPath,
                };
                packageSpec.FilePath = projectPath;

                var sources = new List<PackageSource>();
                var logger = new TestLogger();

                var request = new TestRestoreRequest(packageSpec, sources, "", logger)
                {
                    LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference
                };

                var restoreCommand = new RestoreCommand(request);

                var result = await restoreCommand.ExecuteAsync();

                // Assert
                Assert.False(result.Success);
                Assert.Equal(1, logger.ErrorMessages.Count);
                logger.ErrorMessages.TryDequeue(out var errorMessage);
                Assert.EndsWith(string.Format(CultureInfo.CurrentCulture, Strings.Error_CentralPackageManagement_PackageReferenceWithVersionNotAllowed, "bar"), errorMessage);

                var NU1008Messages = result.LockFile.LogMessages.Where(m => m.Code == NuGetLogCode.NU1008);
                Assert.Equal(1, NU1008Messages.Count());
            }
        }

        [Theory]
        [InlineData("bar")]
        [InlineData("Bar")]
        public async Task RestoreCommand_CentralPackageManagement_ErrorWhenCentralPackageVersionFileContainsAutoReferencedReferences(string autoreferencedpackageId)
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var projectName = "TestProject";
                var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
                var outputPath = Path.Combine(projectPath, "obj");
                var dependencyBar = new LibraryDependency(
                    new LibraryRange(
                        autoreferencedpackageId,
                        VersionRange.Parse("3.0.0"),
                        LibraryDependencyTarget.All),
                    LibraryIncludeFlags.All,
                    LibraryIncludeFlags.All,
                    noWarn: [],
                    autoReferenced: true,
                    generatePathProperty: true,
                    versionCentrallyManaged: false,
                    LibraryDependencyReferenceType.Direct,
                    aliases: null,
                    versionOverride: null);

                var centralVersionFoo = new CentralPackageVersion("foo", VersionRange.Parse("1.0.0"));
                var centralVersionBar = new CentralPackageVersion(autoreferencedpackageId.ToLowerInvariant(), VersionRange.Parse("2.0.0"));

                var tfi = CreateTargetFrameworkInformation([dependencyBar], new List<CentralPackageVersion>() { centralVersionFoo, centralVersionBar });
                var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>() { tfi });
                packageSpec.RestoreMetadata = new ProjectRestoreMetadata()
                {
                    ProjectUniqueName = projectName,
                    CentralPackageVersionsEnabled = true,
                    ProjectStyle = ProjectStyle.PackageReference,
                    OutputPath = outputPath,
                };
                packageSpec.FilePath = projectPath;

                var sources = new List<PackageSource>();
                var logger = new TestLogger();

                var request = new TestRestoreRequest(packageSpec, sources, "", logger)
                {
                    LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference
                };

                var restoreCommand = new RestoreCommand(request);

                var result = await restoreCommand.ExecuteAsync();

                // Assert
                Assert.False(result.Success);
                Assert.Equal(1, logger.ErrorMessages.Count);
                logger.ErrorMessages.TryDequeue(out var errorMessage);
                Assert.EndsWith(string.Format(CultureInfo.CurrentCulture, Strings.Error_CentralPackageManagement_ImplicitPackageReferenceWithVersionNotAllowed, autoreferencedpackageId), errorMessage);

                var NU1009Messages = result.LockFile.LogMessages.Where(m => m.Code == NuGetLogCode.NU1009);
                Assert.Equal(1, NU1009Messages.Count());
            }
        }

        [Fact]
        public async Task RestoreCommand_CentralPackageManagement_NoWarningWhenOnlyOneFeedAndPackageSourceMappingNotUsed()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                    new SimpleTestPackageContext("foo", "1.0.0"));

                using var context = new SourceCacheContext();

                var packageSources = new List<PackageSource>
                {
                    new PackageSource(pathContext.PackageSource),
                    new PackageSource("https://feed1"),
                };

                var projectName = "TestProject";
                var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
                var outputPath = Path.Combine(projectPath, "obj");
                var dependencyBar = new LibraryDependency(
                    new LibraryRange(
                        "foo",
                        null,
                        LibraryDependencyTarget.All),
                    LibraryIncludeFlags.All,
                    LibraryIncludeFlags.All,
                    noWarn: [],
                    autoReferenced: false,
                    generatePathProperty: false,
                    versionCentrallyManaged: false,
                    LibraryDependencyReferenceType.Direct,
                    aliases: null,
                    versionOverride: null);

                var centralVersionFoo = new CentralPackageVersion("foo", VersionRange.Parse("1.0.0"));

                var tfi = CreateTargetFrameworkInformation([dependencyBar], new List<CentralPackageVersion>() { centralVersionFoo });
                var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>() { tfi })
                {
                    FilePath = projectPath,
                    Name = projectName,
                    RestoreMetadata = new ProjectRestoreMetadata()
                    {
                        ProjectName = projectName,
                        ProjectUniqueName = projectName,
                        CentralPackageVersionsEnabled = true,
                        ProjectStyle = ProjectStyle.PackageReference,
                        OutputPath = outputPath,
                        Sources = packageSources
                    }
                };

                var logger = new TestLogger();

                PackageSourceMapping packageSourceMappingConfiguration = PackageSourceMapping.GetPackageSourceMapping(NullSettings.Instance);

                var request = new TestRestoreRequest(packageSpec, packageSources, packagesDirectory: "", cacheContext: context, packageSourceMappingConfiguration: packageSourceMappingConfiguration, logger)
                {
                    LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference,

                };

                var restoreCommand = new RestoreCommand(request);

                var result = await restoreCommand.ExecuteAsync();

                // Assert
                Assert.True(result.Success);

                logger.Errors.Should().Be(0);

                logger.WarningMessages.Should().NotContain(i => i.Contains(NuGetLogCode.NU1507.ToString()));
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RestoreCommand_CentralPackageManagement_WarningWhenMoreThanOneFeedAndPackageSourceMappingNotUsed(bool enablePackageSourceMapping)
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                    new SimpleTestPackageContext("foo", "1.0.0"));

                using var context = new SourceCacheContext();

                var packageSources = new List<PackageSource>
                {
                    new PackageSource(pathContext.PackageSource),
                    new PackageSource("https://feed1"),
                    new PackageSource("https://feed2"),
                };

                var projectName = "TestProject";
                var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
                var outputPath = Path.Combine(projectPath, "obj");
                var dependencyBar = new LibraryDependency(
                    new LibraryRange(
                        "foo",
                        null,
                        LibraryDependencyTarget.All),
                    LibraryIncludeFlags.All,
                    LibraryIncludeFlags.All,
                    noWarn: [],
                    autoReferenced: false,
                    generatePathProperty: false,
                    versionCentrallyManaged: false,
                    LibraryDependencyReferenceType.Direct,
                    aliases: null,
                    versionOverride: null);

                var centralVersionFoo = new CentralPackageVersion("foo", VersionRange.Parse("1.0.0"));

                var tfi = CreateTargetFrameworkInformation([dependencyBar], new List<CentralPackageVersion>() { centralVersionFoo });
                var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>() { tfi })
                {
                    FilePath = projectPath,
                    Name = projectName,
                    RestoreMetadata = new ProjectRestoreMetadata()
                    {
                        ProjectName = projectName,
                        ProjectUniqueName = projectName,
                        CentralPackageVersionsEnabled = true,
                        ProjectStyle = ProjectStyle.PackageReference,
                        OutputPath = outputPath,
                        Sources = packageSources
                    }
                };

                var logger = new TestLogger();

                PackageSourceMapping packageSourceMappingConfiguration = enablePackageSourceMapping
                    ? new PackageSourceMapping(new Dictionary<string, IReadOnlyList<string>>
                    {
                        [pathContext.PackageSource] = new List<string> { "foo" },
                        ["https://feed1"] = new List<string> { "bar" },
                        ["https://feed2"] = new List<string> { "baz" },
                    })
                    : PackageSourceMapping.GetPackageSourceMapping(NullSettings.Instance);

                var request = new TestRestoreRequest(packageSpec, packageSources, packagesDirectory: "", cacheContext: context, packageSourceMappingConfiguration: packageSourceMappingConfiguration, logger)
                {
                    LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference,

                };

                var restoreCommand = new RestoreCommand(request);

                var result = await restoreCommand.ExecuteAsync();

                // Assert
                Assert.True(result.Success);

                logger.Errors.Should().Be(0);

                if (enablePackageSourceMapping)
                {
                    logger.WarningMessages.Should().NotContain(i => i.Contains(NuGetLogCode.NU1507.ToString()));
                }
                else
                {
                    // NU1507: There are 3 package sources defined in your configuration. When using central package management, please map your package sources with package source mapping (https://aka.ms/nuget-package-source-mapping) or specify a single package source. The following sources are defined: D:\NuGet\.test\work\298ed94f\653dd6db\source, https://feed1, https://feed2
                    logger.WarningMessages.Should()
                        .Contain(i => i.Contains(NuGetLogCode.NU1507.ToString()))
                        .Which.Should().Contain("There are 2 package sources defined in your configuration")
                        .And.Contain($"The following sources are defined: https://feed1, https://feed2");
                }
            }
        }

        [Fact]
        public async Task RestoreCommand_LogDowngradeWarningsOrErrorsAsync_ErrorWhenCpvmEnabled()
        {
            // Arrange
            // create graph with a downgrade
            var centralPackageName = "D";
            var centralPackageVersion = "2.0.0";
            var otherVersion = "3.0.0";
            NuGetFramework framework = NuGetFramework.Parse("net45");
            var logger = new TestLogger();

            var context = new TestRemoteWalkContext();
            var provider = new DependencyProvider();
            // D is a transitive dependency for package A through package B -> C -> D
            // D is defined as a Central Package Version
            // In this context Package D with version centralPackageVersion will be added as inner node of Node A, next to B

            // Input
            // A -> B (version = 3.0.0) -> C (version = 3.0.0) -> D (version = 3.0.0)
            // A ~> D (version = 2.0.0
            //         the dependency is not direct,
            //         it simulates the fact that there is a centrally defined "D" package
            //         the information is added to the provider)

            // The expected output graph
            //    -> B (version = 3.0.0) -> C (version = 3.0.0)
            // A
            //    -> D (version = 2.0.0)
            provider.Package("A", otherVersion)
                    .DependsOn("B", otherVersion)
                    .DependsOn(centralPackageName, centralPackageVersion, LibraryDependencyTarget.Package, versionCentrallyManaged: true, libraryDependencyReferenceType: LibraryDependencyReferenceType.None);

            provider.Package("B", otherVersion)
                   .DependsOn("C", otherVersion);

            provider.Package("C", otherVersion)
                  .DependsOn(centralPackageName, otherVersion);

            // Simulates the existence of a D centrally defined package that is not direct dependency
            provider.Package("A", otherVersion)
                     .DependsOn(centralPackageName, centralPackageVersion, LibraryDependencyTarget.Package, versionCentrallyManaged: true, libraryDependencyReferenceType: LibraryDependencyReferenceType.None);

            // Add central package to the source with multiple versions
            provider.Package(centralPackageName, "1.0.0");
            provider.Package(centralPackageName, centralPackageVersion);
            provider.Package(centralPackageName, "3.0.0");

            context.LocalLibraryProviders.Add(provider);
            var walker = new RemoteDependencyWalker(context);

            // Act
            var rootNode = await DoWalkAsync(walker, "A", framework);
            RestoreTargetGraph restoreTargetGraph = RestoreTargetGraph.Create(RuntimeGraph.Empty, new List<GraphNode<RemoteResolveResult>>() { rootNode }, context, framework.GetShortFolderName(), framework, runtimeIdentifier: null);

            await RestoreCommand.LogDowngradeWarningsOrErrorsAsync(new List<RestoreTargetGraph>() { restoreTargetGraph }, logger);

            // Assert
            Assert.Equal(1, logger.Errors);
            Assert.Equal(1, logger.LogMessages.Count);
            var logMessage = logger.LogMessages.First();
            Assert.Equal(LogLevel.Error, logMessage.Level);
            Assert.True(logMessage.Message.Contains("Detected package downgrade: D from 3.0.0 to centrally defined 2.0.0. "));
            Assert.Equal(NuGetLogCode.NU1109, logMessage.Code);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task RestoreCommand_DowngradeIsErrorWhen_DowngradedByCentralTransitiveDependency(bool CentralPackageTransitivePinningEnabled)
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var projectName = "TestProject";
                var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
                var sources = new List<PackageSource> { new PackageSource(pathContext.PackageSource) };
                var tdpString = CentralPackageTransitivePinningEnabled ? "true" : "false";
                var project1Json = @"
                {
                  ""version"": ""1.0.0"",
                    ""restore"": {
                                    ""projectUniqueName"": ""TestProject"",
                                    ""centralPackageVersionsManagementEnabled"": true,
                                    ""CentralPackageTransitivePinningEnabled"": " + tdpString + @",
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""packageA"": {
                                    ""version"": ""[2.0.0,)"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true
                                }
                        },
                        ""centralPackageVersions"": {
                            ""packageA"": ""[2.0.0,)"",
                            ""packageB"": ""[1.0.0,)""
                        }
                    }
                  }
                }";

                var packageA_Version200 = new SimpleTestPackageContext("packageA", "2.0.0");
                var packageB_Version100 = new SimpleTestPackageContext("packageB", "1.0.0");
                var packageB_Version200 = new SimpleTestPackageContext("packageB", "2.0.0");

                packageA_Version200.Dependencies.Add(packageB_Version200);

                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageA_Version200,
                    packageB_Version100,
                    packageB_Version200
                    );

                // set up the project
                var spec = JsonPackageSpecReader.GetPackageSpec(project1Json, projectName, Path.Combine(projectPath, $"{projectName}.json")).WithTestRestoreMetadata();

                var request = new TestRestoreRequest(spec, sources, pathContext.UserPackagesFolder, logger)
                {
                    LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference
                };

                var command = new RestoreCommand(request);

                // Act
                var result = await command.ExecuteAsync();

                // Assert
                if (CentralPackageTransitivePinningEnabled)
                {
                    Assert.False(result.Success);
                    var downgradeErrorMessages = logger.Messages.Where(s => s.Contains("Detected package downgrade: packageB from 2.0.0 to centrally defined 1.0.0.")).ToList();
                    Assert.Equal(1, downgradeErrorMessages.Count);
                }
                else
                {
                    Assert.True(result.Success);
                }
            }
        }

        [Fact]
        public async Task RestoreCommand_DowngradeIsNotErrorWhen_DowngradedByCentralDirectDependency()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var projectName = "TestProject";
                var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
                var sources = new List<PackageSource> { new PackageSource(pathContext.PackageSource) };

                var project1Json = @"
                {
                  ""version"": ""1.0.0"",
                    ""restore"": {
                                    ""projectUniqueName"": ""TestProject"",
                                    ""centralPackageVersionsManagementEnabled"": true
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""packageA"": {
                                    ""version"": ""[2.0.0]"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true
                                },
                                ""packageB"": {
                                    ""version"": ""[1.0.0]"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true
                                }
                        },
                        ""centralPackageVersions"": {
                            ""packageA"": ""[2.0.0]"",
                            ""packageB"": ""[1.0.0]""
                        }
                    }
                  }
                }";

                var packageA_Version200 = new SimpleTestPackageContext("packageA", "2.0.0");
                var packageB_Version100 = new SimpleTestPackageContext("packageB", "1.0.0");
                var packageB_Version200 = new SimpleTestPackageContext("packageB", "2.0.0");

                packageA_Version200.Dependencies.Add(packageB_Version200);

                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageA_Version200,
                    packageB_Version100,
                    packageB_Version200
                    );

                // set up the project
                var spec = JsonPackageSpecReader.GetPackageSpec(project1Json, projectName, Path.Combine(projectPath, $"{projectName}.json")).WithTestRestoreMetadata();

                var request = new TestRestoreRequest(spec, sources, pathContext.UserPackagesFolder, logger)
                {
                    LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference
                };

                var command = new RestoreCommand(request);

                // Act
                var result = await command.ExecuteAsync();

                // Assert
                Assert.True(result.Success);
            }
        }

        // P -> X -> Z [1.0.0]
        // P -> Y -> Z >= 2.0.0
        // This creates a conflict.
        [Fact]
        public async Task RestoreCommand_VersionConflict_CentralTransitive_ShowsCorrectErrorMessage()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var logger = new TestLogger();
            var projectName = "TestProject";
            var sources = new List<PackageSource> { new PackageSource(pathContext.PackageSource) };

            var packageX = new SimpleTestPackageContext("x", "1.0.0");
            packageX.Dependencies.Add(new SimpleTestPackageContext("z", "[1.0.0]"));

            var packageY = new SimpleTestPackageContext("y", "1.0.0");
            var packageZ2 = new SimpleTestPackageContext("z", "2.0.0");
            packageY.Dependencies.Add(packageZ2);

            await SimpleTestPackageUtility.CreatePackagesWithoutDependenciesAsync(
                pathContext.PackageSource,
                packageX,
                packageY,
                new SimpleTestPackageContext("z", "1.0.0"),
                packageZ2,
                new SimpleTestPackageContext("z", "3.0.0")
                );

            var packageSpec = @"
            {
              ""restore"": {
                ""centralPackageVersionsManagementEnabled"": true,
                ""CentralPackageTransitivePinningEnabled"": true
              },
              ""frameworks"": {
                ""net472"": {
                  ""dependencies"": {
                    ""x"": {
                      ""version"": ""[1.0.0,)"",
                      ""target"": ""Package"",
                      ""versionCentrallyManaged"": true
                    },
                    ""y"": {
                      ""version"": ""[1.0.0,)"",
                      ""target"": ""Package"",
                      ""versionCentrallyManaged"": true
                    }
                  },
                  ""centralPackageVersions"": {
                    ""x"": ""[1.0.0,)"",
                    ""y"": ""[1.0.0,)"",
                  }
                }
              }
            }";

            var spec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec(projectName, pathContext.SolutionRoot, packageSpec);
            spec.RestoreMetadata.UseLegacyDependencyResolver = true;
            var request = new TestRestoreRequest(spec, sources, pathContext.UserPackagesFolder, logger);
            var command = new RestoreCommand(request);

            // Act
            var result = await command.ExecuteAsync();

            // Assert
            result.Success.Should().BeFalse(logger.ShowMessages());

            result.LockFile.LogMessages.Should().Contain(e => e.Code == NuGetLogCode.NU1107);

            var errorMessage = result.LockFile.LogMessages[0].Message;

            var expectedMessage = string.Format(
                                Strings.Log_VersionConflictForCentralTransitive,
                               "z", "z 2.0.0");
            errorMessage.Should().StartWith(expectedMessage);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task RestoreCommand_CentralPackageManagement_ErrorWhenFloatingCentralVersions(bool enabled)
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    new SimpleTestPackageContext("foo", "1.0.0"));

                using var context = new SourceCacheContext();

                var projectName = "TestProject";
                var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
                var outputPath = Path.Combine(projectPath, "obj");
                // Package Bar does not have a corresponding PackageVersion
                var packageRefDependecyFoo = new LibraryDependency()
                {
                    LibraryRange = new LibraryRange("foo", versionRange: null, typeConstraint: LibraryDependencyTarget.Package),
                };

                var centralVersionFoo = new CentralPackageVersion("foo", VersionRange.Parse("1.*", allowFloating: true));

                var tfi = CreateTargetFrameworkInformation(
                    [packageRefDependecyFoo],
                    new List<CentralPackageVersion>() { centralVersionFoo });

                var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>() { tfi })
                {
                    FilePath = projectPath,
                    Name = projectName,
                    RestoreMetadata = new ProjectRestoreMetadata()
                    {
                        ProjectUniqueName = projectName,
                        CentralPackageVersionsEnabled = true,
                        CentralPackageFloatingVersionsEnabled = enabled,
                        ProjectStyle = ProjectStyle.PackageReference,
                        OutputPath = outputPath,
                    }
                };

                var dgspec = new DependencyGraphSpec();
                dgspec.AddProject(packageSpec);

                var sources = new List<PackageSource> { new PackageSource(pathContext.PackageSource) };
                var logger = new TestLogger();

                var request = new TestRestoreRequest(packageSpec, sources, "", logger)
                {
                    LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference
                };

                var restoreCommand = new RestoreCommand(request);

                var result = await restoreCommand.ExecuteAsync();

                // Assert
                if (enabled)
                {
                    Assert.True(result.Success);
                }
                else
                {
                    Assert.False(result.Success);
                    Assert.Equal(1, logger.ErrorMessages.Count);
                    logger.ErrorMessages.TryDequeue(out var errorMessage);
                    Assert.EndsWith(string.Format(CultureInfo.CurrentCulture, Strings.Error_CentralPackageManagement_FloatingVersionsNotAllowed, "foo"), errorMessage);

                    var messagesForNU1011 = result.LockFile.LogMessages.Where(m => m.Code == NuGetLogCode.NU1011);
                    Assert.Equal(1, messagesForNU1011.Count());
                }
            }
        }

        [Fact]
        public async Task RestoreCommand_CentralPackageManagement_ErrorWhenNotAllPRItemsHaveCorrespondingPackageVersion()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var projectName = "TestProject";
                var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
                var outputPath = Path.Combine(projectPath, "obj");
                // Package Bar does not have a corresponding PackageVersion
                var packageRefDependencyBar = new LibraryDependency()
                {
                    LibraryRange = new LibraryRange("bar", versionRange: null, typeConstraint: LibraryDependencyTarget.Package),
                };

                var centralVersionFoo = new CentralPackageVersion("foo", VersionRange.Parse("1.0.0"));

                var tfi = CreateTargetFrameworkInformation(
                    [packageRefDependencyBar],
                    new List<CentralPackageVersion>() { centralVersionFoo });

                var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>() { tfi });
                packageSpec.RestoreMetadata = new ProjectRestoreMetadata()
                {
                    ProjectUniqueName = projectName,
                    CentralPackageVersionsEnabled = true,
                    ProjectStyle = ProjectStyle.PackageReference,
                    OutputPath = outputPath,
                };
                packageSpec.FilePath = projectPath;

                var dgspec = new DependencyGraphSpec();
                dgspec.AddProject(packageSpec);

                var sources = new List<PackageSource>();
                var logger = new TestLogger();

                var request = new TestRestoreRequest(dgspec.GetProjectSpec(projectName), sources, "", logger)
                {
                    LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference
                };

                var restoreCommand = new RestoreCommand(request);

                var result = await restoreCommand.ExecuteAsync();

                // Assert
                Assert.False(result.Success);
                Assert.Equal(1, logger.ErrorMessages.Count);
                logger.ErrorMessages.TryDequeue(out var errorMessage);
                Assert.EndsWith(string.Format(CultureInfo.CurrentCulture, Strings.Error_CentralPackageManagement_MissingPackageVersion, "bar"), errorMessage);

                var messagesForNU1010 = result.LockFile.LogMessages.Where(m => m.Code == NuGetLogCode.NU1010);
                Assert.Equal(1, messagesForNU1010.Count());
            }
        }

        [Fact]
        public async Task RestoreCommand_CentralPackageManagement_Multitargeting_NoFailureSamePackageInTwoFrameworksDirectAndTransitive()
        {
            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();
                var projectName = "TestProject";
                var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
                var sources = new List<PackageSource> { new PackageSource(pathContext.PackageSource) };

                // net472 will have packageA as direct dependency that has packageB as transitive
                // netstandard1.1 will have packageB as direct dependency
                var project1Json = @"
                {
                  ""version"": ""1.0.0"",
                    ""restore"": {
                                    ""projectUniqueName"": ""TestProject"",
                                    ""centralPackageVersionsManagementEnabled"": true
                    },
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                                ""packageA"": {
                                    ""version"": ""[2.0.0]"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true
                                }
                        },
                        ""centralPackageVersions"": {
                            ""packageA"": ""[2.0.0]"",
                            ""packageB"": ""[2.0.0]""
                        }
                    },
                    ""netstandard1.1"": {
                        ""dependencies"": {
                                ""packageB"": {
                                    ""version"": ""[2.0.0]"",
                                    ""target"": ""Package"",
                                    ""versionCentrallyManaged"": true
                                }
                        },
                        ""centralPackageVersions"": {
                            ""packageA"": ""[2.0.0]"",
                            ""packageB"": ""[2.0.0]""
                        }
                    }
                  }
                }";

                var packageA_Version200 = new SimpleTestPackageContext("packageA", "2.0.0");
                var packageB_Version200 = new SimpleTestPackageContext("packageB", "2.0.0");

                packageA_Version200.Dependencies.Add(packageB_Version200);

                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageA_Version200,
                    packageB_Version200
                    );

                // set up the project
                var spec = JsonPackageSpecReader.GetPackageSpec(project1Json, projectName, Path.Combine(projectPath, $"{projectName}.json")).WithTestRestoreMetadata();

                var request = new TestRestoreRequest(spec, sources, pathContext.UserPackagesFolder, logger)
                {
                    LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference
                };

                var command = new RestoreCommand(request);

                // Act
                var result = await command.ExecuteAsync();

                // Assert
                Assert.True(result.Success);
            }
        }

        [Fact]
        public async Task RestoreCommand_CentralPackageManagement_AssetsFile_VerifyProjectsReferencesInTargets()
        {
            // Arrange
            var framework = new NuGetFramework("net46");
            var projectName1 = "TestProject1";
            var projectName2 = "TestProject2";
            var packageName = "foo";
            var dummyPackageName = "dummy";
            var packageVersion = "1.0.0";

            using (var pathContext = new SimpleTestPathContext())
            {
                var projectPath1 = Path.Combine(pathContext.SolutionRoot, projectName1, $"{projectName1}.csproj");
                var projectPath2 = Path.Combine(pathContext.SolutionRoot, projectName2, $"{projectName2}.csproj");
                var sources = new List<PackageSource>();
                sources.Add(new PackageSource(pathContext.PackageSource));
                var logger = new TestLogger();

                var dependencyFoo = new LibraryDependency()
                {
                    LibraryRange = new LibraryRange() { Name = packageName }
                };
                var centralVersionFoo = new CentralPackageVersion(packageName, VersionRange.Parse(packageVersion));
                var centralVersionDummy = new CentralPackageVersion(dummyPackageName, VersionRange.Parse(packageVersion));

                var packageFooContext = new SimpleTestPackageContext(packageName, packageVersion);
                packageFooContext.AddFile("runtimes/win7-x64/lib/net46/foo.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageFooContext);

                var packageDummyontext = new SimpleTestPackageContext(dummyPackageName, packageVersion);
                packageDummyontext.AddFile("runtimes/win7-x64/lib/net46/dummy.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageDummyontext);

                var tfi = CreateTargetFrameworkInformation(
                    [dependencyFoo],
                    new List<CentralPackageVersion>() { centralVersionFoo, centralVersionDummy },
                    framework);

                PackageSpec packageSpec2 = CreatePackageSpec(new List<TargetFrameworkInformation>() { tfi }, framework, projectName2, projectPath2, centralPackageManagementEnabled: true);
                PackageSpec packageSpec1 = CreatePackageSpec(new List<TargetFrameworkInformation>() { tfi }, framework, projectName1, projectPath1, centralPackageManagementEnabled: true);
                packageSpec1 = packageSpec1.WithTestProjectReference(packageSpec2);

                var dgspec = new DependencyGraphSpec();
                dgspec.AddProject(packageSpec1);

                var request = new TestRestoreRequest(dgspec.GetProjectSpec(projectName1), sources, pathContext.PackagesV2, logger)
                {
                    LockFilePath = Path.Combine(projectPath1, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference
                };
                request.ExternalProjects.Add(new ExternalProjectReference(
                   projectName1,
                   packageSpec1,
                   projectPath1,
                   new string[] { projectName2 }));

                request.ExternalProjects.Add(new ExternalProjectReference(
                   projectName2,
                   packageSpec2,
                   projectPath2,
                   Array.Empty<string>()));

                var restoreCommand = new RestoreCommand(request);
                var result = await restoreCommand.ExecuteAsync();
                var lockFile = result.LockFile;

                var targetLib = lockFile.Targets.First().Libraries.FirstOrDefault(l => l.Name == projectName2);

                // Assert
                Assert.True(result.Success);
                Assert.NotNull(targetLib);
                Assert.Equal(1, targetLib.Dependencies.Count);
                Assert.Contains(targetLib.Dependencies, d => d.Id == packageName);
            }
        }

        /// <summary>
        /// Verifies that when a transitive package version is pinned, the PrivateAssets flow from the package that pulled it into the graph to the pinned dependency.
        /// </summary>
        /// <returns></returns>
        [Fact]
        public async Task RestoreCommand_CentralPackageManagement_AssetsFile_PrivateAssetsFlowsToPinnedDependenciesWithTopLevelDependency()
        {
            // Arrange
            var framework = new NuGetFramework("net46");

            using (var pathContext = new SimpleTestPathContext())
            {
                var projectInfo = new
                {
                    Name = "ProjectA",
                    Directory = Directory.CreateDirectory(Path.Combine(pathContext.SolutionRoot, "ProjectA")),
                    Path = new FileInfo(Path.Combine(pathContext.SolutionRoot, "ProjectA", "Project1.csproj")).FullName
                };

                var logger = new TestLogger();

                // PackageA 1.0.0 -> PackageB 1.0.0 -> PackageC 1.0.0 -> PackageD 1.0.0
                var packageA = new PackageIdentity("PackageA", new NuGetVersion("1.0.0"));
                var packageB = new PackageIdentity("PackageB", new NuGetVersion("1.0.0"));
                var packageC = new PackageIdentity("PackageC", new NuGetVersion("1.0.0"));
                var packageD = new PackageIdentity("PackageD", new NuGetVersion("1.0.0"));

                var packageDContext = new SimpleTestPackageContext(packageD);
                packageDContext.AddFile("lib/net46/PackageD.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageDContext);

                var packageCContext = new SimpleTestPackageContext(packageC);
                packageCContext.AddFile("lib/net46/PackageC.dll");
                packageCContext.Dependencies.Add(packageDContext);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageCContext);

                var packageBContext = new SimpleTestPackageContext(packageB);
                packageBContext.AddFile("lib/net46/PackageB.dll");
                packageBContext.Dependencies.Add(packageCContext);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageBContext);

                var packageAContext = new SimpleTestPackageContext(packageA);
                packageAContext.AddFile("lib/net46/PackageA.dll");
                packageAContext.Dependencies.Add(packageBContext);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageAContext);

                var tfi = CreateTargetFrameworkInformation(
                    [
                        new LibraryDependency()
                        {
                            LibraryRange = new LibraryRange()
                            {
                                Name = packageA.Id,
                                TypeConstraint = LibraryDependencyTarget.Package,
                            },
                            VersionCentrallyManaged = true,
                            SuppressParent = LibraryIncludeFlags.Runtime | LibraryIncludeFlags.Compile
                        },
                        new LibraryDependency()
                        {
                            LibraryRange = new LibraryRange()
                            {
                                Name = packageB.Id,
                                TypeConstraint = LibraryDependencyTarget.Package,
                            },
                            VersionCentrallyManaged = true,
                            SuppressParent = LibraryIncludeFlags.Build
                        }
                    ],
                    new List<CentralPackageVersion>
                    {
                        new CentralPackageVersion(packageA.Id, new VersionRange(packageA.Version)),
                        new CentralPackageVersion(packageB.Id, new VersionRange(packageB.Version)),
                        new CentralPackageVersion(packageD.Id, new VersionRange(packageD.Version))
                    },
                    framework);

                PackageSpec packageSpec = CreatePackageSpec(
                    new List<TargetFrameworkInformation>() { tfi },
                    framework,
                    projectInfo.Name,
                    projectInfo.Path,
                    centralPackageManagementEnabled: true,
                    centralPackageTransitivePinningEnabled: true);


                var dgspec = new DependencyGraphSpec();
                dgspec.AddProject(packageSpec);

                var request = new TestRestoreRequest(dgspec.GetProjectSpec(projectInfo.Name), new[] { new PackageSource(pathContext.PackageSource) }, pathContext.PackagesV2, logger)
                {
                    LockFilePath = Path.Combine(projectInfo.Directory.FullName, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference
                };

                var restoreCommand = new RestoreCommand(request);
                var result = await restoreCommand.ExecuteAsync();
                var lockFile = result.LockFile;

                var targetLib = lockFile.Targets.First().Libraries.FirstOrDefault(l => l.Name == packageA.Id);

                // Assert
                Assert.True(result.Success);
                Assert.Equal(1, lockFile.CentralTransitiveDependencyGroups.Count);

                List<LibraryDependency> transitiveDependencies = lockFile.CentralTransitiveDependencyGroups.First().TransitiveDependencies.ToList();

                // Only PackageD should be in the transitive pinned items
                Assert.Equal(1, transitiveDependencies.Count);

                LibraryDependency transitiveDependency = transitiveDependencies.First();

                Assert.Equal(packageD.Id, transitiveDependency.Name);
                Assert.Equal(LibraryIncludeFlags.Build, transitiveDependency.SuppressParent);
            }
        }

        /// <summary>
        /// Verifies that when a transitive package version is pinned, the PrivateAssets flow from the package that pulled it into the graph to the pinned dependency.
        /// </summary>
        /// <returns></returns>
        [Fact]
        public async Task RestoreCommand_CentralPackageManagement_AssetsFile_PrivateAssetsFlowsToPinnedDependenciesWithSingleParent()
        {
            // Arrange
            var framework = new NuGetFramework("net46");

            using (var pathContext = new SimpleTestPathContext())
            {
                var projectInfo = new
                {
                    Name = "ProjectA",
                    Directory = Directory.CreateDirectory(Path.Combine(pathContext.SolutionRoot, "ProjectA")),
                    Path = new FileInfo(Path.Combine(pathContext.SolutionRoot, "ProjectA", "Project1.csproj")).FullName
                };

                var logger = new TestLogger();

                // PackageA 1.0.0 -> PackageB 1.0.0 -> PackageC 1.0.0 -> PackageD 1.0.0
                var packageA = new PackageIdentity("PackageA", new NuGetVersion("1.0.0"));
                var packageB = new PackageIdentity("PackageB", new NuGetVersion("1.0.0"));
                var packageC = new PackageIdentity("PackageC", new NuGetVersion("1.0.0"));
                var packageD = new PackageIdentity("PackageD", new NuGetVersion("1.0.0"));

                var packageDContext = new SimpleTestPackageContext(packageD);
                packageDContext.AddFile("lib/net46/PackageD.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageDContext);

                var packageCContext = new SimpleTestPackageContext(packageC);
                packageCContext.AddFile("lib/net46/PackageC.dll");
                packageCContext.Dependencies.Add(packageDContext);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageCContext);

                var packageBContext = new SimpleTestPackageContext(packageB);
                packageBContext.AddFile("lib/net46/PackageB.dll");
                packageBContext.Dependencies.Add(packageCContext);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageBContext);

                var packageAContext = new SimpleTestPackageContext(packageA);
                packageAContext.AddFile("lib/net46/PackageA.dll");
                packageAContext.Dependencies.Add(packageBContext);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageAContext);

                var tfi = CreateTargetFrameworkInformation(
                    [
                        new LibraryDependency()
                        {
                            LibraryRange = new LibraryRange()
                            {
                                Name = packageA.Id,
                                TypeConstraint = LibraryDependencyTarget.Package,
                            },
                            VersionCentrallyManaged = true,
                            SuppressParent = LibraryIncludeFlags.Runtime | LibraryIncludeFlags.Compile
                        },
                    ],
                    new List<CentralPackageVersion>
                    {
                        new CentralPackageVersion(packageA.Id, new VersionRange(packageA.Version)),
                        new CentralPackageVersion(packageB.Id, new VersionRange(packageB.Version)),
                        new CentralPackageVersion(packageD.Id, new VersionRange(packageD.Version))
                    },
                    framework);

                PackageSpec packageSpec = CreatePackageSpec(
                    new List<TargetFrameworkInformation>() { tfi },
                    framework,
                    projectInfo.Name,
                    projectInfo.Path,
                    centralPackageManagementEnabled: true,
                    centralPackageTransitivePinningEnabled: true);


                var dgspec = new DependencyGraphSpec();
                dgspec.AddProject(packageSpec);

                var request = new TestRestoreRequest(dgspec.GetProjectSpec(projectInfo.Name), new[] { new PackageSource(pathContext.PackageSource) }, pathContext.PackagesV2, logger)
                {
                    LockFilePath = Path.Combine(projectInfo.Directory.FullName, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference
                };

                var restoreCommand = new RestoreCommand(request);
                var result = await restoreCommand.ExecuteAsync();
                var lockFile = result.LockFile;

                var targetLib = lockFile.Targets.First().Libraries.FirstOrDefault(l => l.Name == packageA.Id);

                // Assert
                Assert.True(result.Success);
                Assert.Equal(1, lockFile.CentralTransitiveDependencyGroups.Count);

                List<LibraryDependency> transitiveDependencies = lockFile.CentralTransitiveDependencyGroups.First().TransitiveDependencies.ToList();

                Assert.Equal(2, transitiveDependencies.Count);

                LibraryDependency transitiveDependencyB = transitiveDependencies.Single(i => i.Name.Equals(packageB.Id));

                Assert.Equal(LibraryIncludeFlags.Runtime | LibraryIncludeFlags.Compile, transitiveDependencyB.SuppressParent);

                LibraryDependency transitiveDependencyD = transitiveDependencies.Single(i => i.Name.Equals(packageD.Id));

                Assert.Equal(LibraryIncludeFlags.Runtime | LibraryIncludeFlags.Compile, transitiveDependencyD.SuppressParent);
            }
        }

        [Theory]
        [InlineData(LibraryIncludeFlags.All, 0)]
        [InlineData(LibraryIncludeFlags.None, 1)]
        public async Task RestoreCommand_CentralPackageManagement_AssetsFile_PrivateAssetsFlowsToPinnedDependenciesWithSingleParentProject(LibraryIncludeFlags privateAssets, int expectedCount)
        {
            // Arrange
            using (var testPathContext = new SimpleTestPathContext())
            {
                var logger = new TestLogger();

                var project1Directory = new DirectoryInfo(Path.Combine(testPathContext.SolutionRoot, "Project1"));
                var project2Directory = new DirectoryInfo(Path.Combine(testPathContext.SolutionRoot, "Project2"));

                // Project1 -> Project2 -> PackageA 1.0.0
                var packageA = new SimpleTestPackageContext { Id = "PackageA", Version = "1.0.0", };
                await SimpleTestPackageUtility.CreateFullPackageAsync(testPathContext.PackageSource, packageA);

                var project2Spec = PackageReferenceSpecBuilder.Create("Project2", project2Directory.FullName)
                    .WithTargetFrameworks(new[]
                    {
                        new TargetFrameworkInformation
                        {
                            FrameworkName = NuGetFramework.Parse("net46"),
                            Dependencies =
                            [
                                new LibraryDependency
                                {
                                    LibraryRange = new LibraryRange("PackageA", VersionRange.Parse("1.0.0"), LibraryDependencyTarget.All),
                                    VersionCentrallyManaged = true,
                                },
                            ],
                            CentralPackageVersions = new Dictionary<string, CentralPackageVersion>(StringComparer.OrdinalIgnoreCase)
                            {
                                { "PackageA", new CentralPackageVersion("PackageA", VersionRange.Parse("1.0.0")) },
                            }
                        }
                    })
                    .WithCentralPackageVersionsEnabled()
                    .WithCentralPackageTransitivePinningEnabled()
                    .Build()
                    .WithTestRestoreMetadata();

                var project1Spec = PackageReferenceSpecBuilder.Create("Project1", project1Directory.FullName)
                    .WithTargetFrameworks(new[]
                    {
                        new TargetFrameworkInformation
                        {
                            FrameworkName = NuGetFramework.Parse("net46"),
                            Dependencies = [],
                            CentralPackageVersions = new Dictionary<string, CentralPackageVersion>(StringComparer.OrdinalIgnoreCase)
                            {
                                { "PackageA", new CentralPackageVersion("PackageA", VersionRange.Parse("1.0.0")) },
                            }
                        }
                    })
                    .WithCentralPackageVersionsEnabled()
                    .WithCentralPackageTransitivePinningEnabled()
                    .Build()
                    .WithTestRestoreMetadata()
                    .WithTestProjectReference(project2Spec, privateAssets: privateAssets);

                var restoreContext = new RestoreArgs()
                {
                    Sources = new List<string> { testPathContext.PackageSource },
                    GlobalPackagesFolder = testPathContext.UserPackagesFolder,
                    Log = logger,
                    CacheContext = new TestSourceCacheContext(),
                };

                var request = await ProjectTestHelpers.GetRequestAsync(restoreContext, project1Spec, project2Spec);
                var restoreCommand = new RestoreCommand(request);
                var result = await restoreCommand.ExecuteAsync();
                var lockFile = result.LockFile;

                // Assert
                Assert.True(result.Success);
                Assert.Equal(expectedCount, lockFile.CentralTransitiveDependencyGroups.Count);
            }
        }

        /// <summary>
        /// Verifies that when a transitive package version is pinned and is referenced by multiple parents, the PrivateAssets flow from the package that pulled it into the graph to the pinned dependency.
        /// </summary>
        [Theory]
        [InlineData(
            LibraryIncludeFlags.All, // PrivateAssets="All"
            LibraryIncludeFlags.Build | LibraryIncludeFlags.ContentFiles | LibraryIncludeFlags.Analyzers, // Default PrivateAssets
            LibraryIncludeFlags.Build | LibraryIncludeFlags.ContentFiles | LibraryIncludeFlags.Analyzers)] // Expect only the intersection, in this case the default
        [InlineData(
            LibraryIncludeFlags.Compile | LibraryIncludeFlags.Runtime, // PrivateAssets="Compile;Runtime"
            LibraryIncludeFlags.Compile, // PrivateAssets="Compile"
            LibraryIncludeFlags.Compile)] // The intersection is Compile
        [InlineData(LibraryIncludeFlags.All, LibraryIncludeFlags.All, LibraryIncludeFlags.All)] // When both parents have PrivateAssets="All", expect that the dependency does not flow
        [InlineData(LibraryIncludeFlags.None, LibraryIncludeFlags.None, LibraryIncludeFlags.None)] // When both parents have PrivateAssets="None", expect all assets of the dependency to flow
        [InlineData(LibraryIncludeFlags.None, LibraryIncludeFlags.Runtime | LibraryIncludeFlags.Compile, LibraryIncludeFlags.None)] // When both parents have PrivateAssets="None", expect that the dependency is completely suppressed
        public async Task RestoreCommand_CentralPackageManagement_AssetsFile_PrivateAssetsFlowsToPinnedDependenciesWithMultipleParents(LibraryIncludeFlags suppressParent1, LibraryIncludeFlags suppressParent2, LibraryIncludeFlags expected)
        {
            // Arrange
            var framework = new NuGetFramework("net46");

            using (var pathContext = new SimpleTestPathContext())
            {
                var projectInfo = new
                {
                    Name = "ProjectA",
                    Directory = Directory.CreateDirectory(Path.Combine(pathContext.SolutionRoot, "ProjectA")),
                    Path = new FileInfo(Path.Combine(pathContext.SolutionRoot, "ProjectA", "Project1.csproj")).FullName
                };

                var logger = new TestLogger();

                var packageA = new PackageIdentity("PackageA", new NuGetVersion("1.0.0"));
                var packageB = new PackageIdentity("PackageB", new NuGetVersion("1.0.0"));
                var packageC1_0 = new PackageIdentity("PackageC", new NuGetVersion("1.0.0"));
                var packageC2_0 = new PackageIdentity("PackageC", new NuGetVersion("2.0.0"));

                var packageC2_0Context = new SimpleTestPackageContext(packageC2_0);
                packageC2_0Context.AddFile("lib/net46/PackageC.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageC2_0Context);

                var packageC1_0Context = new SimpleTestPackageContext(packageC1_0);
                packageC1_0Context.AddFile("lib/net46/PackageC.dll");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageC1_0Context);

                // PackageB 1.0.0 -> PackageC 2.0.0
                var packageBContext = new SimpleTestPackageContext(packageB);
                packageBContext.AddFile("lib/net46/PackageB.dll");
                packageBContext.Dependencies.Add(packageC2_0Context);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageBContext);

                // PackageA 1.0.0 -> PackageC 1.0.0
                var packageAContext = new SimpleTestPackageContext(packageA);
                packageAContext.AddFile("lib/net46/PackageA.dll");
                packageAContext.Dependencies.Add(packageC1_0Context);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageAContext);

                var tfi = CreateTargetFrameworkInformation(
                    [
                        new LibraryDependency()
                        {
                            LibraryRange = new LibraryRange()
                            {
                                Name = packageA.Id,
                                TypeConstraint = LibraryDependencyTarget.Package,
                            },
                            VersionCentrallyManaged = true,
                            SuppressParent = suppressParent1,
                        },
                        new LibraryDependency()
                        {
                            LibraryRange = new LibraryRange()
                            {
                                Name = packageB.Id,
                                TypeConstraint = LibraryDependencyTarget.Package,
                            },
                            VersionCentrallyManaged = true,
                            SuppressParent = suppressParent2,
                        },
                    ],
                    new List<CentralPackageVersion>
                    {
                        new CentralPackageVersion(packageA.Id, new VersionRange(packageA.Version)),
                        new CentralPackageVersion(packageB.Id, new VersionRange(packageB.Version)),
                        new CentralPackageVersion(packageC2_0.Id, new VersionRange(packageC2_0.Version))
                    },
                    framework);

                PackageSpec packageSpec = CreatePackageSpec(
                    new List<TargetFrameworkInformation>() { tfi },
                    framework,
                    projectInfo.Name,
                    projectInfo.Path,
                    centralPackageManagementEnabled: true,
                    centralPackageTransitivePinningEnabled: true);


                var dgspec = new DependencyGraphSpec();
                dgspec.AddProject(packageSpec);

                var request = new TestRestoreRequest(dgspec.GetProjectSpec(projectInfo.Name), new[] { new PackageSource(pathContext.PackageSource) }, pathContext.PackagesV2, logger)
                {
                    LockFilePath = Path.Combine(projectInfo.Directory.FullName, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference
                };

                var restoreCommand = new RestoreCommand(request);
                var result = await restoreCommand.ExecuteAsync();
                var lockFile = result.LockFile;

                // Assert
                Assert.True(result.Success);
                if (expected == LibraryIncludeFlags.All)
                {
                    Assert.Equal(0, lockFile.CentralTransitiveDependencyGroups.Count);
                }
                else
                {
                    Assert.Equal(1, lockFile.CentralTransitiveDependencyGroups.Count);

                    List<LibraryDependency> transitiveDependencies = lockFile.CentralTransitiveDependencyGroups.First().TransitiveDependencies.ToList();

                    Assert.Equal(1, transitiveDependencies.Count);

                    LibraryDependency transitiveDependencyC = transitiveDependencies.Single(i => i.Name.Equals(packageC2_0.Id));

                    Assert.Equal(expected, transitiveDependencyC.SuppressParent);
                }
            }
        }

        [Fact]
        public async Task RestoreCommand_CentralVersion_AssetsFile_UnresolvedTransitivelyPinnedPackage()
        {
            // Arrange
            var framework = new NuGetFramework("net46");

            using (var pathContext = new SimpleTestPathContext())
            {
                var projectDirectory = new DirectoryInfo(Path.Combine(pathContext.SolutionRoot, "Project1"));

                // PackageA 1.0.0 -> PackageB 1.0.0
                var packageA = new SimpleTestPackageContext { Id = "PackageA", Version = "1.0.0", };
                var packageB = new SimpleTestPackageContext { Id = "PackageB", Version = "1.0.0", };

                packageA.Dependencies.Add(packageB);

                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, packageA);

                var projectSpec = PackageReferenceSpecBuilder.Create("Project1", projectDirectory.FullName)
                    .WithTargetFrameworks(
                    [
                        new TargetFrameworkInformation
                        {
                            FrameworkName = NuGetFramework.Parse("net46"),
                            Dependencies =
                            [
                                new LibraryDependency
                                {
                                    LibraryRange = new LibraryRange(packageA.PackageName, VersionRange.Parse(packageA.Version), LibraryDependencyTarget.All),
                                    VersionCentrallyManaged = true,
                                },
                            ],
                            CentralPackageVersions = new Dictionary<string, CentralPackageVersion>(StringComparer.OrdinalIgnoreCase)
                            {
                                { packageA.PackageName, new CentralPackageVersion(packageA.PackageName, VersionRange.Parse(packageA.Version)) },
                                { packageB.PackageName, new CentralPackageVersion(packageB.PackageName, VersionRange.Parse(packageB.Version)) }
                            }
                        }
                    ])
                    .WithCentralPackageVersionsEnabled()
                    .WithCentralPackageTransitivePinningEnabled()
                    .Build()
                    .WithTestRestoreMetadata();

                // Act
                var restoreContext = new RestoreArgs()
                {
                    Sources = new List<string> { pathContext.PackageSource },
                    GlobalPackagesFolder = pathContext.UserPackagesFolder,
                    Log = NullLogger.Instance,
                    CacheContext = new TestSourceCacheContext(),
                };
                var request = await ProjectTestHelpers.GetRequestAsync(restoreContext, projectSpec);
                var restoreCommand = new RestoreCommand(request);
                var result = await restoreCommand.ExecuteAsync();
                var lockFile = result.LockFile;

                var targetLib = lockFile.Targets.First().Libraries.FirstOrDefault(l => l.Name == packageA.Id);

                // Assert
                Assert.False(result.Success);
                Assert.Equal(0, lockFile.CentralTransitiveDependencyGroups.Count);
            }
        }

        /// <summary>
        /// Verifies an error is logged when a user attempts to specify a VersionOverride but the feature is disabled and that restore succeeds if the feature is enabled.
        /// </summary>
        /// <returns></returns>
        [Theory]
        [InlineData(true, true)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(false, false)]
        public async Task RestoreCommand_CentralPackageManagement_ErrorWhenVersionOverrideUsedButIsDisabled(bool isCentralPackageVersionOverrideDisabled, bool isVersionOverrideUsed)
        {
            const string projectName = "TestProject";

            const string packageName = "PackageA";

            // Arrange
            using (var pathContext = new SimpleTestPathContext())
            {
                string projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
                string outputPath = Path.Combine(projectPath, "obj");

                await SimpleTestPackageUtility.CreateFolderFeedV3Async(pathContext.PackageSource, PackageSaveMode.Defaultv3, new SimpleTestPackageContext(packageName, "1.0.0"), new SimpleTestPackageContext(packageName, "2.0.0"));

                var packageRefDependencyFoo = new LibraryDependency()
                {
                    LibraryRange = new LibraryRange(packageName, versionRange: null, typeConstraint: LibraryDependencyTarget.Package),
                    VersionOverride = isVersionOverrideUsed ? new VersionRange(NuGetVersion.Parse("2.0.0")) : null
                };

                var packageVersion = new CentralPackageVersion(packageName, VersionRange.Parse("1.0.0"));

                TargetFrameworkInformation targetFrameworkInformation = CreateTargetFrameworkInformation(
                    [packageRefDependencyFoo],
                    new List<CentralPackageVersion>
                    {
                        packageVersion
                    });

                PackageSpec packageSpec = CreatePackageSpec(new List<TargetFrameworkInformation>() { targetFrameworkInformation }, targetFrameworkInformation.FrameworkName, projectName, projectPath, centralPackageManagementEnabled: true);

                packageSpec.RestoreMetadata.CentralPackageVersionOverrideDisabled = isCentralPackageVersionOverrideDisabled;

                var dgspec = new DependencyGraphSpec();

                dgspec.AddProject(packageSpec);

                var sources = new List<PackageSource>();
                var logger = new TestLogger();

                var request = new TestRestoreRequest(packageSpec, new PackageSource[] { new PackageSource(pathContext.PackageSource) }, pathContext.UserPackagesFolder, logger)
                {
                    LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference,
                };

                var restoreCommand = new RestoreCommand(request);

                var result = await restoreCommand.ExecuteAsync();

                // Assert

                if (isCentralPackageVersionOverrideDisabled && isVersionOverrideUsed)
                {
                    Assert.False(result.Success);

                    Assert.Equal(1, logger.ErrorMessages.Count);

                    logger.ErrorMessages.TryDequeue(out var errorMessage);

                    Assert.True(errorMessage.Contains(NuGetLogCode.NU1013.ToString()));

                    Assert.True(result.LockFile.LogMessages.Any(m => m.Code == NuGetLogCode.NU1013), "Lockfile should contain an error with code NU1013");
                }
                else
                {
                    Assert.True(result.Success);

                    Assert.Equal(0, logger.ErrorMessages.Count);
                }
            }
        }

        [Fact]
        public async Task ExecuteAsync_WithSinglePackage_PopulatesCorrectTelemetry()
        {
            // Arrange
            using var context = new SourceCacheContext();
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472", "a");
            packageSpec.RestoreMetadata.RestoreAuditProperties.EnableAudit = bool.TrueString;
            packageSpec.RestoreMetadata.RestoreAuditProperties.SuppressedAdvisories = new HashSet<string> { "https://cve-1" };

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0"));
            var logger = new TestLogger();

            var request = new TestRestoreRequest(packageSpec, new PackageSource[] { new PackageSource(pathContext.PackageSource) }, pathContext.UserPackagesFolder, logger)
            {
                LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                ProjectStyle = ProjectStyle.PackageReference,
            };

            // Set-up telemetry service - Important to set-up the service *after* the package source creation call as that emits telemetry!
            var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
            var _telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
            _telemetryService
                .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));

            TelemetryActivity.NuGetTelemetryService = _telemetryService.Object;

            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();

            // Assert
            result.Success.Should().BeTrue(because: logger.ShowMessages());
            IEnumerable<string> telEventNames = telemetryEvents.Select(e => e.Name);
            telemetryEvents.Should().HaveCountLessThanOrEqualTo(3);
            telEventNames.Should().Contain("ProjectRestoreInformation");

            var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));

            var expectedProperties = new Dictionary<string, Action<object>>()
            {
                ["RestoreSuccess"] = value => value.Should().Be(true),
                ["NoOpResult"] = value => value.Should().Be(false),
                ["IsCentralVersionManagementEnabled"] = value => value.Should().Be(false),
                ["NoOpCacheFileEvaluationResult"] = value => value.Should().Be(false),
                ["IsLockFileEnabled"] = value => value.Should().Be(false),
                ["IsLockFileValidForRestore"] = value => value.Should().Be(false),
                ["LockFileEvaluationResult"] = value => value.Should().Be(true),
                ["NoOpDuration"] = value => value.Should().NotBeNull(),
                ["TotalUniquePackagesCount"] = value => value.Should().Be(1),
                ["NewPackagesInstalledCount"] = value => value.Should().Be(1),
                ["AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharacters"] = value => value.Should().Be(false),
                ["EvaluateLockFileDuration"] = value => value.Should().NotBeNull(),
                ["CreateRestoreTargetGraphDuration"] = value => value.Should().NotBeNull(),
                ["GenerateRestoreGraphDuration"] = value => value.Should().NotBeNull(),
                ["CreateRestoreResultDuration"] = value => value.Should().NotBeNull(),
                ["WalkFrameworkDependencyDuration"] = value => value.Should().NotBeNull(),
                ["GenerateAssetsFileDuration"] = value => value.Should().NotBeNull(),
                ["ValidateRestoreGraphsDuration"] = value => value.Should().NotBeNull(),
                ["EvaluateDownloadDependenciesDuration"] = value => value.Should().NotBeNull(),
                ["NoOpCacheFileEvaluateDuration"] = value => value.Should().NotBeNull(),
                ["StartTime"] = value => value.Should().NotBeNull(),
                ["EndTime"] = value => value.Should().NotBeNull(),
                ["OperationId"] = value => value.Should().NotBeNull(),
                ["Duration"] = value => value.Should().NotBeNull(),
                ["PackageSourceMapping.IsMappingEnabled"] = value => value.Should().Be(false),
                ["SourcesCount"] = value => value.Should().Be(1),
                ["HttpSourcesCount"] = value => value.Should().Be(0),
                ["LocalSourcesCount"] = value => value.Should().Be(1),
                ["FallbackFoldersCount"] = value => value.Should().Be(0),
                ["Audit.Enabled"] = value => value.Should().Be("enabled"),
                ["AnalyzerAssets.Enabled"] = value => value.Should().BeOfType<bool>(),
                ["AnalyzerAssets.Excluded"] = value => value.Should().BeOfType<bool>(),
                ["AnalyzerAssets.PackagesWithAnalyzers.Count"] = value => value.Should().BeOfType<int>(),
                ["AnalyzerAssets.PackagesWithExcludedAnalyzers.Count"] = value => value.Should().BeOfType<int>(),
                ["AnalyzerAssets.ExcludedByPrivateAssets.Count"] = value => value.Should().BeOfType<int>(),
                ["AnalyzerAssets.ExcludedByExcludeAssets.Count"] = value => value.Should().BeOfType<int>(),
                ["Audit.Level"] = value => value.Should().Be(0),
                ["Audit.Mode"] = value => value.Should().Be("Unknown"),
                ["Audit.SuppressedAdvisories.Defined.Count"] = value => value.Should().Be(1),
                ["PackagesWithFloatingVersionCount"] = value => value.Should().Be(0),
                ["Audit.SuppressedAdvisories.TotalWarningsSuppressed.Count"] = value => value.Should().Be(0),
                ["Audit.SuppressedAdvisories.DistinctAdvisoriesSuppressed.Count"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Direct.Count"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Direct.Severity0"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Direct.Severity1"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Direct.Severity2"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Direct.Severity3"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Direct.SeverityInvalid"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Transitive.Count"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Transitive.Severity0"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Transitive.Severity1"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Transitive.Severity2"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Transitive.Severity3"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.Transitive.SeverityInvalid"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.PackageDownload.Severity0"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.PackageDownload.Severity1"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.PackageDownload.Severity2"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.PackageDownload.Severity3"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.PackageDownload.SeverityInvalid"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.PackageDownloads.TotalWarningsSuppressed.Count"] = value => value.Should().Be(0),
                ["Audit.Vulnerability.PackageDownload.DistinctAdvisoriesSuppressed.Count"] = value => value.Should().Be(0),
                ["Audit.DataSources"] = value => value.Should().Be(0),
                ["Audit.Duration.Download"] = value => value.Should().BeOfType<double>(),
                ["Audit.Duration.Total"] = value => value.Should().BeOfType<double>(),
                ["UseLegacyDependencyResolver"] = value => value.Should().BeOfType<bool>(),
                ["UsedLegacyDependencyResolver"] = value => value.Should().BeOfType<bool>(),
                ["TargetFrameworks"] = value => value.Should().Be("net472"),
                ["TargetFrameworksCount"] = value => value.Should().Be(1),
                ["RuntimeIdentifiersCount"] = value => value.Should().Be(0),
                ["TreatWarningsAsErrors"] = value => value.Should().Be(false),
                ["SDKAnalysisLevel"] = value => value.Should().Be(null),
                ["UsingMicrosoftNETSdk"] = value => value.Should().Be(false),
                ["IsPackageInstallationTrigger"] = value => value.Should().Be(false),
                ["ForceRestore"] = value => value.Should().Be(false),
                ["UpdatedAssetsFile"] = value => value.Should().Be(true),
                ["UpdatedMSBuildFiles"] = value => value.Should().Be(true),
                ["NETSdkVersion"] = value => value.Should().Be(null),
                ["Pruning.FrameworksEnabled.Count"] = value => value.Should().BeOfType<int>(),
                ["Pruning.FrameworksDisabled.Count"] = value => value.Should().BeOfType<int>(),
                ["Pruning.FrameworksUnsupported.Count"] = value => value.Should().BeOfType<int>(),
                ["Pruning.DefaultEnabled"] = value => value.Should().BeOfType<bool>(),
                ["Pruning.RemovablePackages.Count"] = value => value.Should().BeOfType<int>(),
                ["Pruning.Pruned.Direct.Count"] = value => value.Should().BeOfType<int>(),
                ["UsesLegacyPackagesDirectory"] = value => value.Should().Be(false),
                ["UsesLegacyAssetTargetFallback"] = value => value.Should().Be(false),
            };

            HashSet<string> actualProperties = new();
            foreach (var eventProperty in projectInformationEvent)
            {
                actualProperties.Add(eventProperty.Key);
            }

            expectedProperties.Keys.Except(actualProperties).Should().BeEmpty();
            actualProperties.Except(expectedProperties.Keys).Should().BeEmpty();

            foreach (var kvp in expectedProperties)
            {
                object value = projectInformationEvent[kvp.Key];
                kvp.Value(value);
            }
        }

        [Theory]
        [InlineData("1.0.0", 0)]
        [InlineData("[1.0.0]", 0)]
        [InlineData("*", 1)]
        [InlineData("1.*", 1)]
        [InlineData("1.0.*", 1)]
        [InlineData("1.0.0-*", 1)]
        public void CountPackagesWithFloatingVersion_WithSingleDependency_ReturnsExpectedCount(string version, int expectedCount)
        {
            // Arrange
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec("TestProject", @"C:\", "net8.0", "packageA", version);

            // Act
            int actualCount = RestoreCommand.CountPackagesWithFloatingVersion(packageSpec);

            // Assert
            actualCount.Should().Be(expectedCount);
        }

        [Fact]
        public void CountPackagesWithFloatingVersion_WithSamePackageFloatingInMultipleFrameworks_CountsPackageOnce()
        {
            // Arrange
            const string spec = @"
                {
                    ""frameworks"": {
                        ""net8.0"": {
                            ""dependencies"": {
                                ""packageA"" : ""1.0.*"",
                                ""packageB"" : ""2.0.0""
                            }
                        },
                        ""net9.0"": {
                            ""dependencies"": {
                                ""packageA"" : ""1.0.*""
                            }
                        }
                    }
                }";
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpecWithProjectNameAndSpec("TestProject", @"C:\", spec);

            // Act
            int actualCount = RestoreCommand.CountPackagesWithFloatingVersion(packageSpec);

            // Assert
            actualCount.Should().Be(1);
        }

        [Fact]
        public void AreFloatingVersionsCompatibleWithPackageSourceCooldown_WithoutSourceMappingAndCooldownEnabled_ReturnsFalse()
        {
            // Arrange
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec("TestProject", @"C:\", "net8.0", "packageA", "1.*");
            var source = new PackageSource("https://source.test/v3/index.json", "source")
            {
                MinPublishAge = TimeSpan.FromHours(24)
            };
            var logger = new TestLogger();
            var request = new TestRestoreRequest(packageSpec, [source], @"C:\packages", logger);

            // Act
            bool result = RestoreCommand.AreFloatingVersionsCompatibleWithPackageSourceCooldown(request, logger);

            // Assert
            result.Should().BeFalse();
            logger.LogMessages.Should().ContainSingle(message => message.Code == NuGetLogCode.NU1020);
        }

        [Fact]
        public void AreFloatingVersionsCompatibleWithPackageSourceCooldown_WithPackageMappedOnlyToSourceWithoutCooldown_ReturnsTrue()
        {
            // Arrange
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec("TestProject", @"C:\", "net8.0", "packageA", "1.*");
            var sourceWithCooldown = new PackageSource("https://cooldown.test/v3/index.json", "cooldown")
            {
                MinPublishAge = TimeSpan.FromHours(24)
            };
            var sourceWithoutCooldown = new PackageSource("https://immediate.test/v3/index.json", "immediate");
            var packageSourceMapping = new PackageSourceMapping(new Dictionary<string, IReadOnlyList<string>>
            {
                ["immediate"] = ["packageA"]
            });
            var logger = new TestLogger();
            var request = new TestRestoreRequest(
                packageSpec,
                [sourceWithCooldown, sourceWithoutCooldown],
                @"C:\packages",
                new TestSourceCacheContext(),
                packageSourceMapping,
                logger);

            // Act
            bool result = RestoreCommand.AreFloatingVersionsCompatibleWithPackageSourceCooldown(request, logger);

            // Assert
            result.Should().BeTrue();
            logger.LogMessages.Should().BeEmpty();
        }

        [Fact]
        public void AreFloatingVersionsCompatibleWithPackageSourceCooldown_WithPackageMappedToSourceWithCooldown_ReturnsFalse()
        {
            // Arrange
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec("TestProject", @"C:\", "net8.0", "packageA", "1.*");
            var sourceWithCooldown = new PackageSource("https://cooldown.test/v3/index.json", "cooldown")
            {
                MinPublishAge = TimeSpan.FromHours(24)
            };
            var sourceWithoutCooldown = new PackageSource("https://immediate.test/v3/index.json", "immediate");
            var packageSourceMapping = new PackageSourceMapping(new Dictionary<string, IReadOnlyList<string>>
            {
                ["COOLDOWN"] = ["packageA"]
            });
            var logger = new TestLogger();
            var request = new TestRestoreRequest(
                packageSpec,
                [sourceWithCooldown, sourceWithoutCooldown],
                @"C:\packages",
                new TestSourceCacheContext(),
                packageSourceMapping,
                logger);

            // Act
            bool result = RestoreCommand.AreFloatingVersionsCompatibleWithPackageSourceCooldown(request, logger);

            // Assert
            result.Should().BeFalse();
            logger.LogMessages.Should().ContainSingle(message => message.Code == NuGetLogCode.NU1020);
        }

        [Fact]
        public void AreFloatingVersionsCompatibleWithPackageSourceCooldown_WithMatchingException_ReturnsTrue()
        {
            // Arrange
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec("TestProject", @"C:\", "net8.0", "packageA", "1.*");
            var source = new PackageSource("https://source.test/v3/index.json", "source")
            {
                MinPublishAge = TimeSpan.FromHours(24)
            };
            var logger = new TestLogger();
            var request = new TestRestoreRequest(packageSpec, [source], @"C:\packages", logger)
            {
                MinPublishAgeExceptions = new MinPublishAgeExceptions(
                    [new MinPublishAgeExceptionItem { Pattern = "packageA" }])
            };

            // Act
            bool result = RestoreCommand.AreFloatingVersionsCompatibleWithPackageSourceCooldown(request, logger);

            // Assert
            result.Should().BeTrue();
            logger.LogMessages.Should().BeEmpty();
        }

        [Fact]
        public void AreFloatingVersionsCompatibleWithPackageSourceCooldown_WithFixedVersionAndCooldownEnabled_ReturnsTrue()
        {
            // Arrange
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec("TestProject", @"C:\", "net8.0", "packageA", "1.0.0");
            var source = new PackageSource("https://source.test/v3/index.json", "source")
            {
                MinPublishAge = TimeSpan.FromHours(24)
            };
            var logger = new TestLogger();
            var request = new TestRestoreRequest(packageSpec, [source], @"C:\packages", logger);

            // Act
            bool result = RestoreCommand.AreFloatingVersionsCompatibleWithPackageSourceCooldown(request, logger);

            // Assert
            result.Should().BeTrue();
            logger.LogMessages.Should().BeEmpty();
        }

        [Fact]
        public async Task ExecuteAsync_WithFloatingVersionAndCooldownEnabled_FailsWithNU1020()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(
                "TestProject",
                pathContext.SolutionRoot,
                "net8.0",
                "packageA",
                "1.*");
            var source = new PackageSource(pathContext.PackageSource, "source")
            {
                MinPublishAge = TimeSpan.FromHours(24)
            };
            var logger = new TestLogger();
            var request = new TestRestoreRequest(packageSpec, [source], pathContext.UserPackagesFolder, logger)
            {
                LockFilePath = Path.Combine(packageSpec.RestoreMetadata.OutputPath, LockFileFormat.AssetsFileName)
            };
            var command = new RestoreCommand(request);

            // Act
            RestoreResult result = await command.ExecuteAsync();

            // Assert
            result.Success.Should().BeFalse();
            logger.LogMessages.Should().ContainSingle(message => message.Code == NuGetLogCode.NU1020);
        }

        [Fact]
        public async Task ExecuteAsync_WithSuppressedWarning_PopulatesCorrectTelemetry()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472", "a");
            packageSpec.RestoreMetadata.ProjectWideWarningProperties.NoWarn.Add(NuGetLogCode.NU1603);

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.5.0"));

            var logger = new TestLogger();

            // Set-up telemetry service - Important to set-up the service *after* the package source creation call as that emits telemetry!
            var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
            var _telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
            _telemetryService
                .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));

            TelemetryActivity.NuGetTelemetryService = _telemetryService.Object;

            //Act
            var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();

            // Assert
            var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));
            Assert.Equal("NU1603", projectInformationEvent["SuppressedWarningCodes"]);
            Assert.Null(projectInformationEvent["WarningCodes"]);
        }

        [Fact]
        public async Task LockFileBuilder_WithUnmatchedTargetAlias_DoesNotThrow()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            const string ProjectName = "TestProject";
            const string PackageId = "a";
            NuGetFramework framework = NuGetFramework.Parse("net45");
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(ProjectName, pathContext.SolutionRoot, framework.GetShortFolderName(), PackageId);

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext(PackageId, "1.0.0"));

            var logger = new TestLogger();
            TestRestoreRequest request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
            RestoreResult restoreResult = await new RestoreCommand(request).ExecuteAsync();
            restoreResult.Success.Should().BeTrue(because: logger.ShowMessages());

            var context = new TestRemoteWalkContext();
            var provider = new DependencyProvider();
            provider.Package(PackageId, "1.0.0");
            context.LocalLibraryProviders.Add(provider);

            var walker = new RemoteDependencyWalker(context);
            GraphNode<RemoteResolveResult> rootNode = await DoWalkAsync(walker, PackageId, framework);
            RestoreTargetGraph targetGraph = RestoreTargetGraph.Create(
                RuntimeGraph.Empty,
                new[] { rootNode },
                context,
                targetAlias: "unmatched",
                framework,
                runtimeIdentifier: null);

            var lockFileBuilder = new LockFileBuilder(
                LockFileFormat.AliasedVersion,
                logger,
                new Dictionary<RestoreTargetGraph, Dictionary<string, LibraryIncludeFlags>>());

            // Act
            Action act = () => lockFileBuilder.CreateLockFile(
                previousLockFile: null,
                packageSpec,
                new[] { targetGraph },
                new[] { new NuGetv3LocalRepository(pathContext.UserPackagesFolder) },
                context,
                new LockFileBuilderCache());

            // Assert
            act.Should().NotThrow();
        }

        [Fact]
        public async Task ExecuteAsync_WithMultiTargetedProject_PopulatesShortTargetFrameworkNamesTelemetry()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472", "a");
            NuGetFramework secondFramework = NuGetFramework.Parse(".NETCoreApp,Version=v8.0");
            packageSpec.TargetFrameworks.Add(new TargetFrameworkInformation() { FrameworkName = secondFramework });
            packageSpec.RestoreMetadata.TargetFrameworks.Add(new ProjectRestoreMetadataFrameworkInfo(secondFramework) { TargetAlias = secondFramework.GetShortFolderName() });
            packageSpec.RestoreMetadata.OriginalTargetFrameworks.Add(secondFramework.GetShortFolderName());

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0"));

            var logger = new TestLogger();
            var request = new TestRestoreRequest(packageSpec, new PackageSource[] { new PackageSource(pathContext.PackageSource) }, pathContext.UserPackagesFolder, logger)
            {
                LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                ProjectStyle = ProjectStyle.PackageReference,
            };

            var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
            var telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
            telemetryService
                .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));

            TelemetryActivity.NuGetTelemetryService = telemetryService.Object;

            // Act
            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();

            // Assert
            result.Success.Should().BeTrue(because: logger.ShowMessages());
            var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));
            projectInformationEvent["TargetFrameworks"].Should().Be("net472;net8.0");
            projectInformationEvent["TargetFrameworksCount"].Should().Be(2);
        }

        [Fact]
        public async Task ExecuteAsync_WithSinglePackage_WhenNoOping_PopulatesCorrectTelemetry()
        {
            // Arrange
            using var context = new SourceCacheContext();
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472", "a");
            packageSpec.RestoreMetadata.ProjectWideWarningProperties.AllWarningsAsErrors = true;
            packageSpec.RestoreMetadata.UsingMicrosoftNETSdk = true;
            packageSpec.RestoreMetadata.SdkAnalysisLevel = NuGetVersion.Parse("9.0.100");
            packageSpec.RestoreSettings.SdkVersion = NuGetVersion.Parse("10.0.100");

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0"));
            var logger = new TestLogger();

            var request = new TestRestoreRequest(packageSpec, new PackageSource[] { new PackageSource(pathContext.PackageSource) }, pathContext.UserPackagesFolder, logger)
            {
                LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                ProjectStyle = ProjectStyle.PackageReference
            };

            // Set-up telemetry service - Important to set-up the service *after* the package source creation call as that emits telemetry!
            var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
            var _telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
            _telemetryService
                .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));

            TelemetryActivity.NuGetTelemetryService = _telemetryService.Object;

            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();
            await result.CommitAsync(logger, CancellationToken.None);
            // Pre-conditions
            result.Success.Should().BeTrue(because: logger.ShowMessages());
            IEnumerable<string> telEventNames = telemetryEvents.Select(e => e.Name);
            telemetryEvents.Should().HaveCountLessThanOrEqualTo(3);
            telEventNames.Should().Contain("ProjectRestoreInformation");

            while (telemetryEvents.TryDequeue(out _))
            {
                // Clear telemetry
            }

            // Act!
            restoreCommand = new RestoreCommand(request);
            result = await restoreCommand.ExecuteAsync();

            telemetryEvents.Should().HaveCount(1);

            var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));

            var expectedProperties = new Dictionary<string, Action<object>>()
            {
                ["RestoreSuccess"] = value => value.Should().Be(true),
                ["NoOpResult"] = value => value.Should().Be(true),
                ["PackagesWithFloatingVersionCount"] = value => value.Should().Be(0),
                ["IsCentralVersionManagementEnabled"] = value => value.Should().Be(false),
                ["NoOpCacheFileEvaluationResult"] = value => value.Should().Be(true),
                ["NoOpRestoreOutputEvaluationResult"] = value => value.Should().Be(true),
                ["NoOpDuration"] = value => value.Should().NotBeNull(),
                ["TotalUniquePackagesCount"] = value => value.Should().Be(1),
                ["NewPackagesInstalledCount"] = value => value.Should().Be(0),
                ["NoOpCacheFileEvaluateDuration"] = value => value.Should().NotBeNull(),
                ["StartTime"] = value => value.Should().NotBeNull(),
                ["EndTime"] = value => value.Should().NotBeNull(),
                ["OperationId"] = value => value.Should().NotBeNull(),
                ["Duration"] = value => value.Should().NotBeNull(),
                ["NoOpRestoreOutputEvaluationDuration"] = value => value.Should().NotBeNull(),
                ["NoOpReplayLogsDuration"] = value => value.Should().NotBeNull(),
                ["PackageSourceMapping.IsMappingEnabled"] = value => value.Should().Be(false),
                ["SourcesCount"] = value => value.Should().Be(1),
                ["HttpSourcesCount"] = value => value.Should().Be(0),
                ["LocalSourcesCount"] = value => value.Should().Be(1),
                ["FallbackFoldersCount"] = value => value.Should().Be(0),
                ["IsLockFileEnabled"] = value => value.Should().Be(false),
                ["NoOpCacheFileAgeDays"] = value => value.Should().NotBeNull(),
                ["AnalyzerAssets.Enabled"] = value => value.Should().BeOfType<bool>(),
                ["UseLegacyDependencyResolver"] = value => value.Should().BeOfType<bool>(),
                ["UsedLegacyDependencyResolver"] = value => value.Should().BeOfType<bool>(),
                ["Audit.Enabled"] = value => value.Should().BeOfType<string>(),
                ["TargetFrameworks"] = value => value.Should().Be("net472"),
                ["TargetFrameworksCount"] = value => value.Should().Be(1),
                ["RuntimeIdentifiersCount"] = value => value.Should().Be(0),
                ["TreatWarningsAsErrors"] = value => value.Should().Be(true),
                ["SDKAnalysisLevel"] = value => value.Should().Be(NuGetVersion.Parse("9.0.100")),
                ["UsingMicrosoftNETSdk"] = value => value.Should().Be(true),
                ["IsPackageInstallationTrigger"] = value => value.Should().Be(false),
                ["ForceRestore"] = value => value.Should().Be(false),
                ["UpdatedAssetsFile"] = value => value.Should().Be(false),
                ["UpdatedMSBuildFiles"] = value => value.Should().Be(false),
                ["NETSdkVersion"] = value => value.Should().Be(NuGetVersion.Parse("10.0.100")),
                ["Pruning.FrameworksEnabled.Count"] = value => value.Should().Be(0),
                ["Pruning.FrameworksDisabled.Count"] = value => value.Should().Be(0),
                ["Pruning.FrameworksUnsupported.Count"] = value => value.Should().Be(1),
                ["Pruning.DefaultEnabled"] = value => value.Should().Be(false),
                ["UsesLegacyPackagesDirectory"] = value => value.Should().Be(false),
                ["UsesLegacyAssetTargetFallback"] = value => value.Should().Be(false),
            };

            HashSet<string> actualProperties = new();
            foreach (var eventProperty in projectInformationEvent)
            {
                actualProperties.Add(eventProperty.Key);
            }

            expectedProperties.Keys.Except(actualProperties).Should().BeEmpty();
            actualProperties.Except(expectedProperties.Keys).Should().BeEmpty();

            foreach (var kvp in expectedProperties)
            {
                object value = projectInformationEvent[kvp.Key];
                kvp.Value(value);
            }
        }

        [Fact]
        public async Task ExecuteAsync_WithPartiallyPopulatedGlobalPackagesFolder_PopulatesNewlyInstalledPackagesTelemetry()
        {
            // Arrange
            using var context = new SourceCacheContext();
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472", "a");
            var packageA = new SimpleTestPackageContext("a", "1.0.0");
            var packageB = new SimpleTestPackageContext("b", "1.0.0");
            packageA.Dependencies.Add(packageB);

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageA,
                packageB);

            // package B should be installed in the global packages folder.

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.UserPackagesFolder,
                PackageSaveMode.Defaultv3,
                packageB);

            var logger = new TestLogger();

            var request = new TestRestoreRequest(packageSpec, new PackageSource[] { new PackageSource(pathContext.PackageSource) }, pathContext.UserPackagesFolder, logger)
            {
                LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                ProjectStyle = ProjectStyle.PackageReference
            };

            // Set-up telemetry service - Important to set-up the service *after* the package source creation call as that emits telemetry!
            var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
            var _telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
            _telemetryService
                .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));

            TelemetryActivity.NuGetTelemetryService = _telemetryService.Object;

            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();
            await result.CommitAsync(logger, CancellationToken.None);

            // Assert
            result.Success.Should().BeTrue(because: logger.ShowMessages());
            IEnumerable<string> telEventNames = telemetryEvents.Select(e => e.Name);
            telemetryEvents.Should().HaveCountLessThanOrEqualTo(3);
            telEventNames.Should().Contain("ProjectRestoreInformation");

            var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));

            var expectedProperties = new Dictionary<string, Action<object>>()
            {
                ["RestoreSuccess"] = value => value.Should().Be(true),
                ["NoOpResult"] = value => value.Should().Be(false),
                ["IsCentralVersionManagementEnabled"] = value => value.Should().Be(false),
                ["NoOpCacheFileEvaluationResult"] = value => value.Should().Be(false),
                ["IsLockFileEnabled"] = value => value.Should().Be(false),
                ["IsLockFileValidForRestore"] = value => value.Should().Be(false),
                ["LockFileEvaluationResult"] = value => value.Should().Be(true),
                ["NoOpDuration"] = value => value.Should().NotBeNull(),
                ["TotalUniquePackagesCount"] = value => value.Should().Be(2),
                ["PackagesWithFloatingVersionCount"] = value => value.Should().Be(0),
                ["AnalyzerAssets.Enabled"] = value => value.Should().BeOfType<bool>(),
                ["AnalyzerAssets.Excluded"] = value => value.Should().BeOfType<bool>(),
                ["AnalyzerAssets.PackagesWithAnalyzers.Count"] = value => value.Should().BeOfType<int>(),
                ["AnalyzerAssets.PackagesWithExcludedAnalyzers.Count"] = value => value.Should().BeOfType<int>(),
                ["AnalyzerAssets.ExcludedByPrivateAssets.Count"] = value => value.Should().BeOfType<int>(),
                ["AnalyzerAssets.ExcludedByExcludeAssets.Count"] = value => value.Should().BeOfType<int>(),
                ["NewPackagesInstalledCount"] = value => value.Should().Be(1),
                ["AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharacters"] = value => value.Should().Be(false),
                ["EvaluateLockFileDuration"] = value => value.Should().NotBeNull(),
                ["CreateRestoreTargetGraphDuration"] = value => value.Should().NotBeNull(),
                ["GenerateRestoreGraphDuration"] = value => value.Should().NotBeNull(),
                ["CreateRestoreResultDuration"] = value => value.Should().NotBeNull(),
                ["WalkFrameworkDependencyDuration"] = value => value.Should().NotBeNull(),
                ["GenerateAssetsFileDuration"] = value => value.Should().NotBeNull(),
                ["ValidateRestoreGraphsDuration"] = value => value.Should().NotBeNull(),
                ["EvaluateDownloadDependenciesDuration"] = value => value.Should().NotBeNull(),
                ["NoOpCacheFileEvaluateDuration"] = value => value.Should().NotBeNull(),
                ["StartTime"] = value => value.Should().NotBeNull(),
                ["EndTime"] = value => value.Should().NotBeNull(),
                ["OperationId"] = value => value.Should().NotBeNull(),
                ["Duration"] = value => value.Should().NotBeNull(),
                ["PackageSourceMapping.IsMappingEnabled"] = value => value.Should().Be(false),
                ["SourcesCount"] = value => value.Should().Be(1),
                ["HttpSourcesCount"] = value => value.Should().Be(0),
                ["LocalSourcesCount"] = value => value.Should().Be(1),
                ["FallbackFoldersCount"] = value => value.Should().Be(0),
                ["Audit.Enabled"] = value => value.Should().BeOfType<string>(),
                ["UseLegacyDependencyResolver"] = value => value.Should().BeOfType<bool>(),
                ["UsedLegacyDependencyResolver"] = value => value.Should().BeOfType<bool>(),
                ["TargetFrameworks"] = value => value.Should().Be("net472"),
                ["TargetFrameworksCount"] = value => value.Should().Be(1),
                ["RuntimeIdentifiersCount"] = value => value.Should().Be(0),
                ["TreatWarningsAsErrors"] = value => value.Should().Be(false),
                ["SDKAnalysisLevel"] = value => value.Should().Be(null),
                ["UsingMicrosoftNETSdk"] = value => value.Should().Be(false),
                ["IsPackageInstallationTrigger"] = value => value.Should().Be(false),
                ["ForceRestore"] = value => value.Should().Be(false),
                ["UpdatedAssetsFile"] = value => value.Should().Be(true),
                ["UpdatedMSBuildFiles"] = value => value.Should().Be(true),
                ["NETSdkVersion"] = value => value.Should().Be(null),
                ["Pruning.FrameworksEnabled.Count"] = value => value.Should().BeOfType<int>(),
                ["Pruning.FrameworksDisabled.Count"] = value => value.Should().BeOfType<int>(),
                ["Pruning.FrameworksUnsupported.Count"] = value => value.Should().BeOfType<int>(),
                ["Pruning.DefaultEnabled"] = value => value.Should().BeOfType<bool>(),
                ["Pruning.RemovablePackages.Count"] = value => value.Should().BeOfType<int>(),
                ["Pruning.Pruned.Direct.Count"] = value => value.Should().BeOfType<int>(),
                ["UsesLegacyPackagesDirectory"] = value => value.Should().Be(false),
                ["UsesLegacyAssetTargetFallback"] = value => value.Should().Be(false),
            };

            HashSet<string> actualProperties = new();
            foreach (var eventProperty in projectInformationEvent)
            {
                actualProperties.Add(eventProperty.Key);
            }

            expectedProperties.Keys.Except(actualProperties).Should().BeEmpty();
            actualProperties.Except(expectedProperties.Keys).Should().BeEmpty();

            foreach (var kvp in expectedProperties)
            {
                object value = projectInformationEvent[kvp.Key];
                kvp.Value(value);
            }
        }

        /// A 1.0.0 -> C 1.0.0 -> D 1.1.0
        /// B 1.0.0 -> C 1.1.0 -> D 1.0.0
        /// D 1.0.0
        [Fact]
        public async Task ExecuteAsync_WithDowngradesInPrunedSubgraph_DoesNotRaiseNU1605()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var logger = new TestLogger();
            var projectName = "TestProject";
            var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
            var sources = new List<PackageSource> { new PackageSource(pathContext.PackageSource) };

            var project1Json = @"
                {
                  ""version"": ""1.0.0"",
                  ""frameworks"": {
                    ""net472"": {
                        ""dependencies"": {
                            ""A"": ""1.0.0"",
                            ""B"": ""1.0.0"",
                            ""D"" : ""1.0.0""
                        }
                    }
                  }
                }";

            var A = new SimpleTestPackageContext("A", "1.0.0");
            var B = new SimpleTestPackageContext("B", "1.0.0");
            var D100 = new SimpleTestPackageContext("D", "1.0.0");
            var D110 = new SimpleTestPackageContext("D", "1.1.0");
            var C100 = new SimpleTestPackageContext("C", "1.0.0");
            var C110 = new SimpleTestPackageContext("C", "1.1.0");

            A.Dependencies.Add(C100);
            B.Dependencies.Add(C110);
            C100.Dependencies.Add(D110);
            C110.Dependencies.Add(D100);

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                A,
                B,
                D100,
                D110,
                C100,
                C110
                );

            // set up the project
            var spec = JsonPackageSpecReader.GetPackageSpec(project1Json, projectName, Path.Combine(projectPath, $"{projectName}.json")).WithTestRestoreMetadata();

            var request = new TestRestoreRequest(spec, sources, pathContext.UserPackagesFolder, logger)
            {
                LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                ProjectStyle = ProjectStyle.PackageReference
            };

            var command = new RestoreCommand(request);

            // Act
            var result = await command.ExecuteAsync();

            // Assert
            result.Success.Should().BeTrue();
            result.LogMessages.Should().HaveCount(0);
            result.LockFile.Libraries.Count.Should().Be(4);
        }

        /// <summary>
        /// A 1.0 -> D 1.0 (Central transitive)
        ///       -> B 1.0 -> D 3.0 (Central transitive - should be ignored because it is not at root)
        ///                -> C 1.0 -> D 2.0
        /// </summary>
        [Fact]
        public async Task ExecuteAsync_TransitiveDependenciesFromNonRootLibraries_AreIgnored()
        {
            // Arrange
            var framework = new NuGetFramework("net46");
            var projectNameA = "ProjectA";
            var projectNameB = "ProjectB";
            var projectNameC = "ProjectC";
            var packageName = "PackageD";

            using (var pathContext = new SimpleTestPathContext())
            {
                var projectPathA = Path.Combine(pathContext.SolutionRoot, projectNameA, $"{projectNameA}.csproj");
                var projectPathB = Path.Combine(pathContext.SolutionRoot, projectNameB, $"{projectNameB}.csproj");
                var projectPathC = Path.Combine(pathContext.SolutionRoot, projectNameC, $"{projectNameC}.csproj");
                var sources = new List<PackageSource>();
                sources.Add(new PackageSource(pathContext.PackageSource));
                var logger = new TestLogger();

                var dependencyD = new LibraryDependency
                {
                    LibraryRange = new LibraryRange { Name = packageName }
                };

                var centralVersion1 = new CentralPackageVersion(packageName, VersionRange.Parse("1.0.0"));
                var centralVersion2 = new CentralPackageVersion(packageName, VersionRange.Parse("2.0.0"));
                var centralVersion3 = new CentralPackageVersion(packageName, VersionRange.Parse("3.0.0"));

                var package1Context = new SimpleTestPackageContext(packageName, "1.0.0");
                var package2Context = new SimpleTestPackageContext(packageName, "2.0.0");
                var package3Context = new SimpleTestPackageContext(packageName, "3.0.0");
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package1Context);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package2Context);
                await SimpleTestPackageUtility.CreateFullPackageAsync(pathContext.PackageSource, package3Context);

                var tfiA = CreateTargetFrameworkInformation(
                    [], // no direct dependencies
                    new List<CentralPackageVersion>() { centralVersion1 },
                    framework);

                var tfiB = CreateTargetFrameworkInformation(
                    [], // no direct dependencies
                    new List<CentralPackageVersion>() { centralVersion3 },
                    framework);

                var tfiC = CreateTargetFrameworkInformation(
                    [dependencyD], // direct dependency
                    new List<CentralPackageVersion>() { centralVersion2 },
                    framework);

                PackageSpec packageSpecA = CreatePackageSpec(new List<TargetFrameworkInformation>() { tfiA }, framework, projectNameA, projectPathA, centralPackageManagementEnabled: true);
                PackageSpec packageSpecB = CreatePackageSpec(new List<TargetFrameworkInformation>() { tfiB }, framework, projectNameB, projectPathB, centralPackageManagementEnabled: true);
                PackageSpec packageSpecC = CreatePackageSpec(new List<TargetFrameworkInformation>() { tfiC }, framework, projectNameC, projectPathC, centralPackageManagementEnabled: true);
                packageSpecA = packageSpecA.WithTestProjectReference(packageSpecB);
                packageSpecB = packageSpecB.WithTestProjectReference(packageSpecC);
                packageSpecA.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
                packageSpecB.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;
                packageSpecC.RestoreMetadata.CentralPackageTransitivePinningEnabled = true;

                var dgspec = new DependencyGraphSpec();
                dgspec.AddProject(packageSpecA);

                var request = new TestRestoreRequest(dgspec.GetProjectSpec(projectNameA), sources, pathContext.PackagesV2, logger)
                {
                    LockFilePath = Path.Combine(projectPathA, "project.assets.json"),
                    ProjectStyle = ProjectStyle.PackageReference,
                };

                var externalProjectA = new ExternalProjectReference(projectNameA, packageSpecA, projectPathA, new[] { projectNameB });
                var externalProjectB = new ExternalProjectReference(projectNameB, packageSpecB, projectPathB, new[] { projectNameC });
                var externalProjectC = new ExternalProjectReference(projectNameC, packageSpecC, projectPathC, new string[] { });
                request.ExternalProjects.Add(externalProjectA);
                request.ExternalProjects.Add(externalProjectB);
                request.ExternalProjects.Add(externalProjectC);
                var restoreCommand = new RestoreCommand(request);
                var result = await restoreCommand.ExecuteAsync();

                // Assert
                Assert.False(result.Success);
                var downgrades = result.RestoreGraphs.Single().AnalyzeResult.Downgrades;
                downgrades.Count.Should().Be(1);
                var d = downgrades.Single();
                d.DowngradedFrom.Key.ToString().Should().Be("PackageD (>= 2.0.0)");
                d.DowngradedTo.Key.ToString().Should().Be("PackageD (>= 1.0.0)");
            }
        }

        [Fact]
        public async Task ExecuteAsync_ProjectWithWarnings_SkipsWritingAssetsFileWhenUpToDate()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472", "a");

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.5.0"));

            var logger = new TestLogger();

            // Pre-Conditions
            var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();
            result.Success.Should().BeTrue(because: logger.ShowMessages());

            await result.CommitAsync(logger, CancellationToken.None);
            var logMessages = result.LogMessages;
            logMessages.Should().HaveCount(1);
            logMessages[0].Code.Should().Be(NuGetLogCode.NU1603);
            DateTime assetsFileWriteTime = GetFileLastWriteTime(result.LockFilePath);

            // Act
            var forceRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
            forceRequest.AllowNoOp = false;
            var forceRestoreCommand = new RestoreCommand(forceRequest);
            RestoreResult forceResult = await forceRestoreCommand.ExecuteAsync();
            await forceResult.CommitAsync(logger, CancellationToken.None);

            // Assert
            forceResult.Success.Should().BeTrue(because: logger.ShowMessages());
            logMessages = forceResult.LogMessages;
            logMessages.Should().HaveCount(1);
            logMessages[0].Code.Should().Be(NuGetLogCode.NU1603);

            var currentWriteTime = GetFileLastWriteTime(result.LockFilePath);
            currentWriteTime.Should().Be(assetsFileWriteTime);

            static DateTime GetFileLastWriteTime(string path)
            {
                var fileInfo = new FileInfo(path);
                fileInfo.Exists.Should().BeTrue();
                return fileInfo.LastWriteTimeUtc;
            }
        }

        [Fact]
        public async Task ExecuteAsync_ProjectWithDuplicateSources_SkipsWritingAssetsFileWhenUpToDate()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            pathContext.Settings.AddSource("extra-source", pathContext.PackageSource);
            ISettings settings = Settings.LoadDefaultSettings(pathContext.SolutionRoot);
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(settings, projectName, pathContext.SolutionRoot, "net472", "a");

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("a", "1.0.0"));

            var logger = new TestLogger();

            // Pre-Conditions
            var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();
            result.Success.Should().BeTrue(because: logger.ShowMessages());

            await result.CommitAsync(logger, CancellationToken.None);
            result.LogMessages.Should().HaveCount(0);
            DateTime assetsFileWriteTime = GetFileLastWriteTime(result.LockFilePath);

            // Act
            var forceRequest = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
            forceRequest.AllowNoOp = false;
            var forceRestoreCommand = new RestoreCommand(forceRequest);
            RestoreResult forceResult = await forceRestoreCommand.ExecuteAsync();
            await forceResult.CommitAsync(logger, CancellationToken.None);

            // Assert
            forceResult.Success.Should().BeTrue(because: logger.ShowMessages());
            var currentWriteTime = GetFileLastWriteTime(result.LockFilePath);
            currentWriteTime.Should().Be(assetsFileWriteTime);

            static DateTime GetFileLastWriteTime(string path)
            {
                var fileInfo = new FileInfo(path);
                fileInfo.Exists.Should().BeTrue();
                return fileInfo.LastWriteTimeUtc;
            }
        }

        [Fact]
        public async Task ExecuteAsync_WithLegacyAlgorithmOptIn_ExecutesLegacyAlgorithm()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472");
            packageSpec.RestoreMetadata.UseLegacyDependencyResolver = true;

            var logger = new TestLogger();

            // Act
            var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();
            result.Success.Should().BeTrue(because: logger.ShowMessages());

            // Assert
            result.LockFile.PackageSpec.RestoreMetadata.UseLegacyDependencyResolver.Should().BeTrue();
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void GetRestoreOutput_WithProjectLibraries_OnlyIncludesPackageMarkers(
            bool useFallbackFolder,
            bool useNupkgMetadata)
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var packageSpec = ProjectTestHelpers.GetPackageSpec("ProbeConsumer", pathContext.SolutionRoot, "net10.0");
            packageSpec.RestoreMetadata.FallbackFolders.Add(pathContext.FallbackFolder);
            var downloadDependency = new DownloadDependency("ProbeDownload", VersionRange.Parse("[4.5.6]"));
            packageSpec.TargetFrameworks[0] = new TargetFrameworkInformation(packageSpec.TargetFrameworks[0])
            {
                DownloadDependencies = [downloadDependency]
            };

            var projectLibrary = new LockFileLibrary
            {
                Name = "ProbeLibrary",
                Version = NuGetVersion.Parse("2.3.4"),
                Type = LibraryType.Project
            };
            var packageLibrary = new LockFileLibrary
            {
                Name = "ProbePackage",
                Version = NuGetVersion.Parse("3.4.5"),
                Type = LibraryType.Package
            };
            var lockFile = new LockFile
            {
                Libraries = { projectLibrary, packageLibrary }
            };
            var resolver = new VersionFolderPathResolver(
                useFallbackFolder ? pathContext.FallbackFolder : pathContext.UserPackagesFolder);

            // Package markers for the project identity reveal accidental inclusion of project libraries.
            var projectMarker = CreateMarkerFile(projectLibrary.Name, projectLibrary.Version);
            var packageMarker = CreateMarkerFile(packageLibrary.Name, packageLibrary.Version);
            var downloadMarker = CreateMarkerFile(downloadDependency.Name, downloadDependency.VersionRange.MinVersion);
            var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, new TestLogger(), packageSpec);

            // Act
            var output = NoOpRestoreUtilities.GetRestoreOutput(request, lockFile);

            // Assert
            output.Should().NotContain(projectMarker);
            output.Should().Equal(packageMarker, downloadMarker);

            string CreateMarkerFile(string packageId, NuGetVersion version)
            {
                var path = useNupkgMetadata
                    ? resolver.GetNupkgMetadataPath(packageId, version)
                    : resolver.GetHashPath(packageId, version);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, string.Empty);
                return path;
            }
        }

        /// <summary>
        /// Verifies that the <see cref="RestoreCommand.CreateFrameworkRuntimeDefinitions(PackageSpec, ISet{string})" /> method returns pairs with frameworks with no runtimes first, then pairs with frameworks and runtimes after.
        /// </summary>
        [Fact]
        public void CreateFrameworkRuntimeDefinitions_ReturnsPairsInExpectedOrder()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472");
            packageSpec.TargetFrameworks.Add(new TargetFrameworkInformation { FrameworkName = FrameworkConstants.CommonFrameworks.Net80 });

            HashSet<string> runtimeIds = new() { "win-x86", "win-x64" };

            var logger = new TestLogger();

            // Act
            var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, packageSpec);
            var pairs = RestoreCommand.CreateFrameworkRuntimeDefinitions(request.Project, runtimeIds).ToList();

            // Assert
            pairs[0].Framework.Should().Be(FrameworkConstants.CommonFrameworks.Net472);
            pairs[0].RuntimeIdentifier.Should().BeEmpty();

            pairs[1].Framework.Should().Be(FrameworkConstants.CommonFrameworks.Net80);
            pairs[1].RuntimeIdentifier.Should().BeEmpty();

            pairs[2].Framework.Should().Be(FrameworkConstants.CommonFrameworks.Net472);
            pairs[2].RuntimeIdentifier.Should().Be("win-x86");

            pairs[3].Framework.Should().Be(FrameworkConstants.CommonFrameworks.Net472);
            pairs[3].RuntimeIdentifier.Should().Be("win-x64");

            pairs[4].Framework.Should().Be(FrameworkConstants.CommonFrameworks.Net80);
            pairs[4].RuntimeIdentifier.Should().Be("win-x86");

            pairs[5].Framework.Should().Be(FrameworkConstants.CommonFrameworks.Net80);
            pairs[5].RuntimeIdentifier.Should().Be("win-x64");
        }

        private static SimpleTestPackageContext CreateAnalyzerPackageContext(string packageId)
        {
            var package = new SimpleTestPackageContext(packageId)
            {
                UseDefaultRuntimeAssemblies = false,
            };

            package.AddFile("analyzers/dotnet/NeutralAnalyzer.dll");
            package.AddFile("analyzers/dotnet/cs/CSharpAnalyzer.dll");
            package.AddFile("analyzers/dotnet/vb/VisualBasicAnalyzer.dll");
            package.AddFile("analyzers/dotnet/fs/FSharpAnalyzer.dll");
            package.AddFile("analyzers/dotnet/cs/CSharpAnalyzer.resources.dll");
            package.AddFile("analyzers/dotnet/cs/NotAnAnalyzer.exe");
            package.AddFile("analyzers/dotnet/cs/NotAnAnalyzer.winmd");
            package.AddFile("analyzers/dotnet/foo/UnknownFolderAnalyzer.dll");
            package.AddFile("lib/netstandard2.0/Package.dll");

            return package;
        }

        private static PackageSpec CreateAnalyzerPackageSpec(
            string projectDirectory,
            string packageId,
            bool restoreEnableAnalyzerAssets,
            LibraryIncludeFlags includeType = LibraryIncludeFlags.All,
            LibraryIncludeFlags? suppressParent = null,
            string projectName = "AnalyzerProject")
        {
            return CreateAnalyzerProjectSpec(
                projectName,
                projectDirectory,
                [
                    CreateAnalyzerPackageDependency(packageId, includeType, suppressParent),
                ],
                restoreEnableAnalyzerAssets);
        }

        private static PackageSpec CreateAnalyzerProjectSpec(
            string projectName,
            string projectDirectory,
            ImmutableArray<LibraryDependency> dependencies,
            bool restoreEnableAnalyzerAssets)
        {
            var packageSpec = PackageReferenceSpecBuilder.Create(projectName, projectDirectory)
                .WithTargetFrameworks(
                [
                    new TargetFrameworkInformation
                    {
                        FrameworkName = NuGetFramework.Parse("netstandard2.0"),
                        Dependencies = dependencies,
                    },
                ])
                .Build()
                .WithTestRestoreMetadata();

            packageSpec.RestoreMetadata.RestoreEnableAnalyzerAssets = restoreEnableAnalyzerAssets;

            return packageSpec;
        }

        private static LibraryDependency CreateAnalyzerPackageDependency(
            string packageId,
            LibraryIncludeFlags includeType,
            LibraryIncludeFlags? suppressParent)
        {
            return new LibraryDependency
            {
                LibraryRange = new LibraryRange(
                    packageId,
                    VersionRange.Parse("1.0.0"),
                    LibraryDependencyTarget.All),
                IncludeType = includeType,
                SuppressParent = suppressParent ?? LibraryIncludeFlagUtils.DefaultSuppressParent,
            };
        }

        private static List<string> GetAnalyzerAssetPaths(LockFileTargetLibrary targetLibrary)
        {
            return targetLibrary.AnalyzerAssets
                .Select(item => item.Path)
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToList();
        }

        private static void AssertAnalyzerMetadata(LockFileTargetLibrary targetLibrary, string path, string codeLanguage, string compilerApiVersion = null)
        {
            var item = targetLibrary.AnalyzerAssets.Single(a => a.Path == path);

            item.Properties.TryGetValue("codeLanguage", out var actualCodeLanguage);
            actualCodeLanguage.Should().Be(codeLanguage, because: $"{path} should report its code language");

            item.Properties.TryGetValue("compilerApiVersion", out var actualCompilerApiVersion);
            actualCompilerApiVersion.Should().Be(compilerApiVersion, because: $"{path} should report its compiler API version");
        }

        private static void AssertAnalyzerAssetsSelected(LockFileTargetLibrary targetLibrary)
        {
            Assert.Equal(
                new[]
                {
                    "analyzers/dotnet/NeutralAnalyzer.dll",
                    "analyzers/dotnet/cs/CSharpAnalyzer.dll",
                    "analyzers/dotnet/foo/UnknownFolderAnalyzer.dll",
                    "analyzers/dotnet/fs/FSharpAnalyzer.dll",
                    "analyzers/dotnet/vb/VisualBasicAnalyzer.dll",
                },
                GetAnalyzerAssetPaths(targetLibrary));

            // Selected analyzers (including ones that flow across project references) carry their metadata.
            AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/NeutralAnalyzer.dll", codeLanguage: "any");
            AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/cs/CSharpAnalyzer.dll", codeLanguage: "cs");
            AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/foo/UnknownFolderAnalyzer.dll", codeLanguage: "any");
            AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/fs/FSharpAnalyzer.dll", codeLanguage: "fs");
            AssertAnalyzerMetadata(targetLibrary, "analyzers/dotnet/vb/VisualBasicAnalyzer.dll", codeLanguage: "vb");
        }

        private static void AssertAnalyzerAssetsExcluded(LockFileTargetLibrary targetLibrary)
        {
            Assert.Equal(
                new[]
                {
                    "analyzers/dotnet/_._",
                },
                GetAnalyzerAssetPaths(targetLibrary));
        }

        private static LockFileTargetLibrary GetAnalyzerTargetLibrary(LockFile lockFile, string packageId)
        {
            return lockFile.Targets.Single().Libraries.Single(library => library.Name == packageId);
        }

        private static TargetFrameworkInformation CreateTargetFrameworkInformation(ImmutableArray<LibraryDependency> dependencies, List<CentralPackageVersion> centralVersionsDependencies, NuGetFramework framework = null)
        {
            NuGetFramework nugetFramework = framework ?? new NuGetFramework("net40");
            var centralPackageVersions = centralVersionsDependencies.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
            var newDependencies = ApplyCentralVersionInformation(dependencies, centralPackageVersions);

            TargetFrameworkInformation tfi = new TargetFrameworkInformation()
            {
                AssetTargetFallback = true,
                CentralPackageVersions = centralPackageVersions,
                Dependencies = newDependencies,
                FrameworkName = nugetFramework,
                Warn = false,
            };

            return tfi;

            static ImmutableArray<LibraryDependency> ApplyCentralVersionInformation(ImmutableArray<LibraryDependency> packageReferences, IReadOnlyDictionary<string, CentralPackageVersion> centralPackageVersions)
            {
                LibraryDependency[] result = new LibraryDependency[packageReferences.Length];
                for (int i = 0; i < packageReferences.Length; i++)
                {
                    LibraryDependency d = packageReferences[i];
                    if (!d.AutoReferenced && d.LibraryRange.VersionRange == null)
                    {
                        var libraryRange = d.LibraryRange;
                        var versionCentrallyManaged = d.VersionCentrallyManaged;

                        if (d.VersionOverride != null)
                        {
                            libraryRange = new LibraryRange(d.LibraryRange) { VersionRange = d.VersionOverride };
                        }
                        else
                        {
                            if (centralPackageVersions.TryGetValue(d.Name, out CentralPackageVersion centralPackageVersion))
                            {
                                libraryRange = new LibraryRange(d.LibraryRange) { VersionRange = centralPackageVersion.VersionRange };
                            }

                            versionCentrallyManaged = true;
                        }

                        d = new LibraryDependency(d)
                        {
                            LibraryRange = libraryRange,
                            VersionCentrallyManaged = versionCentrallyManaged
                        };
                    }

                    result[i] = d;
                }

                return ImmutableCollectionsMarshal.AsImmutableArray(result);
            }
        }

        private static PackageSpec CreatePackageSpec(List<TargetFrameworkInformation> tfis, NuGetFramework framework, string projectName, string projectPath, bool centralPackageManagementEnabled, bool centralPackageTransitivePinningEnabled = false)
        {
            var packageSpec = new PackageSpec(tfis);
            packageSpec.RestoreMetadata = new ProjectRestoreMetadata()
            {
                ProjectUniqueName = projectName,
                CentralPackageVersionsEnabled = centralPackageManagementEnabled,
                CentralPackageTransitivePinningEnabled = centralPackageTransitivePinningEnabled,
                ProjectStyle = ProjectStyle.PackageReference,
                TargetFrameworks = new List<ProjectRestoreMetadataFrameworkInfo>() { new ProjectRestoreMetadataFrameworkInfo(framework) },
                OutputPath = Path.Combine(projectPath, "obj"),
                ProjectPath = projectPath,
            };
            packageSpec.Name = projectName;
            packageSpec.FilePath = projectPath;

            return packageSpec;
        }

        [Fact]
        public async Task ExecuteAsync_WithASCIIPackageId_AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharactersIsFalse()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472", "My.Package1");

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("My.Package1", "1.0.0"));
            var logger = new TestLogger();

            var request = new TestRestoreRequest(packageSpec, new PackageSource[] { new PackageSource(pathContext.PackageSource) }, pathContext.UserPackagesFolder, logger)
            {
                LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                ProjectStyle = ProjectStyle.PackageReference,
            };

            // Set-up telemetry service - Important to set-up the service *after* the package source creation call as that emits telemetry!
            var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
            var _telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
            _telemetryService
                .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));

            TelemetryActivity.NuGetTelemetryService = _telemetryService.Object;

            // Act
            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();

            // Assert
            result.Success.Should().BeTrue(because: logger.ShowMessages());
            var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));
            projectInformationEvent["AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharacters"].Should().Be(false);
        }

        [Theory]
        [InlineData("Pac\u212Bage")]         // Kelvin sign K (U+212A)
        [InlineData("Package\u03B1")]        // Greek lowercase alpha (U+03B1)
        [InlineData("Package\u00E9")]        // Latin small letter e with acute (U+00E9)
        [InlineData("\u0410.Package")]        // Cyrillic capital A (U+0410)
        public async Task ExecuteAsync_WithNonAlphanumericDotDashOrUnderscorePackageId_AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharactersIsTrue(string packageId)
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472", packageId);

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext(packageId, "1.0.0"));
            var logger = new TestLogger();

            var request = new TestRestoreRequest(packageSpec, new PackageSource[] { new PackageSource(pathContext.PackageSource) }, pathContext.UserPackagesFolder, logger)
            {
                LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                ProjectStyle = ProjectStyle.PackageReference,
            };

            // Set-up telemetry service - Important to set-up the service *after* the package source creation call as that emits telemetry!
            var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
            var _telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
            _telemetryService
                .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));

            TelemetryActivity.NuGetTelemetryService = _telemetryService.Object;

            // Act
            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();

            // Assert
            result.Success.Should().BeTrue(because: logger.ShowMessages());
            var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));
            projectInformationEvent["AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharacters"].Should().Be(true);
        }

        [Theory]
        [InlineData("Pac\u212Bage")]         // Kelvin sign K (U+212A)
        [InlineData("Package\u03B1")]        // Greek lowercase alpha (U+03B1)
        public async Task ExecuteAsync_WithMixedPackageIds_AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharactersIsTrue(string packageId)
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            var projectPath = Path.Combine(pathContext.SolutionRoot, projectName);
            var asciiOnlyPkg = new SimpleTestPackageContext("Some.Package", "1.0.0");
            var NonAlphanumericDotDashOrUnderscorePkg = new SimpleTestPackageContext(packageId, "1.0.0");
            asciiOnlyPkg.Dependencies.Add(NonAlphanumericDotDashOrUnderscorePkg);

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                asciiOnlyPkg,
                NonAlphanumericDotDashOrUnderscorePkg);

            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472", "Some.Package");
            var logger = new TestLogger();

            var request = new TestRestoreRequest(packageSpec, new PackageSource[] { new PackageSource(pathContext.PackageSource) }, pathContext.UserPackagesFolder, logger)
            {
                LockFilePath = Path.Combine(projectPath, "project.assets.json"),
                ProjectStyle = ProjectStyle.PackageReference,
            };

            // Set-up telemetry service - Important to set-up the service *after* the package source creation call as that emits telemetry!
            var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
            var _telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
            _telemetryService
                .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));

            TelemetryActivity.NuGetTelemetryService = _telemetryService.Object;

            // Act
            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();

            // Assert
            result.Success.Should().BeTrue(because: logger.ShowMessages());
            var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));
            projectInformationEvent["AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharacters"].Should().Be(true);
        }

        [Fact]
        public async Task ExecuteAsync_WithNonAlphanumericDotDashOrUnderscoreProjectReferenceName_AndAllAsciiPackageIds_AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharactersIsFalse()
        {

            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var rootProjectName = "TestProject";
            var referencedProjectName = "\u0420\u0435\u0444"; // Cyrillic (Реф)
            var rootProjectPath = Path.Combine(pathContext.SolutionRoot, rootProjectName);

            // Root project depends on an ASCII-only package and references a project with a non-ASCII name.
            PackageSpec rootSpec = ProjectTestHelpers.GetPackageSpec(rootProjectName, pathContext.SolutionRoot, "net472", "My.Package1");
            PackageSpec referencedSpec = ProjectTestHelpers.GetPackageSpec(referencedProjectName, pathContext.SolutionRoot, "net472");
            rootSpec = rootSpec.WithTestProjectReference(referencedSpec);

            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                new SimpleTestPackageContext("My.Package1", "1.0.0"));
            var logger = new TestLogger();

            var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, rootSpec, referencedSpec);

            // Set-up telemetry service - Important to set-up the service *after* the package source creation call as that emits telemetry!
            var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
            var _telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
            _telemetryService
                .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));

            TelemetryActivity.NuGetTelemetryService = _telemetryService.Object;

            // Act
            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();

            // Assert
            result.Success.Should().BeTrue(because: logger.ShowMessages());
            var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));

            // The only package id ("My.Package1") is ASCII, so the flag should be false.
            projectInformationEvent["AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharacters"].Should().Be(false);
        }

        [Fact]
        public async Task ExecuteAsync_WithUnresolvedNonAlphanumericDotDashOrUnderscorePackageId_AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharactersIsFalse()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var projectName = "TestProject";
            var packageId = "Package\u03B1"; // Greek lowercase alpha (U+03B1)
            PackageSpec packageSpec = ProjectTestHelpers.GetPackageSpec(projectName, pathContext.SolutionRoot, "net472", packageId);

            // The package is intentionally NOT published to the feed, so the reference is unresolved and restore fails.
            var logger = new TestLogger();

            var request = new TestRestoreRequest(packageSpec, new PackageSource[] { new PackageSource(pathContext.PackageSource) }, pathContext.UserPackagesFolder, logger)
            {
                ProjectStyle = ProjectStyle.PackageReference,
            };

            // Set-up telemetry service - Important to set-up the service *after* the package source creation call as that emits telemetry!
            var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
            var _telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
            _telemetryService
                .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));

            TelemetryActivity.NuGetTelemetryService = _telemetryService.Object;

            // Act
            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();

            // Assert
            result.Success.Should().BeFalse(because: logger.ShowMessages());
            var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));

            // The package never resolved, so the flag should be false.
            projectInformationEvent["AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharacters"].Should().Be(false);
        }

        [Fact]
        public async Task ExecuteAsync_WithNonExistentProjectReference_AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharactersIsFalse()
        {
            // Arrange
            using var pathContext = new SimpleTestPathContext();
            var rootProjectName = "Project1";

            // Project1 references Project2, but Project2 does not exist on disk (its spec is never written nor passed to
            // restore), which causes NU1104.
            PackageSpec rootSpec = ProjectTestHelpers.GetPackageSpec(rootProjectName, pathContext.SolutionRoot, "net472");
            PackageSpec missingSpec = ProjectTestHelpers.GetPackageSpec("Project2", pathContext.SolutionRoot, "net472");
            rootSpec = rootSpec.WithTestProjectReference(missingSpec);

            var logger = new TestLogger();

            // Only the root project is restored; the referenced Project2 is intentionally absent from disk and the closure.
            var request = ProjectTestHelpers.CreateRestoreRequest(pathContext, logger, rootSpec);

            // Set-up telemetry service - Important to set-up the service *after* the package source creation call as that emits telemetry!
            var telemetryEvents = new ConcurrentQueue<TelemetryEvent>();
            var _telemetryService = new Mock<INuGetTelemetryService>(MockBehavior.Loose);
            _telemetryService
                .Setup(x => x.EmitTelemetryEvent(It.IsAny<TelemetryEvent>()))
                .Callback<TelemetryEvent>(x => telemetryEvents.Enqueue(x));

            TelemetryActivity.NuGetTelemetryService = _telemetryService.Object;

            // Act
            var restoreCommand = new RestoreCommand(request);
            RestoreResult result = await restoreCommand.ExecuteAsync();

            // Assert
            result.Success.Should().BeFalse(because: logger.ShowMessages());
            result.LockFile.LogMessages.Should().Contain(m => m.Code == NuGetLogCode.NU1104, because: logger.ShowMessages());
            var projectInformationEvent = telemetryEvents.Single(e => e.Name.Equals("ProjectRestoreInformation"));

            // No package was restored, so the flag should be false.
            projectInformationEvent["AnyPackageIdContainsNonAlphanumericDotDashOrUnderscoreCharacters"].Should().Be(false);
        }

        private Task<GraphNode<RemoteResolveResult>> DoWalkAsync(RemoteDependencyWalker walker, string name, NuGetFramework framework)
        {
            var range = new LibraryRange
            {
                Name = name,
                VersionRange = new VersionRange(new NuGetVersion("1.0"))
            };

            return walker.WalkAsync(range, framework, runtimeIdentifier: null, runtimeGraph: null, recursive: true);
        }

        [Theory]
        [InlineData("banana/3")]
        [InlineData("foo\\bar")]
        [InlineData("a/b/c")]
        [InlineData("net10.0/linux-x64")]
        public void EnsureNoAliasesWithDisallowedCharacters_WithPathSeparatorInAlias_ReturnsFalseAndLogsNU1019(string invalidAlias)
        {
            var logger = new TestLogger();
            var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>
            {
                new TargetFrameworkInformation
                {
                    FrameworkName = FrameworkConstants.CommonFrameworks.Net80,
                    TargetAlias = invalidAlias
                }
            });
            packageSpec.Name = "TestProject";
            packageSpec.RestoreMetadata = new ProjectRestoreMetadata
            {
                SdkAnalysisLevel = NuGetVersion.Parse("10.0.300"),
                UsingMicrosoftNETSdk = true,
            };

            var result = RestoreCommand.EnsureNoAliasesWithDisallowedCharacters(packageSpec, logger);

            result.Should().BeFalse();
            logger.ErrorMessages.Should().ContainSingle();
            logger.ErrorMessages.Single().Should().Contain(invalidAlias);
            logger.ErrorMessages.Single().Should().Contain("NU1019");
        }

        [Theory]
        [InlineData("apple")]
        [InlineData("banana")]
        [InlineData("net10.0")]
        [InlineData("net10.0-linux")]
        public void EnsureNoAliasesWithDisallowedCharacters_WithValidAlias_ReturnsTrueAndLogsNothing(string validAlias)
        {
            var logger = new TestLogger();
            var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>
            {
                new TargetFrameworkInformation
                {
                    FrameworkName = FrameworkConstants.CommonFrameworks.Net80,
                    TargetAlias = validAlias
                }
            });
            packageSpec.Name = "TestProject";
            packageSpec.RestoreMetadata = new ProjectRestoreMetadata
            {
                SdkAnalysisLevel = NuGetVersion.Parse("10.0.300"),
                UsingMicrosoftNETSdk = true,
            };

            var result = RestoreCommand.EnsureNoAliasesWithDisallowedCharacters(packageSpec, logger);

            result.Should().BeTrue();
            logger.ErrorMessages.Should().BeEmpty();
            logger.WarningMessages.Should().BeEmpty();
        }

        [Theory]
        [InlineData("10.0.200")]
        [InlineData("9.0.100")]
        public void EnsureNoAliasesWithDisallowedCharacters_WithOldSdkAnalysisLevel_ReturnsTrueRegardlessOfAlias(string sdkAnalysisLevel)
        {
            var logger = new TestLogger();
            var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>
            {
                new TargetFrameworkInformation
                {
                    FrameworkName = FrameworkConstants.CommonFrameworks.Net80,
                    TargetAlias = "banana/3"
                }
            });
            packageSpec.Name = "TestProject";
            packageSpec.RestoreMetadata = new ProjectRestoreMetadata
            {
                SdkAnalysisLevel = NuGetVersion.Parse(sdkAnalysisLevel),
                UsingMicrosoftNETSdk = true,
            };

            var result = RestoreCommand.EnsureNoAliasesWithDisallowedCharacters(packageSpec, logger);

            result.Should().BeTrue();
            logger.ErrorMessages.Should().BeEmpty();
        }

        [Fact]
        public void EnsureNoAliasesWithDisallowedCharacters_WithMultipleInvalidAliases_LogsErrorForEach()
        {
            var logger = new TestLogger();
            var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>
            {
                new TargetFrameworkInformation
                {
                    FrameworkName = FrameworkConstants.CommonFrameworks.Net80,
                    TargetAlias = "foo/bar"
                },
                new TargetFrameworkInformation
                {
                    FrameworkName = FrameworkConstants.CommonFrameworks.Net80,
                    TargetAlias = "baz\\qux"
                }
            });
            packageSpec.Name = "TestProject";
            packageSpec.RestoreMetadata = new ProjectRestoreMetadata
            {
                SdkAnalysisLevel = NuGetVersion.Parse("10.0.300"),
                UsingMicrosoftNETSdk = true,
            };

            var result = RestoreCommand.EnsureNoAliasesWithDisallowedCharacters(packageSpec, logger);

            result.Should().BeFalse();
            logger.ErrorMessages.Should().HaveCount(2);
            logger.ErrorMessages.Should().Contain(m => m.Contains("foo/bar"));
            logger.ErrorMessages.Should().Contain(m => m.Contains("baz\\qux"));
        }

        [Theory]
        [InlineData("café")]
        [InlineData("net10.0-línux")]
        [InlineData("日本語")]
        public void EnsureNoAliasesWithDisallowedCharacters_WithNonAsciiAlias_AtV11_ReturnsErrorNU1019(string invalidAlias)
        {
            var logger = new TestLogger();
            var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>
            {
                new TargetFrameworkInformation
                {
                    FrameworkName = FrameworkConstants.CommonFrameworks.Net80,
                    TargetAlias = invalidAlias
                }
            });
            packageSpec.Name = "TestProject";
            packageSpec.RestoreMetadata = new ProjectRestoreMetadata
            {
                SdkAnalysisLevel = NuGetVersion.Parse("11.0.100"),
                UsingMicrosoftNETSdk = true,
            };

            var result = RestoreCommand.EnsureNoAliasesWithDisallowedCharacters(packageSpec, logger);

            result.Should().BeFalse();
            logger.ErrorMessages.Should().ContainSingle();
            logger.ErrorMessages.Single().Should().Contain(invalidAlias);
            logger.ErrorMessages.Single().Should().Contain("NU1019");
        }

        [Theory]
        [InlineData("café")]
        [InlineData("net10.0-línux")]
        [InlineData("日本語")]
        public void EnsureNoAliasesWithDisallowedCharacters_WithNonAsciiAlias_AtV10_0_300_ReturnsWarningNU1019(string invalidAlias)
        {
            var logger = new TestLogger();
            var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>
            {
                new TargetFrameworkInformation
                {
                    FrameworkName = FrameworkConstants.CommonFrameworks.Net80,
                    TargetAlias = invalidAlias
                }
            });
            packageSpec.Name = "TestProject";
            packageSpec.RestoreMetadata = new ProjectRestoreMetadata
            {
                SdkAnalysisLevel = NuGetVersion.Parse("10.0.300"),
                UsingMicrosoftNETSdk = true,
            };

            var result = RestoreCommand.EnsureNoAliasesWithDisallowedCharacters(packageSpec, logger);

            result.Should().BeTrue();
            logger.WarningMessages.Should().ContainSingle();
            logger.WarningMessages.Single().Should().Contain(invalidAlias);
            logger.WarningMessages.Single().Should().Contain("NU1019");
            logger.ErrorMessages.Should().BeEmpty();
        }

        [Theory]
        [InlineData("café")]
        [InlineData("日本語")]
        public void EnsureNoAliasesWithDisallowedCharacters_WithNonAsciiAlias_AtOldSdk_ReturnsTrue(string alias)
        {
            var logger = new TestLogger();
            var packageSpec = new PackageSpec(new List<TargetFrameworkInformation>
            {
                new TargetFrameworkInformation
                {
                    FrameworkName = FrameworkConstants.CommonFrameworks.Net80,
                    TargetAlias = alias
                }
            });
            packageSpec.Name = "TestProject";
            packageSpec.RestoreMetadata = new ProjectRestoreMetadata
            {
                SdkAnalysisLevel = NuGetVersion.Parse("9.0.100"),
                UsingMicrosoftNETSdk = true,
            };

            var result = RestoreCommand.EnsureNoAliasesWithDisallowedCharacters(packageSpec, logger);

            result.Should().BeTrue();
            logger.ErrorMessages.Should().BeEmpty();
            logger.WarningMessages.Should().BeEmpty();
        }
    }
}
