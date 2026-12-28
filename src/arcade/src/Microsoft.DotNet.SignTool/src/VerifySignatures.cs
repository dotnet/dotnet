// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.Extensions.DependencyInjection;
using NuGet.Common;
using NuGet.Packaging;
using NuGet.Packaging.Signing;
using System;
using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.DotNet.Build.Tasks.Installers;
using Task = System.Threading.Tasks.Task;
#if !NET472
using System.Buffers.Binary;
using System.Security.Cryptography.Pkcs;
#endif

namespace Microsoft.DotNet.SignTool;

internal class VerifySignatures
{
#if !NET472
    internal const int MaxDownloadAttempts = 7;

    private static readonly HttpClient client = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) });
    private static readonly object publicKeysLock = new();
    private static Task publicKeysImport;
#endif

    internal static SigningStatus IsSignedDeb(TaskLoggingHelper log, string filePath)
    {
# if NET472
        // Debian unpack tooling is not supported on .NET Framework
        log.LogMessage(MessageImportance.Low, $"Skipping signature verification of {filePath} for .NET Framework");
        return SigningStatus.Unknown;
# else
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
# endif
    }

    internal static SigningStatus IsSignedRpm(TaskLoggingHelper log, string filePath)
    {
# if NET472
        // RPM unpack tooling is not supported on .NET Framework
        log.LogMessage(MessageImportance.Low, $"Skipping signature verification of {filePath} for .NET Framework");
        return SigningStatus.Unknown;
# else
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
# endif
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
#if NETFRAMEWORK
            if (isSigned)
            {
                try
                {
                    // A package will fail integrity checks if, for example, the package is signed and then:
                    // - it is repacked
                    // - it has its symbols stripped
                    // - it is otherwise modified
                    using (Stream stream = SignedPackageArchiveUtility.OpenPackageSignatureFileStream(binaryReader))
                    {
                        using (PackageArchiveReader par = new PackageArchiveReader(filePath))
                        {
                            var signature = par.GetPrimarySignatureAsync(CancellationToken.None).Result;

                            var task = par.ValidateIntegrityAsync(signature.SignatureContent, CancellationToken.None);
                            task.Wait();
                        }
                    }
                }
                catch (Exception)
                {
                    isSigned = false;
                }
            }
#endif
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
        using (var stream = new FileStream(filePath, FileMode.Open))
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
    /// to be signed: SignCheck doesn't accept other signers or a wrong timestamp, and the ad-hoc signatures that linkers
    /// add have no signer.
    /// </summary>
    internal static SigningStatus IsSignedMachO(string filePath)
    {
# if NET472
        // The needed APIs don't exist on .NET Framework, so these files are always signed.
        return SigningStatus.Unknown;
# else
        try
        {
            return IsSignedMachO(File.ReadAllBytes(filePath)) ? SigningStatus.Signed : SigningStatus.NotSigned;
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            // The file has invalid offsets or lengths, or an invalid signature.
            return SigningStatus.Unknown;
        }
# endif
    }

#if !NET472
    private static bool IsSignedMachO(ReadOnlySpan<byte> file)
    {
        const uint MachO64Magic = 0xFEEDFACF;
        const uint LC_CODE_SIGNATURE = 0x1D;
        const uint CSMAGIC_EMBEDDED_SIGNATURE = 0xFADE0CC0;
        const uint CSSLOT_CODEDIRECTORY = 0;
        const uint CSSLOT_INFOSLOT = 1;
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

        // The code signature is big-endian and contains several blobs.
        ReadOnlySpan<byte> signature = file.Slice(
            BinaryPrimitives.ReadInt32LittleEndian(command.Slice(8)),
            BinaryPrimitives.ReadInt32LittleEndian(command.Slice(12)));
        if (BinaryPrimitives.ReadUInt32BigEndian(signature) != CSMAGIC_EMBEDDED_SIGNATURE)
        {
            return false;
        }

        signature = signature.Slice(0, BinaryPrimitives.ReadInt32BigEndian(signature.Slice(4)));
        ReadOnlySpan<byte> codeDirectory = FindMachOSignatureBlob(signature, CSSLOT_CODEDIRECTORY);
        ReadOnlySpan<byte> cms = FindMachOSignatureBlob(signature, CSSLOT_SIGNATURESLOT);
        if (cms.Length == 0 || cms.Length == BlobHeaderSize)
        {
            return false;
        }

        // The CMS signature covers the code directory. Throws if they don't match.
        var signedCms = new SignedCms(new ContentInfo(codeDirectory.ToArray()), detached: true);
        signedCms.Decode(cms.Slice(BlobHeaderSize).ToArray());
        signedCms.CheckSignature(verifySignatureOnly: true);

        string signer = signedCms.SignerInfos[0].Certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
        if (!signer.StartsWith("Developer ID Application: Microsoft Corporation", StringComparison.Ordinal))
        {
            return false;
        }

        if (!HasMatchingTimestamp(signedCms.SignerInfos[0]))
        {
            return false;
        }

        // The code directory contains the hashes of all pages in front of the code signature.
        int hashOffset = BinaryPrimitives.ReadInt32BigEndian(codeDirectory.Slice(16));
        int pageCount = BinaryPrimitives.ReadInt32BigEndian(codeDirectory.Slice(28));
        ReadOnlySpan<byte> code = file.Slice(0, BinaryPrimitives.ReadInt32BigEndian(codeDirectory.Slice(32)));
        int pageSize = 1 << codeDirectory.Slice(39, 1)[0];
        for (int i = 0; i < pageCount; i++)
        {
            ReadOnlySpan<byte> page = code.Slice(i * pageSize, Math.Min(pageSize, code.Length - i * pageSize));
            if (!GetHash(codeDirectory, hashOffset, i).SequenceEqual(SHA256.HashData(page)))
            {
                return false;
            }
        }

        // The hashes of the other blobs, for example the entitlements, are in front of the page hashes in reverse order.
        uint otherBlobCount = BinaryPrimitives.ReadUInt32BigEndian(codeDirectory.Slice(24));
        for (uint slot = 1; slot <= otherBlobCount; slot++)
        {
            ReadOnlySpan<byte> expectedHash = GetHash(codeDirectory, hashOffset, -(int)slot);
            ReadOnlySpan<byte> blob = FindMachOSignatureBlob(signature, slot);

            // An embedded Info.plist has a hash but no blob, because it's part of the code.
            bool isValid = blob.IsEmpty
                ? slot == CSSLOT_INFOSLOT || expectedHash.IndexOfAnyExcept((byte)0) < 0
                : expectedHash.SequenceEqual(SHA256.HashData(blob));
            if (!isValid)
            {
                return false;
            }
        }

        return true;

        static ReadOnlySpan<byte> GetHash(ReadOnlySpan<byte> codeDirectory, int hashOffset, int index)
            => codeDirectory.Slice(hashOffset + index * SHA256.HashSizeInBytes, SHA256.HashSizeInBytes);
    }

    /// <summary>
    /// Checks if the timestamp of a Mach-O signature is at most three minutes apart from the signing time. codesign reports
    /// a larger difference as an error, also when it replaces the signature on a user's machine.
    /// </summary>
    private static bool HasMatchingTimestamp(SignerInfo signer)
    {
        const string TimestampTokenOid = "1.2.840.113549.1.9.16.2.14";

        DateTimeOffset? signingTime = null;
        foreach (CryptographicAttributeObject attribute in signer.SignedAttributes)
        {
            if (attribute.Values[0] is Pkcs9SigningTime value)
            {
                signingTime = value.SigningTime;
            }
        }

        DateTimeOffset? timestamp = null;
        foreach (CryptographicAttributeObject attribute in signer.UnsignedAttributes)
        {
            if (attribute.Oid.Value == TimestampTokenOid &&
                Rfc3161TimestampToken.TryDecode(attribute.Values[0].RawData, out Rfc3161TimestampToken token, out _))
            {
                timestamp = token.TokenInfo.Timestamp;
            }
        }

        return (signingTime - timestamp)?.Duration() <= TimeSpan.FromMinutes(3);
    }

    /// <summary>
    /// Finds a blob in the index of a Mach-O code signature, which contains a slot and an offset for each blob.
    /// </summary>
    private static ReadOnlySpan<byte> FindMachOSignatureBlob(ReadOnlySpan<byte> signature, uint slot)
    {
        int blobCount = BinaryPrimitives.ReadInt32BigEndian(signature.Slice(8));
        for (int i = 0; i < blobCount; i++)
        {
            ReadOnlySpan<byte> entry = signature.Slice(12 + i * 8);
            if (BinaryPrimitives.ReadUInt32BigEndian(entry) == slot)
            {
                ReadOnlySpan<byte> blob = signature.Slice(BinaryPrimitives.ReadInt32BigEndian(entry.Slice(4)));
                return blob.Slice(0, BinaryPrimitives.ReadInt32BigEndian(blob.Slice(4)));
            }
        }

        return default;
    }
#endif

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

# if !NET472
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
            "https://packages.microsoft.com/azurelinux/3.0/prod/base/x86_64/repodata/repomd.xml.key" // Azure linux public key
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
# endif
}
