// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

#nullable disable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Internal.NuGet.Testing.SignedPackages.ChildProcess;
using Newtonsoft.Json.Linq;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Protocol;
using NuGet.Test.Utility;
using NuGet.Versioning;
using NuGet.XPlat.FuncTest;
using Test.Utility;
using Xunit;
using Xunit.Abstractions;
using Strings = NuGet.CommandLine.XPlat.Strings;

namespace Dotnet.Integration.Test
{
    [Collection(DotnetIntegrationCollection.Name)]
    public class DotnetListPackageTests
    {
        private static readonly string ProjectName = "test_project_listpkg";

        private static readonly string TransitiveHeading = "   Transitive Package      Resolved   Reason(s)      Alternative";
        private static readonly string DirectHeading = "   Top-level Package      Requested   Resolved   Reason(s)      Alternative";

        private readonly DotnetIntegrationTestFixture _fixture;
        private readonly ITestOutputHelper _testOutputHelper;

        public DotnetListPackageTests(DotnetIntegrationTestFixture fixture, ITestOutputHelper testOutputHelper)
        {
            _fixture = fixture;
            _testOutputHelper = testOutputHelper;
        }

        [PlatformFact(Platform.Windows)]
        public async Task DotnetListPackage_Succeed()
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, TestConstants.ProjectTargetFramework);

                var packageX = XPlatTestUtils.CreatePackage();

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --version 1.0.0 --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package",
                    testOutputHelper: _testOutputHelper);

                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, "packageX1.0.01.0.0"));
            }
        }

        [Theory]
        [InlineData("list {0} package")]
        [InlineData("package list --project {0}")]
        public async Task DotnetListPackage_RelativeProjectPath_Succeeds(string commandTemplate)
        {
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, TestConstants.ProjectTargetFramework);

            var packageX = XPlatTestUtils.CreatePackage();

            // Generate Package
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageX);

            {
                using var stream = File.Open(projectA.ProjectPath, FileMode.Open, FileAccess.ReadWrite);
                var xml = XDocument.Load(stream);
                ProjectFileUtils.AddItem(xml, "PackageReference", "packageX", string.Empty, [], new Dictionary<string, string>() { { "Version", "1.0.0" } });
                ProjectFileUtils.WriteXmlToFile(xml, stream);
            }

            var relativeProjectPath = Path.GetRelativePath(pathContext.SolutionRoot, projectA.ProjectPath);
            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(
                pathContext.SolutionRoot,
                string.Format(CultureInfo.InvariantCulture, commandTemplate, relativeProjectPath),
                testOutputHelper: _testOutputHelper);

            Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, "packageX1.0.01.0.0"));
        }

        [Fact]
        public async Task DotnetListPackage_FileBasedApp()
        {
            using var pathContext = _fixture.CreateSimpleTestPathContext();

            // Create the file-based app.
            var fbaDir = Path.Join(pathContext.SolutionRoot, "fba");
            Directory.CreateDirectory(fbaDir);

            var appFile = Path.Join(fbaDir, "app.cs");
            File.WriteAllText(appFile, """
                #:property PublishAot=false
                #:package packageX@1.0.0
                Console.WriteLine();
                """);

            var packageX = XPlatTestUtils.CreatePackage();
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(pathContext.PackageSource, PackageSaveMode.Defaultv3, packageX);

            // Restore.
            _fixture.RunDotnetExpectSuccess(fbaDir, "restore app.cs", testOutputHelper: _testOutputHelper);

            // List packages.
            var result = _fixture.RunDotnetExpectSuccess(fbaDir, "package list --file app.cs --format json", testOutputHelper: _testOutputHelper);

            Assert.Contains("packageX", result.AllOutput);
            Assert.Contains("1.0.0", result.AllOutput);
        }

        [PlatformFact(Platform.Windows)]
        public async Task DotnetListPackage_NoRestore_Fail()
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, "net46");

                var packageX = XPlatTestUtils.CreatePackage();

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX);


                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --no-restore",
                    testOutputHelper: _testOutputHelper);

                CommandRunnerResult listResult = _fixture.RunDotnetExpectFailure(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package --no-restore",
                    testOutputHelper: _testOutputHelper);

                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, "No assets file was found".Replace(" ", "")));
            }
        }

        [PlatformFact(Platform.Windows)]
        public async Task DotnetListPackage_VersionRanges_WithCPM()
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, "net7.0");

                var packageX = XPlatTestUtils.CreatePackage("X", "1.0.0");

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX);

                var propsFile =
@$"<Project>
    <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
    <ItemGroup>
        <PackageVersion Include=""X"" Version=""[0.1.0,)"" />
    </ItemGroup>
</Project>";

                File.WriteAllText(Path.Combine(pathContext.SolutionRoot, "Directory.Packages.props"), propsFile);

                string projectContent =
@$"<Project  Sdk=""Microsoft.NET.Sdk"">
<PropertyGroup>
	<TargetFramework>{TestConstants.ProjectTargetFramework}</TargetFramework>
	</PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X""/>
    </ItemGroup>
</Project>";
                File.WriteAllText(Path.Combine(pathContext.SolutionRoot, ProjectName, string.Concat(ProjectName, ".csproj")), projectContent);

                _fixture.RunDotnetExpectSuccess(Path.Combine(pathContext.SolutionRoot, projectA.ProjectName),
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package",
                    testOutputHelper: _testOutputHelper);

                // Assert Requested version is [0.1.0,), but 1.0.0 was resolved
                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, "[0.1.0,)"));
                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, "1.0.0"));
            }
        }

        [PlatformFact(Platform.Windows)]
        public async Task DotnetListPackage_WithCPM_WithVersionOverride()
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, "net7.0");

                var packageX = XPlatTestUtils.CreatePackage("X", "1.0.0");
                var packageX2 = XPlatTestUtils.CreatePackage("X", "2.0.0");

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX,
                    packageX2);

                var propsFile =
@$"<Project>
    <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
    <ItemGroup>
        <PackageVersion Include=""X"" Version=""2.0.0"" />
    </ItemGroup>
</Project>";

                File.WriteAllText(Path.Combine(pathContext.SolutionRoot, "Directory.Packages.props"), propsFile);

                string projectContent =
@$"<Project  Sdk=""Microsoft.NET.Sdk"">
<PropertyGroup>
	<TargetFramework>{TestConstants.ProjectTargetFramework}</TargetFramework>
	</PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X"" VersionOverride=""1.0.0""/>
    </ItemGroup>
</Project>";
                File.WriteAllText(Path.Combine(pathContext.SolutionRoot, ProjectName, string.Concat(ProjectName, ".csproj")), projectContent);

                _fixture.RunDotnetExpectSuccess(Path.Combine(pathContext.SolutionRoot, projectA.ProjectName),
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package",
                    testOutputHelper: _testOutputHelper);

                // Assert Resolved version is 1.0.0 and Requested version is 1.0.0, since it was overridden by VersionOverride tag
                Assert.False(ContainsIgnoringSpaces(listResult.AllOutput, "2.0.0"));
                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, "1.0.0"));
            }
        }

        [PlatformFact(Platform.Windows)]
        public async Task DotnetListPackage_WithCPM_GlobalPackageReference()
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, "net7.0");

                var packageX = XPlatTestUtils.CreatePackage("X", "1.0.0");

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX);

                var propsFile =
@$"<Project>
    <PropertyGroup>
        <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
    </PropertyGroup>
    <ItemGroup>
        <GlobalPackageReference Include=""X"" Version=""0.1.0"" />
    </ItemGroup>
</Project>";

                File.WriteAllText(Path.Combine(pathContext.SolutionRoot, "Directory.Packages.props"), propsFile);

                string projectContent =
@$"<Project  Sdk=""Microsoft.NET.Sdk"">
<PropertyGroup>
	<TargetFramework>{TestConstants.ProjectTargetFramework}</TargetFramework>
	</PropertyGroup>
    <ItemGroup>
        <PackageReference Include=""X""/>
    </ItemGroup>
</Project>";
                File.WriteAllText(Path.Combine(pathContext.SolutionRoot, ProjectName, string.Concat(ProjectName, ".csproj")), projectContent);

                var projectDirectory = Path.Combine(pathContext.SolutionRoot, ProjectName);
                var projectFilePath = Path.Combine(projectDirectory, $"{ProjectName}.csproj");

                _fixture.RunDotnetExpectSuccess(projectDirectory,
                    $"restore {projectFilePath}",
                    testOutputHelper: _testOutputHelper);

                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package",
                    testOutputHelper: _testOutputHelper);

                // Assert Requested version is 0.1.0, but the resolved version is 1.0.0
                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, "0.1.0"));
                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, "1.0.0"));
            }
        }

        [PlatformFact(Platform.Windows)]
        public async Task DotnetListPackage_Transitive()
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, TestConstants.ProjectTargetFramework);

                var packageX = XPlatTestUtils.CreatePackage();
                var packageY = XPlatTestUtils.CreatePackage(packageId: "packageY");
                packageX.Dependencies.Add(packageY);

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX,
                    packageY);


                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package",
                    testOutputHelper: _testOutputHelper);

                Assert.False(ContainsIgnoringSpaces(listResult.AllOutput, "packageY"));

                listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package --include-transitive",
                    testOutputHelper: _testOutputHelper);

                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, "packageY"));

            }
        }

        [PlatformTheory(Platform.Windows)]
        [InlineData("")]
        [InlineData(" --outdated")]
        [InlineData(" --vulnerable")]
        [InlineData(" --deprecated")]
        public async Task DotnetListPackage_DoesNotReturnProjects(string args)
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                string directDependencyProjectName = $"{ProjectName}Dependency";
                string transitiveDependencyProjectName = $"{ProjectName}TransitiveDependency";
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, TestConstants.ProjectTargetFramework);
                var projectB = XPlatTestUtils.CreateProject(directDependencyProjectName, pathContext, TestConstants.ProjectTargetFramework);
                var projectC = XPlatTestUtils.CreateProject(transitiveDependencyProjectName, pathContext, TestConstants.ProjectTargetFramework);

                var packageX = XPlatTestUtils.CreatePackage(packageId: "packageX");
                var packageY = XPlatTestUtils.CreatePackage(packageId: "packageY");
                var packageZ = XPlatTestUtils.CreatePackage(packageId: "packageZ");
                var packageT = XPlatTestUtils.CreatePackage(packageId: "packageT");
                packageX.Dependencies.Add(packageT);
                packageY.Dependencies.Add(packageT);
                packageZ.Dependencies.Add(packageT);

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX,
                    packageY,
                    packageZ,
                    packageT);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} reference {projectB.ProjectPath}",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectB.ProjectPath} reference {projectC.ProjectPath}",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectB.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectB.ProjectPath).FullName,
                    $"add {projectB.ProjectPath} package packageY --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectB.ProjectPath).FullName,
                    $"add {projectC.ProjectPath} package packageZ --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj");

                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package{args}",
                    testOutputHelper: _testOutputHelper);

                Assert.False(ContainsIgnoringSpaces(listResult.AllOutput, projectB.ProjectName));
                Assert.False(ContainsIgnoringSpaces(listResult.AllOutput, projectC.ProjectName));

                listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package{args} --include-transitive",
                    testOutputHelper: _testOutputHelper);

                Assert.False(ContainsIgnoringSpaces(listResult.AllOutput, projectB.ProjectName));
                Assert.False(ContainsIgnoringSpaces(listResult.AllOutput, projectC.ProjectName));
            }
        }

        [PlatformTheory(Platform.Windows)]
        [InlineData("1.0.0", "--highest-patch", "1.0.2")]
        [InlineData("1.0.0", "--highest-patch --include-prerelease", "1.0.3-beta")]
        [InlineData("1.0.0", "--highest-minor", "1.1.0")]
        [InlineData("1.0.0", "--highest-minor --include-prerelease", "1.2.0-beta")]
        [InlineData("1.0.0", "", "2.0.0")]
        [InlineData("1.0.0", "--include-prerelease", "3.0.0-beta")]
        public async Task DotnetListPackage_Outdated_IncludeTransitive_Succeed(string currentVersion, string args, string expectedVersion)
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                // Arrange
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, "net472");

                var versions = new List<string> { "1.0.0", "1.0.2", "1.0.3-beta", "1.1.0", "1.2.0-beta", "2.0.0", "3.0.0-beta" };
                foreach (var version in versions)
                {
                    var packageX = XPlatTestUtils.CreatePackage(packageId: "packageX", packageVersion: version);
                    var packageY = XPlatTestUtils.CreatePackage(packageId: "packageY", packageVersion: version);
                    packageX.Dependencies.Add(packageY);

                    // Generate Package
                    await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                        pathContext.PackageSource,
                        PackageSaveMode.Defaultv3,
                        packageX, packageY);
                }

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --version {currentVersion} --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                // Act
                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"package list --project {projectA.ProjectPath} --outdated --include-transitive {args}", testOutputHelper: _testOutputHelper);

                // Assert
                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, $"packageX{currentVersion}{currentVersion}{expectedVersion}"));
                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, $"packageY{currentVersion}{expectedVersion}"));
            }
        }

        [PlatformTheory(Platform.Windows)]
        [InlineData("--framework net46", "packageX2.0.02.0.0", "packageY3.0.03.0.0", "packageZ4.0.04.0.0")]
        [InlineData("--framework net48", "packageX2.0.02.0.0", "packageZ4.0.04.0.0", "packageY3.0.03.0.0")]
        public async Task DotnetListPackage_MultiTargetFramework_Success(string args, string shouldInclude1, string shouldInclude2, string shouldntInclude)
        {
            // Arrange
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, "net46;net48");

                var packageX = XPlatTestUtils.CreatePackage(packageId: "packageX", packageVersion: "2.0.0", frameworkString: "net46;net48");
                var packageY = XPlatTestUtils.CreatePackage(packageId: "packageY", packageVersion: "3.0.0", frameworkString: "net46");
                var packageZ = XPlatTestUtils.CreatePackage(packageId: "packageZ", packageVersion: "4.0.0", frameworkString: "net48");

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX, packageY, packageZ);

                string projectContent =
@$"<Project Sdk=""Microsoft.NET.Sdk"">
<PropertyGroup>
	<TargetFrameworks>net46;net48</TargetFrameworks>
	<AutomaticallyUseReferenceAssemblyPackages>false</AutomaticallyUseReferenceAssemblyPackages>
	</PropertyGroup>
	<ItemGroup>
		<PackageReference Include=""PackageX"" Version=""2.0.0""/>
     </ItemGroup>
     <ItemGroup Condition = ""'$(TargetFramework)' == 'net46'"">
         <PackageReference Include=""PackageY"" Version=""3.0.0""/>
     </ItemGroup>
     <ItemGroup Condition = ""'$(TargetFramework)' == 'net48'"">
         <PackageReference Include=""PackageZ"" Version=""4.0.0""/>
     </ItemGroup>
</Project>";
                File.WriteAllText(Path.Combine(pathContext.SolutionRoot, ProjectName, string.Concat(ProjectName, ".csproj")), projectContent);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                // Act
                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"package list --project {projectA.ProjectPath} {args}",
                    testOutputHelper: _testOutputHelper);

                // Assert
                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, shouldInclude1.Replace(" ", "")));
                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, shouldInclude2.Replace(" ", "")));
                Assert.False(ContainsIgnoringSpaces(listResult.AllOutput, shouldntInclude.Replace(" ", "")));
            }
        }

        [PlatformTheory(Platform.Windows)]
        [InlineData("", "net48", null)]
        [InlineData("", "net46", null)]
        [InlineData("--framework net46 --framework net48", "net48", null)]
        [InlineData("--framework net46 --framework net48", "net46", null)]
        [InlineData("--framework net46", "net46", "net48")]
        [InlineData("--framework net48", "net48", "net46")]
        public async Task DotnetListPackage_FrameworkSpecific_Success(string args, string shouldInclude, string shouldntInclude)
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, "net46;net48");

                var packageX = XPlatTestUtils.CreatePackage(frameworkString: "net46;net48");

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX);


                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --no-restore",
                    testOutputHelper: _testOutputHelper);

                // Disable implicit reference assembly packages to avoid needing Microsoft.NETFramework.ReferenceAssemblies
                var doc = XDocument.Load(projectA.ProjectPath);
                doc.Root.Element(XName.Get("PropertyGroup")).Add(new XElement(XName.Get("AutomaticallyUseReferenceAssemblyPackages"), "false"));
                doc.Save(projectA.ProjectPath);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package {args}",
                    testOutputHelper: _testOutputHelper);

                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, shouldInclude.Replace(" ", "")));

                if (shouldntInclude != null)
                {
                    Assert.False(ContainsIgnoringSpaces(listResult.AllOutput, shouldntInclude.Replace(" ", "")));
                }

            }
        }

        [PlatformFact(Platform.Windows)]
        public async Task DotnetListPackage_InvalidFramework_Fail()
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, TestConstants.ProjectTargetFramework);

                var packageX = XPlatTestUtils.CreatePackage();

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX);


                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectFailure(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package --framework {TestConstants.ProjectTargetFramework} --framework invalidFramework",
                    testOutputHelper: _testOutputHelper);
            }
        }

        [PlatformFact(Platform.Windows)]
        public void DotnetListPackage_DeprecatedAndOutdated_Fail()
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, TestConstants.ProjectTargetFramework);

                var listResult = _fixture.RunDotnetExpectFailure(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package --deprecated --outdated",
                    testOutputHelper: _testOutputHelper);

                Assert.Contains(string.Format(Strings.ListPkg_InvalidOptions, "--outdated", "--deprecated"), listResult.Errors);
            }
        }

        // In 2.2.100 of CLI. DotNet list package would show a section for each TFM and for each TFM/RID.
        // This is testing to ensure that it only shows one section for each TFM.
        [PlatformFact(Platform.Windows)]
        public async Task DotnetListPackage_ShowFrameworksOnly_SDK()
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, "net461");

                projectA.Properties.Add("RuntimeIdentifiers", "win;win-x86;win-x64");

                var packageX = XPlatTestUtils.CreatePackage();

                projectA.AddPackageToAllFrameworks(packageX);

                projectA.Save();

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                //the assets file should generate 4 sections in Targets: 1 for TFM only , and 3 for TFM + RID combinations
                var assetsFile = projectA.AssetsFile;
                Assert.Equal(4, assetsFile.Targets.Count);

                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package",
                    testOutputHelper: _testOutputHelper);

                //make sure there is no duplicate in output
                Assert.True(NoDuplicateSection(listResult.AllOutput), listResult.AllOutput);

            }
        }

        [PlatformTheory(Platform.Windows)]
        [InlineData("1.0.0", "", "2.1.0")]
        [InlineData("1.0.0", "--include-prerelease", "2.2.0-beta")]
        [InlineData("1.0.0-beta", "", "2.1.0")]
        [InlineData("1.0.0", "--highest-patch", "1.0.9")]
        [InlineData("1.0.0", "--highest-minor", "1.9.0")]
        [InlineData("1.0.0", "--highest-patch --include-prerelease", "1.0.10-beta")]
        [InlineData("1.0.0", "--highest-minor --include-prerelease", "1.10.0-beta")]
        public async Task DotnetListPackage_Outdated_Succeed(string currentVersion, string args, string expectedVersion)
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, "net472");
                var versions = new List<string> { "1.0.0-beta", "1.0.0", "1.0.9", "1.0.10-beta", "1.9.0", "1.10.0-beta", "2.1.0", "2.2.0-beta" };
                foreach (var version in versions)
                {
                    var packageX = XPlatTestUtils.CreatePackage(packageId: "packageX", packageVersion: version);

                    // Generate Package
                    await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                        pathContext.PackageSource,
                        PackageSaveMode.Defaultv3,
                        packageX);
                }

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --version {currentVersion} --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package --outdated {args}",
                    testOutputHelper: _testOutputHelper);

                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, $"packageX{currentVersion}{currentVersion}{expectedVersion}"));

            }
        }

        [PlatformFact(Platform.Windows)]
        public async Task DotnetListPackage_OutdatedWithNoVersionsFound_Succeeds()
        {
            // Arrange
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, "net472");
                var packageX = XPlatTestUtils.CreatePackage(packageId: "packageX", packageVersion: "1.0.0");

                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                        pathContext.PackageSource,
                        PackageSaveMode.Defaultv3,
                        packageX);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --version 1.0.0 --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                foreach (var nupkg in Directory.EnumerateDirectories(pathContext.PackageSource))
                {
                    Directory.Delete(nupkg, recursive: true);
                }

                // Act
                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package --outdated",
                    testOutputHelper: _testOutputHelper);

                // Assert
                string[] lines = listResult.AllOutput.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
                Assert.True(lines.Any(l => l.Contains("packageX") && l.Contains("Not found at the sources")), "Line containing 'packageX' and 'Not found at the sources' not found: " + listResult.AllOutput);
            }
        }

        [Fact]
        public async Task DotnetListPackage_Outdated_WithHighestVersionUnlisted_ReportsHighestListedVersion()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, TestConstants.ProjectTargetFramework);

            var packageA100 = new SimpleTestPackageContext("PackageA", "1.0.0");
            var packageA200 = new SimpleTestPackageContext("PackageA", "2.0.0");
            var packageA300 = new SimpleTestPackageContext("PackageA", "3.0.0");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100, packageA200, packageA300);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource);
            var packageSource = new PackageSource(mockServer.ServiceIndexUri, "source");
            pathContext.Settings.RemoveSource(packageSource.Name);
            pathContext.Settings.AddSource(packageSource.Name, packageSource.Source, allowInsecureConnectionsValue: "true");
            mockServer.Start();

            // Mark the highest version as unlisted
            mockServer.UnlistedPackages.Add(packageA300.Identity);

            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package PackageA --version 1.0.0", testOutputHelper: _testOutputHelper);

            // Act
            var result = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, "list package --outdated", testOutputHelper: _testOutputHelper);

            // Assert
            // Should show 2.0.0 as the latest version, not 3.0.0 (which is unlisted)
            Assert.True(ContainsIgnoringSpaces(result.AllOutput, "PackageA1.0.01.0.02.0.0"));
            Assert.False(ContainsIgnoringSpaces(result.AllOutput, "3.0.0"));
        }

        [PlatformTheory(Platform.Windows)]
        [InlineData("1.1.0-beta", "")]
        [InlineData("2.0.0-beta", "--highest-patch")]
        [InlineData("2.0.0-beta", "--highest-minor")]
        public async Task DotnetListPackage_OutdatedWithNoAvailableVersion_Succeeds(string currentVersion, string args)
        {
            // Arrange
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, "net472");
                var packageX = XPlatTestUtils.CreatePackage(packageId: "packageX", packageVersion: currentVersion);
                var packageY = XPlatTestUtils.CreatePackage(packageId: "packageY", packageVersion: "1.0.0");
                var packageY2 = XPlatTestUtils.CreatePackage(packageId: "packageY", packageVersion: "1.0.1");

                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                        pathContext.PackageSource,
                        PackageSaveMode.Defaultv3,
                        packageX,
                        packageY,
                        packageY2);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --version {currentVersion} --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageY --version 1.0.0 --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                // Act
                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package --outdated {args}",
                    testOutputHelper: _testOutputHelper);

                // Assert
                string[] lines = listResult.AllOutput.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
                Assert.True(lines.Any(l => l.Contains("packageY") && l.Contains("1.0.1")), "Line containing 'packageY' and '1.0.1' not found: " + listResult.AllOutput);
                Assert.True(lines.Any(l => l.Contains("packageX") && l.Contains("Not found at the sources")), "Line containing 'packageX' and 'Not found at the sources' not found: " + listResult.AllOutput);
            }
        }

        // We read the original PackageReference items by calling the CollectPackageReference target.
        // If a project has InitialTargets we need to deal with the response properly in the C# based invocation.
        [PlatformFact(Platform.Windows)]
        public async Task DotnetListPackage_ProjectWithInitialTargets_Succeeds()
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var projectA = XPlatTestUtils.CreateProject(ProjectName, pathContext, TestConstants.ProjectTargetFramework);

                var doc = XDocument.Parse(File.ReadAllText(projectA.ProjectPath));

                doc.Root.Add(new XAttribute("InitialTargets", "FirstTarget"));

                doc.Root.Add(new XElement(XName.Get("Target"),
                    new XAttribute(XName.Get("Name"), "FirstTarget"),
                    new XElement(XName.Get("Message"),
                        new XAttribute(XName.Get("Text"), "I am the first target invoked every time a target is called on this project!"))));

                File.WriteAllText(projectA.ProjectPath, doc.ToString());

                var packageX = XPlatTestUtils.CreatePackage();

                // Generate Package
                await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                    pathContext.PackageSource,
                    PackageSaveMode.Defaultv3,
                    packageX);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"add {projectA.ProjectPath} package packageX --version 1.0.0 --no-restore",
                    testOutputHelper: _testOutputHelper);

                _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"restore {projectA.ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName,
                    $"list {projectA.ProjectPath} package",
                    testOutputHelper: _testOutputHelper);

                Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, "packageX1.0.01.0.0"));
            }
        }

        [PlatformTheory(Platform.Windows, Skip = "Enabled after .NET CLI integration. Tracked by https://github.com/NuGet/Home/issues/9800.")]
        [InlineData("", false)]
        [InlineData("--verbosity minimal", false)]
        [InlineData("--verbosity normal", true)]
        public void DotnetListPackage_VerbositySwitchTogglesHttpVisibility(string args, bool showsHttp)
        {
            using (var pathContext = _fixture.CreateSimpleTestPathContext())
            {
                var source = "https://api.nuget.org/v3/index.json";
                var emptyHttpCache = new Dictionary<string, string>
                {
                    { "NUGET_HTTP_CACHE_PATH", pathContext.HttpCacheFolder },
                };

                ProjectFileBuilder
                    .Create()
                    .WithProjectName(ProjectName)
                    .WithProperty("targetFramework", "net46")
                    .WithItem("PackageReference", "BaseTestPackage.SearchFilters", version: "1.1.0")
                    .WithProperty("RestoreSources", source)
                    .Build(_fixture, pathContext.SolutionRoot);

                var workingDirectory = Path.Combine(pathContext.SolutionRoot, ProjectName);
                _fixture.RunDotnetExpectSuccess(workingDirectory, $"restore {ProjectName}.csproj",
                    testOutputHelper: _testOutputHelper);

                // Act
                CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(
                    workingDirectory,
                    $"list package --outdated --source {source} {args}",
                    environmentVariables: emptyHttpCache,
                    testOutputHelper: _testOutputHelper);

                // Assert
                if (showsHttp)
                {
                    Assert.Contains("GET http", CollapseSpaces(listResult.AllOutput));
                }
                else
                {
                    Assert.DoesNotContain("GET http", CollapseSpaces(listResult.AllOutput));
                }

                Assert.Contains("BaseTestPackage.SearchFilters 1.1.0 1.1.0 1.3.0", CollapseSpaces(listResult.AllOutput));
            }
        }

        [PlatformFact(Platform.Windows)]
        public async Task RunDotnetListPackage_WithHttpSourceAndAllowInsecureConnections_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, "net472");

            var packageA100 = new SimpleTestPackageContext("A", "1.0.0");
            var packageA200 = new SimpleTestPackageContext("A", "2.0.0");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100, packageA200);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource);
            mockServer.Start();

            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package A --version 1.0.0", testOutputHelper: _testOutputHelper);

            var packageSource = new PackageSource(mockServer.ServiceIndexUri, "http-source");
            pathContext.Settings.AddSource(packageSource.Name, packageSource.Source, allowInsecureConnectionsValue: "true");

            // Act
            var result = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"list package --outdated", testOutputHelper: _testOutputHelper);

            // Assert
            var lines = result.AllOutput.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
            lines.Should().Contain(l => l.Contains("> A                    1.0.0       1.0.0      2.0.0"));
            result.AllOutput.Should().NotContain(string.Format(CultureInfo.CurrentCulture, Strings.Error_HttpServerUsage, "list package", packageSource));
        }

        [PlatformFact(Platform.Windows)]
        public async Task RunDotnetListPackage_WithHttpSourceWithoutAllowInsecureConnections_LogsAnError()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, "net472");

            var packageA100 = new SimpleTestPackageContext("A", "1.0.0");
            var packageA200 = new SimpleTestPackageContext("A", "2.0.0");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100, packageA200);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource);
            mockServer.Start();

            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package A --version 1.0.0", testOutputHelper: _testOutputHelper);

            var packageSource = new PackageSource(mockServer.ServiceIndexUri, "http-source");
            pathContext.Settings.AddSource(packageSource.Name, packageSource.Source, allowInsecureConnectionsValue: "false");

            // Act
            var result = _fixture.RunDotnetExpectFailure(Directory.GetParent(projectA.ProjectPath).FullName, $"list package --outdated --no-restore", testOutputHelper: _testOutputHelper);

            // Assert
            result.AllOutput.Should().Contain(string.Format(CultureInfo.CurrentCulture, Strings.Error_HttpServerUsage, "list package", packageSource));
        }

        [PlatformFact(Platform.Windows)]
        public async Task RunDotnetListPackage_WithMultipleHttpSourcesWithoutAllowInsecureConnections_LogsAnError()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var project = XPlatTestUtils.CreateProject("ProjectA", pathContext, "net472");

            var packageA100 = new SimpleTestPackageContext("A", "1.0.0");
            var packageA200 = new SimpleTestPackageContext("A", "2.0.0");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100, packageA200);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource);
            mockServer.Start();

            var projectDirectory = Directory.GetParent(project.ProjectPath)!.FullName;
            _fixture.RunDotnetExpectSuccess(projectDirectory, "add package A --version 1.0.0", testOutputHelper: _testOutputHelper);

            var httpSources = new[]
            {
                new PackageSource(mockServer.ServiceIndexUri, "http-source1"),
                new PackageSource(mockServer.ServiceIndexUri, "http-source2")
            };

            foreach (var source in httpSources)
            {
                pathContext.Settings.AddSource(source.Name, source.Source, allowInsecureConnectionsValue: "false");
            }

            // Act
            var result = _fixture.RunDotnetExpectFailure(projectDirectory, "list package --outdated --no-restore", testOutputHelper: _testOutputHelper);

            // Assert
            var expectedError = string.Format(
                CultureInfo.CurrentCulture,
                Strings.Error_HttpServerUsage_MultipleSources,
                "list package",
                Environment.NewLine + string.Join(Environment.NewLine, httpSources.Select(s => s.Name)));

            result.AllOutput.Should().Contain(expectedError);
        }

        [PlatformFact(Platform.Windows)]
        public async Task DeprecatedOption_WithDirectPackageReferenceDeprecated_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, "net472");

            var packageA100 = new SimpleTestPackageContext("A", "1.0.0");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource);
            var packageSource = new PackageSource(mockServer.ServiceIndexUri, "source");
            pathContext.Settings.RemoveSource(packageSource.Name);
            pathContext.Settings.AddSource(packageSource.Name, packageSource.Source, allowInsecureConnectionsValue: "true");
            mockServer.Start();

            mockServer.DeprecatedPackages.Add(packageA100.Identity);

            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package A --version 1.0.0", testOutputHelper: _testOutputHelper);

            // Act
            var result = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"list package --deprecated", testOutputHelper: _testOutputHelper);

            // Assert
            string[] lines = result.AllOutput.Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries);
            lines.Should().Contain(DirectHeading);
            var index = Array.IndexOf(lines, DirectHeading) + 1;
            lines[index].Should().StartWith("   > A                    1.0.0       1.0.0      CriticalBugs");
            if (lines.Length > index + 1)
            {
                lines[index + 1].Should().NotStartWith("   >");
            }
            lines.Should().NotContain(TransitiveHeading);
        }

        [PlatformTheory(Platform.Windows)]
        [InlineData(" --include-transitive", true)]
        [InlineData("", false)]
        public async Task DeprecatedOption_WithTransitivePackageReferenceDeprecated_Succeeds(string additionalOptions, bool shouldReportTransitivePackages)
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, "net472");

            var packageA100 = new SimpleTestPackageContext("A", "1.0.0");
            var packageB100 = new SimpleTestPackageContext("B", "1.0.0");
            packageA100.Dependencies.Add(packageB100);

            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource);
            var packageSource = new PackageSource(mockServer.ServiceIndexUri, "source");
            pathContext.Settings.RemoveSource(packageSource.Name);
            pathContext.Settings.AddSource(packageSource.Name, packageSource.Source, allowInsecureConnectionsValue: "true");
            mockServer.Start();

            mockServer.DeprecatedPackages.Add(packageB100.Identity);

            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package A --version 1.0.0", testOutputHelper: _testOutputHelper);

            // Act
            var result = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"list package --deprecated {additionalOptions}", testOutputHelper: _testOutputHelper);

            // Assert
            string[] lines = result.AllOutput.Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries);
            lines.Should().NotContain(DirectHeading);

            if (shouldReportTransitivePackages)
            {
                lines.Should().Contain(TransitiveHeading);
                var index = Array.IndexOf(lines, TransitiveHeading) + 1;
                lines[index].Should().StartWith("   > B                     1.0.0      CriticalBugs");
                if (lines.Length > index + 1)
                {
                    lines[index + 1].Should().NotStartWith("   >");
                }
            }
            else
            {
                lines.Should().NotContain(TransitiveHeading);
            }
        }

        [PlatformTheory(Platform.Windows)]
        [InlineData(" --include-transitive", true)]
        [InlineData(" --include-transitive --framework " + TestConstants.ProjectTargetFramework, false)]
        [InlineData(" --include-transitive --framework net472", true)]
        [InlineData("", false)]
        public async Task DeprecatedOption_WithMultiTargetedProjectsAndDeprecatedPackages_Succeeds(string additionalOptions, bool shouldReportTransitivePackages)
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, "net472;" + TestConstants.ProjectTargetFramework);

            var packageA100 = new SimpleTestPackageContext("A", "1.0.0");
            var packageB100 = new SimpleTestPackageContext("B", "1.0.0");
            packageA100.PerFrameworkDependencies.Add(FrameworkConstants.CommonFrameworks.Net472, [packageB100]);
            packageA100.PerFrameworkDependencies.Add(TestConstants.DefaultTargetFramework, []);

            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100, packageB100);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource);
            var packageSource = new PackageSource(mockServer.ServiceIndexUri, "source");
            pathContext.Settings.RemoveSource(packageSource.Name);
            pathContext.Settings.AddSource(packageSource.Name, packageSource.Source, allowInsecureConnectionsValue: "true");
            mockServer.Start();

            mockServer.DeprecatedPackages.Add(packageB100.Identity);

            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package A --version 1.0.0", testOutputHelper: _testOutputHelper);

            // Act
            var result = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"list package --deprecated {additionalOptions}", testOutputHelper: _testOutputHelper);

            // Assert
            string[] lines = result.AllOutput.Split([Environment.NewLine], StringSplitOptions.RemoveEmptyEntries);
            lines.Should().NotContain(DirectHeading);

            if (shouldReportTransitivePackages)
            {
                lines.Should().Contain(TransitiveHeading);
                var index = Array.IndexOf(lines, TransitiveHeading) + 1;
                lines[index].Should().StartWith("   > B                     1.0.0      CriticalBugs");
                if (lines.Length > index + 1)
                {
                    lines[index + 1].Should().NotStartWith("   >");
                }
            }
            else
            {
                lines.Should().NotContain(TransitiveHeading);
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void SolutionFilter_DoesNotOutputExcludedProject(bool useSlnx)
        {
            // Arrange
            var pathContext = new SimpleTestPathContext();

            var projectA = SimpleTestProjectContext.CreateNETCore("ProjectA", pathContext.SolutionRoot, FrameworkConstants.CommonFrameworks.Net90);
            var projectB = SimpleTestProjectContext.CreateNETCore("ProjectB", pathContext.SolutionRoot, FrameworkConstants.CommonFrameworks.Net90);

            var solution = new SimpleTestSolutionContext(pathContext.SolutionRoot, useSlnx, projectA, projectB);
            solution.Create();

            string slnfContents = $$"""
                {
                    "solution": {
                        "path": "solution.{{(useSlnx ? "slnx" : "sln")}}",
                        "projects": [
                            "ProjectA\\ProjectA.csproj"
                        ]
                    }
                }
                """;
            string slnfPath = Path.Combine(pathContext.SolutionRoot, "filter.slnf");
            File.WriteAllText(slnfPath, slnfContents);

            // Act
            var result = _fixture.RunDotnetExpectSuccess(pathContext.SolutionRoot, $"package list --project {slnfPath} --format json");

            // Assert
            var json = JObject.Parse(result.AllOutput);
            var projects = (JArray)json.SelectToken("$.projects");
            projects.Count.Should().Be(1);
            projects[0]["path"].ToString().Should().Be(PathUtility.GetPathWithForwardSlashes(projectA.ProjectPath));
        }

        [PlatformFact(Platform.Windows)]
        public async Task DotnetListPackage_PackageWithTargetsFileErrors_ReturnsCorrectResults()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            _fixture.CreateDotnetNewProject(pathContext.SolutionRoot, ProjectName, args: "classlib", _testOutputHelper);
            string projectPath = Path.Combine(pathContext.SolutionRoot, ProjectName, $"{ProjectName}.csproj");

            // Create a package with a .targets file that logs an error
            var packageX = new SimpleTestPackageContext("PackageX", "1.0.0");
            packageX.AddFile("lib/net5.0/_._");

            var targetsContent = @"
<Project InitialTargets=""ErrorToFailBuild"">
  <Target Name=""ErrorToFailBuild"">
    <Error Text=""This is a failure within a package targets, to ensure list package is able to handle it."" />
  </Target>
</Project>";
            packageX.AddFile("build/PackageX.targets", targetsContent);

            // Generate Package
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageX);

            // Pre-Req
            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectPath).FullName,
                $"add {projectPath} package PackageX --version 1.0.0",
                testOutputHelper: _testOutputHelper);

            // Act - dotnet list package should succeed despite the MSBuild error in the .targets file
            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectPath).FullName,
                $"list {projectPath} package",
                testOutputHelper: _testOutputHelper);

            // Assert - Verify the package is listed correctly
            Assert.True(ContainsIgnoringSpaces(listResult.AllOutput, "PackageX1.0.01.0.0"));
        }

        [Fact]
        public async Task DeprecatedOption_WithUnlistedPackage_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, TestConstants.ProjectTargetFramework);

            var packageA100 = new SimpleTestPackageContext("PackageA", "1.0.0");
            var packageB100 = new SimpleTestPackageContext("PackageB", "1.0.0");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100, packageB100);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource);
            var packageSource = new PackageSource(mockServer.ServiceIndexUri, "source");
            pathContext.Settings.RemoveSource(packageSource.Name);
            pathContext.Settings.AddSource(packageSource.Name, packageSource.Source, allowInsecureConnectionsValue: "true");
            mockServer.Start();

            mockServer.UnlistedPackages.Add(packageA100.Identity);
            mockServer.UnlistedPackages.Add(packageB100.Identity);

            // Only PackageA is deprecated
            mockServer.DeprecatedPackages.Add(packageA100.Identity);

            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package PackageA --version 1.0.0", testOutputHelper: _testOutputHelper);
            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package PackageB --version 1.0.0", testOutputHelper: _testOutputHelper);

            // Act
            var result = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, "list package --deprecated --format json", testOutputHelper: _testOutputHelper);

            // Assert
            var json = JObject.Parse(result.AllOutput);
            var projects = (JArray)json.SelectToken("$.projects");
            projects.Should().NotBeNull();
            projects.Count.Should().Be(1);

            var frameworks = (JArray)projects[0].SelectToken("$.frameworks");
            frameworks.Should().NotBeNull();
            frameworks.Count.Should().Be(1);

            var topLevelPackages = (JArray)frameworks[0].SelectToken("$.topLevelPackages");
            topLevelPackages.Should().NotBeNull();
            topLevelPackages.Count.Should().Be(1, "only PackageA should be listed as it's deprecated");

            var package = topLevelPackages[0];
            package["id"].ToString().Should().Be("PackageA");
            package["resolvedVersion"].ToString().Should().Be("1.0.0");
            package["deprecationReasons"].Should().NotBeNull();
            ((JArray)package["deprecationReasons"]).Select(t => t.ToString()).Should().Contain("CriticalBugs");
        }

        [Fact]
        public async Task DeprecatedOption_WithPrereleasePackage_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, TestConstants.ProjectTargetFramework);

            var packageA100 = new SimpleTestPackageContext("PackageA", "1.0.0-alpha");
            var packageB100 = new SimpleTestPackageContext("PackageB", "1.0.0-alpha");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100, packageB100);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource);
            var packageSource = new PackageSource(mockServer.ServiceIndexUri, "source");
            pathContext.Settings.RemoveSource(packageSource.Name);
            pathContext.Settings.AddSource(packageSource.Name, packageSource.Source, allowInsecureConnectionsValue: "true");
            mockServer.Start();

            // Only PackageA is deprecated
            mockServer.DeprecatedPackages.Add(packageA100.Identity);

            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package PackageA --version 1.0.0-alpha", testOutputHelper: _testOutputHelper);
            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package PackageB --version 1.0.0-alpha", testOutputHelper: _testOutputHelper);

            // Act
            // Do not pass --prerelease argument. Since the project is already referencing the prerelease version, the command should still work.
            var result = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, "list package --deprecated --format json", testOutputHelper: _testOutputHelper);

            // Assert
            var json = JObject.Parse(result.AllOutput);
            var projects = (JArray)json.SelectToken("$.projects");
            projects.Should().NotBeNull();
            projects.Count.Should().Be(1);

            var frameworks = (JArray)projects[0].SelectToken("$.frameworks");
            frameworks.Should().NotBeNull();
            frameworks.Count.Should().Be(1);

            var topLevelPackages = (JArray)frameworks[0].SelectToken("$.topLevelPackages");
            topLevelPackages.Should().NotBeNull();
            topLevelPackages.Count.Should().Be(1, "only PackageA should be listed as it's deprecated");

            var package = topLevelPackages[0];
            package["id"].ToString().Should().Be("PackageA");
            package["resolvedVersion"].ToString().Should().Be("1.0.0-alpha");
            package["deprecationReasons"].Should().NotBeNull();
            ((JArray)package["deprecationReasons"]).Select(t => t.ToString()).Should().Contain("CriticalBugs");
        }

        [Fact]
        public async Task VulnerableOption_WithUnlistedPackage_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, TestConstants.ProjectTargetFramework);

            var packageA100 = new SimpleTestPackageContext("PackageA", "1.0.0");
            var packageB100 = new SimpleTestPackageContext("PackageB", "1.0.0");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100, packageB100);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource, sourceReportsVulnerabilities: true);
            var packageSource = new PackageSource(mockServer.ServiceIndexUri, "source");
            pathContext.Settings.RemoveSource(packageSource.Name);
            pathContext.Settings.AddSource(packageSource.Name, packageSource.Source, allowInsecureConnectionsValue: "true");
            mockServer.Start();

            mockServer.UnlistedPackages.Add(packageA100.Identity);
            mockServer.UnlistedPackages.Add(packageB100.Identity);

            // Only PackageA is vulnerable
            mockServer.Vulnerabilities.Add("PackageA", new List<(Uri, PackageVulnerabilitySeverity, VersionRange)>
            {
                (new Uri("https://contoso.com/advisory"), PackageVulnerabilitySeverity.Moderate, VersionRange.Parse("[1.0.0]"))
            });

            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package PackageA --version 1.0.0", testOutputHelper: _testOutputHelper);
            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package PackageB --version 1.0.0", testOutputHelper: _testOutputHelper);

            // Act
            var result = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, "list package --vulnerable --format json", testOutputHelper: _testOutputHelper);

            // Assert
            var json = JObject.Parse(result.AllOutput);
            var projects = (JArray)json.SelectToken("$.projects");
            projects.Should().NotBeNull();
            projects.Count.Should().Be(1);

            var frameworks = (JArray)projects[0].SelectToken("$.frameworks");
            frameworks.Should().NotBeNull();
            frameworks.Count.Should().Be(1);

            var topLevelPackages = (JArray)frameworks[0].SelectToken("$.topLevelPackages");
            topLevelPackages.Should().NotBeNull();
            topLevelPackages.Count.Should().Be(1, "only PackageA should be listed as it's vulnerable");

            var package = topLevelPackages[0];
            package["id"].ToString().Should().Be("PackageA");
            package["resolvedVersion"].ToString().Should().Be("1.0.0");
            package["vulnerabilities"].Should().NotBeNull();
            ((JArray)package["vulnerabilities"]).Count.Should().BeGreaterThan(0);
        }

        [Fact]
        public async Task VulnerableOption_WithPrereleasePackage_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, TestConstants.ProjectTargetFramework);

            var packageA100 = new SimpleTestPackageContext("PackageA", "1.0.0-alpha");
            var packageB100 = new SimpleTestPackageContext("PackageB", "1.0.0-alpha");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100, packageB100);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource, sourceReportsVulnerabilities: true);
            var packageSource = new PackageSource(mockServer.ServiceIndexUri, "source");
            pathContext.Settings.RemoveSource(packageSource.Name);
            pathContext.Settings.AddSource(packageSource.Name, packageSource.Source, allowInsecureConnectionsValue: "true");
            mockServer.Start();

            // Only PackageA is vulnerable
            mockServer.Vulnerabilities.Add("PackageA", new List<(Uri, PackageVulnerabilitySeverity, VersionRange)>
            {
                (new Uri("https://contoso.com/advisory"), PackageVulnerabilitySeverity.Moderate, VersionRange.Parse("[1.0.0-alpha]"))
            });

            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package PackageA --version 1.0.0-alpha", testOutputHelper: _testOutputHelper);
            _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, $"add package PackageB --version 1.0.0-alpha", testOutputHelper: _testOutputHelper);

            // Act
            // Do not pass --prerelease argument. Since the project is already referencing the prerelease version, the command should still work.
            var result = _fixture.RunDotnetExpectSuccess(Directory.GetParent(projectA.ProjectPath).FullName, "list package --vulnerable --format json", testOutputHelper: _testOutputHelper);

            // Assert
            var json = JObject.Parse(result.AllOutput);
            var projects = (JArray)json.SelectToken("$.projects");
            projects.Should().NotBeNull();
            projects.Count.Should().Be(1);

            var frameworks = (JArray)projects[0].SelectToken("$.frameworks");
            frameworks.Should().NotBeNull();
            frameworks.Count.Should().Be(1);

            var topLevelPackages = (JArray)frameworks[0].SelectToken("$.topLevelPackages");
            topLevelPackages.Should().NotBeNull();
            topLevelPackages.Count.Should().Be(1, "only PackageA should be listed as it's vulnerable");

            var package = topLevelPackages[0];
            package["id"].ToString().Should().Be("PackageA");
            package["resolvedVersion"].ToString().Should().Be("1.0.0-alpha");
            package["vulnerabilities"].Should().NotBeNull();
            ((JArray)package["vulnerabilities"]).Count.Should().BeGreaterThan(0);
        }

        [Fact]
        public async Task VulnerableOption_WithNuGetAuditSuppress_ExcludesSuppressedAdvisories()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var projectA = XPlatTestUtils.CreateProject("ProjectA", pathContext, TestConstants.ProjectTargetFramework);

            var packageC100 = new SimpleTestPackageContext("PackageC", "1.0.0");
            var packageB100 = new SimpleTestPackageContext("PackageB", "1.0.0")
            {
                PerFrameworkDependencies =
                {
                    { NuGetFramework.Parse(TestConstants.ProjectTargetFramework), new List<SimpleTestPackageContext> { packageC100 } }
                }
            };
            var packageA100 = new SimpleTestPackageContext("PackageA", "1.0.0");
            await SimpleTestPackageUtility.CreatePackagesAsync(pathContext.PackageSource, packageA100, packageB100, packageC100);

            using var mockServer = new FileSystemBackedV3MockServer(pathContext.PackageSource, sourceReportsVulnerabilities: true);
            var packageSource = new PackageSource(mockServer.ServiceIndexUri, "source");
            pathContext.Settings.RemoveSource(packageSource.Name);
            pathContext.Settings.AddSource(packageSource.Name, packageSource.Source, allowInsecureConnectionsValue: "true");
            mockServer.Start();

            mockServer.Vulnerabilities.Add("PackageA", new List<(Uri, PackageVulnerabilitySeverity, VersionRange)>
            {
                (new Uri("https://contoso.com/advisory-a"), PackageVulnerabilitySeverity.Moderate, VersionRange.Parse("[1.0.0]"))
            });
            mockServer.Vulnerabilities.Add("PackageB", new List<(Uri, PackageVulnerabilitySeverity, VersionRange)>
            {
                (new Uri("https://contoso.com/advisory-b1"), PackageVulnerabilitySeverity.Moderate, VersionRange.Parse("[1.0.0]")),
                (new Uri("https://contoso.com/advisory-b2"), PackageVulnerabilitySeverity.High, VersionRange.Parse("[1.0.0]"))
            });
            mockServer.Vulnerabilities.Add("PackageC", new List<(Uri, PackageVulnerabilitySeverity, VersionRange)>
            {
                (new Uri("https://contoso.com/advisory-c"), PackageVulnerabilitySeverity.Low, VersionRange.Parse("[1.0.0]"))
            });

            var projectXml = XDocument.Load(projectA.ProjectPath);
            projectXml.Root.Add(new XElement("ItemGroup",
                new XElement("NuGetAuditSuppress", new XAttribute("Include", "https://contoso.com/advisory-a")),
                new XElement("NuGetAuditSuppress", new XAttribute("Include", "https://contoso.com/advisory-b1")),
                new XElement("NuGetAuditSuppress", new XAttribute("Include", "https://contoso.com/advisory-c"))));
            projectXml.Save(projectA.ProjectPath);

            string projectDir = Directory.GetParent(projectA.ProjectPath).FullName;
            _fixture.RunDotnetExpectSuccess(projectDir, "add package PackageA --version 1.0.0", testOutputHelper: _testOutputHelper);
            _fixture.RunDotnetExpectSuccess(projectDir, "add package PackageB --version 1.0.0", testOutputHelper: _testOutputHelper);

            // Act
            CommandRunnerResult result = _fixture.RunDotnetExpectSuccess(projectDir, "list package --vulnerable --include-transitive --format json", testOutputHelper: _testOutputHelper);

            // Assert
            var json = JObject.Parse(result.AllOutput);
            var projects = (JArray)json.SelectToken("$.projects");
            projects.Should().NotBeNull();
            projects.Count.Should().Be(1);

            var frameworks = (JArray)projects[0].SelectToken("$.frameworks");
            frameworks.Should().NotBeNull();
            frameworks.Count.Should().Be(1);

            var topLevelPackages = (JArray)frameworks[0].SelectToken("$.topLevelPackages");
            topLevelPackages.Should().NotBeNull();
            topLevelPackages.Count.Should().Be(1, "PackageA is fully suppressed and only PackageB has an unsuppressed advisory");

            JToken package = topLevelPackages[0];
            package["id"].ToString().Should().Be("PackageB");
            var vulnerabilities = (JArray)package["vulnerabilities"];
            vulnerabilities.Should().NotBeNull();
            vulnerabilities.Count.Should().Be(1);
            vulnerabilities[0]["advisoryurl"].ToString().Should().Be("https://contoso.com/advisory-b2");

            frameworks[0].SelectToken("$.transitivePackages").Should().BeNull("transitive PackageC is suppressed");
        }

        [Fact]
        public async Task DotnetListPackage_SingleTargetWithAlias_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var (projectDirectory, projectPath) = await CreateSingleTargetAliasProjectAsync(pathContext);

            // Act
            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(projectDirectory,
                $"list {projectPath} package",
                testOutputHelper: _testOutputHelper);

            // Assert
            ShouldContainIgnoringSpaces(listResult.AllOutput, "PackageX1.0.01.0.0");
            ShouldContainIgnoringSpaces(listResult.AllOutput, "banana");

        }

        [Fact]
        public async Task DotnetListPackage_MultiTargetWithAliases_DifferentFrameworks_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var (projectDirectory, projectPath) = await CreateMultiTargetDifferentAliasProjectAsync(pathContext, TestConstants.DefaultTargetFramework.Version.Major);

            // Act
            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(projectDirectory,
                $"list {projectPath} package",
                testOutputHelper: _testOutputHelper);

            // Assert
            ShouldContainIgnoringSpaces(listResult.AllOutput, "PackageX1.0.01.0.0");
            // In 11.0.1xx, this will be apple & banana.
            ShouldContainIgnoringSpaces(listResult.AllOutput, "apple");
            ShouldContainIgnoringSpaces(listResult.AllOutput, "banana");
        }

        [Fact]
        public async Task DotnetListPackage_MultiTargetWithAliases_SameFramework_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var (projectDirectory, projectPath) = await CreateMultiTargetSameAliasProjectAsync(pathContext);

            // Act

            CommandRunnerResult restore = _fixture.RunDotnetExpectSuccess(projectDirectory,
               $"restore {projectPath}",
               testOutputHelper: _testOutputHelper);

            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(projectDirectory,
                $"list {projectPath} package",
                testOutputHelper: _testOutputHelper);

            // Assert
            ShouldContainIgnoringSpaces(listResult.AllOutput, "PackageX1.0.01.0.0");
            ShouldContainIgnoringSpaces(listResult.AllOutput, "apple");
            ShouldContainIgnoringSpaces(listResult.AllOutput, "banana");
        }

        [Fact]
        public async Task DotnetListPackage_SingleTargetWithAlias_FormatJson_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var (projectDirectory, projectPath) = await CreateSingleTargetAliasProjectAsync(pathContext);

            // Act
            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(projectDirectory,
                $"list {projectPath} package --format json",
                testOutputHelper: _testOutputHelper);

            // Assert
            var json = JObject.Parse(listResult.AllOutput);
            var frameworks = (JArray)json.SelectToken("$.projects[0].frameworks");
            frameworks.Should().NotBeNull();
            frameworks.Count.Should().Be(1);
            frameworks[0]["framework"].ToString().Should().Be("banana");
            var topLevelPackages = (JArray)frameworks[0]["topLevelPackages"];
            topLevelPackages.Should().NotBeNull();
            topLevelPackages.Count.Should().Be(1);
            topLevelPackages[0]["id"].ToString().Should().Be("PackageX");
            topLevelPackages[0]["resolvedVersion"].ToString().Should().Be("1.0.0");
        }

        [Fact]
        public async Task DotnetListPackage_MultiTargetWithAliases_DifferentFrameworks_FormatJson_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            int frameworkVersion = TestConstants.DefaultTargetFramework.Version.Major;
            var (projectDirectory, projectPath) = await CreateMultiTargetDifferentAliasProjectAsync(pathContext, frameworkVersion);

            // Act
            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(projectDirectory,
                $"list {projectPath} package --format json",
                testOutputHelper: _testOutputHelper);

            // Assert
            var json = JObject.Parse(listResult.AllOutput);
            var frameworks = (JArray)json.SelectToken("$.projects[0].frameworks");
            frameworks.Should().NotBeNull();
            frameworks.Count.Should().Be(2);
            frameworks.Select(f => f["framework"].ToString()).Should().BeEquivalentTo(["apple", "banana"]);

            foreach (var fw in frameworks)
            {
                var topLevelPackages = (JArray)fw["topLevelPackages"];
                topLevelPackages.Should().NotBeNull();
                topLevelPackages.Count.Should().Be(1);
                topLevelPackages[0]["id"].ToString().Should().Be("PackageX");
                topLevelPackages[0]["resolvedVersion"].ToString().Should().Be("1.0.0");
            }
        }

        [Fact]
        public async Task DotnetListPackage_MultiTargetWithAliases_SameFramework_FormatJson_Succeeds()
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var (projectDirectory, projectPath) = await CreateMultiTargetSameAliasProjectAsync(pathContext);

            // Act
            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(projectDirectory,
                $"list {projectPath} package --format json",
                testOutputHelper: _testOutputHelper);

            // Assert
            var json = JObject.Parse(listResult.AllOutput);
            var frameworks = (JArray)json.SelectToken("$.projects[0].frameworks");
            frameworks.Should().NotBeNull();
            frameworks.Count.Should().Be(2);
            frameworks.Select(f => f["framework"].ToString()).Should().BeEquivalentTo(["apple", "banana"]);

            foreach (var fw in frameworks)
            {
                var topLevelPackages = (JArray)fw["topLevelPackages"];
                topLevelPackages.Should().NotBeNull();
                topLevelPackages.Count.Should().Be(1);
                topLevelPackages[0]["id"].ToString().Should().Be("PackageX");
                topLevelPackages[0]["resolvedVersion"].ToString().Should().Be("1.0.0");
            }
        }

        [Theory]
        [InlineData("apple")]
        [InlineData("banana")]
        public async Task DotnetListPackage_MultiTargetWithAliases_DifferentFrameworks_FrameworkFilter_Succeeds(string alias)
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            int frameworkVersion = TestConstants.DefaultTargetFramework.Version.Major;
            var (projectDirectory, projectPath) = await CreateMultiTargetDifferentAliasProjectAsync(pathContext, frameworkVersion);

            // Act
            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(projectDirectory,
                $"list {projectPath} package --framework {alias}",
                testOutputHelper: _testOutputHelper);

            // Assert
            ShouldContainIgnoringSpaces(listResult.AllOutput, "PackageX1.0.01.0.0");
            ShouldContainIgnoringSpaces(listResult.AllOutput, alias); // In 11.0.1xx, this will be alias

            // The other alias should not appear
            string otherAlias = alias == "apple" ? "banana" : "apple";
            listResult.AllOutput.Should().NotContain($"[{otherAlias}]");
        }

        [Theory]
        [InlineData("apple")]
        [InlineData("banana")]
        public async Task DotnetListPackage_MultiTargetWithAliases_SameFramework_FrameworkFilter_Succeeds(string alias)
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var (projectDirectory, projectPath) = await CreateMultiTargetSameAliasProjectAsync(pathContext);

            // Act
            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(projectDirectory,
                $"list {projectPath} package --framework {alias}",
                testOutputHelper: _testOutputHelper);

            // Assert
            ShouldContainIgnoringSpaces(listResult.AllOutput, "PackageX1.0.01.0.0");
            ShouldContainIgnoringSpaces(listResult.AllOutput, alias);

            // The other alias should not appear
            string otherAlias = alias == "apple" ? "banana" : "apple";
            listResult.AllOutput.Should().NotContain($"[{otherAlias}]");
        }

        [Theory]
        [InlineData("apple")]
        [InlineData("banana")]
        public async Task DotnetListPackage_MultiTargetWithAliases_DifferentFrameworks_FrameworkFilter_FormatJson_Succeeds(string alias)
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            int frameworkVersion = TestConstants.DefaultTargetFramework.Version.Major;
            var (projectDirectory, projectPath) = await CreateMultiTargetDifferentAliasProjectAsync(pathContext, frameworkVersion);

            string expectedFramework = alias == "apple" ? $"net{frameworkVersion}.0" : $"net{frameworkVersion - 1}.0";

            // Act
            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(projectDirectory,
                $"list {projectPath} package --framework {alias} --format json",
                testOutputHelper: _testOutputHelper);

            // Assert
            var json = JObject.Parse(listResult.AllOutput);
            var frameworks = (JArray)json.SelectToken("$.projects[0].frameworks");
            frameworks.Should().NotBeNull();
            frameworks.Count.Should().Be(1);
            frameworks[0]["framework"].ToString().Should().Be(alias);

            var topLevelPackages = (JArray)frameworks[0]["topLevelPackages"];
            topLevelPackages.Should().NotBeNull();
            topLevelPackages.Count.Should().Be(1);
            topLevelPackages[0]["id"].ToString().Should().Be("PackageX");
            topLevelPackages[0]["resolvedVersion"].ToString().Should().Be("1.0.0");
        }

        [Theory]
        [InlineData("apple")]
        [InlineData("banana")]
        public async Task DotnetListPackage_MultiTargetWithAliases_SameFramework_FrameworkFilter_FormatJson_Succeeds(string alias)
        {
            // Arrange
            using var pathContext = _fixture.CreateSimpleTestPathContext();
            var (projectDirectory, projectPath) = await CreateMultiTargetSameAliasProjectAsync(pathContext);

            // Act
            CommandRunnerResult listResult = _fixture.RunDotnetExpectSuccess(projectDirectory,
                $"list {projectPath} package --framework {alias} --format json",
                testOutputHelper: _testOutputHelper);

            // Assert
            var json = JObject.Parse(listResult.AllOutput);
            var frameworks = (JArray)json.SelectToken("$.projects[0].frameworks");
            frameworks.Should().NotBeNull();
            frameworks.Count.Should().Be(1);
            frameworks[0]["framework"].ToString().Should().Be(alias);

            var topLevelPackages = (JArray)frameworks[0]["topLevelPackages"];
            topLevelPackages.Should().NotBeNull();
            topLevelPackages.Count.Should().Be(1);
            topLevelPackages[0]["id"].ToString().Should().Be("PackageX");
            topLevelPackages[0]["resolvedVersion"].ToString().Should().Be("1.0.0");
        }

        private async Task<(string projectDirectory, string projectPath)> CreateSingleTargetAliasProjectAsync(SimpleTestPathContext pathContext)
        {
            var packageX = new SimpleTestPackageContext("PackageX", "1.0.0");
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageX);

            var projectDirectory = Path.Combine(pathContext.SolutionRoot, ProjectName);
            var projectPath = Path.Combine(projectDirectory, $"{ProjectName}.csproj");
            _fixture.CreateDotnetNewProject(pathContext.SolutionRoot, ProjectName, args: "classlib", _testOutputHelper);

            var targetFrameworkVersion = $"v{TestConstants.DefaultTargetFramework.Version.Major}.{TestConstants.DefaultTargetFramework.Version.Minor}";
            using (var stream = File.Open(projectPath, FileMode.Open, FileAccess.ReadWrite))
            {
                var xml = XDocument.Load(stream);
                ProjectFileUtils.SetTargetFrameworkForProject(xml, "TargetFramework", "banana");
                ProjectFileUtils.AddProperties(xml, new Dictionary<string, string>
                {
                    { "TargetFrameworkIdentifier", ".NETCoreApp" },
                    { "TargetFrameworkVersion", targetFrameworkVersion }
                });
                ProjectFileUtils.AddItem(xml, "PackageReference", "PackageX", string.Empty, new Dictionary<string, string>(), new Dictionary<string, string>() { { "Version", "1.0.0" } });
                ProjectFileUtils.WriteXmlToFile(xml, stream);
            }

            return (projectDirectory, projectPath);
        }

        private async Task<(string projectDirectory, string projectPath)> CreateMultiTargetDifferentAliasProjectAsync(SimpleTestPathContext pathContext, int defaultMajorFrameworkVersion)
        {
            pathContext.Settings.AddNetStandardFeeds();
            var packageX = new SimpleTestPackageContext("PackageX", "1.0.0");
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageX);

            var projectDirectory = Path.Combine(pathContext.SolutionRoot, ProjectName);
            var projectPath = Path.Combine(projectDirectory, $"{ProjectName}.csproj");
            _fixture.CreateDotnetNewProject(pathContext.SolutionRoot, ProjectName, args: "classlib", _testOutputHelper);

            var targetFrameworkVersion = $"v{defaultMajorFrameworkVersion}.0";
            var previewTargetFrameworkVersion = $"v{defaultMajorFrameworkVersion - 1}.0";
            using (var stream = File.Open(projectPath, FileMode.Open, FileAccess.ReadWrite))
            {
                var xml = XDocument.Load(stream);
                ProjectFileUtils.SetTargetFrameworkForProject(xml, "TargetFrameworks", "apple;banana");
                ProjectFileUtils.AddProperties(xml, new Dictionary<string, string>
                {
                    { "TargetFrameworkIdentifier", ".NETCoreApp" },
                    { "TargetFrameworkVersion", targetFrameworkVersion }
                }, $" '$(TargetFramework)' == 'apple' ");

                ProjectFileUtils.AddProperties(xml, new Dictionary<string, string>
                {
                    { "TargetFrameworkIdentifier", ".NETCoreApp" },
                    { "TargetFrameworkVersion", previewTargetFrameworkVersion }
                }, $" '$(TargetFramework)' == 'banana' ");
                ProjectFileUtils.AddItem(xml, "PackageReference", "PackageX", string.Empty, new Dictionary<string, string>(), new Dictionary<string, string>() { { "Version", "1.0.0" } });
                ProjectFileUtils.WriteXmlToFile(xml, stream);
            }

            return (projectDirectory, projectPath);
        }

        private async Task<(string projectDirectory, string projectPath)> CreateMultiTargetSameAliasProjectAsync(SimpleTestPathContext pathContext)
        {
            var packageX = new SimpleTestPackageContext("PackageX", "1.0.0");
            await SimpleTestPackageUtility.CreateFolderFeedV3Async(
                pathContext.PackageSource,
                PackageSaveMode.Defaultv3,
                packageX);

            var projectDirectory = Path.Combine(pathContext.SolutionRoot, ProjectName);
            var projectPath = Path.Combine(projectDirectory, $"{ProjectName}.csproj");
            _fixture.CreateDotnetNewProject(pathContext.SolutionRoot, ProjectName, args: "classlib", _testOutputHelper);

            var targetFrameworkVersion = $"v{TestConstants.DefaultTargetFramework.Version.Major}.{TestConstants.DefaultTargetFramework.Version.Minor}";
            using (var stream = File.Open(projectPath, FileMode.Open, FileAccess.ReadWrite))
            {
                var xml = XDocument.Load(stream);
                ProjectFileUtils.SetTargetFrameworkForProject(xml, "TargetFrameworks", "apple;banana");

                ProjectFileUtils.AddProperties(xml, new Dictionary<string, string>
                {
                    { "TargetFrameworkIdentifier", ".NETCoreApp" },
                    { "TargetFrameworkVersion", targetFrameworkVersion }
                }, $" '$(TargetFramework)' == 'apple' ");

                ProjectFileUtils.AddProperties(xml, new Dictionary<string, string>
                {
                    { "TargetFrameworkIdentifier", ".NETCoreApp" },
                    { "TargetFrameworkVersion", targetFrameworkVersion }
                }, $" '$(TargetFramework)' == 'banana' ");
                ProjectFileUtils.AddItem(xml, "PackageReference", "PackageX", string.Empty, new Dictionary<string, string>(), new Dictionary<string, string>() { { "Version", "1.0.0" } });
                ProjectFileUtils.WriteXmlToFile(xml, stream);
            }

            return (projectDirectory, projectPath);
        }

        private static string CollapseSpaces(string input)
        {
            return Regex.Replace(input, " +", " ");
        }

        private static bool ContainsIgnoringSpaces(string output, string pattern)
        {
            var commandResultNoSpaces = output.Replace(" ", "");

            return commandResultNoSpaces.ToLowerInvariant().Contains(pattern.ToLowerInvariant());
        }

        private void ShouldContainIgnoringSpaces(string output, string pattern)
        {
            var commandResultNoSpaces = output.Replace(" ", "");
            commandResultNoSpaces.Should().Contain(pattern);
        }

        private static bool NoDuplicateSection(string output)
        {
            var sections = output.Replace(" ", "").Replace("\r", "").Replace("\n", "").Split("[");
            if (sections.Length == 1)
            {
                return false;
            }

            for (var i = 1; i <= sections.Length - 2; i++)
            {
                for (var j = i + 1; j <= sections.Length - 1; j++)
                {
                    if (sections[i].Equals(sections[j]))
                    {
                        return false;
                    }
                }
            }
            return true;
        }
    }
}
