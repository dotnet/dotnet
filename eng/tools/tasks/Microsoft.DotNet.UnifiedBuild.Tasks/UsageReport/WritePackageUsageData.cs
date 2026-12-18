// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable disable

using Microsoft.Build.Framework;
using NuGet.Packaging.Core;
using NuGet.Versioning;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Task = Microsoft.Build.Utilities.Task;

namespace Microsoft.DotNet.UnifiedBuild.Tasks.UsageReport
{
    public class WritePackageUsageData : Task
    {
        public string[] RestoredPackageFiles { get; set; }
        public string[] TarballPrebuiltPackageFiles { get; set; }
        public string[] ReferencePackageFiles { get; set; }
        public string[] SourceBuiltPackageFiles { get; set; }

        /// <summary>
        /// Specific PackageInfo items to check for usage. An alternative to passing lists of nupkgs
        /// when the nupkgs have already been parsed to get package info items.
        ///
        /// %(Identity): Path to the original nupkg.
        /// %(PackageId): Identity of the package.
        /// %(PackageVersion): Version of the package.
        /// </summary>
        public ITaskItem[] NuGetPackageInfos { get; set; }

        /// <summary>
        /// runtime.json files (from Microsoft.NETCore.Platforms) to use to look for the set of all
        /// possible runtimes. This is used to determine which part of a package id is its
        /// 'runtime.{rid}.' prefix, if it has the prefix.
        /// </summary>
        public string[] PlatformsRuntimeJsonFiles { get; set; }

        /// <summary>
        /// Keep track of the RID built that caused these usages.
        /// </summary>
        public string TargetRid { get; set; }

        /// <summary>
        /// Project directories to scan for project.assets.json files. If these directories contain
        /// one another, the project.assets.json files is reported as belonging to the first project
        /// directory that contains it. For useful results, put the leafmost directories first.
        ///
        /// This isn't used here, but it's included in the usage data so report generation can
        /// happen independently of commits that add/remove submodules.
        /// </summary>
        public string[] ProjectDirectories { get; set; }

        /// <summary>
        /// A root dir that contains all ProjectDirectories. This is used to find the relative path
        /// of each usage.
        /// </summary>
        [Required]
        public string RootDir { get; set; }

        /// <summary>
        /// project.assets.json files to ignore, for example, because they are checked-in assets not
        /// generated during source-build and cause false positives.
        /// </summary>
        public string[] IgnoredProjectAssetsJsonFiles { get; set; }

        /// <summary>
        /// Output usage data JSON file path.
        /// </summary>
        [Required]
        public string DataFile { get; set; }

        /// <summary>
        /// If passed, the path of the archive file to generate that includes a copy of all
        /// project.asset.json files found.
        /// </summary>
        public string ProjectAssetsJsonArchiveFile { get; set; }

        /// <summary>
        /// Output: List of prebuilt packages detected.
        /// Each item has PackageId and PackageVersion metadata.
        /// </summary>
        [Output]
        public ITaskItem[] PrebuiltPackages { get; set; }

        public override bool Execute()
        {
            DateTime startTime = DateTime.Now;
            Log.LogMessage(MessageImportance.Normal, "Writing package usage data...");

            string[] projectDirectoriesOutsideRoot = ProjectDirectories.NullAsEmpty()
                .Where(dir => !dir.StartsWith(RootDir, StringComparison.Ordinal))
                .ToArray();

            if (projectDirectoriesOutsideRoot.Any())
            {
                throw new ArgumentException(
                    $"All ProjectDirectories must be in RootDir '{RootDir}', but found " +
                    string.Join(", ", projectDirectoriesOutsideRoot));
            }

            Log.LogMessage(MessageImportance.Low, "Finding set of RIDs...");

            string[] possibleRids = PlatformsRuntimeJsonFiles.NullAsEmpty()
                .SelectMany(ReadRidsFromRuntimeJson)
                .Distinct()
                .ToArray();

            Log.LogMessage(MessageImportance.Low, "Reading package identities...");

            PackageIdentity[] restored = RestoredPackageFiles.NullAsEmpty()
                .Select(ReadNuGetPackageInfos.ReadIdentity)
                .Distinct()
                .ToArray();

            PackageIdentity[] tarballPrebuilt = TarballPrebuiltPackageFiles.NullAsEmpty()
                .Select(ReadNuGetPackageInfos.ReadIdentity)
                .Distinct()
                .ToArray();

            PackageIdentity[] referencePackages = ReferencePackageFiles.NullAsEmpty()
                .Select(ReadNuGetPackageInfos.ReadIdentity)
                .Distinct()
                .ToArray();

            PackageIdentity[] sourceBuilt = SourceBuiltPackageFiles.NullAsEmpty()
                .Select(ReadNuGetPackageInfos.ReadIdentity)
                .Distinct()
                .ToArray();

            IEnumerable<PackageIdentity> prebuilt = restored.Except(sourceBuilt).Except(referencePackages);

            PackageIdentity[] toCheck = NuGetPackageInfos.NullAsEmpty()
                .Select(item => new PackageIdentity(
                    item.GetMetadata("PackageId"),
                    NuGetVersion.Parse(item.GetMetadata("PackageVersion"))))
                .Concat(prebuilt)
                .ToArray();

            Log.LogMessage(MessageImportance.Low, "Finding project.assets.json files...");

            string[] assetFiles = Directory
                .GetFiles(RootDir, "project.assets.json", SearchOption.AllDirectories)
                .Select(GetPathRelativeToRoot)
                .Except(IgnoredProjectAssetsJsonFiles.NullAsEmpty().Select(GetPathRelativeToRoot))
                .ToArray();

            if (!string.IsNullOrEmpty(ProjectAssetsJsonArchiveFile))
            {
                Log.LogMessage(MessageImportance.Low, "Archiving project.assets.json files...");

                Directory.CreateDirectory(Path.GetDirectoryName(ProjectAssetsJsonArchiveFile));

                using (var projectAssetArchive = new ZipArchive(
                    File.Open(
                        ProjectAssetsJsonArchiveFile,
                        FileMode.Create,
                        FileAccess.ReadWrite),
                    ZipArchiveMode.Create))
                {
                    // Only one entry can be open at a time, so don't do this during the Parallel
                    // ForEach later.
                    foreach (var relativePath in assetFiles)
                    {
                        if (!TryReadAssetFile(relativePath, out byte[] content))
                        {
                            continue;
                        }

                        using (Stream entryWriter = projectAssetArchive
                            .CreateEntry(relativePath, CompressionLevel.Optimal)
                            .Open())
                        {
                            entryWriter.Write(content);
                        }
                    }
                }
            }

            Log.LogMessage(MessageImportance.Low, "Reading usage info...");

            var usages = new ConcurrentBag<Usage>();
            var deletedAssetFiles = new ConcurrentBag<string>();

            Parallel.ForEach(
                assetFiles,
                assetFile =>
                {
                    if (!TryReadAssetFile(assetFile, out byte[] content))
                    {
                        deletedAssetFiles.Add(assetFile);
                        return;
                    }

                    using var jsonDoc = JsonDocument.Parse(content);
                    var root = jsonDoc.RootElement;

                    var properties = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    // Collect property names from $.targets.* children
                    if (root.TryGetProperty("targets", out var targets))
                    {
                        foreach (var targetFramework in targets.EnumerateObject())
                        {
                            foreach (var package in targetFramework.Value.EnumerateObject())
                            {
                                properties.Add(package.Name);
                            }
                        }
                    }

                    // Collect property names from $.libraries
                    if (root.TryGetProperty("libraries", out var libraries))
                    {
                        foreach (var library in libraries.EnumerateObject())
                        {
                            properties.Add(library.Name);
                        }
                    }

                    // Collect direct dependencies from $.project.frameworks.*.dependencies
                    var directDependencies = new List<(string name, VersionRange version, bool autoReferenced)>();

                    if (root.TryGetProperty("project", out var project) &&
                        project.TryGetProperty("frameworks", out var frameworks))
                    {
                        foreach (var framework in frameworks.EnumerateObject())
                        {
                            if (framework.Value.TryGetProperty("dependencies", out var dependencies))
                            {
                                foreach (var dep in dependencies.EnumerateObject())
                                {
                                    string versionStr = dep.Value.TryGetProperty("version", out var versionProp)
                                        ? versionProp.GetString() : null;
                                    bool autoReferenced = dep.Value.TryGetProperty("autoReferenced", out var autoRefProp)
                                        && autoRefProp.ValueKind == JsonValueKind.True;

                                    directDependencies.Add((dep.Name, VersionRange.Parse(versionStr), autoReferenced));
                                }
                            }
                        }
                    }

                    foreach (var identity in toCheck
                        .Where(id => properties.Contains(id.Id + "/" + id.Version.OriginalVersion)))
                    {
                        int idx = directDependencies.FindIndex(
                            d => d.name == identity.Id &&
                                 d.version.Satisfies(identity.Version));
                        bool isDirect = idx >= 0;
                        usages.Add(Usage.Create(
                            assetFile,
                            identity,
                            isDirect,
                            isDirect && directDependencies[idx].autoReferenced,
                            possibleRids));
                    }
                });

            foreach (string deletedAssetFile in deletedAssetFiles)
            {
                Log.LogMessage(MessageImportance.Normal, $"Skipped '{deletedAssetFile}', it was deleted after it was found.");
            }

            Log.LogMessage(MessageImportance.Low, "Searching for unused packages...");

            foreach (PackageIdentity restoredWithoutUsagesFound in
                toCheck.Except(usages.Select(u => u.PackageIdentity)))
            {
                usages.Add(Usage.Create(
                    null,
                    restoredWithoutUsagesFound,
                    false,
                    false,
                    possibleRids));
            }

            // Packages that were included in the tarball as prebuilts, but weren't even restored.
            PackageIdentity[] neverRestoredTarballPrebuilts = tarballPrebuilt
                .Except(restored)
                .ToArray();

            Log.LogMessage(MessageImportance.Low, $"Writing data to '{DataFile}'...");

            var data = new UsageData
            {
                CreatedByRid = TargetRid,
                Usages = usages.ToArray(),
                NeverRestoredTarballPrebuilts = neverRestoredTarballPrebuilts,
                ProjectDirectories = ProjectDirectories
                    ?.Select(GetPathRelativeToRoot)
                    .ToArray()
            };

            Directory.CreateDirectory(Path.GetDirectoryName(DataFile));
            File.WriteAllText(DataFile, data.ToXml().ToString());

            PrebuiltPackages = prebuilt
                .Select(p => new Microsoft.Build.Utilities.TaskItem(
                    p.ToString(),
                    new Dictionary<string, string>
                    {
                        { "PackageId", p.Id },
                        { "PackageVersion", p.Version.ToNormalizedString() }
                    }))
                .ToArray();

            Log.LogMessage(MessageImportance.Normal, $"Writing package usage data... done. Took {DateTime.Now - startTime}");

            return !Log.HasLoggedErrors;
        }

        private bool TryReadAssetFile(string relativePath, out byte[] content)
        {
            // With CleanWhileBuilding, repo artifacts dirs are deleted in the background, so a file
            // found by the scan can disappear before it is read. Its contents were already backed up
            // to the artifacts obj dir by BackupProjectAssetsJsonFiles, which is scanned as well.
            try
            {
                content = File.ReadAllBytes(Path.Combine(RootDir, relativePath));
                return true;
            }
            catch (Exception e) when (e is FileNotFoundException || e is DirectoryNotFoundException)
            {
                content = null;
                return false;
            }
        }

        private string GetPathRelativeToRoot(string path)
        {
            if (path.StartsWith(RootDir))
            {
                return path.Substring(RootDir.Length).Replace(Path.DirectorySeparatorChar, '/');
            }

            throw new ArgumentException($"Path '{path}' is not within RootDir '{RootDir}'");
        }

        private static string[] ReadRidsFromRuntimeJson(string path)
        {
            using var jsonDoc = JsonDocument.Parse(File.ReadAllText(path));
            if (jsonDoc.RootElement.TryGetProperty("runtimes", out var runtimes))
            {
                return runtimes.EnumerateObject()
                    .Select(p => p.Name)
                    .ToArray();
            }
            return Array.Empty<string>();
        }
    }
}
