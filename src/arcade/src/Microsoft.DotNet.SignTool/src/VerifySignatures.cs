// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.Extensions.DependencyInjection;
using NuGet.Common;
using NuGet.Packaging;
using NuGet.Packaging.Signing;
using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.DotNet.Build.Tasks.Installers;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.DotNet.SignTool;

internal class VerifySignatures
{
    internal const int MaxDownloadAttempts = 7;

    private static readonly HttpClient client = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) });
    private static readonly object publicKeysLock = new();
    private static Task publicKeysImport;

    internal static SigningStatus IsSignedDeb(TaskLoggingHelper log, string filePath)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            log.LogMessage(MessageImportance.Low, $"Skipping signature verification of {filePath} for Windows.");
            return SigningStatus.Unknown;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(tempDir);

        // https://microsoft.sharepoint.com/teams/prss/esrp/info/SitePages/Linux%20GPG%20Signing.aspx
        try
        {
            string debianBinary = ExtractDebContainerEntry(filePath, "debian-binary", tempDir);
            string controlTar = ExtractDebContainerEntry(filePath, "control.tar", tempDir);
            string dataTar = ExtractDebContainerEntry(filePath, "data.tar", tempDir);
            RunCommand($"cat {debianBinary} {controlTar} {dataTar} > {tempDir}/combined-contents");

            string gpgOrigin = ExtractDebContainerEntry(filePath, "_gpgorigin", tempDir);
            return GPGVerifySignature(log, filePath, gpgOrigin, $"{tempDir}/combined-contents");
        }
        catch(Exception e)
        {
            log.LogMessage(MessageImportance.Low, $"Failed to verify signature of {filePath} with the following error: {e}");
            return SigningStatus.NotSigned;
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    internal static SigningStatus IsSignedRpm(TaskLoggingHelper log, string filePath)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            log.LogMessage(MessageImportance.Low, $"Skipping signature verification of {filePath} for Windows.");
            return SigningStatus.Unknown;
        }

        string tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(tempDir);

        try
        {
            string signableContent = Path.Combine(tempDir, "signableContent");
            string pgpSignableContent = Path.Combine(tempDir, "pgpSignableContent");

            using var rpmPackageStream = File.Open(filePath, FileMode.Open);
            using (RpmPackage rpmPackage = RpmPackage.Read(rpmPackageStream))
            {
                var pgpEntry = rpmPackage.Signature.Entries.FirstOrDefault(e => e.Tag == RpmSignatureTag.PgpHeaderAndPayload).Value;
                if (pgpEntry == null)
                {
                    return SigningStatus.NotSigned;
                }

                File.WriteAllBytes(pgpSignableContent, [.. (ArraySegment<byte>)pgpEntry]);
            }

            // Get signable content
            using (var signableContentStream = File.Create(signableContent))
            {
                rpmPackageStream.Seek(0, SeekOrigin.Begin);
                RpmPackage.GetSignableContent(rpmPackageStream).CopyTo(signableContentStream);
            }

            return GPGVerifySignature(log, filePath, pgpSignableContent, signableContent);
        }
        catch (Exception e)
        {
            log.LogMessage(MessageImportance.Low, $"Failed to verify signature of {filePath} with the following error: {e}");
            return SigningStatus.NotSigned;
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    internal static SigningStatus IsSignedPowershellFile(string filePath)
    {
        return File.ReadLines(filePath).Any(line => line.IndexOf("# SIG # Begin Signature Block", StringComparison.OrdinalIgnoreCase) >= 0) 
            ? SigningStatus.Signed : SigningStatus.NotSigned;
    }

    internal static SigningStatus IsSignedNupkg(string filePath)
    {
        bool isSigned = false;
        using (BinaryReader binaryReader = new BinaryReader(File.OpenRead(filePath)))
        {
            isSigned = SignedPackageArchiveUtility.IsSigned(binaryReader);
        }
        return isSigned ? SigningStatus.Signed : SigningStatus.NotSigned;
    }

    internal static SigningStatus IsSignedVSIXByFileMarker(string filePath)
    {
        using var archive = new ZipArchive(File.OpenRead(filePath), ZipArchiveMode.Read, leaveOpen: false);
        return archive.GetFiles().Any(f => f.StartsWith("package/services/digital-signature/", StringComparison.OrdinalIgnoreCase)) ? 
            SigningStatus.Signed : SigningStatus.NotSigned;
    }

    internal static SigningStatus IsSignedPkgOrAppBundle(TaskLoggingHelper log, string filePath, string pkgToolPath)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            log.LogMessage(MessageImportance.Low, $"Skipping signature verification of {filePath} for non-OSX.");
            return SigningStatus.Unknown;
        }

        return ZipData.RunPkgProcess(filePath, null, "verify", pkgToolPath) ? SigningStatus.Signed : SigningStatus.NotSigned;
    }

    public static SigningStatus IsSignedPE(string filePath)
    {
        // Open read-only with a shared lock. Verification only reads PE headers, so
        // requesting write access (the FileStream(path, FileMode) default) is unnecessary
        // and causes a sharing violation when another process (e.g. an antimalware scanner)
        // momentarily holds the freshly-built file open.
        using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            return IsSignedPE(stream);
        }
    }

    public static SigningStatus IsSignedPE(Stream assemblyStream)
    {
        using (var peReader = new PEReader(assemblyStream))
        {
            var headers = peReader.PEHeaders;
            var entry = headers.PEHeader.CertificateTableDirectory;

            return entry.Size > 0 ? SigningStatus.Signed : SigningStatus.NotSigned;
        }
    }

    /// <summary>
    /// Checks if a Mach-O file is already signed by Microsoft and wasn't modified afterwards. Everything else still needs
    /// to be signed: SignCheck doesn't accept other signers, and the ad-hoc signatures that linkers add have no signer.
    /// </summary>
    internal static SigningStatus IsSignedMachO(string filePath)
    {
        try
        {
            return IsSignedMachO(File.ReadAllBytes(filePath)) ? SigningStatus.Signed : SigningStatus.NotSigned;
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            // The file has invalid offsets or lengths, or an invalid signature.
            return SigningStatus.Unknown;
        }
    }

    private static bool IsSignedMachO(ReadOnlySpan<byte> file)
    {
        const uint MachO64Magic = 0xFEEDFACF;
        const uint LC_CODE_SIGNATURE = 0x1D;
        const uint CSSLOT_CODEDIRECTORY = 0;
        const uint CSSLOT_ALTERNATE_CODEDIRECTORIES = 0x1000;
        const uint CSSLOT_SIGNATURESLOT = 0x10000;
        const int BlobHeaderSize = 8;

        // The load commands follow the header. One of them points to the code signature.
        ReadOnlySpan<byte> command = file.Slice(BinaryPrimitives.ReadUInt32LittleEndian(file) == MachO64Magic ? 32 : 28);
        uint remainingCommands = BinaryPrimitives.ReadUInt32LittleEndian(file.Slice(16));
        while (remainingCommands > 0 && BinaryPrimitives.ReadUInt32LittleEndian(command) != LC_CODE_SIGNATURE)
        {
            command = command.Slice(BinaryPrimitives.ReadInt32LittleEndian(command.Slice(4)));
            remainingCommands--;
        }

        if (remainingCommands == 0)
        {
            return false;
        }

        // The code signature is big-endian and starts with an index of its blobs: a type and an offset for each.
        ReadOnlySpan<byte> signature = file.Slice(BinaryPrimitives.ReadInt32LittleEndian(command.Slice(8)));
        ReadOnlySpan<byte> codeDirectory = default;
        ReadOnlySpan<byte> cms = default;
        int blobCount = BinaryPrimitives.ReadInt32BigEndian(signature.Slice(8));
        for (int i = 0; i < blobCount; i++)
        {
            ReadOnlySpan<byte> entry = signature.Slice(12 + i * 8);
            ReadOnlySpan<byte> blob = signature.Slice(BinaryPrimitives.ReadInt32BigEndian(entry.Slice(4)));
            blob = blob.Slice(0, BinaryPrimitives.ReadInt32BigEndian(blob.Slice(4)));

            switch (BinaryPrimitives.ReadUInt32BigEndian(entry))
            {
                case CSSLOT_CODEDIRECTORY:
                    codeDirectory = blob;
                    break;
                case CSSLOT_SIGNATURESLOT:
                    cms = blob.Slice(BlobHeaderSize);
                    break;
            }
        }

        if (cms.IsEmpty)
        {
            return false;
        }

        // The CMS signature covers the code directory. Throws if they don't match.
        var signedCms = new SignedCms(new ContentInfo(codeDirectory.ToArray()), detached: true);
        signedCms.Decode(cms.ToArray());
        signedCms.CheckSignature(verifySignatureOnly: true);

        string signer = signedCms.SignerInfos[0].Certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        if (!signer.StartsWith("Developer ID Application: Microsoft Corporation", StringComparison.Ordinal))
        {
            return false;
        }

        // The code directory contains the hashes of all pages in front of the code signature.
        int hashOffset = BinaryPrimitives.ReadInt32BigEndian(codeDirectory.Slice(16));
        int specialSlotCount = BinaryPrimitives.ReadInt32BigEndian(codeDirectory.Slice(24));
        int pageCount = BinaryPrimitives.ReadInt32BigEndian(codeDirectory.Slice(28));
        ReadOnlySpan<byte> code = file.Slice(0, BinaryPrimitives.ReadInt32BigEndian(codeDirectory.Slice(32)));
        ReadOnlySpan<byte> hashInfo = codeDirectory.Slice(36, 4);
        if (hashInfo[0] != SHA256.HashSizeInBytes || hashInfo[1] != 2 ||
            hashOffset < 40 || specialSlotCount < 0 || (uint)specialSlotCount >= CSSLOT_ALTERNATE_CODEDIRECTORIES ||
            specialSlotCount > (hashOffset - 40) / SHA256.HashSizeInBytes)
        {
            return false;
        }

        // Special slots precede the code hashes in reverse order. A nonzero hash without an
        // embedded blob cannot be verified here (for example, bundle resources).
        for (int slot = 1; slot <= specialSlotCount; slot++)
        {
            ReadOnlySpan<byte> expectedHash = codeDirectory.Slice(hashOffset - slot * SHA256.HashSizeInBytes, SHA256.HashSizeInBytes);
            bool found = false;
            for (int i = 0; i < blobCount; i++)
            {
                ReadOnlySpan<byte> entry = signature.Slice(12 + i * 8);
                if (BinaryPrimitives.ReadUInt32BigEndian(entry) != (uint)slot)
                {
                    continue;
                }

                if (found)
                {
                    return false;
                }

                ReadOnlySpan<byte> blob = signature.Slice(BinaryPrimitives.ReadInt32BigEndian(entry.Slice(4)));
                int blobLength = BinaryPrimitives.ReadInt32BigEndian(blob.Slice(4));
                if (blobLength < BlobHeaderSize || !expectedHash.SequenceEqual(SHA256.HashData(blob.Slice(0, blobLength))))
                {
                    return false;
                }

                found = true;
            }

            if (!found && expectedHash.IndexOfAnyExcept((byte)0) >= 0)
            {
                return false;
            }
        }

        for (int i = 0; i < blobCount; i++)
        {
            uint slot = BinaryPrimitives.ReadUInt32BigEndian(signature.Slice(12 + i * 8));
            if (slot > 0 && slot < CSSLOT_ALTERNATE_CODEDIRECTORIES && slot > (uint)specialSlotCount)
            {
                return false;
            }
        }

        int pageSize = 1 << hashInfo[3];
        for (int i = 0; i < pageCount; i++)
        {
            ReadOnlySpan<byte> page = code.Slice(i * pageSize, Math.Min(pageSize, code.Length - i * pageSize));
            ReadOnlySpan<byte> expectedHash = codeDirectory.Slice(hashOffset + i * SHA256.HashSizeInBytes, SHA256.HashSizeInBytes);
            if (!expectedHash.SequenceEqual(SHA256.HashData(page)))
            {
                return false;
            }
        }

        return true;
    }

    internal static SigningStatus IsWixSigned(string fullPath)
    {
        X509Certificate2 certificate;
        try
        {
            // We later suppress SYSLIB0057 because X509CertificateLoader does not handle authenticode inputs
            // so we should verify that the certificate is authenticode before using X509Certificate2.CreateFromSignedFile
            var certContentType = X509Certificate2.GetCertContentType(fullPath);
            if (certContentType != X509ContentType.Authenticode)
            {
                return SigningStatus.NotSigned;
            }

            #pragma warning disable SYSLIB0057 // Suppress obsoletion warning for CreateFromSignedFile
            X509Certificate signer = X509Certificate2.CreateFromSignedFile(fullPath);
            certificate = new X509Certificate2(signer);
            #pragma warning restore SYSLIB0057
        }
        catch (Exception)
        {
            return SigningStatus.NotSigned;
        }
        return certificate.Verify() ? SigningStatus.Signed : SigningStatus.NotSigned;
    }

    private static string RunCommand(string command, bool throwOnError = true)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "bash",
            Arguments = $"-c \"{command}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using (var process = Process.Start(psi))
        {
            string output = process.StandardOutput.ReadToEnd();
            string error = process.StandardError.ReadToEnd();

            process.WaitForExit(10000); // 10 seconds
            if (process.ExitCode != 0 && throwOnError)
            {
                throw new Exception($"Command '{command}' failed with exit code {process.ExitCode}");
            }

            // Some processes write to stderr even if they succeed. 'gpg' is one such example
            return $"{output}{error}";
        }
    }

    /// <summary>
    /// Imports the public keys once per process. Builds verify many packages, so downloading the keys
    /// for each of them makes it likely that a request fails.
    /// </summary>
    private static void ImportPublicKeys(TaskLoggingHelper log)
    {
        lock (publicKeysLock)
        {
            publicKeysImport ??= Task.Run(() => DownloadAndImportPublicKeysAsync(log));
        }

        publicKeysImport.GetAwaiter().GetResult();
    }

    private static async Task DownloadAndImportPublicKeysAsync(TaskLoggingHelper log)
    {
        string[] keyUrls = new string[]
        {
            "https://packages.microsoft.com/keys/microsoft.asc", // SHA-1 Microsoft public key
            "https://packages.microsoft.com/keys/microsoft-2025.asc", // Microsoft public key for new repos not compatible with SHA-1
            "https://packages.microsoft.com/keys/microsoft-rolling.asc", // Non-SHA1 Microsoft public keys for non-Azure Linux distributions
            "https://raw.githubusercontent.com/microsoft/azurelinux/3.0/SPECS/azurelinux-repos/MICROSOFT-RPM-GPG-KEY" // Azure linux public key
        };

        string tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(tempDir);
        try
        {
            foreach (string keyUrl in keyUrls)
            {
                string keyPath = Path.Combine(tempDir, Path.GetFileName(keyUrl));
                File.WriteAllBytes(keyPath, await DownloadWithRetryAsync(client, keyUrl, TimeSpan.FromSeconds(1), log));
                RunCommand($"gpg --import {keyPath}");
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    internal static async Task<byte[]> DownloadWithRetryAsync(HttpClient client, string url, TimeSpan initialDelay, TaskLoggingHelper log)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return await client.GetByteArrayAsync(url);
            }
            catch (Exception e) when (IsDownloadError(e) && attempt < MaxDownloadAttempts)
            {
                TimeSpan delay = initialDelay * Math.Pow(2, attempt - 1);
                log.LogMessage(MessageImportance.High, $"Failed to download {url}, trying again in {delay.TotalSeconds} s: {e.Message}");
                await Task.Delay(delay);
            }
        }
    }

    private static bool IsDownloadError(Exception e) => e is HttpRequestException or TaskCanceledException;

    private static SigningStatus GPGVerifySignature(TaskLoggingHelper log, string filePath, string signatureFile, string contentFile)
    {
        try
        {
            ImportPublicKeys(log);
        }
        catch (Exception e) when (IsDownloadError(e))
        {
            log.LogError($"The signature of {filePath} can't be verified, because the public keys can't be downloaded: {e.Message}");
            return SigningStatus.Unknown;
        }

        // 'gpg --verify' will return a non-zero exit code if the signature is invalid
        // We don't want to throw an exception in that case, so we pass throwOnError: false
        string output = RunCommand($"gpg --verify {signatureFile} {contentFile}", throwOnError: false);
        if (output.Contains("Good signature"))
        {
            return SigningStatus.Signed;
        }
        return SigningStatus.NotSigned;
    }

    private static string ExtractDebContainerEntry(string debianPackage, string entryName, string workingDir)
    {
        var entry = ZipData.ReadDebContainerEntries(debianPackage, entryName).Single();
        string entryPath = Path.Combine(workingDir, entry.RelativePath);
        entry.WriteToFile(entryPath);

        return entryPath;
    }
}
