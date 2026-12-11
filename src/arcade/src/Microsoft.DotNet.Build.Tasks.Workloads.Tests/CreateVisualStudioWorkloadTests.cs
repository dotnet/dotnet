// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml.Linq;
using AwesomeAssertions;
using Microsoft.Arcade.Test.Common;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.DotNet.Build.Tasks.Workloads.Msi;
using NuGet.Packaging;
using NuGet.Versioning;
using WixToolset.Dtf.WindowsInstaller;
using Xunit;

namespace Microsoft.DotNet.Build.Tasks.Workloads.Tests;

[Collection("Workload Creation")]
public class CreateVisualStudioWorkloadTests : TestBase
{
    [SkipOnCI(reason: "This test builds the full WASM workload.")]
    [WindowsOnlyFact]
    public void ItCreatesPackGroups()
    {
        string packageSource = Path.Combine(TestAssetsPath, "wasm");
        // Create intermediate outputs under %temp% to avoid path issues and make sure it's clean so we don't pick up
        // conflicting sources from previous runs.
        string testCaseDirectory = GetTestCaseDirectory();
        string baseIntermediateOutputPath = testCaseDirectory;

        ITaskItem[] manifestsPackages =
        {
            new TaskItem(Path.Combine(packageSource, "microsoft.net.workload.mono.toolchain.current.manifest-10.0.100.10.0.100.nupkg"))
            .WithMetadata(Metadata.MsiVersion, "10.0.456")
        };

        IBuildEngine buildEngine = new MockBuildEngine();
        CreateVisualStudioWorkload createWorkloadTask = new CreateVisualStudioWorkload()
        {
            AllowMissingPacks = true,
            BaseOutputPath = Path.Combine(testCaseDirectory, "bin"),
            BaseIntermediateOutputPath = baseIntermediateOutputPath,
            BuildEngine = buildEngine,
            ComponentResources = Array.Empty<ITaskItem>(),
            CreateWorkloadPackGroups = true,
            DisableParallelPackageGroupProcessing = false,
            IsOutOfSupportInVisualStudio = false,
            ManifestMsiVersion = null,
            PackageSource = packageSource,
            ShortNames = Array.Empty<ITaskItem>(),
            WixExe = ToolsetInfo.WixExePath,
            HeatExe = ToolsetInfo.HeatExePath,
            WixExtensions = WixExtensions,
            WorkloadManifestPackageFiles = manifestsPackages
        };

        bool result = createWorkloadTask.Execute();
        Assert.True(result);

        // Verify that the Visual Studio workload components reference workload pack groups.
        string componentSwr = File.ReadAllText(
            Path.Combine(Path.GetDirectoryName(
                createWorkloadTask.SwixProjects.FirstOrDefault(
                    i => i.ItemSpec.Contains("wasm.tools.10.0.swixproj")).ItemSpec), "component.swr"));
        Assert.Contains("vs.dependency id=wasm.tools.WorkloadPacks", componentSwr);

        // Manifest installers should contain additional JSON files describing pack groups.
        ITaskItem manifestMsi = createWorkloadTask.Msis.First(m => m.GetMetadata(Metadata.PackageType) == "manifest");
        MsiUtils.GetAllFiles(manifestMsi.ItemSpec).Should().Contain(f => f.FileName.EndsWith("WorkloadPackGroups.json"));

        // Verify the package group JSON and ensure there are no duplicates.
        var json = File.ReadAllText(Path.Combine(manifestMsi.GetMetadata(Metadata.SourcePath), "json", "WorkloadPackGroups.json"));
        var groupIds = JsonSerializer.Deserialize<JsonElement>(json).EnumerateArray();
        groupIds.Count().Should().Be(groupIds.Distinct().Count(), "because there should be no duplicate pack group IDs");

        // The iOS workload's own packs are only available for macOS hosts, so it shouldn't reference an (empty) workload
        // pack group, but should still depend on the workload it extends.
        string iosComponentSwr = File.ReadAllText(
            Path.Combine(Path.GetDirectoryName(
                createWorkloadTask.SwixProjects.FirstOrDefault(
                    i => i.ItemSpec.Contains("microsoft.net.runtime.ios.10.0.swixproj")).ItemSpec), "component.swr"));
        iosComponentSwr.Should().NotContain("vs.dependency id=microsoft.net.runtime.ios.WorkloadPacks");
        iosComponentSwr.Should().Contain("vs.dependency id=runtimes.ios");
    }

    [WindowsOnlyFact]
    public void ItCanCreateWorkloads()
    {
        // Create intermediate outputs under %temp% to avoid path issues and make sure it's clean so we don't pick up
        // conflicting sources from previous runs.
        string testCaseDirectory = GetTestCaseDirectory();
        string baseIntermediateOutputPath = testCaseDirectory;

        ITaskItem[] manifestsPackages =
        [
            new TaskItem(Path.Combine(TestAssetsPath, "microsoft.net.workload.emscripten.manifest-6.0.200.6.0.4.nupkg"))
            .WithMetadata(Metadata.MsiVersion, "6.33.28")
        ];

        ITaskItem[] componentResources =
        [
            new TaskItem("microsoft-net-sdk-emscripten")
            .WithMetadata(Metadata.Title, ".NET WebAssembly Build Tools (Emscripten)")
            .WithMetadata(Metadata.Description, "Build tools for WebAssembly ahead-of-time (AoT) compilation and native linking.")
            .WithMetadata(Metadata.Version, "5.6.7.8")
        ];

        ITaskItem[] shortNames =
        [
            new TaskItem("Microsoft.NET.Workload.Emscripten").WithMetadata("Replacement", "Emscripten"),
            new TaskItem("microsoft.netcore.app.runtime").WithMetadata("Replacement", "Microsoft"),
            new TaskItem("Microsoft.NETCore.App.Runtime").WithMetadata("Replacement", "Microsoft"),
            new TaskItem("microsoft.net.runtime").WithMetadata("Replacement", "Microsoft"),
            new TaskItem("Microsoft.NET.Runtime").WithMetadata("Replacement", "Microsoft")
        ];

        IBuildEngine buildEngine = new MockBuildEngine();

        CreateVisualStudioWorkload createWorkloadTask = new CreateVisualStudioWorkload()
        {
            AllowMissingPacks = true,
            BaseOutputPath = Path.Combine(testCaseDirectory, "bin"),
            BaseIntermediateOutputPath = baseIntermediateOutputPath,
            BuildEngine = buildEngine,
            ComponentResources = componentResources,
            ManifestMsiVersion = null,
            PackageSource = TestAssetsPath,
            ShortNames = shortNames,
            WixExe = ToolsetInfo.WixExePath,
            HeatExe = ToolsetInfo.HeatExePath,
            WixExtensions = WixExtensions,
            WorkloadManifestPackageFiles = manifestsPackages,
            IsOutOfSupportInVisualStudio = true
        };

        bool result = createWorkloadTask.Execute();

        Assert.True(result);
        ITaskItem manifestMsiItem = createWorkloadTask.Msis.Where(m => m.ItemSpec.ToLowerInvariant().Contains("d96ba8044ad35589f97716ecbf2732fb-x64.msi")).FirstOrDefault();
        Assert.NotNull(manifestMsiItem);

        // Spot check one of the manifest MSIs. We have additional tests that cover MSI generation.
        // The UpgradeCode is predictable/stable for manifest MSIs since they are upgradable withing an SDK feature band,
        Assert.Equal("{C4F269D9-6B65-36C5-9556-75B78EFE9EDA}", MsiUtils.GetProperty(manifestMsiItem.ItemSpec, MsiProperty.UpgradeCode));
        // The version should match the value passed to the build task. For actual builds like dotnet/runtiem, this value would
        // be generated.
        Assert.Equal("6.33.28", MsiUtils.GetProperty(manifestMsiItem.ItemSpec, MsiProperty.ProductVersion));
        Assert.Equal("Microsoft.NET.Workload.Emscripten,6.0.200,x64", MsiUtils.GetProviderKeyName(manifestMsiItem.ItemSpec));

        // Process the template in the summary information stream. This is the only way to verify the intended platform
        // of the MSI itself.
        using SummaryInfo si = new(manifestMsiItem.ItemSpec, enableWrite: false);
        Assert.Equal("x64;1033", si.Template);

        // Verify the SWIX authoring for the component representing the workload in VS. The first should be a standard
        // component. There should also be a second preview component.
        string componentSwr = File.ReadAllText(
            Path.Combine(Path.GetDirectoryName(
                createWorkloadTask.SwixProjects.FirstOrDefault(
                    i => i.ItemSpec.Contains("microsoft.net.sdk.emscripten.5.6.swixproj")).ItemSpec), "component.swr"));
        Assert.Contains("package name=microsoft.net.sdk.emscripten", componentSwr);
        string previewComponentSwr = File.ReadAllText(
            Path.Combine(Path.GetDirectoryName(
                createWorkloadTask.SwixProjects.FirstOrDefault(
                    i => i.ItemSpec.Contains("microsoft.net.sdk.emscripten.pre.5.6.swixproj")).ItemSpec), "component.swr"));
        Assert.Contains("package name=microsoft.net.sdk.emscripten.pre", previewComponentSwr);

        // Emscripten is an abstract workload so it should be a component group.
        Assert.Contains("vs.package.type=component", componentSwr);
        Assert.Contains("vs.package.outOfSupport=yes", componentSwr);
        Assert.Contains("isUiGroup=yes", componentSwr);
        Assert.Contains("version=5.6.7.8", componentSwr);

        Assert.Contains("vs.package.type=component", previewComponentSwr);
        Assert.Contains("isUiGroup=yes", previewComponentSwr);
        Assert.Contains("version=5.6.7.8", previewComponentSwr);

        // Verify pack dependencies. These should map to MSI packages. The VS package IDs should be the non-aliased
        // pack IDs and version from the workload manifest. The actual VS packages will point to the MSIs generated from the
        // aliased workload pack packages. 
        Assert.Contains("vs.dependency id=Microsoft.Emscripten.Node.6.0.4", componentSwr);
        Assert.Contains("vs.dependency id=Microsoft.Emscripten.Python.6.0.4", componentSwr);
        Assert.Contains("vs.dependency id=Microsoft.Emscripten.Sdk.6.0.4", componentSwr);

        // Pack dependencies for preview components should be identical to the non-preview component.
        Assert.Contains("vs.dependency id=Microsoft.Emscripten.Node.6.0.4", previewComponentSwr);
        Assert.Contains("vs.dependency id=Microsoft.Emscripten.Python.6.0.4", previewComponentSwr);
        Assert.Contains("vs.dependency id=Microsoft.Emscripten.Sdk.6.0.4", previewComponentSwr);

        // Verify the SWIX authoring for the VS package wrapping the manifest MSI
        string manifestMsiSwr = File.ReadAllText(
            Path.Combine(Path.GetDirectoryName(
                createWorkloadTask.SwixProjects.FirstOrDefault(
                    i => i.GetMetadata(Metadata.PackageType) == DefaultValues.PackageTypeMsiManifest).ItemSpec), "msi.swr"));
        Assert.Contains("package name=Emscripten.Manifest-6.0.200", manifestMsiSwr);
        Assert.Contains("vs.package.type=msi", manifestMsiSwr);
        Assert.Contains("vs.package.chip=", manifestMsiSwr);
        Assert.DoesNotContain("vs.package.machineArch", manifestMsiSwr);
        Assert.DoesNotContain("vs.package.outOfSupport", manifestMsiSwr);

        // There should be no SWIX projects generated targeting arm64 when VS does not support it.
        createWorkloadTask.SwixProjects.Where(s => s.GetMetadata(Metadata.Platform) == "arm64").Should().BeEmpty();

        // Verify the SWIX authoring for one of the workload pack MSIs. Packs get assigned random sub-folders so we
        // need to filter out the SWIX project output items the task produced.
        ITaskItem pythonPackSwixItem = createWorkloadTask.SwixProjects.FirstOrDefault(s =>
            s.GetMetadata(Metadata.PackageType) == DefaultValues.PackageTypeMsiPack &&
            s.GetMetadata(Metadata.Platform) == "x64" &&
            s.GetMetadata(Metadata.SwixPackageId).Contains("Python"));
        string packMsiSwr = File.ReadAllText(Path.Combine(Path.GetDirectoryName(pythonPackSwixItem.ItemSpec), "msi.swr"));
        Assert.Contains("package name=Microsoft.Emscripten.Python.6.0.4", packMsiSwr);
        Assert.Contains("vs.package.chip=x64", packMsiSwr);
        Assert.Contains("vs.package.outOfSupport=yes", packMsiSwr);
        Assert.DoesNotContain("vs.package.machineArch", packMsiSwr);

        string m = File.ReadAllText(
            Path.Combine(Path.GetDirectoryName(
                createWorkloadTask.SwixProjects.FirstOrDefault(
                    i => i.GetMetadata(Metadata.PackageType) == DefaultValues.PackageTypeMsiManifest).ItemSpec), "msi.swr"));

        // Verify the swix project items for components. The project files names always contain the major.minor suffix, so we'll end up
        // with microsoft.net.sdk.emscripten.5.6.swixproj and microsoft.net.sdk.emscripten.pre.5.6.swixproj
        IEnumerable<ITaskItem> swixComponentProjects = createWorkloadTask.SwixProjects.Where(s => s.GetMetadata(Metadata.PackageType).Equals(DefaultValues.PackageTypeComponent));
        Assert.All(swixComponentProjects, c => Assert.True(c.ItemSpec.Contains(".pre.") && c.GetMetadata(Metadata.IsPreview) == "true" ||
            !c.ItemSpec.Contains(".pre.") && c.GetMetadata(Metadata.IsPreview) == "false"));
    }

    [WindowsOnlyFact]
    public void ItUsesPrebuiltPackMsis()
    {
        // Build the workload once to produce the pack MSIs.
        CreateVisualStudioWorkload initialTask = CreateEmscriptenWorkloadTask(GetTestCaseDirectory(), prebuiltPackMsiPackages: null);
        Assert.True(initialTask.Execute());
        ITaskItem[] packMsis = initialTask.Msis.Where(IsPackMsi).ToArray();
        string pythonMsi = packMsis.Single(IsPythonX64).ItemSpec;

        // Wrap the MSIs in payload packages, similar to the ones previously published for CLI installs.
        string testCaseDirectory = GetTestCaseDirectory();
        CreateVisualStudioWorkload createWorkloadTask = CreateEmscriptenWorkloadTask(testCaseDirectory, CreateMsiPayloadPackages(testCaseDirectory, packMsis));
        Assert.True(createWorkloadTask.Execute());

        // No MSIs should be built (and hence packaged) for the prebuilt packs.
        createWorkloadTask.Msis.Where(IsPackMsi).Should().BeEmpty();

        // The SWIX project should still be generated and use the MSI from the prebuilt package as its payload.
        ITaskItem pythonPackSwixItem = createWorkloadTask.SwixProjects.Single(s =>
            s.GetMetadata(Metadata.PackageType) == DefaultValues.PackageTypeMsiPack && IsPythonX64(s));
        Assert.Equal("Microsoft.Emscripten.Python.6.0.4", pythonPackSwixItem.GetMetadata(Metadata.SwixPackageId));
        string payloadSource = XDocument.Load(pythonPackSwixItem.ItemSpec).Descendants().Single(e => e.Name.LocalName == "PayloadSource").Value;
        Assert.Equal(Path.GetFileName(pythonMsi), Path.GetFileName(payloadSource));
        Assert.Equal(File.ReadAllBytes(pythonMsi), File.ReadAllBytes(payloadSource));
    }

    [WindowsOnlyFact]
    public void ItUsesPackMsisCreatedWithoutAManifest()
    {
        // Build the pack MSIs directly from the packs, the way a repo producing the packs would.
        // Use the same casing as the paths CreateVisualStudioWorkload derives from the manifest since they determine the MSI file names.
        string testCaseDirectory = GetTestCaseDirectory();
        CreateWorkloadPackMsis createMsisTask = new()
        {
            BaseOutputPath = Path.Combine(testCaseDirectory, "msis", "bin"),
            BaseIntermediateOutputPath = Path.Combine(testCaseDirectory, "msis"),
            BuildEngine = new MockBuildEngine(),
            ShortNames = [new TaskItem("Microsoft.NET.Runtime").WithMetadata("Replacement", "Microsoft")],
            WixExe = ToolsetInfo.WixExePath,
            HeatExe = ToolsetInfo.HeatExePath,
            WixExtensions = WixExtensions,
            WorkloadPackFiles =
            [
                new TaskItem(Path.Combine(TestAssetsPath, "Microsoft.NET.Runtime.Emscripten.2.0.23.Node.win-x64.6.0.4.nupkg")),
                new TaskItem(Path.Combine(TestAssetsPath, "Microsoft.NET.Runtime.Emscripten.2.0.23.Python.win-x64.6.0.4.nupkg")),
                new TaskItem(Path.Combine(TestAssetsPath, "Microsoft.NET.Runtime.Emscripten.2.0.23.Sdk.win-x64.6.0.4.nupkg"))
            ]
        };
        Assert.True(createMsisTask.Execute());

        createMsisTask.Msis.Should().HaveCount(3);
        Assert.All(createMsisTask.Msis, m =>
        {
            Assert.Equal("x64", m.GetMetadata(Metadata.Platform));
            Assert.True(File.Exists(m.GetMetadata(Metadata.PackageProject)));
        });
        createMsisTask.SwixProjects.Should().BeEmpty();
        string pythonMsi = createMsisTask.Msis.Single(IsPythonX64).ItemSpec;

        // The MSIs must be interchangeable with the ones CreateVisualStudioWorkload builds from the manifest.
        CreateVisualStudioWorkload manifestTask = CreateEmscriptenWorkloadTask(GetTestCaseDirectory(), prebuiltPackMsiPackages: null);
        Assert.True(manifestTask.Execute());
        string manifestPythonMsi = manifestTask.Msis.Single(IsPythonX64).ItemSpec;
        Assert.Equal(Path.GetFileName(manifestPythonMsi), Path.GetFileName(pythonMsi));
        Assert.Equal(MsiUtils.GetProperty(manifestPythonMsi, MsiProperty.UpgradeCode), MsiUtils.GetProperty(pythonMsi, MsiProperty.UpgradeCode));
        Assert.Equal(MsiUtils.GetProperty(manifestPythonMsi, MsiProperty.ProductVersion), MsiUtils.GetProperty(pythonMsi, MsiProperty.ProductVersion));
        Assert.Equal(MsiUtils.GetProviderKeyName(manifestPythonMsi), MsiUtils.GetProviderKeyName(pythonMsi));

        // CreateVisualStudioWorkload uses the MSIs instead of building new ones.
        CreateVisualStudioWorkload createWorkloadTask = CreateEmscriptenWorkloadTask(testCaseDirectory, CreateMsiPayloadPackages(testCaseDirectory, createMsisTask.Msis));
        Assert.True(createWorkloadTask.Execute());

        createWorkloadTask.Msis.Where(IsPackMsi).Should().BeEmpty();
        ITaskItem pythonPackSwixItem = createWorkloadTask.SwixProjects.Single(s =>
            s.GetMetadata(Metadata.PackageType) == DefaultValues.PackageTypeMsiPack && IsPythonX64(s));
        string payloadSource = XDocument.Load(pythonPackSwixItem.ItemSpec).Descendants().Single(e => e.Name.LocalName == "PayloadSource").Value;
        Assert.Equal(File.ReadAllBytes(pythonMsi), File.ReadAllBytes(payloadSource));
    }

    [WindowsOnlyFact]
    public void ItFailsWhenPrebuiltPackMsisAreMissing()
    {
        // Build the workload once and only provide the MSI for the x64 Python pack.
        CreateVisualStudioWorkload initialTask = CreateEmscriptenWorkloadTask(GetTestCaseDirectory(), prebuiltPackMsiPackages: null);
        Assert.True(initialTask.Execute());
        string testCaseDirectory = GetTestCaseDirectory();
        ITaskItem[] prebuiltPackages = CreateMsiPayloadPackages(testCaseDirectory, initialTask.Msis.Where(IsPythonX64));

        CreateVisualStudioWorkload createWorkloadTask = CreateEmscriptenWorkloadTask(testCaseDirectory, prebuiltPackages);
        MockBuildEngine buildEngine = (MockBuildEngine)createWorkloadTask.BuildEngine;

        // The task fails instead of building the MSIs for the other packs.
        Assert.False(createWorkloadTask.Execute());
        buildEngine.BuildErrorEvents.Should().Contain(e => e.Message.Contains("Microsoft.NET.Runtime.Emscripten.2.0.23.Node.win-x64.Msi.x64"));
        buildEngine.BuildErrorEvents.Should().NotContain(e => e.Message.Contains("Microsoft.NET.Runtime.Emscripten.2.0.23.Python.win-x64.Msi.x64"));
        Assert.Null(createWorkloadTask.Msis);
    }

    private static bool IsPackMsi(ITaskItem item) =>
        item.GetMetadata(Metadata.PackageType) == DefaultValues.WorkloadPackMsi;

    private static bool IsPythonX64(ITaskItem item) =>
        item.GetMetadata(Metadata.Platform) == "x64" && item.GetMetadata(Metadata.SwixPackageId).Contains("Python");

    /// <summary>
    /// Wraps MSIs in payload packages using the package ID and version from their generated payload package projects.
    /// </summary>
    private static ITaskItem[] CreateMsiPayloadPackages(string testCaseDirectory, IEnumerable<ITaskItem> msis)
    {
        string packageDirectory = Path.Combine(testCaseDirectory, "prebuilt");
        Directory.CreateDirectory(packageDirectory);
        List<ITaskItem> packages = new();

        foreach (ITaskItem msi in msis)
        {
            XDocument project = XDocument.Load(msi.GetMetadata(Metadata.PackageProject));
            PackageBuilder builder = new()
            {
                Id = project.Descendants("PackageId").Single().Value,
                Version = NuGetVersion.Parse(project.Descendants("PackageVersion").Single().Value),
                Description = "test"
            };
            builder.Authors.Add("test");
            builder.Files.Add(new PhysicalPackageFile { SourcePath = msi.ItemSpec, TargetPath = $"data/{Path.GetFileName(msi.ItemSpec)}" });

            string packagePath = Path.Combine(packageDirectory, $"{builder.Id}.{builder.Version}.nupkg");
            using (FileStream fs = File.Create(packagePath))
            {
                builder.Save(fs);
            }

            packages.Add(new TaskItem(packagePath));
        }

        return packages.ToArray();
    }

    private static CreateVisualStudioWorkload CreateEmscriptenWorkloadTask(string testCaseDirectory, ITaskItem[] prebuiltPackMsiPackages) =>
        new()
        {
            AllowMissingPacks = true,
            BaseOutputPath = Path.Combine(testCaseDirectory, "bin"),
            BaseIntermediateOutputPath = testCaseDirectory,
            BuildEngine = new MockBuildEngine(),
            ComponentResources = Array.Empty<ITaskItem>(),
            PackageSource = TestAssetsPath,
            PrebuiltPackMsiPackages = prebuiltPackMsiPackages,
            ShortNames = [new TaskItem("Microsoft.NET.Runtime").WithMetadata("Replacement", "Microsoft")],
            WixExe = ToolsetInfo.WixExePath,
            HeatExe = ToolsetInfo.HeatExePath,
            WixExtensions = WixExtensions,
            WorkloadManifestPackageFiles =
            [
                new TaskItem(Path.Combine(TestAssetsPath, "microsoft.net.workload.emscripten.manifest-6.0.200.6.0.4.nupkg"))
                .WithMetadata(Metadata.MsiVersion, "6.33.28")
            ]
        };

    [WindowsOnlyFact]
    public void ItCanCreateWorkloadsThatSupportArm64InVisualStudio()
    {
        // Create intermediate outputs under %temp% to avoid path issues and make sure it's clean so we don't pick up
        // conflicting sources from previous runs.
        string testCaseDirectory = GetTestCaseDirectory();
        string baseIntermediateOutputPath = testCaseDirectory;

        ITaskItem[] manifestsPackages =
        [
            new TaskItem(Path.Combine(TestBase.TestAssetsPath, "microsoft.net.workload.emscripten.manifest-6.0.200.6.0.4.nupkg"))
            .WithMetadata(Metadata.MsiVersion, "6.33.28")
            .WithMetadata(Metadata.SupportsMachineArch, "true")
        ];

        ITaskItem[] componentResources =
        [
            new TaskItem("microsoft-net-sdk-emscripten")
            .WithMetadata(Metadata.Title, ".NET WebAssembly Build Tools (Emscripten)")
            .WithMetadata(Metadata.Description, "Build tools for WebAssembly ahead-of-time (AoT) compilation and native linking.")
            .WithMetadata(Metadata.Version, "5.6.7.8")
        ];

        ITaskItem[] shortNames =
        [
            new TaskItem("Microsoft.NET.Workload.Emscripten").WithMetadata("Replacement", "Emscripten"),
            new TaskItem("microsoft.netcore.app.runtime").WithMetadata("Replacement", "Microsoft"),
            new TaskItem("Microsoft.NETCore.App.Runtime").WithMetadata("Replacement", "Microsoft"),
            new TaskItem("microsoft.net.runtime").WithMetadata("Replacement", "Microsoft"),
            new TaskItem("Microsoft.NET.Runtime").WithMetadata("Replacement", "Microsoft")
        ];

        IBuildEngine buildEngine = new MockBuildEngine();

        CreateVisualStudioWorkload createWorkloadTask = new CreateVisualStudioWorkload()
        {
            AllowMissingPacks = true,
            BaseOutputPath = Path.Combine(testCaseDirectory, "bin"),
            BaseIntermediateOutputPath = baseIntermediateOutputPath,
            BuildEngine = buildEngine,
            ComponentResources = componentResources,
            ManifestMsiVersion = null,
            PackageSource = TestAssetsPath,
            ShortNames = shortNames,
            WixExe = ToolsetInfo.WixExePath,
            HeatExe = ToolsetInfo.HeatExePath,
            WixExtensions = WixExtensions,
            WorkloadManifestPackageFiles = manifestsPackages,
        };

        bool result = createWorkloadTask.Execute();

        Assert.True(result);
        ITaskItem manifestMsiItem = createWorkloadTask.Msis.Where(m => m.ItemSpec.ToLowerInvariant().Contains("d96ba8044ad35589f97716ecbf2732fb-arm64.msi")).FirstOrDefault();
        Assert.NotNull(manifestMsiItem);

        // Spot check one of the manifest MSIs. We have additional tests that cover MSI generation.
        // The UpgradeCode is predictable/stable for manifest MSIs since they are upgradable withing an SDK feature band,
        Assert.Equal("{CBA7CF4A-F3C9-3B75-8F1F-0D08AF7CD7BE}", MsiUtils.GetProperty(manifestMsiItem.ItemSpec, MsiProperty.UpgradeCode));
        // The version should match the value passed to the build task. For actual builds like dotnet/runtiem, this value would
        // be generated.
        Assert.Equal("6.33.28", MsiUtils.GetProperty(manifestMsiItem.ItemSpec, MsiProperty.ProductVersion));
        Assert.Equal("Microsoft.NET.Workload.Emscripten,6.0.200,arm64", MsiUtils.GetProviderKeyName(manifestMsiItem.ItemSpec));

        // Process the template in the summary information stream. This is the only way to verify the intended platform
        // of the MSI itself.
        using SummaryInfo si = new(manifestMsiItem.ItemSpec, enableWrite: false);
        Assert.Equal("Arm64;1033", si.Template);

        // Verify the SWIX authoring for the component representing the workload in VS.
        string componentSwr = File.ReadAllText(
            Path.Combine(Path.GetDirectoryName(
                createWorkloadTask.SwixProjects.FirstOrDefault(
                    i => i.ItemSpec.Contains("microsoft.net.sdk.emscripten.5.6.swixproj")).ItemSpec), "component.swr"));
        Assert.Contains("package name=microsoft.net.sdk.emscripten", componentSwr);

        // Emscripten is an abstract workload so it should be a component group.
        Assert.Contains("vs.package.type=component", componentSwr);
        Assert.Contains("isUiGroup=yes", componentSwr);
        Assert.Contains("version=5.6.7.8", componentSwr);
        // Default setting should be off
        Assert.Contains("vs.package.outOfSupport=no", componentSwr);

        // Verify pack dependencies. These should map to MSI packages. The VS package IDs should be the non-aliased
        // pack IDs and version from the workload manifest. The actual VS packages will point to the MSIs generated from the
        // aliased workload pack packages. 
        Assert.Contains("vs.dependency id=Microsoft.Emscripten.Node.6.0.4", componentSwr);
        Assert.Contains("vs.dependency id=Microsoft.Emscripten.Python.6.0.4", componentSwr);
        Assert.Contains("vs.dependency id=Microsoft.Emscripten.Sdk.6.0.4", componentSwr);

        // Verify the SWIX authoring for the VS package wrapping the manifest MSI
        string manifestMsiSwr = File.ReadAllText(
            Path.Combine(Path.GetDirectoryName(
                createWorkloadTask.SwixProjects.FirstOrDefault(
                    i => i.GetMetadata(Metadata.PackageType) == DefaultValues.PackageTypeMsiManifest).ItemSpec), "msi.swr"));
        Assert.Contains("package name=Emscripten.Manifest-6.0.200", manifestMsiSwr);
        Assert.Contains("vs.package.type=msi", manifestMsiSwr);
        Assert.DoesNotContain("vs.package.chip", manifestMsiSwr);
        Assert.Contains("vs.package.machineArch=", manifestMsiSwr);
    }

    [Theory]
    [InlineData(null, new[] { "x64", "arm64" })]
    [InlineData(new string[0], new[] { "x64", "arm64" })]
    [InlineData(new[] { "ARM64" }, new[] { "arm64" })]
    [InlineData(new[] { "x64", "x86" }, new[] { "x64" })]
    public void ItFiltersPlatforms(string[] requestedPlatforms, string[] expectedPlatforms)
    {
        CreateVisualStudioWorkload.FilterPlatforms(["x64", "arm64"], requestedPlatforms).Should().Equal(expectedPlatforms);
    }

    [WindowsOnlyFact]
    public void ItCanCreateOnlyManifestMsisAndComponentsForASinglePlatform()
    {
        CreateVisualStudioWorkload createWorkloadTask = CreateEmscriptenWorkloadTask();
        createWorkloadTask.CreatePackMsis = false;
        createWorkloadTask.Platforms = ["arm64"];

        Assert.True(createWorkloadTask.Execute());

        createWorkloadTask.Msis.Should().ContainSingle()
            .Which.GetMetadata(Metadata.Platform).Should().Be("arm64");
        createWorkloadTask.Msis.Should().OnlyContain(m => m.GetMetadata(Metadata.PackageType) == "manifest");
        createWorkloadTask.SwixProjects.Should().NotContain(s => s.GetMetadata(Metadata.PackageType) == DefaultValues.PackageTypeMsiPack);
        createWorkloadTask.SwixProjects.Should().Contain(s => s.GetMetadata(Metadata.PackageType) == DefaultValues.PackageTypeComponent);

        // Components should still reference the workload packs even though no pack MSIs were built.
        string componentSwr = File.ReadAllText(
            Path.Combine(Path.GetDirectoryName(
                createWorkloadTask.SwixProjects.First(
                    i => i.ItemSpec.Contains("microsoft.net.sdk.emscripten.5.6.swixproj")).ItemSpec), "component.swr"));
        Assert.Contains("vs.dependency id=Microsoft.Emscripten.Python.6.0.4", componentSwr);
    }

    [WindowsOnlyFact]
    public void ItCanCreateOnlyPackMsis()
    {
        CreateVisualStudioWorkload createWorkloadTask = CreateEmscriptenWorkloadTask();
        createWorkloadTask.CreateManifestMsis = false;
        createWorkloadTask.CreateComponents = false;

        Assert.True(createWorkloadTask.Execute());

        createWorkloadTask.Msis.Should().NotBeEmpty();
        createWorkloadTask.Msis.Should().NotContain(m => m.GetMetadata(Metadata.PackageType) == "manifest");
        createWorkloadTask.SwixProjects.Should().OnlyContain(s => s.GetMetadata(Metadata.PackageType) == DefaultValues.PackageTypeMsiPack);
    }

    [Fact]
    public void ItRejectsPackGroupsWithoutPackMsis()
    {
        CreateVisualStudioWorkload createWorkloadTask = CreateEmscriptenWorkloadTask();
        createWorkloadTask.CreatePackMsis = false;
        createWorkloadTask.CreateWorkloadPackGroups = true;

        Assert.False(createWorkloadTask.Execute());
    }

    [Fact]
    public void ItRejectsPrebuiltPackMsisWithPackGroups()
    {
        CreateVisualStudioWorkload createWorkloadTask = CreateEmscriptenWorkloadTask();
        createWorkloadTask.CreateWorkloadPackGroups = true;
        createWorkloadTask.PrebuiltPackMsiPackages = [new TaskItem("prebuilt.nupkg")];

        Assert.False(createWorkloadTask.Execute());
        Assert.Contains(nameof(CreateVisualStudioWorkload.PrebuiltPackMsiPackages), ((MockBuildEngine)createWorkloadTask.BuildEngine).ErrorSummary);
    }

    [Fact]
    public void ItUsesPrebuiltPackMsisForSelectedPlatform()
    {
        const string packId = "Microsoft.NET.Runtime.WebAssembly.Sdk";
        string testCaseDirectory = GetTestCaseDirectory();
        string packageSource = Path.Combine(testCaseDirectory, "packs");
        Directory.CreateDirectory(packageSource);
        File.Copy(Path.Combine(TestAssetsPath, "wasm", "microsoft.net.runtime.webassembly.sdk.10.0.0.nupkg"),
            Path.Combine(packageSource, $"{packId}.10.0.0.nupkg"));

        byte[] payload = [1, 2, 3];
        string msiPath = Path.Combine(testCaseDirectory, "prebuilt.msi");
        File.WriteAllBytes(msiPath, payload);
        string prebuiltPackagePath = Path.Combine(testCaseDirectory, "prebuilt.nupkg");
        PackageBuilder builder = new()
        {
            Id = $"{packId}.Msi.arm64",
            Version = NuGetVersion.Parse("10.0.0"),
            Description = "test"
        };
        builder.Authors.Add("test");
        builder.Files.Add(new PhysicalPackageFile { SourcePath = msiPath, TargetPath = "data/prebuilt.msi" });
        using (FileStream fs = File.Create(prebuiltPackagePath))
        {
            builder.Save(fs);
        }

        MockBuildEngine buildEngine = new();
        CreateVisualStudioWorkload createWorkloadTask = new()
        {
            AllowMissingPacks = true,
            BaseOutputPath = Path.Combine(testCaseDirectory, "bin"),
            BaseIntermediateOutputPath = Path.Combine(testCaseDirectory, "obj"),
            BuildEngine = buildEngine,
            ComponentResources = [],
            CreateComponents = false,
            CreateManifestMsis = false,
            PackageSource = packageSource,
            Platforms = ["arm64"],
            PrebuiltPackMsiPackages = [new TaskItem(prebuiltPackagePath)],
            ShortNames = [],
            WixExe = ToolsetInfo.WixExePath,
            HeatExe = ToolsetInfo.HeatExePath,
            WixExtensions = WixExtensions,
            WorkloadManifestPackageFiles =
            [
                // Omitting SupportsMachineArch avoids inspecting the placeholder MSI when generating SWIX.
                new TaskItem(Path.Combine(TestAssetsPath, "wasm", "microsoft.net.workload.mono.toolchain.current.manifest-10.0.100.10.0.100.nupkg"))
                .WithMetadata(Metadata.MsiVersion, "10.0.456")
            ]
        };

        Assert.True(createWorkloadTask.Execute(), buildEngine.ErrorSummary);
        createWorkloadTask.Msis.Should().BeEmpty();
        string reusedMsi = Path.Combine(createWorkloadTask.BaseOutputPath, "msi", "prebuilt", $"{packId}.Msi.arm64", "10.0.0", "prebuilt.msi");
        Assert.Equal(payload, File.ReadAllBytes(reusedMsi));
    }

    private CreateVisualStudioWorkload CreateEmscriptenWorkloadTask()
    {
        string testCaseDirectory = GetTestCaseDirectory();

        return new CreateVisualStudioWorkload()
        {
            AllowMissingPacks = true,
            BaseOutputPath = Path.Combine(testCaseDirectory, "bin"),
            BaseIntermediateOutputPath = testCaseDirectory,
            BuildEngine = new MockBuildEngine(),
            ComponentResources = [],
            PackageSource = TestAssetsPath,
            ShortNames = [new TaskItem("Microsoft.NET.Workload.Emscripten").WithMetadata("Replacement", "Emscripten")],
            WixExe = ToolsetInfo.WixExePath,
            HeatExe = ToolsetInfo.HeatExePath,
            WixExtensions = WixExtensions,
            WorkloadManifestPackageFiles =
            [
                new TaskItem(Path.Combine(TestAssetsPath, "microsoft.net.workload.emscripten.manifest-6.0.200.6.0.4.nupkg"))
                .WithMetadata(Metadata.MsiVersion, "6.33.28")
                .WithMetadata(Metadata.SupportsMachineArch, "true")
            ]
        };
    }
}
