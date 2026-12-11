// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Microsoft.DotNet.Build.Tasks.VisualStudio;

/// <summary>
/// Adds an SBOM payload to each package listed in Visual Studio setup package manifests (*.json) produced by the SWIX compiler.
/// 
/// The SBOM file specified by <c>SBOMFileLocation</c> metadata of a manifest item is copied next to the manifest
/// to a file named <c>{id}[.{language}][.{productArch}][.{chip}][.{machineArch}]_sbom.json</c>, which is then added
/// as a payload of the corresponding package. Manifest items that do not specify <c>SBOMFileLocation</c> are skipped.
/// </summary>
[MSBuildMultiThreadableTask]
public sealed class AddSbomToSetupManifest : Task, IMultiThreadableTask
{
    /// <summary>Injected by MSBuild so paths resolve against the project directory in multithreaded builds.</summary>
    public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

    internal const string SbomFileLocationMetadataName = "SBOMFileLocation";

    private const string SbomFileNameSuffix = "_sbom.json";
    private const string NeutralValue = "neutral";

    /// <summary>
    /// Package manifest files. <c>SBOMFileLocation</c> metadata specifies the path to the SBOM file to add to the manifest.
    /// </summary>
    [Required]
    public ITaskItem[] Manifests { get; set; }

    /// <summary>
    /// SBOM files copied next to the manifests.
    /// </summary>
    [Output]
    public ITaskItem[] SbomFiles { get; set; }

    public override bool Execute()
    {
        var sbomFiles = new List<ITaskItem>();

        foreach (var manifest in Manifests)
        {
            var sbomFileLocation = manifest.GetMetadata(SbomFileLocationMetadataName);
            if (string.IsNullOrEmpty(sbomFileLocation))
            {
                Log.LogMessage(MessageImportance.Low, $"Manifest '{manifest.ItemSpec}' does not specify {SbomFileLocationMetadataName}.");
                continue;
            }

            AbsolutePath manifestPath = TaskEnvironment.GetAbsolutePath(manifest.ItemSpec);
            if (!File.Exists(manifestPath))
            {
                Log.LogError($"Manifest file not found: '{manifestPath}'.");
                continue;
            }

            AbsolutePath sbomPath = TaskEnvironment.GetAbsolutePath(sbomFileLocation);
            if (!File.Exists(sbomPath))
            {
                Log.LogError($"SBOM file specified for manifest '{manifestPath}' not found: '{sbomPath}'.");
                continue;
            }

            AddSbomToManifest(manifestPath, sbomPath, sbomFiles);
        }

        SbomFiles = sbomFiles.ToArray();
        return !Log.HasLoggedErrors;
    }

    private void AddSbomToManifest(AbsolutePath manifestPath, AbsolutePath sbomPath, List<ITaskItem> sbomFiles)
    {
        JObject json;
        try
        {
            json = JObject.Parse(File.ReadAllText(manifestPath));
        }
        catch (JsonException e)
        {
            Log.LogError($"Unable to read manifest '{manifestPath}': {e.Message}");
            return;
        }

        if (json["packages"] is not JArray packages)
        {
            Log.LogError($"Manifest '{manifestPath}' does not list any packages.");
            return;
        }

        var manifestDirectory = Path.GetDirectoryName(manifestPath);
        var sbomSize = new FileInfo(sbomPath).Length;
        bool manifestChanged = false;

        foreach (var package in packages.OfType<JObject>())
        {
            var sbomFileName = GetSbomFileName(package);
            if (sbomFileName == null)
            {
                Log.LogError($"Package listed in manifest '{manifestPath}' does not specify 'id'.");
                continue;
            }

            AbsolutePath sbomCopyPath = TaskEnvironment.GetAbsolutePath(Path.Combine(manifestDirectory, sbomFileName));
            Log.LogMessage(MessageImportance.Low, $"Copying SBOM '{sbomPath}' to '{sbomCopyPath}'.");
            File.Copy(sbomPath, sbomCopyPath, overwrite: true);
            sbomFiles.Add(new TaskItem(sbomCopyPath));

            if (package["payloads"] is not JArray payloads)
            {
                payloads = new JArray();
                package["payloads"] = payloads;
            }

            var payload = payloads.OfType<JObject>().FirstOrDefault(p => string.Equals((string)p["fileName"], sbomFileName, StringComparison.OrdinalIgnoreCase));
            if (payload == null)
            {
                payloads.Add(new JObject
                {
                    ["fileName"] = sbomFileName,
                    ["size"] = sbomSize,
                });

                manifestChanged = true;
            }
            else if (payload["size"]?.Type != JTokenType.Integer || (long)payload["size"] != sbomSize)
            {
                payload["size"] = sbomSize;
                manifestChanged = true;
            }
        }

        if (manifestChanged)
        {
            File.WriteAllText(manifestPath, json.ToString(Formatting.Indented));
        }
    }

    /// <summary>
    /// Returns the name of the SBOM file for the given package, or null if the package does not specify id.
    /// The name is composed of the values of package properties that identify the package, excluding
    /// "neutral" values and chip that is the same as productArch.
    /// </summary>
    private static string GetSbomFileName(JObject package)
    {
        var id = (string)package["id"];
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }

        var parts = new List<string> { id };

        var productArch = (string)package["productArch"];

        foreach (var key in new[] { "language", "productArch", "chip", "machineArch" })
        {
            var value = (string)package[key];
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (key == "chip"
                ? string.Equals(value, productArch, StringComparison.OrdinalIgnoreCase)
                : string.Equals(value, NeutralValue, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            parts.Add(value);
        }

        return string.Join(".", parts) + SbomFileNameSuffix;
    }
}
