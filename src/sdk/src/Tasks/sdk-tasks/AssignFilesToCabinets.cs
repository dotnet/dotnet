// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if !NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.Build.Framework;

namespace Microsoft.DotNet.Build.Tasks;

/// <summary>
/// Assigns the components of a WiX source file to cabinets by setting Component/@DiskId, so that WiX can compress
/// the cabinets in parallel without making the installer larger.
/// </summary>
/// <remarks>
/// WiX compresses each cabinet on its own thread and stores files with identical content only once per cabinet.
/// Components whose files have identical content are therefore always assigned to the same cabinet. The groups of
/// identical components are distributed largest first, each to the cabinet with the least content so far.
/// </remarks>
public sealed class AssignFilesToCabinets : Task
{
    private static readonly XNamespace s_wixNamespace = "http://wixtoolset.org/schemas/v4/wxs";

    /// <summary>
    /// The WiX source file (typically the output of heat) whose components are assigned to cabinets. It is updated in place.
    /// </summary>
    [Required]
    public string WixSourceFile { get; set; } = string.Empty;

    /// <summary>
    /// The name of the preprocessor variable that the File/@Source attributes are relative to.
    /// </summary>
    [Required]
    public string PreprocessorVariable { get; set; } = string.Empty;

    /// <summary>
    /// The directory that <see cref="PreprocessorVariable"/> refers to.
    /// </summary>
    [Required]
    public string SourceDirectory { get; set; } = string.Empty;

    /// <summary>
    /// The number of cabinets. The authoring must declare a Media element for each disk id from 1 to this number.
    /// </summary>
    [Required]
    public int CabinetCount { get; set; }

    public override bool Execute()
    {
        if (CabinetCount < 1)
        {
            Log.LogError($"CabinetCount must be at least 1 but is {CabinetCount}.");
            return false;
        }

        XDocument document = XDocument.Load(WixSourceFile);
        string[] variablePrefixes = [$"$(var.{PreprocessorVariable})", $"$({PreprocessorVariable})"];

        var groups = new Dictionary<string, ComponentGroup>(StringComparer.Ordinal);
        foreach (XElement component in document.Descendants(s_wixNamespace + "Component"))
        {
            string[] files = component.Elements(s_wixNamespace + "File")
                .Select(file => ResolveSource((string?)file.Attribute("Source") ?? string.Empty, variablePrefixes))
                .ToArray();
            if (files.Length == 0)
            {
                continue;
            }

            long size = 0;
            var key = new List<string>(files.Length);
            foreach (string file in files)
            {
                if (!File.Exists(file))
                {
                    Log.LogError($"File '{file}' referenced by component '{(string?)component.Attribute("Id")}' does not exist.");
                    continue;
                }

                long length = new FileInfo(file).Length;
                size += length;
                key.Add($"{length}:{FileHasher.ComputeFileHash(file)}");
            }

            string groupKey = string.Join("|", key);
            if (!groups.TryGetValue(groupKey, out ComponentGroup? group))
            {
                groups.Add(groupKey, group = new ComponentGroup(size, files[0]));
            }

            group.Components.Add(component);
        }

        if (Log.HasLoggedErrors)
        {
            return false;
        }

        long[] cabinetSizes = new long[CabinetCount];
        bool changed = false;
        foreach (ComponentGroup group in groups.Values
            .OrderByDescending(g => g.Size)
            .ThenBy(g => g.FirstFile, StringComparer.Ordinal))
        {
            int cabinet = 0;
            for (int i = 1; i < cabinetSizes.Length; i++)
            {
                if (cabinetSizes[i] < cabinetSizes[cabinet])
                {
                    cabinet = i;
                }
            }

            cabinetSizes[cabinet] += group.Size;
            string diskId = (cabinet + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (XElement component in group.Components)
            {
                if ((string?)component.Attribute("DiskId") != diskId)
                {
                    component.SetAttributeValue("DiskId", diskId);
                    changed = true;
                }
            }
        }

        // Don't touch the file when nothing changed (e.g. on an incremental build where harvesting was skipped).
        if (changed)
        {
            document.Save(WixSourceFile);
        }

        Log.LogMessage(MessageImportance.Normal,
            $"Assigned {groups.Values.Sum(g => g.Components.Count)} components ({groups.Count} with unique content) to {CabinetCount} cabinets: " +
            string.Join(", ", cabinetSizes.Select(s => $"{s / (1024.0 * 1024.0):F1} MB")));

        return true;
    }

    private string ResolveSource(string source, string[] variablePrefixes)
    {
        foreach (string prefix in variablePrefixes)
        {
            if (source.StartsWith(prefix, StringComparison.Ordinal))
            {
                return Path.GetFullPath(Path.Combine(SourceDirectory, source.Substring(prefix.Length).TrimStart('\\', '/')));
            }
        }

        return Path.GetFullPath(source);
    }

    private sealed class ComponentGroup(long size, string firstFile)
    {
        public long Size { get; } = size;
        public string FirstFile { get; } = firstFile;
        public List<XElement> Components { get; } = [];
    }
}
#endif
