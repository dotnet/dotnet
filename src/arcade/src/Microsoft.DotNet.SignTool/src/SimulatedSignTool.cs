// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Microsoft.DotNet.SignTool;

/// <summary>
/// NOT FOR MERGING. Stands in for the signing service to measure and check the signing of the VMR in public builds: it adds a
/// unique, invalid signature to every file that gets signed and takes about as long as the service.
/// </summary>
internal sealed class SimulatedSignTool : SignTool
{
    private const string Marker = "SIMULATED-SIGNATURE";
    private const string NuGetSignatureEntry = ".signature.simulated";

    internal static bool IsEnabled => Environment.GetEnvironmentVariable("SIGNTOOL_SIMULATION") == "true";

    private static double Speed => double.Parse(Environment.GetEnvironmentVariable("SIGNTOOL_SIMULATION_SPEED") ?? "1", CultureInfo.InvariantCulture);

    internal SimulatedSignTool(SignToolArgs args, TaskLoggingHelper log) : base(args, log)
    {
    }

    public override bool RunMSBuild(IBuildEngine buildEngine, string projectFilePath, string binLogPath, string logPath, string errorLogPath, bool suppressErrors = false)
    {
        (string Path, string Certificates)[] files = XDocument.Load(projectFilePath).Descendants("FilesToSign")
            .Select(file => (Uri.UnescapeDataString((string)file.Attribute("Include")), $"{(string)file.Element("Authenticode")},{(string)file.Element("StrongName")}"))
            .ToArray();

        // The client sends up to 5 requests at a time with up to 75 files each. The durations are those of the signed build 3171916.
        double[] requests = new double[5];
        foreach ((string Path, string)[] batch in files.GroupBy(file => file.Certificates).SelectMany(group => group.Chunk(75)))
        {
            int next = Array.IndexOf(requests, requests.Min());
            requests[next] += 130 + 3 * batch.Count(file => IsNuGetPackage(file.Path)) + batch.Sum(file => new FileInfo(file.Path).Length) / 8_000_000d;
        }

        DateTime start = DateTime.UtcNow;
        Parallel.ForEach(files, file => AddSignature(file.Path));
        TimeSpan duration = TimeSpan.FromSeconds((5 + requests.Max()) / Speed);

        Directory.CreateDirectory(Path.GetDirectoryName(logPath));
        File.WriteAllLines(logPath, files.Select(file => $"{file.Certificates}\t{file.Path}").Prepend($"{start:O}\t{duration.TotalSeconds:0}s\t{files.Length} files"));
        _log.LogMessage(MessageImportance.High, $"SIMULATION: signing {files.Length} files takes {duration.TotalSeconds:0} seconds.");

        TimeSpan remaining = duration - (DateTime.UtcNow - start);
        if (remaining > TimeSpan.Zero)
        {
            Thread.Sleep(remaining);
        }

        return true;
    }

    internal static bool HasSimulatedNuGetSignature(string path)
    {
        using ZipArchive archive = ZipFile.OpenRead(path);
        return archive.GetEntry(NuGetSignatureEntry) != null;
    }

    internal static bool EndsWithSimulatedSignature(string path)
    {
        using FileStream stream = File.OpenRead(path);
        stream.Seek(-Math.Min(stream.Length, 512), SeekOrigin.End);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return reader.ReadToEnd().Contains(Marker);
    }

    private static bool IsNuGetPackage(string path) => path.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase);

    private static void AddSignature(string path)
    {
        string signature = $"{Marker} {Guid.NewGuid()} {Path.GetFileName(path)}";
        string extension = Path.GetExtension(path).ToLowerInvariant();

        if (FileSignInfo.IsPEFile(path))
        {
            AddCertificateTable(path, Encoding.ASCII.GetBytes(signature));
        }
        else if (extension is ".nupkg" or ".vsix" or ".jar" or ".zip")
        {
            string entryName = extension switch
            {
                ".nupkg" => NuGetSignatureEntry,
                ".vsix" => "package/services/digital-signature/simulated",
                _ => "META-INF/SIMULATED.SF"
            };
            using ZipArchive archive = ZipFile.Open(path, ZipArchiveMode.Update);
            archive.GetEntry(entryName)?.Delete();
            using var writer = new StreamWriter(archive.CreateEntry(entryName).Open());
            writer.Write(signature);
        }
        else if (extension is ".ps1" or ".psm1" or ".psd1" or ".ps1xml")
        {
            File.AppendAllText(path, $"\r\n# SIG # Begin signature block\r\n# {signature}\r\n# SIG # End signature block\r\n");
        }
        else if (extension is not (".deb" or ".rpm" or ".pkg" or ".app") && !IsMachO(path))
        {
            // The files above would no longer work.
            File.AppendAllText(path, extension == ".js" ? $"\r\n// {signature}\r\n" : signature);
        }
    }

    private static bool IsMachO(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        return reader.BaseStream.Length > 4 && reader.ReadUInt32() is 0xFEEDFACF or 0xBEBAFECA;
    }

    /// <summary>
    /// Adds an Authenticode certificate table that contains an invalid signature.
    /// </summary>
    private static void AddCertificateTable(string path, byte[] signature)
    {
        using FileStream stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
        using var reader = new BinaryReader(stream);
        using var writer = new BinaryWriter(stream);

        stream.Position = 0x3C;
        long optionalHeader = reader.ReadInt32() + 24;
        stream.Position = optionalHeader;
        bool isPE32Plus = reader.ReadUInt16() == 0x20B;
        long directoryEntry = optionalHeader + (isPE32Plus ? 112 : 96) + 4 * 8;

        long tableOffset = (stream.Length + 7) & ~7;
        int tableSize = (8 + signature.Length + 7) & ~7;
        stream.SetLength(tableOffset + tableSize);
        stream.Position = tableOffset;
        writer.Write(tableSize);
        writer.Write((ushort)0x0200);
        writer.Write((ushort)0x0002);
        writer.Write(signature);

        stream.Position = directoryEntry;
        writer.Write((uint)tableOffset);
        writer.Write(tableSize);
    }

    public override bool LocalStrongNameSign(IBuildEngine buildEngine, int round, IEnumerable<FileSignInfo> files)
        => files.Where(file => file.SignInfo.ShouldLocallyStrongNameSign).All(LocalStrongNameSign);

    public override void RemoveStrongNameSign(string assemblyPath)
    {
    }

    public override SigningStatus VerifySignedPEFile(Stream assemblyStream) => VerifySignatures.IsSignedPE(assemblyStream);
    public override SigningStatus VerifySignedPowerShellFile(string filePath) => VerifySignatures.IsSignedPowershellFile(filePath);
    public override SigningStatus VerifySignedNuGet(string filePath) => VerifySignatures.IsSignedNupkg(filePath);
    public override SigningStatus VerifySignedVSIX(string filePath) => VerifySignatures.IsSignedVSIXByFileMarker(filePath);
    public override SigningStatus VerifyStrongNameSign(string fileFullPath) => SigningStatus.Signed;
    public override SigningStatus VerifySignedDeb(TaskLoggingHelper log, string filePath) => SigningStatus.Signed;
    public override SigningStatus VerifySignedRpm(TaskLoggingHelper log, string filePath) => SigningStatus.Signed;
    public override SigningStatus VerifySignedPkgOrAppBundle(TaskLoggingHelper log, string filePath, string pkgToolPath) => SigningStatus.Signed;
}
