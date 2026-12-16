// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Xml.Linq;

namespace Microsoft.DotNet.Build.Tasks.Installers;

/// <summary>
/// Spreads the components of a harvested WiX source file across several cabinets so that WiX compresses them in
/// parallel, and adds the corresponding Media elements to the file.
/// </summary>
/// <remarks>
/// WiX compresses each cabinet on its own thread, so an installer with a single large cabinet is compressed on one
/// core. WiX also stores files with identical content only once per cabinet, so components whose files have
/// identical content are always assigned to the same cabinet. The groups of identical components are distributed
/// largest first, each to the cabinet with the least content so far. The authoring must not declare other Media
/// elements or a MediaTemplate; components that aren't in the harvested file are placed in the first cabinet.
/// </remarks>
[MSBuildMultiThreadableTask]
public class AssignFilesToCabinets : Task, IMultiThreadableTask
{
    /// <summary>Injected by MSBuild so paths resolve against the project directory in multithreaded builds.</summary>
    public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

    /// <summary>
    /// The WiX source file (typically the output of heat) whose components are assigned to cabinets. It is updated
    /// in place.
    /// </summary>
    [Required]
    public string WixSourceFile { get; set; }

    /// <summary>
    /// The name of the preprocessor variable that the File/@Source attributes are relative to.
    /// </summary>
    [Required]
    public string PreprocessorVariable { get; set; }

    /// <summary>
    /// The directory that <see cref="PreprocessorVariable"/> refers to.
    /// </summary>
    [Required]
    public string SourceDirectory { get; set; }

    /// <summary>
    /// The maximum number of cabinets, unless more are needed to stay within <see cref="MaximumCabinetSizeInMB"/>.
    /// </summary>
    public int MaximumCabinetCount { get; set; } = 8;

    /// <summary>
    /// The minimum average amount of unique (uncompressed) content per cabinet, in megabytes. Small installers use
    /// fewer cabinets because each additional cabinet slightly reduces the compression ratio.
    /// </summary>
    public int MinimumCabinetSizeInMB { get; set; } = 8;

    /// <summary>
    /// The maximum amount of unique (uncompressed) content per cabinet, in megabytes. Cabinets are limited to 2 GB.
    /// Only a single file (or set of identical files) that is larger than this gets a cabinet with more content.
    /// </summary>
    public int MaximumCabinetSizeInMB { get; set; } = 1024;

    /// <summary>
    /// The compression level of the cabinets.
    /// </summary>
    public string CompressionLevel { get; set; } = "high";

    /// <summary>
    /// The number of cabinets (Media elements) that were added. Zero if the file doesn't contain any files.
    /// </summary>
    [Output]
    public int CabinetCount { get; set; }

    public override bool Execute()
    {
        if (MaximumCabinetCount < 1)
        {
            Log.LogError($"{nameof(MaximumCabinetCount)} must be at least 1 but is {MaximumCabinetCount}.");
            return false;
        }

        AbsolutePath wixSourceFile = TaskEnvironment.GetAbsolutePath(WixSourceFile);
        AbsolutePath sourceDirectory = TaskEnvironment.GetAbsolutePath(SourceDirectory);
        string originalContent = File.ReadAllText(wixSourceFile);
        XDocument document = XDocument.Parse(originalContent);
        XNamespace ns = document.Root.GetDefaultNamespace();

        // Remove media added by a previous run, e.g. on an incremental build that didn't harvest again.
        document.Root.Elements(ns + "Fragment").Elements(ns + "Media").Remove();

        string[] variablePrefixes = [$"$(var.{PreprocessorVariable})", $"$({PreprocessorVariable})"];
        var groups = new Dictionary<string, ComponentGroup>(StringComparer.Ordinal);
        foreach (XElement component in document.Descendants(ns + "Component"))
        {
            AbsolutePath[] files = component.Elements(ns + "File")
                .Select(file => ResolveSource((string)file.Attribute("Source") ?? string.Empty, variablePrefixes, sourceDirectory))
                .ToArray();
            if (files.Length == 0)
            {
                continue;
            }

            long size = 0;
            var key = new List<string>(files.Length);
            foreach (AbsolutePath file in files)
            {
                if (!File.Exists(file))
                {
                    Log.LogError($"File '{file}' of component '{(string)component.Attribute("Id")}' does not exist.");
                    continue;
                }

                long length = new FileInfo(file).Length;
                size += length;
                key.Add($"{length}:{ComputeHash(file)}");
            }

            string groupKey = string.Join("|", key);
            if (!groups.TryGetValue(groupKey, out ComponentGroup group))
            {
                groups.Add(groupKey, group = new ComponentGroup(size, files[0]));
            }

            group.Components.Add(component);
        }

        if (Log.HasLoggedErrors)
        {
            return false;
        }

        if (groups.Count == 0)
        {
            CabinetCount = 0;
            return true;
        }

        long uniqueSize = groups.Values.Sum(g => g.Size);
        long minimumCabinetSize = Math.Max(1, (long)MinimumCabinetSizeInMB * 1024 * 1024);
        long maximumCabinetSize = Math.Max(1, (long)MaximumCabinetSizeInMB * 1024 * 1024);
        // Round down so that the cabinets get at least the minimum size on average, but use more cabinets than
        // MaximumCabinetCount if the content doesn't fit into them otherwise. Every cabinet must get at least one
        // file; RunLightLinker treats WiX's empty-cabinet warning as an error.
        int cabinetCount = (int)Math.Clamp(uniqueSize / minimumCabinetSize, 1, MaximumCabinetCount);
        cabinetCount = (int)Math.Min(Math.Max(cabinetCount, (uniqueSize + maximumCabinetSize - 1) / maximumCabinetSize), groups.Count);

        ComponentGroup[] orderedGroups = groups.Values
            .OrderByDescending(g => g.Size)
            .ThenBy(g => g.FirstFile, StringComparer.Ordinal)
            .ToArray();
        int[] assignment = AssignToCabinets(orderedGroups, cabinetCount, out long[] cabinetSizes);
        // The largest-first assignment can exceed the maximum in a cabinet even when the average is below it.
        while (cabinetSizes.Max() > maximumCabinetSize && cabinetCount < orderedGroups.Length)
        {
            assignment = AssignToCabinets(orderedGroups, ++cabinetCount, out cabinetSizes);
        }

        CabinetCount = cabinetCount;
        for (int i = 0; i < orderedGroups.Length; i++)
        {
            foreach (XElement component in orderedGroups[i].Components)
            {
                component.SetAttributeValue("DiskId", (assignment[i] + 1).ToString(CultureInfo.InvariantCulture));
            }
        }

        // The Media elements must be in a fragment that the installer references; the one that contains the
        // components is.
        XElement fragment = document.Descendants(ns + "Component").First().Ancestors(ns + "Fragment").First();
        fragment.AddFirst(Enumerable.Range(1, CabinetCount).Select(id => new XElement(ns + "Media",
            new XAttribute("Id", id),
            new XAttribute("Cabinet", $"cab{id}.cab"),
            new XAttribute("CompressionLevel", CompressionLevel),
            new XAttribute("EmbedCab", "yes"))));

        // Don't touch the file when nothing changed so that incremental builds stay incremental.
        string newContent = document.Declaration is null ? document.ToString() : document.Declaration + Environment.NewLine + document;
        if (!string.Equals(newContent, originalContent, StringComparison.Ordinal))
        {
            File.WriteAllText(wixSourceFile, newContent);
        }

        Log.LogMessage(MessageImportance.Normal,
            $"Assigned {groups.Values.Sum(g => g.Components.Count)} components ({groups.Count} with unique content) " +
            $"to {CabinetCount} cabinets: {string.Join(", ", cabinetSizes.Select(s => $"{s / (1024.0 * 1024.0):F1} MB"))}");

        return true;
    }

    private AbsolutePath ResolveSource(string source, string[] variablePrefixes, AbsolutePath sourceDirectory)
    {
        foreach (string prefix in variablePrefixes)
        {
            if (source.StartsWith(prefix, StringComparison.Ordinal))
            {
                return TaskEnvironment.GetAbsolutePath(Path.Combine(sourceDirectory, source.Substring(prefix.Length).TrimStart('\\', '/')));
            }
        }

        return TaskEnvironment.GetAbsolutePath(Path.Combine(sourceDirectory, source));
    }

    private static int[] AssignToCabinets(ComponentGroup[] orderedGroups, int cabinetCount, out long[] cabinetSizes)
    {
        int[] assignment = new int[orderedGroups.Length];
        cabinetSizes = new long[cabinetCount];
        for (int group = 0; group < orderedGroups.Length; group++)
        {
            int cabinet = 0;
            for (int i = 1; i < cabinetCount; i++)
            {
                if (cabinetSizes[i] < cabinetSizes[cabinet])
                {
                    cabinet = i;
                }
            }

            cabinetSizes[cabinet] += orderedGroups[group].Size;
            assignment[group] = cabinet;
        }

        return assignment;
    }

    private static string ComputeHash(AbsolutePath path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed class ComponentGroup(long size, string firstFile)
    {
        public long Size { get; } = size;
        public string FirstFile { get; } = firstFile;
        public List<XElement> Components { get; } = [];
    }
}
