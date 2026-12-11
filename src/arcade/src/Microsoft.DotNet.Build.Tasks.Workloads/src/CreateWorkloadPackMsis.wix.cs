// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Build.Framework;
using Microsoft.DotNet.Build.Tasks.Workloads.Msi;
using Microsoft.NET.Sdk.WorkloadManifestReader;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using Parallel = System.Threading.Tasks.Parallel;

namespace Microsoft.DotNet.Build.Tasks.Workloads;

/// <summary>
/// An MSBuild task used to create MSIs and their NuGet payload package projects for individual workload pack
/// packages without requiring a workload manifest. This allows repos that produce workload packs to also produce
/// the MSIs for them, which can then be consumed by <see cref="CreateVisualStudioWorkload"/> through
/// <see cref="CreateVisualStudioWorkload.PrebuiltPackMsiPackages"/>.
/// </summary>
public class CreateWorkloadPackMsis : VisualStudioWorkloadTaskBase
{
    /// <summary>
    /// The workload pack packages to create MSIs for. The optional <c>Kind</c> metadata specifies the kind of workload
    /// pack (sdk, framework, library, template or tool) and defaults to sdk. The optional <c>Platform</c> metadata
    /// specifies the MSI platforms, separated by semicolons. When it's not set, the platform is inferred from the
    /// <c>win-&lt;arch&gt;</c> RID suffix of the package ID.
    /// </summary>
    [Required]
    public ITaskItem[] WorkloadPackFiles
    {
        get;
        set;
    }

    /// <summary>
    /// Items used to shorten the names of the generated MSIs.
    /// </summary>
    public ITaskItem[] ShortNames
    {
        get;
        set;
    }

    protected override bool ExecuteCore()
    {
        List<(WorkloadPackPackage package, string platform)> msisToBuild = new();

        foreach (ITaskItem workloadPackFile in WorkloadPackFiles)
        {
            string packagePath = workloadPackFile.GetMetadata(Metadata.FullPath);
            PackageIdentity identity;

            using (PackageArchiveReader reader = new(packagePath))
            {
                identity = reader.GetIdentity();
            }

            string kindMetadata = workloadPackFile.GetMetadata(nameof(WorkloadPack.Kind));
            WorkloadPackKind kind = WorkloadPackKind.Sdk;

            if (!string.IsNullOrWhiteSpace(kindMetadata) && !Enum.TryParse(kindMetadata, ignoreCase: true, out kind))
            {
                Log.LogError(string.Format(Strings.UnknownWorkloadKind, kindMetadata));
                continue;
            }

            string[] platforms = GetPlatforms(workloadPackFile, identity.Id);

            if (platforms.Length == 0)
            {
                Log.LogError($"Unable to determine the MSI platform for '{packagePath}'. Specify it using the {Metadata.Platform} metadata.");
                continue;
            }

            string unsupportedPlatform = platforms.FirstOrDefault(p => !SupportedPlatforms.Contains(p));

            if (unsupportedPlatform != null)
            {
                Log.LogError($"Unsupported MSI platform '{unsupportedPlatform}' for '{packagePath}'.");
                continue;
            }

            WorkloadPack pack = new(new WorkloadPackId(identity.Id), identity.Version.ToNormalizedString(), kind, aliasTo: null);
            WorkloadPackPackage package = WorkloadPackPackage.Create(pack, packagePath, platforms, PackageRootDirectory, ShortNames, Log);

            msisToBuild.AddRange(platforms.Select(platform => (package, platform)));
        }

        if (Log.HasLoggedErrors)
        {
            return false;
        }

        Parallel.ForEach(msisToBuild.Select(m => m.package).Distinct(), package =>
        {
            Log.LogMessage(MessageImportance.Low, string.Format(Strings.BuildExtractingPackage, package.PackagePath));
            package.Extract();
        });

        List<ITaskItem> msiItems = new();

        Parallel.ForEach(msisToBuild, m =>
        {
            WorkloadPackMsi msi = new(m.package, m.platform, BuildEngine, WixToolsetConfig, BaseIntermediateOutputPath, CreateWixPacks);
            ITaskItem msiOutputItem = msi.Build(MsiOutputPath);

            // Generate a .csproj to package the MSI and its manifest for CLI installs.
            MsiPayloadPackageProject csproj = new(msi.Metadata, msiOutputItem, BaseIntermediateOutputPath, BaseOutputPath, msi.NuGetPackageFiles);
            msiOutputItem.SetMetadata(Metadata.PackageProject, csproj.Create());

            lock (msiItems)
            {
                msiItems.Add(msiOutputItem);
            }
        });

        Msis = msiItems.ToArray();
        SwixProjects = Array.Empty<ITaskItem>();

        return true;
    }

    private static string[] GetPlatforms(ITaskItem workloadPackFile, string packageId)
    {
        string platformMetadata = workloadPackFile.GetMetadata(Metadata.Platform);

        if (!string.IsNullOrWhiteSpace(platformMetadata))
        {
            return platformMetadata.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        int ridIndex = packageId.LastIndexOf(".win-", StringComparison.OrdinalIgnoreCase);

        return ridIndex >= 0 ? [packageId.Substring(ridIndex + ".win-".Length).ToLowerInvariant()] : [];
    }
}
