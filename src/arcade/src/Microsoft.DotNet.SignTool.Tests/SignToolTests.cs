// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using AwesomeAssertions;
using Microsoft.Arcade.Test.Common;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Xunit;
using Xunit.Abstractions;
using Microsoft.DotNet.Build.Tasks.Installers;
using Microsoft.DotNet.StrongName;

namespace Microsoft.DotNet.SignTool.Tests;

public class SignToolTests : IDisposable
{
    private readonly string _tmpDir;
    private readonly ITestOutputHelper _output;

    // Default extension based signing information
    private static readonly Dictionary<string, List<SignInfo>> s_fileExtensionSignInfo = new Dictionary<string, List<SignInfo>>()
    {
        {".jar",  new List<SignInfo>{ new SignInfo("JARCertificate") } },
        {".ps1",  new List<SignInfo>{ new SignInfo("PSCertificate") } },
        {".psd1",  new List<SignInfo>{ new SignInfo("PSDCertificate") } },
        {".psm1",  new List<SignInfo>{ new SignInfo("PSMCertificate") } },
        {".psc1",   new List<SignInfo>{ new SignInfo("PSCCertificate") } },
        {".dylib", new List<SignInfo>{ new SignInfo("DylibCertificate") } },
        {".deb", new List<SignInfo>{ new SignInfo("LinuxSign") } },
        {".rpm", new List<SignInfo>{ new SignInfo("LinuxSign") } },
        {".dll",  new List<SignInfo>{ new SignInfo("Microsoft400") } }, // lgtm [cs/common-default-passwords] Safe, these are certificate names
        {".exe",  new List<SignInfo>{ new SignInfo("Microsoft400") } }, // lgtm [cs/common-default-passwords] Safe, these are certificate names
        {".msi",  new List<SignInfo>{ new SignInfo("Microsoft400") } }, // lgtm [cs/common-default-passwords] Safe, these are certificate names
        {".vsix",  new List<SignInfo>{ new SignInfo("VsixSHA2") } },
        {".zip",  new List<SignInfo>{ SignInfo.Ignore } },
        {".tgz",  new List<SignInfo>{ SignInfo.Ignore } },
        {".pkg",  new List<SignInfo>{ new SignInfo("MacDeveloperHarden") } }, // lgtm [cs/common-default-passwords] Safe, these are certificate names
        {".app",  new List<SignInfo>{ new SignInfo("MacDeveloperHarden") } }, // lgtm [cs/common-default-passwords] Safe, these are certificate names
        {".py",  new List<SignInfo>{ new SignInfo("Microsoft400") } }, // lgtm [cs/common-default-passwords] Safe, these are certificate names
        {".nupkg",  new List<SignInfo>{ new SignInfo("NuGet") } },
        {".symbols.nupkg",  new List<SignInfo>{ SignInfo.Ignore } },
    };

    private static readonly Dictionary<string, List<SignInfo>> s_fileExtensionSignInfoWithCollisionId = 
        new Dictionary<string, List<SignInfo>>()
    {
        {".jar", new List<SignInfo>{ new SignInfo("JARCertificate", collisionPriorityId: "123") } },
        { ".ps1", new List<SignInfo>{ new SignInfo("PSCertificate", collisionPriorityId: "123") } },
        { ".psd1", new List<SignInfo>{ new SignInfo("PSDCertificate", collisionPriorityId: "123") } },
        { ".psm1", new List<SignInfo>{ new SignInfo("PSMCertificate", collisionPriorityId: "123") } },
        { ".psc1", new List<SignInfo>{ new SignInfo("PSCCertificate", collisionPriorityId: "123") } },
        { ".dylib", new List<SignInfo>{ new SignInfo("DylibCertificate", collisionPriorityId: "123") } },
        { ".deb", new List<SignInfo>{ new SignInfo("LinuxSign", collisionPriorityId: "123") } },
        { ".dll", new List<SignInfo>
            { 
                new SignInfo("Microsoft400", collisionPriorityId: "123"), // lgtm [cs/common-default-passwords] Safe, these are certificate names
                new SignInfo("FakeOne", collisionPriorityId: "456")
            } 
         },
        { ".exe", new List<SignInfo>{ new SignInfo("Microsoft400", collisionPriorityId:  "123") } }, // lgtm [cs/common-default-passwords] Safe, these are certificate names
        { ".msi", new List<SignInfo>{ new SignInfo("Microsoft400", collisionPriorityId:  "123") } }, // lgtm [cs/common-default-passwords] Safe, these are certificate names
        { ".vsix", new List<SignInfo>{ new SignInfo("VsixSHA2", collisionPriorityId: "123") } },
        { ".zip", new List<SignInfo>{ SignInfo.Ignore } },
        { ".tgz", new List<SignInfo>{ SignInfo.Ignore } },
        { ".pkg", new List<SignInfo>{ new SignInfo("Microsoft400", collisionPriorityId:  "123") } },
        { ".app",  new List<SignInfo>{ new SignInfo("Microsoft400", collisionPriorityId:  "123") } },
        { ".nupkg", new List<SignInfo>{ new SignInfo("NuGet", collisionPriorityId: "123") } },
        { ".symbols.nupkg",  new List<SignInfo>{ SignInfo.Ignore } },
    };

    // Default extension based signing information post build
    private static readonly ITaskItem[] s_fileExtensionSignInfoPostBuild = new ITaskItem[]
    {
        new TaskItem(".jar", new Dictionary<string, string> {
            { "CertificateName", "JARCertificate" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".ps1", new Dictionary<string, string> {
            { "CertificateName", "PSCertificate" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".psd1", new Dictionary<string, string> {
            { "CertificateName", "PSDCertificate" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".psm1", new Dictionary<string, string> {
            { "CertificateName", "PSMCertificate" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".psc1", new Dictionary<string, string> {
            { "CertificateName", "PSCCertificate" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".dylib", new Dictionary<string, string> {
            { "CertificateName", "DylibCertificate" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".deb", new Dictionary<string, string> {
            { "CertificateName", "LinuxSign" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".dll", new Dictionary<string, string> {
            { "CertificateName", "Microsoft400" }, // lgtm [cs/common-default-passwords] Safe, these are certificate names
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".exe", new Dictionary<string, string> {
            { "CertificateName", "Microsoft400" }, // lgtm [cs/common-default-passwords] Safe, these are certificate names
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".zip", new Dictionary<string, string> {
            { "CertificateName", "None" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".tgz", new Dictionary<string, string> {
            { "CertificateName", "None" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".pkg", new Dictionary<string, string> {
            { "CertificateName", "Microsoft400" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".app", new Dictionary<string, string> {
            { "CertificateName", "Microsoft400" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".nupkg", new Dictionary<string, string> {
            { "CertificateName", "NuGet" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".vsix", new Dictionary<string, string> {
            { "CertificateName", "VsixSHA2" },
            { SignToolConstants.CollisionPriorityId, "123" }
        }),
        new TaskItem(".jar", new Dictionary<string, string> {
            { "CertificateName", "JARCertificate" },
            { SignToolConstants.CollisionPriorityId, "234" }
        }),
        new TaskItem(".ps1", new Dictionary<string, string> {
            { "CertificateName", "PSCertificate" },
            { SignToolConstants.CollisionPriorityId, "234" }
        }),
        new TaskItem(".psd1", new Dictionary<string, string> {
            { "CertificateName", "PSDCertificate" },
            { SignToolConstants.CollisionPriorityId, "234" }
        }),
        new TaskItem(".dll", new Dictionary<string, string> {
            { "CertificateName", "Microsoft400" }, // lgtm [cs/common-default-passwords] Safe, these are certificate names
            { SignToolConstants.CollisionPriorityId, "234" }
        }),
        new TaskItem(".nupkg", new Dictionary<string, string> {
            { "CertificateName", "NuGet" },
            { SignToolConstants.CollisionPriorityId, "234" }
        }),
        new TaskItem(".vsix", new Dictionary<string, string> {
            { "CertificateName", "VsixSHA2" },
            { SignToolConstants.CollisionPriorityId, "234" }
        })
    };

    /// <summary>
    /// List of known signable extensions. Copied, removing duplicates, from here:
    /// https://microsoft.sharepoint.com/teams/codesigninfo/Wiki/Signable%20Files.aspx
    /// </summary>
    public static readonly string[] SignableExtensions =
    {
        ".exe",
        ".dll",
        ".rll",
        ".olb",
        ".ocx",

        ".cab",

        ".cat",

        ".vbs",
        ".js",
        ".wfs",

        ".msi",
        ".mui",
        ".msp",
        ".msu",
        ".psf",
        ".mpb",
        ".mp",
        ".msm",

        ".doc",
        ".xls",
        ".ppt",
        ".xla",
        ".vdx",
        ".xsn",
        ".mpp",

        ".xlam",
        ".xlsb",
        ".xlsm",
        ".xltm",
        ".potm",
        ".ppsm",
        ".pptm",
        ".docm",
        ".dotm",

        ".ttf",
        ".otf",

        ".ps1",
        ".ps1xml",
        ".psm1",
        ".psd1",
        ".psc1",
        ".cdxml",
        ".wsf",
        ".mof",

        ".sft",
        ".dsft",

        ".vsi",

        ".xap",

        ".efi",

        ".vsix",

        ".jar",

        ".winmd",

        ".appx",
        ".appxbundle",

        ".esd",

        ".py",
        ".pyd",
        ".deb",
    };

    public static IEnumerable<object[]> GetSignableExtensions()
    {
        foreach (var extension in SignableExtensions)
        {
            yield return new object[] { extension };
        }
    }

    public static bool PlatformSupportsStrongNameAlgorithm { get; } = StrongNameSupportHelper.GetPlatformSupportsRSASHA1();

    public SignToolTests(ITestOutputHelper output)
    {
        // Keep executable signing fixtures in the build output rather than staging them in the system temp directory.
        _tmpDir = Path.Combine(AppContext.BaseDirectory, "test-artifacts", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmpDir);
        _output = output;
    }

    private string GetWix3ToolPath()
    {
        return Path.Combine(Path.GetDirectoryName(typeof(SignToolTests).Assembly.Location), "tools", "wix3");
    }

    private string GetWixToolPath()
    {
        return Path.Combine(Path.GetDirectoryName(typeof(SignToolTests).Assembly.Location), "tools", "wix", "net472", "x64");
    }

    private static string s_snPath = Path.Combine(Path.GetDirectoryName(typeof(SignToolTests).Assembly.Location), "tools", "sn", "sn.exe");
    private static string s_pkgToolPath = Path.Combine(Path.GetDirectoryName(typeof(SignToolTests).Assembly.Location), "tools", "pkg", "Microsoft.Dotnet.MacOsPkg.Cli.dll");
    private static readonly Lazy<bool> s_isGpgAvailable = new(() =>
    {
        try
        {
            return Process.Run("gpg", ["--version"]).ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false;
        }
    });

    private string GetResourcePath(string name, string relativePath = null)
    {
        var srcPath = Path.Combine(Path.GetDirectoryName(typeof(SignToolTests).Assembly.Location), "Resources", name);

        var dstDir = _tmpDir;

        if (relativePath != null)
        {
            dstDir = Path.Combine(dstDir, relativePath);
            Directory.CreateDirectory(dstDir);
        }

        var dstPath = Path.Combine(dstDir, name);

        if (!File.Exists(dstPath))
        {
            File.Copy(srcPath, dstPath);
        }

        return dstPath;
    }

    private string CreateTestResource(string name)
    {
        var dstPath = Path.Combine(_tmpDir, name);

        File.WriteAllText(dstPath, "This is a test file content");

        return dstPath;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tmpDir, recursive: true);
        }
        catch
        {
        }
    }

    private void ValidateGeneratedProject(
        List<ItemToSign> itemsToSign,
        Dictionary<string, List<SignInfo>> strongNameSignInfo,
        Dictionary<ExplicitSignInfoKey, FileSignInfoEntry> fileSignInfo,
        Dictionary<string, List<SignInfo>> extensionsSignInfo,
        string[] expectedXmlElementsPerSigningRound,
        Dictionary<string, List<AdditionalCertificateInformation>> additionalCertificateInfo = null,
        string wix3ToolsPath = null,
        string wixToolsPath = null,
        FakeBuildEngine buildEngine = null)
    {
        buildEngine ??= new FakeBuildEngine();

        var task = new SignToolTask { BuildEngine = buildEngine };

        // The path to DotNet will always be null in these tests, this will force
        // the signing logic to call our FakeBuildEngine.BuildProjectFile with a path
        // to the XML that store the content of the would be Microbuild sign request.
        var signToolArgs = new SignToolArgs(_tmpDir, microBuildCorePath: "MicroBuildCorePath", testSign: true, dotnetPath: null, msbuildVerbosity: "quiet", _tmpDir, enclosingDir: "", "", wix3ToolsPath: wix3ToolsPath, wixToolsPath: wixToolsPath, pkgToolPath: s_pkgToolPath, dotnetTimeout: -1);

        var signTool = new FakeSignTool(signToolArgs, task.Log);
        // Passing null for the 3rd party check skip as this doesn't affect the generated project.
        var configuration = new Configuration(signToolArgs.TempDir, itemsToSign, strongNameSignInfo, fileSignInfo, extensionsSignInfo, additionalCertificateInfo, null, pkgToolPath: s_pkgToolPath, snPath: s_snPath, task.Log);
        var signingInput = configuration.GenerateListOfFiles();
        var util = new BatchSignUtil(
            task.BuildEngine,
            task.Log,
            signTool,
            signingInput,
            new string[] { },
            configuration._hashToCollisionIdMap);

        var beforeSigningEngineFilesList = Directory.GetFiles(signToolArgs.TempDir, "*-engine.exe", SearchOption.AllDirectories);
        util.Go(doStrongNameCheck: true);
        var afterSigningEngineFilesList = Directory.GetFiles(signToolArgs.TempDir, "*-engine.exe", SearchOption.AllDirectories);

        // validate no intermediate msi engine files have populated the drop (they fail signing validation).
        beforeSigningEngineFilesList.SequenceEqual(afterSigningEngineFilesList).Should().BeTrue();

        // The list of files that would be signed was captured inside the FakeBuildEngine,
        // here we check if that matches what we expected
        var actualXmlElementsPerSigningRound = buildEngine.FilesToSign.OrderBy(entry => entry.Round).Select(entry => string.Join(Environment.NewLine, entry.Files));
        actualXmlElementsPerSigningRound.Count().Should().Be(expectedXmlElementsPerSigningRound.Length);
        int i = 0;
        foreach (var actual in actualXmlElementsPerSigningRound)
        {
            var actualXml = AssertEx.NormalizeWhitespace(actual);
            var expectedXml = AssertEx.NormalizeWhitespace(expectedXmlElementsPerSigningRound[i]);
            actualXml.Should().Be(expectedXml);
            i++;
        }

        task.Log.HasLoggedErrors.Should().BeFalse();
    }

    private void ValidateFileSignInfos(
        List<ItemToSign> itemsToSign,
        Dictionary<string, List<SignInfo>> strongNameSignInfo,
        Dictionary<ExplicitSignInfoKey, FileSignInfoEntry> fileSignInfo,
        Dictionary<string, List<SignInfo>> extensionsSignInfo,
        string[] expected,
        string[] expectedCopyFiles = null,
        Dictionary<string, List<AdditionalCertificateInformation>> additionalCertificateInfo = null,
        HashSet<string> skip3rdPartyCheckFiles = null,
        string[] expectedErrors = null,
        string[] expectedWarnings = null)
    {
        var engine = new FakeBuildEngine();
        var task = new SignToolTask { BuildEngine = engine };
        var signingInput = new Configuration(_tmpDir, itemsToSign, strongNameSignInfo, fileSignInfo, extensionsSignInfo, additionalCertificateInfo,
            skip3rdPartyCheckFiles, pkgToolPath: s_pkgToolPath, snPath: s_snPath, task.Log).GenerateListOfFiles();

        signingInput.FilesToSign.Select(f => f.ToString()).Should().BeEquivalentTo(expected);
        signingInput.FilesToCopy.Select(f => $"{f.Key} -> {f.Value}").Should().BeEquivalentTo(expectedCopyFiles ?? Array.Empty<string>());
        engine.LogErrorEvents.Select(w => w.Message).Should().BeEquivalentTo(expectedErrors ?? Array.Empty<string>());
        engine.LogWarningEvents.Select(w => $"{w.Code}: {w.Message}").Should().BeEquivalentTo(expectedWarnings ?? Array.Empty<string>());
    }

    private void ValidateProducedDebContent(
        string debianPackage,
        (string, string)[] expectedFilesOriginalHashes,
        string[] signableFiles,
        string expectedControlFileContent,
        (string path, string target)[] expectedSymlinks = null)
    {
        string tempDir = Path.Combine(_tmpDir, "verification");
        Directory.CreateDirectory(tempDir);

        string controlArchive = ExtractArchiveFromDebPackage(debianPackage, "control.tar", tempDir);
        string dataArchive = ExtractArchiveFromDebPackage(debianPackage, "data.tar", tempDir);

        string controlLayout = Path.Combine(tempDir, "control");
        string dataLayout = Path.Combine(tempDir, "data");

        Directory.CreateDirectory(controlLayout);
        Directory.CreateDirectory(dataLayout);

        var fakeBuildEngine = new FakeBuildEngine(_output);
        var fakeLog = new TaskLoggingHelper(fakeBuildEngine, "TestLog");

        ZipData.ExtractTarballContents(fakeLog, dataArchive, dataLayout, skipSymlinks: false);
        ZipData.ExtractTarballContents(fakeLog, controlArchive, controlLayout);

        string md5sumsContents = File.ReadAllText(Path.Combine(controlLayout, "md5sums"));

        // Checks:
        // Expected files are present
        // Signed files have hashes different than original
        // md5sums file contains the correct hashes of all files
        // md5sums file does not contain the original hashes of signable files
        foreach ((string targetSystemFilePath, string originalHash) in expectedFilesOriginalHashes)
        {
            string layoutFilePath = Path.Combine(dataLayout, targetSystemFilePath);
            File.Exists(layoutFilePath).Should().BeTrue();

            using MD5 md5 = MD5.Create();
            using FileStream fileStream = File.OpenRead(layoutFilePath);
            string newHash = Convert.ToHexStringLower(md5.ComputeHash(fileStream));

            if (signableFiles.Contains(targetSystemFilePath))
            {
                newHash.Should().NotBe(originalHash);
                md5sumsContents.Should().Contain($"{newHash}  {targetSystemFilePath}");
                md5sumsContents.Should().NotContain($"{originalHash}  {targetSystemFilePath}");
            }
            else
            {
                newHash.Should().Be(originalHash);
                md5sumsContents.Should().Contain($"{originalHash}  {targetSystemFilePath}");
            }
        }

        // Checks: Symbolic links are preserved and point to the correct targets
        if (expectedSymlinks != null)
        {
            foreach ((string symlinkPath, string expectedTarget) in expectedSymlinks)
            {
                string layoutPath = Path.Combine(dataLayout, symlinkPath);
                var fileInfo = new FileInfo(layoutPath);
                fileInfo.Exists.Should().BeTrue($"symlink '{symlinkPath}' should exist");
                fileInfo.LinkTarget.Should().Be(expectedTarget, $"symlink '{symlinkPath}' should point to '{expectedTarget}'");

                // Verify the symlink resolves to a valid file with the same content as its target
                string resolvedTarget = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(layoutPath)!, expectedTarget));
                File.ReadAllBytes(layoutPath).Should().BeEquivalentTo(File.ReadAllBytes(resolvedTarget),
                    $"symlink '{symlinkPath}' should resolve to the signed file");
            }
        }

        // Check: control file contents matches the expected contents
        string controlFileContents = File.ReadAllText(Path.Combine(controlLayout, "control"));
        controlFileContents.Should().Be(expectedControlFileContent);
    }

    private string ExtractArchiveFromDebPackage(string debianPackage, string archiveName, string destinationFolder)
    {
        var entry = ZipData.ReadDebContainerEntries(debianPackage, archiveName).Single();
        string archive = Path.Combine(destinationFolder, entry.RelativePath);
        entry.WriteToFile(archive);
        return archive;
    }

    private void ValidateProducedRpmContent(
        string rpmPackage,
        (string, string)[] expectedFilesOriginalHashes,
        string[] signableFiles,
        string originalUncompressedPayloadChecksum,
        (string path, string target)[] expectedSymlinks = null)
    {
        string tempDir = Path.Combine(_tmpDir, "verification");
        Directory.CreateDirectory(tempDir);

        string layout = Path.Combine(tempDir, "layout");
        Directory.CreateDirectory(layout);

        var fakeBuildEngine = new FakeBuildEngine(_output);
        var fakeLog = new TaskLoggingHelper(fakeBuildEngine, "TestLog");
        ZipData.ExtractRpmPayloadContents(fakeLog, rpmPackage, layout);

        // Checks:
        // Expected files are present
        // Signed files have hashes different than original
        foreach ((string targetSystemFilePath, string originalHash) in expectedFilesOriginalHashes)
        {
            string layoutFilePath = Path.Combine(layout, targetSystemFilePath);
            File.Exists(layoutFilePath).Should().BeTrue();

            using MD5 md5 = MD5.Create(); // lgtm [cs/weak-crypto] Azure Storage specifies use of MD5
            using FileStream fileStream = File.OpenRead(layoutFilePath);
            string newHash = Convert.ToHexString(md5.ComputeHash(fileStream));

            if (signableFiles.Contains(targetSystemFilePath))
            {
                newHash.Should().NotBe(originalHash);
            }
            else
            {
                newHash.Should().Be(originalHash);
            }
        }

        // Checks: Symbolic links are preserved and point to the correct targets
        if (expectedSymlinks != null)
        {
            foreach ((string symlinkPath, string expectedTarget) in expectedSymlinks)
            {
                string layoutPath = Path.Combine(layout, symlinkPath);
                var fileInfo = new FileInfo(layoutPath);
                fileInfo.Exists.Should().BeTrue($"symlink '{symlinkPath}' should exist");
                fileInfo.LinkTarget.Should().Be(expectedTarget, $"symlink '{symlinkPath}' should point to '{expectedTarget}'");

                // Verify the symlink resolves to a valid file with the same content as its target
                string resolvedTarget = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(layoutPath)!, expectedTarget));
                File.ReadAllBytes(layoutPath).Should().BeEquivalentTo(File.ReadAllBytes(resolvedTarget),
                    $"symlink '{symlinkPath}' should resolve to the signed file");
            }
        }

        // Checks:
        // Header payload digest matches the hash of the payload
        // Header payload digest is different than the hash of the original payload
        IReadOnlyList<RpmHeader<RpmHeaderTag>.Entry> headerEntries = ZipData.GetRpmHeaderEntries(rpmPackage);
        string uncompressedPayloadDigest = ((string[])headerEntries.FirstOrDefault(e => e.Tag == RpmHeaderTag.UncompressedPayloadDigest).Value)[0].ToString();
        uncompressedPayloadDigest.Should().NotBe(originalUncompressedPayloadChecksum);

        using var stream = File.Open(rpmPackage, FileMode.Open);
        using RpmPackage package = RpmPackage.Read(stream);
        package.ArchiveStream.Seek(0, SeekOrigin.Begin);
        using (SHA256 sha256 = SHA256.Create())
        {
            byte[] hash = sha256.ComputeHash(package.ArchiveStream);
            string checksum = Convert.ToHexString(hash).ToLower();
            checksum.Should().Be(uncompressedPayloadDigest);
        }
    }

    private void ValidateProducedTarGZipContent(
        string tarGZipPath,
        (string path, string target)[] expectedSymlinks)
    {
        string tempDir = Path.Combine(_tmpDir, "verification");
        Directory.CreateDirectory(tempDir);

        string layout = Path.Combine(tempDir, "tgz");
        Directory.CreateDirectory(layout);

        var fakeBuildEngine = new FakeBuildEngine(_output);
        var fakeLog = new TaskLoggingHelper(fakeBuildEngine, "TestLog");
        ZipData.ExtractTarballContents(fakeLog, tarGZipPath, layout, skipSymlinks: false);

        foreach ((string symlinkPath, string expectedTarget) in expectedSymlinks)
        {
            string layoutPath = Path.Combine(layout, symlinkPath);
            var fileInfo = new FileInfo(layoutPath);
            fileInfo.Exists.Should().BeTrue($"symlink '{symlinkPath}' should exist");
            fileInfo.LinkTarget.Should().Be(expectedTarget, $"symlink '{symlinkPath}' should point to '{expectedTarget}'");

            // Verify the symlink resolves to a valid file with the same content as its target
            string resolvedTarget = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(layoutPath)!, expectedTarget));
            File.ReadAllBytes(layoutPath).Should().BeEquivalentTo(File.ReadAllBytes(resolvedTarget),
                $"symlink '{symlinkPath}' should resolve to the signed file");
        }
    }

    private static void ValidateProducedTarGZipHardlinks(
        string tarGZipPath,
        string signedFilePath,
        (string path, string linkName)[] expectedHardlinks)
    {
        var entries = new Dictionary<string, (TarEntryType EntryType, string LinkName, byte[] Content)>();
        using (FileStream stream = File.OpenRead(tarGZipPath))
        using (GZipStream decompressor = new(stream, CompressionMode.Decompress))
        using (TarReader reader = new(decompressor))
        {
            while (reader.GetNextEntry() is TarEntry entry)
            {
                using var content = new MemoryStream();
                entry.DataStream?.CopyTo(content);
                entries[entry.Name] = (entry.EntryType, entry.LinkName, content.ToArray());
            }
        }

        byte[] signedContent = File.ReadAllBytes(signedFilePath);
        foreach ((string path, string linkName) in expectedHardlinks)
        {
            entries.Should().ContainKey(path);
            entries[path].EntryType.Should().Be(TarEntryType.HardLink, $"'{path}' should be preserved as a hardlink");
            entries[path].LinkName.Should().Be(linkName);

            entries.Should().ContainKey(linkName);
            entries[linkName].Content.Should().Equal(signedContent, $"hardlink '{path}' should resolve to the signed file");
        }
    }

    [Fact]
    public void EmptySigningList()
    {
        var itemsToSign = new List<ItemToSign>();

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();

        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        var task = new SignToolTask { BuildEngine = new FakeBuildEngine() };
        var signingInput = new Configuration(_tmpDir, itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, null, null, pkgToolPath: s_pkgToolPath, snPath: s_snPath, task.Log).GenerateListOfFiles();

        signingInput.FilesToSign.Should().BeEmpty();
        signingInput.ZipDataMap.Should().BeEmpty();
        task.Log.HasLoggedErrors.Should().BeFalse();
    }

    [Fact]
    public void EmptySigningListForTask()
    {
        var task = new SignToolTask
        {
            BuildEngine = new FakeBuildEngine(),
            ItemsToSign = Array.Empty<ITaskItem>(),
            StrongNameSignInfo = Array.Empty<ITaskItem>(),
            LogDir = "LogDir",
            TempDir = "TempDir",
            DryRun = false,
            TestSign = true,
            DotNetPath = CreateTestResource("dotnet.fake"),
            SNBinaryPath = CreateTestResource("fake.sn.exe"),
            PkgToolPath = s_pkgToolPath,
        };

        task.Execute().Should().BeTrue();
    }

    [Fact]
    public void SignWhenSnExeIsNotRequired()
    {
        var task = new SignToolTask
        {
            BuildEngine = new FakeBuildEngine(_output),
            ItemsToSign = Array.Empty<ITaskItem>(),
            StrongNameSignInfo = Array.Empty<ITaskItem>(),
            LogDir = "LogDir",
            TempDir = "TempDir",
            DryRun = false,
            TestSign = true,
            DotNetPath = CreateTestResource("dotnet.fake"),
            DoStrongNameCheck = false,
            SNBinaryPath = null,
            PkgToolPath = s_pkgToolPath,
        };

        task.Execute().Should().BeTrue();
    }

    [Fact]
    public void OnlyContainer()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("ContainerOne.1.0.0.nupkg"), "")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo> {new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.1.0.0.nupkg' Certificate='NuGet'",
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "2", "lib/native/NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
        }*/);
    }

    [Fact]
    public void SkipSigning()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("ContainerOne.1.0.0.nupkg"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo> {new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>
        {
            { new ExplicitSignInfoKey("NativeLibrary.dll"), new FileSignInfoEntry("None") },
            { new ExplicitSignInfoKey("ProjectOne.dll", publicKeyToken: "581d91ccdfc4ea9c", targetFramework: ".NETCoreApp,Version=v2.1"), new FileSignInfoEntry("None") }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.1.0.0.nupkg' Certificate='NuGet'"
        });
    }

    [Fact]
    public void SkipStrongNamingForAlreadyStrongNamedBinary()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("SignedLibrary.dll")),
            new ItemToSign(GetResourcePath("StrongNamedWithEcmaKey.dll"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "31bf3856ad364e35", new List<SignInfo> {new SignInfo(certificate: "FooCert", strongName: "Blah.snk") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, Array.Empty<string>());
    }

    [Fact]
    public void DoNotSkipStrongNamingForDelaySignedBinary()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("DelaySigned.dll"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "b03f5f7f11d50a3a", new List<SignInfo> {new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[] 
        {
            "File 'DelaySigned.dll' TargetFramework='.NETCoreApp,Version=v9.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'"
        });
    }

    [Fact]
    public void SkipStrongNamingForCrossGennedBinary()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("Crossgenned.exe"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "b03f5f7f11d50a3a", new List<SignInfo> {new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'Crossgenned.exe' Certificate='Microsoft400'"
        });
    }

    [ConditionalFact(nameof(PlatformSupportsStrongNameAlgorithm))]
    public void SkipStrongNamingBinaryButDontSkipAuthenticode()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("OpenSigned.dll"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "cc7b13ffcd2ddd51", new List<SignInfo> {new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'OpenSigned.dll' TargetFramework='.NETCoreApp,Version=v9.0' Certificate='3PartySHA2'"
        });
    }

    [Fact]
    public void OnlyAuthenticodeSignByPKT()
    {
        var fileToTest = "ProjectOne.dll";
        var pktToTest = "581d91ccdfc4ea9c";
        var certificateToTest = "3PartySHA2";

        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath(fileToTest), "123")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { pktToTest, new List<SignInfo> { new SignInfo(certificateToTest, collisionPriorityId: "123") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, new Dictionary<string, List<SignInfo>>(), new[]
        {
            $"File '{fileToTest}' TargetFramework='.NETStandard,Version=v2.0' Certificate='{certificateToTest}'",
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, new Dictionary<string, List<SignInfo>>(), new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, fileToTest))}"">
  <Authenticode>{certificateToTest}</Authenticode>
</FilesToSign>
"
        });
    }

    [Fact]
    public void OnlyContainerAndOverridingByPKT()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath(GetResourcePath("ContainerOne.1.0.0.nupkg")))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo> { new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("ProjectOne.dll", "581d91ccdfc4ea9c"), new FileSignInfoEntry("OverriddenCertificate") }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='OverriddenCertificate' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='OverriddenCertificate' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='OverriddenCertificate' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='OverriddenCertificate' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.1.0.0.nupkg' Certificate='NuGet'"
        },
        expectedWarnings: new[]
        {
            // Reenable after https://github.com/dotnet/arcade/issues/10293
            // $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "2", "lib/native/NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "3", "lib/net461/ProjectOne.dll")}' with Microsoft certificate 'OverriddenCertificate'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "5", "lib/netcoreapp2.0/ProjectOne.dll")}' with Microsoft certificate 'OverriddenCertificate'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "6", "lib/netcoreapp2.1/ProjectOne.dll")}' with Microsoft certificate 'OverriddenCertificate'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "7", "lib/netstandard2.0/ProjectOne.dll")}' with Microsoft certificate 'OverriddenCertificate'. The library is considered 3rd party library due to its copyright: ''."
        });
    }

    [Fact]
    public void OnlyContainerAndOverridingByFileName()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("ContainerOne.1.0.0.nupkg"), "123")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo> { new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("NativeLibrary.dll", collisionPriorityId: "123"), new FileSignInfoEntry("OverriddenCertificate1") },
            { new ExplicitSignInfoKey("ProjectOne.dll", collisionPriorityId: "123"), new FileSignInfoEntry("3PartySHA2") }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'NativeLibrary.dll' Certificate='OverriddenCertificate1'",
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='ArcadeCertTest' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.1.0.0.nupkg' Certificate='NuGet'"
        },
        expectedWarnings: new[]
        {
            // Reenable after https://github.com/dotnet/arcade/issues/10293
            // $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "2", "lib/native/NativeLibrary.dll")}' with Microsoft certificate 'OverriddenCertificate1'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "4", "lib/netcoreapp2.0/ContainerOne.dll")}' with Microsoft certificate 'ArcadeCertTest'. The library is considered 3rd party library due to its copyright: ''."
        });
    }

    [Fact]
    public void EmptyPKT()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("EmptyPKT.dll"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo("ArcadeCertTest", "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("EmptyPKT.dll"), new FileSignInfoEntry("3PartySHA2") }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'EmptyPKT.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='3PartySHA2'",
        });
    }

    [Fact]
    public void CrossGenerated()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("CoreLibCrossARM.dll"), "123"),
            new ItemToSign(GetResourcePath("AspNetCoreCrossLib.dll"), "123")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "7cec85d7bea7798e", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } },
            { "adb9793829ddae60", new List<SignInfo>{ new SignInfo(certificate: "Microsoft400", strongName: "AspNetCore", collisionPriorityId: "123") } } // lgtm [cs/common-default-passwords] Safe, these are certificate names
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("EmptyPKT.dll", collisionPriorityId: "123"), new FileSignInfoEntry("3PartySHA2") }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, new Dictionary<string, List<SignInfo>>(), new[]
        {
            "File 'CoreLibCrossARM.dll' Certificate='ArcadeCertTest'",
            "File 'AspNetCoreCrossLib.dll' TargetFramework='.NETCoreApp,Version=v3.0' Certificate='Microsoft400'",
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, new Dictionary<string, List<SignInfo>>(), new[]
        {
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "CoreLibCrossARM.dll"))}"">
  <Authenticode>ArcadeCertTest</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "AspNetCoreCrossLib.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
        });
    }

    [Fact]
    public void DefaultCertificateForAssemblyWithoutStrongName()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("EmptyPKT.dll"), "123")
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "", new List<SignInfo>{ new SignInfo("3PartySHA2", collisionPriorityId: "123") } }
        };

        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>() { };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'EmptyPKT.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='3PartySHA2'",
        });
    }

    [Fact]
    public void CustomTargetFrameworkAttribute()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("CustomTargetFrameworkAttribute.dll"), "123")
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            {  "", new List<SignInfo>{ new SignInfo("DefaultCertificate", collisionPriorityId: "123") } }
        };

        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("CustomTargetFrameworkAttribute.dll", targetFramework: ".NETFramework,Version=v2.0", collisionPriorityId: "123"), new FileSignInfoEntry("3PartySHA2") }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'CustomTargetFrameworkAttribute.dll' TargetFramework='.NETFramework,Version=v2.0' Certificate='3PartySHA2'",
        });
    }

    [Fact]
    public void ThirdPartyLibraryMicrosoftCertificate()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("EmptyPKT.dll"))
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>() { };
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>() { };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'EmptyPKT.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='Microsoft400'",
        },
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "EmptyPKT.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''."
        });
    }

    [Fact]
    public void NoWarnThirdPartyLibraryMicrosoftCertificate()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("EmptyPKT.dll"))
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>() { };
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>() { };
        var noWarn3rdPartySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "EmptyPKT.dll" };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'EmptyPKT.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='Microsoft400'",
        }, skip3rdPartyCheckFiles: noWarn3rdPartySet);
    }

    [WindowsOnlyFact]
    [Trait("Category", "SkipWhenLiveUnitTesting")]
    public void DoubleNestedContainer()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("PackageWithWix.nupkg"), "123"),
            new ItemToSign(GetResourcePath("MsiBootstrapper.exe.wixpack.zip"), "123")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo("3PartySHA2", "ArcadeStrongTest", "123") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'MsiSetup.msi' Certificate='Microsoft400'",
            "File 'MsiBootstrapper.exe' Certificate='Microsoft400'",
            "File 'PackageWithWix.nupkg' Certificate='NuGet'"
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293
        expectedWarnings: new[]
        {
            
            // $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "4", "MsiBootstrapper.exe")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: 'Copyright (c). All rights reserved.'."
        }*/);

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "4", "ABCDEFG/MsiSetup.msi"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "engines\\0\\MsiBootstrapper.exe-engine.exe"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "4", "MsiBootstrapper.exe"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "PackageWithWix.nupkg"))}"">
  <Authenticode>NuGet</Authenticode>
</FilesToSign>"
        },
        wix3ToolsPath: GetWix3ToolPath(),
        wixToolsPath: GetWixToolPath());
    }


    [Fact]
    public void NestedContainer()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("NestedContainer.1.0.0.nupkg"), "123")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerTwo.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.1.0.0.nupkg' Certificate='NuGet'",
            "File 'NestedContainer.1.0.0.nupkg' Certificate='NuGet'"
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "2", "lib/native/NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''."
        }*/);

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "lib/native/NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "3", "lib/net461/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "4", "lib/netcoreapp2.0/ContainerTwo.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "5", "lib/netcoreapp2.0/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "6", "lib/netcoreapp2.1/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "7", "lib/netstandard2.0/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "9", "lib/netcoreapp2.0/ContainerOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "8", "ContainerOne.1.0.0.nupkg"))}"">
  <Authenticode>NuGet</Authenticode>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(GetResourcePath("NestedContainer.1.0.0.nupkg"))}"">
  <Authenticode>NuGet</Authenticode>
</FilesToSign>"
        });
    }

    [Fact]
    public void NestedUnsignedContainerDoesNotDelaySigningOfItsParent()
    {
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("Simple.nupkg")),
            // The assemblies in this package are nested in 'test.zip', which gets repacked but not signed.
            new ItemToSign(GetResourcePath("PackageWithZip.nupkg"))
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>(), s_fileExtensionSignInfo, new[]
        {
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "Simple.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "7", "NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "8", "SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "Simple.nupkg"))}"">
  <Authenticode>NuGet</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "PackageWithZip.nupkg"))}"">
  <Authenticode>NuGet</Authenticode>
</FilesToSign>"
        });
    }

    [Theory]
    // Every container exceeds the size budget, so they are repacked one at a time.
    [InlineData(2, 1)]
    // Containers above the 40,000 byte budget are repacked alone, smaller ones together.
    [InlineData(4, 10_000)]
    // Default budget, all containers are repacked in parallel.
    [InlineData(8, 0)]
    public void RepackedContainersDoNotDependOnRepackScheduling(int repackParallelism, long maximumParallelFileSizeInBytes)
    {
        var expected = SignContainersAndGetContents("serial", repackParallelism: 1, maximumParallelFileSizeInBytes: 0);
        var actual = SignContainersAndGetContents("scheduled", repackParallelism, maximumParallelFileSizeInBytes);

        expected.Should().Contain(entry => entry.EndsWith(".dll signed"));
        actual.Should().Equal(expected);
    }

    [Fact]
    public void RunWithCostBudgetKeepsCombinedCostWithinBudget()
    {
        var items = new (string Item, long Cost)[] { ("a", 6), ("b", 5), ("c", 4), ("d", 3), ("e", 2), ("f", 1) };
        var started = new System.Collections.Concurrent.ConcurrentDictionary<string, System.Threading.ManualResetEventSlim>(
            items.Select(item => new KeyValuePair<string, System.Threading.ManualResetEventSlim>(item.Item, new System.Threading.ManualResetEventSlim())));
        var ran = new System.Collections.Concurrent.ConcurrentBag<string>();
        object inFlightLock = new object();
        long costInFlight = 0, maxCostInFlight = 0;
        bool cStartedWhileARan = false;

        BatchSignUtil.RunWithCostBudget(items, parallelism: 4, costBudget: 10, item =>
        {
            long cost = items.Single(i => i.Item == item).Cost;
            lock (inFlightLock)
            {
                costInFlight += cost;
                maxCostInFlight = Math.Max(maxCostInFlight, costInFlight);
            }

            started[item].Set();

            // Keep every item running for a bit, so that items admitted beyond the budget would overlap.
            System.Threading.Thread.Sleep(50);

            // "a" (6) and "c" (4) fill the budget together, so "a" doesn't finish before "c" starts.
            if (item == "a")
            {
                cStartedWhileARan = started["c"].Wait(TimeSpan.FromSeconds(30));
            }

            lock (inFlightLock)
            {
                costInFlight -= cost;
            }

            ran.Add(item);
        });

        cStartedWhileARan.Should().BeTrue();
        maxCostInFlight.Should().BeLessThanOrEqualTo(10);
        ran.Should().BeEquivalentTo(items.Select(item => item.Item));
    }

    [Fact]
    public void RunWithCostBudgetRunsOversizedItemsAlone()
    {
        var items = new (string Item, long Cost)[] { ("small1", 1), ("large", 100), ("small2", 1), ("small3", 1) };
        object inFlightLock = new object();
        var inFlight = new HashSet<string>();
        var overlappedWithLarge = new List<string>();
        var ran = new System.Collections.Concurrent.ConcurrentBag<string>();

        BatchSignUtil.RunWithCostBudget(items, parallelism: 4, costBudget: 10, item =>
        {
            lock (inFlightLock)
            {
                if (item == "large" ? inFlight.Count > 0 : inFlight.Contains("large"))
                {
                    overlappedWithLarge.Add(item);
                }

                inFlight.Add(item);
            }

            // Give the other workers the chance to start an item while this one runs.
            System.Threading.Thread.Sleep(100);

            lock (inFlightLock)
            {
                inFlight.Remove(item);
            }

            ran.Add(item);
        });

        overlappedWithLarge.Should().BeEmpty();
        ran.Should().BeEquivalentTo(items.Select(item => item.Item));
    }

    [Fact]
    public void RunWithCostBudgetStartsFittingItemWhileLargerItemWaitsForBudget()
    {
        // With "a" (6) running, "b" (5) doesn't fit the budget but "c" (4) does. The second worker must start "c"
        // instead of blocking on "b".
        var items = new (string Item, long Cost)[] { ("a", 6), ("b", 5), ("c", 4) };
        var cStarted = new System.Threading.ManualResetEventSlim();
        bool cStartedWhileARan = false;

        BatchSignUtil.RunWithCostBudget(items, parallelism: 2, costBudget: 10, item =>
        {
            if (item == "c")
            {
                cStarted.Set();
            }
            else if (item == "a")
            {
                cStartedWhileARan = cStarted.Wait(TimeSpan.FromSeconds(5));
            }
        });

        cStartedWhileARan.Should().BeTrue();
    }

    [Fact]
    public void RunWithCostBudgetStopsAndReleasesWaitersWhenActionThrows()
    {
        var items = new (string Item, long Cost)[] { ("throws", 10), ("waits", 6) };
        bool waitsRan = false;

        var run = System.Threading.Tasks.Task.Run(() => BatchSignUtil.RunWithCostBudget(items, parallelism: 2, costBudget: 10, item =>
        {
            if (item == "throws")
            {
                // Let the other worker block on the budget before failing.
                System.Threading.Thread.Sleep(200);
                throw new InvalidOperationException("repack failed");
            }

            waitsRan = true;
        }));

        // The waiting worker must wake up and stop instead of blocking forever, and no further items start.
        Action wait = () => run.Wait(TimeSpan.FromSeconds(30));
        wait.Should().Throw<AggregateException>()
            .Which.Flatten().InnerExceptions.Should().ContainSingle(e => e is InvalidOperationException);
        waitsRan.Should().BeFalse();
    }

    private List<string> SignContainersAndGetContents(string relativePath, int repackParallelism, long maximumParallelFileSizeInBytes)
    {
        var containers = new[] { "NestedContainer.1.0.0.nupkg", "test.zip", "PackageWithZip.nupkg", "test.vsix" };
        var itemsToSign = containers.Select(name => new ItemToSign(GetResourcePath(name, relativePath))).ToList();

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        var buildEngine = new FakeBuildEngine();
        var task = new SignToolTask { BuildEngine = buildEngine };
        var tempDir = Path.Combine(_tmpDir, relativePath, "temp");
        var signToolArgs = new SignToolArgs(tempDir, microBuildCorePath: "MicroBuildCorePath", testSign: true, dotnetPath: null, msbuildVerbosity: "quiet", tempDir, enclosingDir: "", "", wix3ToolsPath: null, wixToolsPath: null, pkgToolPath: s_pkgToolPath, dotnetTimeout: -1);
        var signTool = new FakeSignTool(signToolArgs, task.Log);
        var configuration = new Configuration(signToolArgs.TempDir, itemsToSign, strongNameSignInfo, new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>(), s_fileExtensionSignInfo, null, null, pkgToolPath: s_pkgToolPath, snPath: s_snPath, task.Log);
        var util = new BatchSignUtil(
            task.BuildEngine,
            task.Log,
            signTool,
            configuration.GenerateListOfFiles(),
            new string[] { },
            configuration._hashToCollisionIdMap,
            repackParallelism,
            maximumParallelFileSizeInBytes);

        util.Go(doStrongNameCheck: true);

        task.Log.HasLoggedErrors.Should().BeFalse();

        var contents = new List<string>();
        foreach (var item in itemsToSign)
        {
            using var stream = File.OpenRead(item.FullPath);
            AddZipContents(signTool, stream, Path.GetFileName(item.FullPath), contents);
        }

        return contents;
    }

    private static void AddZipContents(FakeSignTool signTool, Stream stream, string prefix, List<string> contents)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries.OrderBy(e => e.FullName, StringComparer.Ordinal))
        {
            using var entryStream = new MemoryStream();
            using (var source = entry.Open())
            {
                source.CopyTo(entryStream);
            }

            entryStream.Position = 0;
            var name = $"{prefix}/{entry.FullName}";
            var extension = Path.GetExtension(entry.FullName);
            if (extension is ".zip" or ".nupkg" or ".vsix")
            {
                AddZipContents(signTool, entryStream, name, contents);
            }
            else if (extension is ".dll" or ".exe")
            {
                contents.Add($"{name} {(signTool.VerifySignedPEFile(entryStream) == SigningStatus.Signed ? "signed" : "unsigned")}");
            }
            else
            {
                contents.Add(name);
            }
        }
    }

    [Fact]
    public void NestedContainerWithCollisions()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("NestedContainer.1.0.0.nupkg"), "123")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } }
        };

        // Overriding information. Since ContainerOne.dll collides with ContainerTwo.dll already in the hash mapping
        // table with collition id 123, we end up using ArcadeStrongTest instead of OverriddenCertificate1
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("ContainerOne.dll", collisionPriorityId: "456"), new FileSignInfoEntry("OverriddenCertificate1") }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerTwo.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.1.0.0.nupkg' Certificate='NuGet'",
            "File 'NestedContainer.1.0.0.nupkg' Certificate='NuGet'"
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "2", "lib/native/NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''."
        }*/);

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "lib/native/NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "3", "lib/net461/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "4", "lib/netcoreapp2.0/ContainerTwo.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "5", "lib/netcoreapp2.0/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "6", "lib/netcoreapp2.1/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "7", "lib/netstandard2.0/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "9", "lib/netcoreapp2.0/ContainerOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "8", "ContainerOne.1.0.0.nupkg"))}"">
  <Authenticode>NuGet</Authenticode>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(GetResourcePath("NestedContainer.1.0.0.nupkg"))}"">
  <Authenticode>NuGet</Authenticode>
</FilesToSign>"
        });
    }

    [Fact]
    public void SignZipFile()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("test.zip"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'Nested.NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'Nested.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'test.zip'",
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "0", "NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "2", "this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
        }*/);

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "0", "NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "1", "SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "3", "this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
"
        });
    }

    [Fact]
    public void SignArchivesUsingDetachedSignature()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("test.zip")),
            new ItemToSign(GetResourcePath("test.tgz")),
            new ItemToSign(GetResourcePath("NestedZip.zip")),
            new ItemToSign(GetResourcePath("InnerZipFile.zip"))
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();

        // Overriding information
        var explicitCertKeys = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("test.zip"), new FileSignInfoEntry("ArchiveCert") },
            { new ExplicitSignInfoKey("test.tgz"), new FileSignInfoEntry("ArchiveCert") },
            { new ExplicitSignInfoKey("InnerZipFile.zip"), new FileSignInfoEntry("ArchiveCert") }
        };

        var additionalCertificateInfo = new Dictionary<string, List<AdditionalCertificateInformation>>()
        {
            {  "ArchiveCert",
                new List<AdditionalCertificateInformation>() {
                    new AdditionalCertificateInformation() { GeneratesDetachedSignature = true }
                }
            }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, explicitCertKeys, s_fileExtensionSignInfo, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'Nested.NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'Nested.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'test.zip' Certificate='ArchiveCert'",
            "File 'test.tgz' Certificate='ArchiveCert'",
            "File 'InnerZipFile.zip' Certificate='ArchiveCert'",
            "File 'Mid.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'MidNativeLibrary.dll' Certificate='Microsoft400'",
            "File 'NestedZip.zip'",
        },
        additionalCertificateInfo: additionalCertificateInfo,
        expectedCopyFiles: new[]
        {
            $"{Path.Combine(_tmpDir, "ContainerSigning", "6", "InnerZipFile.zip")} -> {Path.Combine(_tmpDir, "InnerZipFile.zip")}",
            $"{Path.Combine(_tmpDir, "ContainerSigning", "6", "InnerZipFile.zip.sig")} -> {Path.Combine(_tmpDir, "InnerZipFile.zip.sig")}"
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, explicitCertKeys, s_fileExtensionSignInfo, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "0", "NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "1", "SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "3", "this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "7", "Mid.SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "8", "MidNativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
",
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.zip"))}"">
  <Authenticode>ArchiveCert</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.tgz"))}"">
  <Authenticode>ArchiveCert</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "6", "InnerZipFile.zip"))}"">
  <Authenticode>ArchiveCert</Authenticode>
</FilesToSign>
"
        }, additionalCertificateInfo: additionalCertificateInfo);
    }

    /// <summary>
    /// Verifies that signing of pkgs can be done on Windows, even though
    /// we will not unpack or repack them.
    /// </summary>
    [WindowsOnlyFact]
    public void SignJustPkgWithoutUnpack()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("test.pkg"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'test.pkg' Certificate='MacDeveloperHarden'",
        });

        // OSX files need to be zipped first before being signed
        // This is why the .pkgs are listed as .zip files below
        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.pkg.zip"))}"">
                <Authenticode>MacDeveloperHarden</Authenticode>
                </FilesToSign>",
        });
    }

    [MacOSOnlyFact]
    public void UnpackAndSignPkg()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("test.pkg"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'Nested.NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'Nested.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'NestedPkg.pkg' Certificate='MacDeveloperHarden'",
            "File 'test.pkg' Certificate='MacDeveloperHarden'",
        });

        // OSX files need to be zipped first before being signed
        // This is why the .pkgs are listed as .zip files below
        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "3", "Payload/SOS.NETCore.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "4", "Payload/NativeLibrary.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "5", "Payload/this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.SOS.NETCore.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "6", "Payload/this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                ",
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "1", "NestedPkg.pkg.zip"))}"">
                <Authenticode>MacDeveloperHarden</Authenticode>
                </FilesToSign>",
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.pkg.zip"))}"">
                <Authenticode>MacDeveloperHarden</Authenticode>
                </FilesToSign>",
        });
    }

    [MacOSOnlyFact]
    public void SignAndNotarizePkgFile()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("test.pkg"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Set up the cert to allow for signing and notarization.
        var additionalCertificateInfo = new Dictionary<string, List<AdditionalCertificateInformation>>()
        {
            {  "MacDeveloperHardenWithNotarization",
                new List<AdditionalCertificateInformation>() {
                    new AdditionalCertificateInformation() { MacNotarizationAppName = "com.microsoft.dotnet", MacSigningOperation = "MacDeveloperHarden" }
                } 
            }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("test.pkg"), new FileSignInfoEntry("MacDeveloperHardenWithNotarization") }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'Nested.NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'Nested.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'NestedPkg.pkg' Certificate='MacDeveloperHarden'",
            "File 'test.pkg' Certificate='MacDeveloperHarden' NotarizationAppName='com.microsoft.dotnet'",
        }, additionalCertificateInfo: additionalCertificateInfo);

        // OSX files need to be zipped first before being signed
        // This is why the .pkgs are listed as .zip files below
        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "3", "Payload/SOS.NETCore.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "4", "Payload/NativeLibrary.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "5", "Payload/this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.SOS.NETCore.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "6", "Payload/this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                ",
            // Signing rounds use .pkg.zip because MicroBuild expects zipped packages
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "1", "NestedPkg.pkg.zip"))}"">
                <Authenticode>MacDeveloperHarden</Authenticode>
                </FilesToSign>",
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.pkg.zip"))}"">
                <Authenticode>MacDeveloperHarden</Authenticode>
                </FilesToSign>
                ",
            // Notarization round uses the unzipped .pkg path — files are unzipped
            // before notarization (see SignTool.cs: "Notarization does not expect zipped packages")
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.pkg"))}"">
                <Authenticode>8020</Authenticode>
                <MacAppName>com.microsoft.dotnet</MacAppName>
                </FilesToSign>",
        }, additionalCertificateInfo: additionalCertificateInfo);
    }

    [MacOSOnlyFact]
    public void SignNestedPkgFile()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign( GetResourcePath("NestedPkg.pkg"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'Nested.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'Nested.NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'NestedPkg.pkg' Certificate='MacDeveloperHarden'",
        });

        // OSX files need to be zipped first before being signed
        // This is why the .pkgs and .apps are listed as .zip files below
        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "Payload/SOS.NETCore.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "3", "Payload/NativeLibrary.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "4", "Payload/this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.SOS.NETCore.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "5", "Payload/this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll"))}"">
                <Authenticode>Microsoft400</Authenticode>
                </FilesToSign>
                ",
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "NestedPkg.pkg.zip"))}"">
                <Authenticode>MacDeveloperHarden</Authenticode>
                </FilesToSign>"
        });
    }

    [MacOSOnlyFact]
    public void SignPkgFileWithApp()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign( GetResourcePath("WithApp.pkg"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        // When .apps are unpacked from .pkgs, they get zipped so they can be signed
        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'libexample.dylib' Certificate='DylibCertificate'",
            "File 'test.app' Certificate='MacDeveloperHarden'",
            "File 'WithApp.pkg' Certificate='MacDeveloperHarden'",
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            // This dylib does not go to a zip file because the cert chosen is DylibCertificate.
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "4", "Contents/Resources/libexample.dylib"))}"">
                <Authenticode>DylibCertificate</Authenticode>
                </FilesToSign>
                ",
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "Payload", "test.app.zip"))}"">
                <Authenticode>MacDeveloperHarden</Authenticode>
                </FilesToSign>
                ",
            $@"
                <FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "WithApp.pkg.zip"))}"">
                <Authenticode>MacDeveloperHarden</Authenticode>
                </FilesToSign>"
        });
    }

    [Fact]
    public void SignTarGZipFile()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("test.tgz"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'Nested.NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'Nested.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'test.tgz'",
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "0", "test/NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "2", "test/this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
        }*/);

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "0", "test/NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "1", "test/SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "test/this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "3", "test/this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
"
        });
    }

    /// <summary>
    /// Validates that tar.gz archives containing symbolic links are handled correctly.
    /// This test is Unix-only because validating the produced symlinks requires creating them,
    /// which needs elevation on Windows.
    /// </summary>
    [UnixOnlyFactAttribute]
    public void SignTarGZipFileWithSymlinks()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("testSymlinks.tgz"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        // The symlink (test/this_is_a_big_folder_name_look/NativeLibrary.dll -> ../NativeLibrary.dll)
        // is skipped, so only regular files are signed.
        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'Nested.NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'Nested.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'testSymlinks.tgz'",
        });

        ValidateProducedTarGZipContent(Path.Combine(_tmpDir, "testSymlinks.tgz"), new[]
        {
            ("test/this_is_a_big_folder_name_look/NativeLibrary.dll", "../NativeLibrary.dll")
        });
    }

    [Fact]
    public void SignTarGZipFileWithHardlinks()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("testHardlinks.tgz"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        // Only the regular file (hardlink1.dll) is signed. The hardlinks to it (hardlink2.dll and original.dll)
        // are skipped and preserved on repack, so that they resolve to the signed file.
        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'hardlink1.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='ArcadeCertTest' StrongName='ArcadeStrongTest'",
            "File 'testHardlinks.tgz'",
        },
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "0", "hardlink1.dll")}' with Microsoft certificate 'ArcadeCertTest'. The library is considered 3rd party library due to its copyright: ''.",
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "0", "hardlink1.dll"))}"">
  <Authenticode>ArcadeCertTest</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
"
        });

        ValidateProducedTarGZipHardlinks(Path.Combine(_tmpDir, "testHardlinks.tgz"), Path.Combine(_tmpDir, "ContainerSigning", "0", "hardlink1.dll"), new[]
        {
            ("hardlink2.dll", "hardlink1.dll"),
            ("original.dll", "hardlink1.dll"),
        });
    }

    [Fact]
    public void SymbolsNupkg()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("test.symbols.nupkg"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'Nested.NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'Nested.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'test.symbols.nupkg'",
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "0", "NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "2", "this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
        }*/);

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "0", "NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "1", "SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "3", "this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
"
        });
    }

    [Fact]
    public void SignedSymbolsNupkg()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("test.symbols.nupkg"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();
        var tempFileExtensionSignInfo = s_fileExtensionSignInfo.Where(s => s.Key != ".symbols.nupkg").ToDictionary(e => e.Key, e => e.Value);
        
        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, tempFileExtensionSignInfo, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'Nested.NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'Nested.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'test.symbols.nupkg' Certificate='NuGet'",
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "0", "NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "2", "this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
        }*/);

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "0", "NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "1", "SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.NativeLibrary.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "3", "this_is_a_big_folder_name_look/this_is_an_even_more_longer_folder_name/but_this_one_is_ever_longer_than_the_previous_other_two/Nested.SOS.NETCore.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
"
        });
    }

    [UnixOnlyFact]
    public void CheckDebSigning()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>
        {
            new ItemToSign(GetResourcePath("test.deb"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'mscorlib.dll' TargetFramework='.NETCoreApp,Version=v10.0' Certificate='Microsoft400'",
            "File 'data.tar.gz'",
            "File 'test.deb' Certificate='LinuxSign'"
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "1", "./usr/local/bin/mscorlib.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.deb"))}"">
  <Authenticode>LinuxSign</Authenticode>
</FilesToSign>"
        });

        var expectedFilesOriginalHashes = new (string, string)[]
        {
            ("usr/local/bin/hello", "644981bbd6f4ed1b3cf68cd0f47981aa"),
            ("usr/local/bin/mscorlib.dll", "b80eeba2b8616b7c37e49b004d69bbb7")
        };
        string[] signableFiles = ["usr/local/bin/mscorlib.dll"];
        string expectedControlFileContent = "Package: test\nVersion: 1.0\nSection: base\nPriority: optional\nArchitecture: all\n";
        expectedControlFileContent +="Maintainer: Arcade <test@example.com>\nInstalled-Size: 48\nDescription: A simple test package\n This is a simple generated .deb package for testing purposes.\n";
        var expectedSymlinks = new (string, string)[]
        {
            ("usr/local/bin/mscorlib-link.dll", "./mscorlib.dll")
        };

        ValidateProducedDebContent(Path.Combine(_tmpDir, "test.deb"), expectedFilesOriginalHashes, signableFiles, expectedControlFileContent, expectedSymlinks);
    }

    [WindowsOnlyFact]
    public void CheckRpmSigningOnWindows()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>
        {
            new ItemToSign(GetResourcePath("test.rpm"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'test.rpm' Certificate='LinuxSign'"
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.rpm"))}"">
  <Authenticode>LinuxSign</Authenticode>
</FilesToSign>"
        });
    }

    [LinuxOnlyFact]
    public void CheckRpmSigning()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>
        {
            new ItemToSign(GetResourcePath("test.rpm"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'mscorlib.dll' TargetFramework='.NETCoreApp,Version=v10.0' Certificate='Microsoft400'",
            "File 'test.rpm' Certificate='LinuxSign'"
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "1", "./usr/local/bin/mscorlib.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.rpm"))}"">
  <Authenticode>LinuxSign</Authenticode>
</FilesToSign>"
        });

        var expectedFilesOriginalHashes = new (string, string)[]
        {
            ("usr/local/bin/hello", "644981BBD6F4ED1B3CF68CD0F47981AA"),
            ("usr/local/bin/mscorlib.dll", "B80EEBA2B8616B7C37E49B004D69BBB7")
        };
        string[] signableFiles = ["usr/local/bin/mscorlib.dll"];
        string originalUncompressedPayloadChecksum = "216c2a99006d2e14d28a40c0f14a63f6462f533e89789a6f294186e0a0aad3fd";
        var expectedSymlinks = new (string, string)[]
        {
            ("usr/local/bin/mscorlib-link.dll", "mscorlib.dll")
        };

        ValidateProducedRpmContent(Path.Combine(_tmpDir, "test.rpm"), expectedFilesOriginalHashes, signableFiles, originalUncompressedPayloadChecksum, expectedSymlinks);
    }

    [Fact]
    public void VerifyDebIntegrity()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>
        {
            new ItemToSign(GetResourcePath("SignedDeb.deb")),
            new ItemToSign(GetResourcePath("IncorrectlySignedDeb.deb"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        var expectedFilesToBeSigned = new List<string>
        {
            "File 'IncorrectlySignedDeb.deb' Certificate='LinuxSign'"
        };

        // If gpg is not available, both packages will be submitted for signing
        // because their signatures cannot be verified.
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !s_isGpgAvailable.Value)
        {
            expectedFilesToBeSigned.Add("File 'SignedDeb.deb' Certificate='LinuxSign'");
        }

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, expectedFilesToBeSigned.ToArray());
    }

    [Fact]
    public void VerifyRpmIntegrity()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>
        {
            new ItemToSign(GetResourcePath("SignedRpm.rpm")),
            new ItemToSign(GetResourcePath("IncorrectlySignedRpm.rpm"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        var expectedFilesToBeSigned = new List<string>
        {
            "File 'IncorrectlySignedRpm.rpm' Certificate='LinuxSign'"
        };

        // If gpg is not available, both packages will be submitted for signing
        // because their signatures cannot be verified.
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) || !s_isGpgAvailable.Value)
        {
            expectedFilesToBeSigned.Add("File 'SignedRpm.rpm' Certificate='LinuxSign'");
        }

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, expectedFilesToBeSigned.ToArray());
    }

    [Fact]
    public async System.Threading.Tasks.Task PublicKeyDownloadIsRetried()
    {
        var server = new BusyServer(rejectedRequests: 2);
        using var client = new HttpClient(server);
        var log = new TaskLoggingHelper(new FakeBuildEngine(_output), "TestLog");

        byte[] key = await VerifySignatures.DownloadWithRetryAsync(client, "https://example.com/key.asc", TimeSpan.Zero, log);

        key.Should().Equal(BusyServer.Content);
        server.Requests.Should().Be(3);
    }

    [Fact]
    public async System.Threading.Tasks.Task PublicKeyDownloadFailsAfterLastAttempt()
    {
        var server = new BusyServer(rejectedRequests: int.MaxValue);
        using var client = new HttpClient(server);
        var log = new TaskLoggingHelper(new FakeBuildEngine(_output), "TestLog");

        Func<System.Threading.Tasks.Task> download = () => VerifySignatures.DownloadWithRetryAsync(client, "https://example.com/key.asc", TimeSpan.Zero, log);

        await download.Should().ThrowAsync<HttpRequestException>().WithMessage("*503*");
        server.Requests.Should().Be(VerifySignatures.MaxDownloadAttempts);
    }

    private sealed class BusyServer(int rejectedRequests) : HttpMessageHandler
    {
        public static readonly byte[] Content = [1, 2, 3];

        public int Requests { get; private set; }

        protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return System.Threading.Tasks.Task.FromResult(Requests <= rejectedRequests
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Content) });
        }
    }

    [Fact]
    public void CheckPowershellSigning()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("SignedScript.ps1")),
            new ItemToSign(GetResourcePath("UnsignedScript.ps1"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'UnsignedScript.ps1' Certificate='PSCertificate'"
        });
    }

    /* NuGet package integrity verification behaves differently on .NET Core vs .NET Framework.
     * On .NET Core, NuGet's SignedPackageArchiveUtility.IsSigned() treats packages with
     * incorrect signatures as signed (only checks for signature markers, not validity).
     * On .NET Framework, it correctly detects the invalid signature.
     * See: https://github.com/NuGet/NuGet.Client/blob/e88a5a03a1b26099f8be225d3ee3a897b2edb1d0/build/common.targets#L18-L25
     */
    [Fact]
    public void VerifyNupkgIntegrity()
    {
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("SignedPackage.1.0.0.nupkg")),
            new ItemToSign(GetResourcePath("IncorrectlySignedPackage.1.0.0.nupkg"))
        };

        // On .NET Core, both packages appear as already signed so nothing needs signing.
        ValidateFileSignInfos(itemsToSign,
                              new Dictionary<string, List<SignInfo>>(),
                              new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>(),
                              s_fileExtensionSignInfo,
                              Array.Empty<string>());
    }

    [Fact]
    public void SignNupkgWithUnsignedContents()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("UnsignedContents.nupkg")),
            new ItemToSign(GetResourcePath("FakeSignedContents.nupkg"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'UnsignedScript.ps1' Certificate='PSCertificate'",
            // FakeSignedContents.nupkg appears as already signed on .NET Core
            // (NuGet only checks for signature markers, not validity).
            "File 'UnsignedContents.nupkg' Certificate='NuGet'"
        });
    }

    [WindowsOnlyFact]
    [Trait("Category", "SkipWhenLiveUnitTesting")]
    public void SignMsiEngine()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("MsiBootstrapper.exe")),
            new ItemToSign(GetResourcePath("MsiBootstrapper.exe.wixpack.zip"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'MsiSetup.msi' Certificate='Microsoft400'",
            "File 'MsiBootstrapper.exe' Certificate='Microsoft400'"
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "MsiBootstrapper.exe")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: 'Copyright (c). All rights reserved.'."
        }*/);

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
{
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "0", "ABCDEFG/MsiSetup.msi"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
 $@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "engines", "0", "MsiBootstrapper.exe-engine.exe"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
 $@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "MsiBootstrapper.exe"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>"
        },
        wix3ToolsPath: GetWix3ToolPath(),
        wixToolsPath: GetWixToolPath());

    }

    [WindowsOnlyFact]
    [Trait("Category", "SkipWhenLiveUnitTesting")]
    public void BundleEngineIsSignedInParallelWithOtherFiles()
    {
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("Simple.nupkg")),
            new ItemToSign(GetResourcePath("MsiBootstrapper.exe")),
            new ItemToSign(GetResourcePath("MsiBootstrapper.exe.wixpack.zip"))
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // The rounds of the package and the engine wait for each other, so this only works if they run in parallel.
        using var bothRoundsStarted = new System.Threading.Barrier(participantCount: 2);
        int overlappingRounds = 0;
        var buildEngine = new FakeBuildEngine
        {
            OnSigningRound = round =>
            {
                if (round is 1 or 2 && bothRoundsStarted.SignalAndWait(TimeSpan.FromSeconds(30)))
                {
                    System.Threading.Interlocked.Increment(ref overlappingRounds);
                }
            }
        };

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>(), s_fileExtensionSignInfo, new[]
        {
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "Simple.dll"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "6", "ABCDEFG/MsiSetup.msi"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "Simple.nupkg"))}"">
  <Authenticode>NuGet</Authenticode>
</FilesToSign>",
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "engines", "0", "MsiBootstrapper.exe-engine.exe"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "MsiBootstrapper.exe"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>"
        },
        wix3ToolsPath: GetWix3ToolPath(),
        wixToolsPath: GetWixToolPath(),
        buildEngine: buildEngine);

        overlappingRounds.Should().Be(2);
    }

    /// <summary>
    /// Signs like one of several SignTool runs that share their signed files.
    /// </summary>
    private static FakeBuildEngine SignWithStore(string directory, string runName, string[] dependencies, IEnumerable<string> itemsToSign, Action<int> onSigningRound = null, string wix3ToolsPath = null, string wixToolsPath = null, Dictionary<ExplicitSignInfoKey, FileSignInfoEntry> fileSignInfo = null)
    {
        var buildEngine = new FakeBuildEngine { OnSigningRound = onSigningRound };
        var task = new SignToolTask { BuildEngine = buildEngine };
        string tempDir = Path.Combine(directory, runName + "-tmp");
        Directory.CreateDirectory(tempDir);
        var signToolArgs = new SignToolArgs(tempDir, microBuildCorePath: "MicroBuildCorePath", testSign: true, dotnetPath: null, msbuildVerbosity: "quiet", tempDir, enclosingDir: "", "", wix3ToolsPath: wix3ToolsPath, wixToolsPath: wixToolsPath, pkgToolPath: s_pkgToolPath, dotnetTimeout: -1);
        var store = new SignedFileStore(Path.Combine(directory, "store"), runName, dependencies);
        store.LoadFilesOfDependencies();
        var configuration = new Configuration(tempDir, itemsToSign.Select(item => new ItemToSign(item)).ToList(), new(), fileSignInfo ?? new(), s_fileExtensionSignInfo, null, null, pkgToolPath: s_pkgToolPath, snPath: s_snPath, task.Log, signedFileStore: store);
        var signingInput = configuration.GenerateListOfFiles();
        store.SetFilesToSign(signingInput.FilesToSign);
        new BatchSignUtil(buildEngine, task.Log, new FakeSignTool(signToolArgs, task.Log), signingInput, [], configuration._hashToCollisionIdMap, signedFileStore: store).Go(doStrongNameCheck: false);
        store.VerifyComplete();

        buildEngine.LogErrorEvents.Should().BeEmpty();
        return buildEngine;
    }

    private static string[] GetSignedFileNames(FakeBuildEngine buildEngine)
        => buildEngine.FilesToSign.SelectMany(round => round.Files).Select(file => Path.GetFileName(Uri.UnescapeDataString(file.Attribute("Include").Value))).Order().ToArray();

    private static byte[] ReadZipEntry(string archivePath, string entryName)
    {
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        using Stream entry = archive.GetEntry(entryName).Open();
        using var content = new MemoryStream();
        entry.CopyTo(content);
        return content.ToArray();
    }

    [Fact]
    public async System.Threading.Tasks.Task RunUsesTheFilesThatItsDependencySigns()
    {
        string package = GetResourcePath("Simple.nupkg", "upstream");
        string library = GetResourcePath("ProjectOne.dll", "upstream");
        string archive = Path.Combine(_tmpDir, "App.zip");
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(package, "simple.nupkg"); // Named like in the package cache of NuGet.
            zip.CreateEntryFromFile(library, "ProjectOne.dll");
            zip.CreateEntryFromFile(GetResourcePath("EmptyPKT.dll"), "EmptyPKT.dll");
        }

        // Both runs are active at the same time: the upstream run only signs its first files once the downstream run has
        // signed its own one, and the downstream run then waits for the other files in its archive.
        using var downstreamRunSigns = new System.Threading.ManualResetEventSlim();

        // A run also uses the signed file of a dependency when it's not supposed to sign that file itself.
        var downstreamFileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry> { { new ExplicitSignInfoKey("ProjectOne.dll"), new FileSignInfoEntry("None") } };

        System.Threading.Tasks.Task<FakeBuildEngine> downstreamRun = System.Threading.Tasks.Task.Run(() => SignWithStore(_tmpDir, "downstream", ["upstream"], [archive], _ => downstreamRunSigns.Set(), fileSignInfo: downstreamFileSignInfo));
        FakeBuildEngine upstreamEngine = SignWithStore(_tmpDir, "upstream", [], [package, library], _ => downstreamRunSigns.Wait(TimeSpan.FromMinutes(1)).Should().BeTrue());

        GetSignedFileNames(upstreamEngine).Should().Equal("ProjectOne.dll", "Simple.dll", "Simple.nupkg");
        GetSignedFileNames(await downstreamRun).Should().Equal("EmptyPKT.dll");
        ReadZipEntry(archive, "simple.nupkg").Should().Equal(File.ReadAllBytes(package));
        ReadZipEntry(archive, "ProjectOne.dll").Should().Equal(File.ReadAllBytes(library));
    }

    [Fact]
    public void RunFailsIfItsDependencyFails()
    {
        string library = GetResourcePath("EmptyPKT.dll");
        string archive = Path.Combine(_tmpDir, "App.zip");
        using (ZipArchive zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(library, "EmptyPKT.dll");
        }

        Action upstreamRun = () => SignWithStore(_tmpDir, "upstream", [], [library], _ => throw new IOException("Signing failed"));
        upstreamRun.Should().Throw<IOException>();
        File.WriteAllText(Path.Combine(_tmpDir, "store", "failed"), "");

        Action downstreamRun = () => SignWithStore(_tmpDir, "downstream", ["upstream"], [archive]);
        downstreamRun.Should().Throw<InvalidOperationException>().WithMessage("*another SignTool run failed*");
    }

    [WindowsOnlyFact]
    [Trait("Category", "SkipWhenLiveUnitTesting")]
    public void InstallerInBundleIsSignedByTheDependencyThatCreatedIt()
    {
        string bundle = GetResourcePath("MsiBootstrapperModernWix.exe", "downstream");
        string bundleWixpack = GetResourcePath("MsiBootstrapperModernWix.exe.wixpack.zip", "downstream");
        string installer = Path.Combine(_tmpDir, "upstream", "MsiSetupModernWix.msi");
        Directory.CreateDirectory(Path.GetDirectoryName(installer));
        File.WriteAllBytes(installer, ReadZipEntry(bundleWixpack, "ABCDEFG/MsiSetupModernWix.msi"));

        // Only the upstream run has the wixpack of the installer, which is necessary to sign the files in it.
        FakeBuildEngine upstreamEngine = SignWithStore(_tmpDir, "upstream", [], [installer, GetResourcePath("MsiSetupModernWix.msi.wixpack.zip", "upstream")], null, GetWix3ToolPath(), GetWixToolPath());
        FakeBuildEngine downstreamEngine = SignWithStore(_tmpDir, "downstream", ["upstream"], [bundle, bundleWixpack], null, GetWix3ToolPath(), GetWixToolPath());

        GetSignedFileNames(upstreamEngine).Should().Equal("MsiApplication.exe", "MsiSetupModernWix.msi");
        GetSignedFileNames(downstreamEngine).Should().Equal("MsiBootstrapperModernWix.exe", "MsiBootstrapperModernWix.exe-engine.exe");
        Directory.GetFiles(Path.Combine(_tmpDir, "downstream-tmp"), "MsiSetupModernWix.msi", SearchOption.AllDirectories)
            .Should().OnlyContain(path => File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(installer)));
    }

    [WindowsOnlyFact]
    [Trait("Category", "SkipWhenLiveUnitTesting")]
    public void SignBundleDoubleNested()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("MsiBootstrapperModernWix.exe")),
            new ItemToSign(GetResourcePath("MsiBootstrapperModernWix.exe.wixpack.zip")),
            new ItemToSign(GetResourcePath("MsiSetupModernWix.msi.wixpack.zip"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'MsiApplication.exe' TargetFramework='.NETFramework,Version=v4.7.2' Certificate='Microsoft400'",
            "File 'MsiSetupModernWix.msi' Certificate='Microsoft400'",
            "File 'MsiBootstrapperModernWix.exe' Certificate='Microsoft400'"
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "MsiBootstrapper.exe")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: 'Copyright (c). All rights reserved.'."
        }*/);

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "0", "ABCDEFG/MsiApplication.exe"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "0", "ABCDEFG/MsiSetupModernWix.msi"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
 $@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "engines", "0", "MsiBootstrapperModernWix.exe-engine.exe"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
 $@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "MsiBootstrapperModernWix.exe"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>"
        },
        wix3ToolsPath: GetWix3ToolPath(),
        wixToolsPath: GetWixToolPath());

    }

    [WindowsOnlyFact]
    [Trait("Category", "SkipWhenLiveUnitTesting")]
    public void MsiWithWixpack()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("MsiSetup.msi"), "123"),
            new ItemToSign(GetResourcePath("MsiSetup.msi.wixpack.zip"), "123")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'MsiApplication.exe' TargetFramework='.NETFramework,Version=v4.7.2' Certificate='Microsoft400'",
            "File 'MsiSetup.msi' Certificate='Microsoft400'"
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
$@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "0", "ABCDEFG/MsiApplication.exe"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>",
 $@"<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "MsiSetup.msi"))}"">
  <Authenticode>Microsoft400</Authenticode>
</FilesToSign>"
        },
        wix3ToolsPath: GetWix3ToolPath(),
        wixToolsPath: GetWixToolPath());
    }

    /// <summary>
    /// Validate that an invalid wix toolset path causes an error
    /// </summary>
    [WindowsOnlyFact]
    public void BadWixToolsetPath()
    {
        var badPath = Path.Combine(GetWixToolPath(), "badpath");

        var fakeBuildEngine = new FakeBuildEngine(_output);
        var task = new SignToolTask
        {
            BuildEngine = fakeBuildEngine,
            ItemsToSign =  Array.Empty<ITaskItem>(),
            StrongNameSignInfo = Array.Empty<ITaskItem>(),
            FileExtensionSignInfo = Array.Empty<ITaskItem>(),
            LogDir = "LogDir",
            TempDir = "TempDir",
            DryRun = true,
            DotNetPath = CreateTestResource("dotnet.fake"),
            DoStrongNameCheck = false,
            SNBinaryPath = null,
            Wix3ToolsPath = GetWix3ToolPath(),
            WixToolsPath = badPath
        };

        task.Execute().Should().BeFalse();
        task.Log.HasLoggedErrors.Should().BeTrue();
        fakeBuildEngine.LogErrorEvents.ForEach(a => a.Message.Should().EndWith(" does not exist." ));
    }

    [Fact]
    public void MPackFile()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("test.mpack"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "3PartySHA2") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'VisualStudio.Mac.Banana.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='3PartySHA2'",
            "File 'test.mpack'",
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "1", "VisualStudio.Mac.Banana.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
</FilesToSign>
"
        });
    }

    [Fact]
    public void VsixPackage_DuplicateVsixAfter()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("test.vsix"), "123"),
            new ItemToSign(GetResourcePath("PackageWithRelationships.vsix"), "123")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'PackageWithRelationships.vsix' Certificate='VsixSHA2'",
            "File 'test.vsix' Certificate='VsixSHA2'",
        },
        new[]
        {
            $"{Path.Combine(_tmpDir, "ContainerSigning", "6", "PackageWithRelationships.vsix")} -> {Path.Combine(_tmpDir, "PackageWithRelationships.vsix")}"
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "1", "lib/net461/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "lib/netstandard2.0/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "8", "Contents/Common7/IDE/PrivateAssemblies/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "6", "PackageWithRelationships.vsix"))}"">
  <Authenticode>VsixSHA2</Authenticode>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.vsix"))}"">
  <Authenticode>VsixSHA2</Authenticode>
</FilesToSign>
"
        });
    }

    [Fact]
    public void VsixPackage_WithSpaces()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("TestSpaces.vsix"), "123"),
            new ItemToSign(GetResourcePath("PackageWithRelationships.vsix"), "123")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'PackageWithRelationships.vsix' Certificate='VsixSHA2'",
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",                            
            "File 'TestSpaces.vsix' Certificate='VsixSHA2'"
        },
        new[]
        {
            $"{Path.Combine(_tmpDir, "ContainerSigning", "4", "PackageWithRelationships.vsix")} -> {Path.Combine(_tmpDir, "PackageWithRelationships.vsix")}"
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "6", "Contents/Common7/IDE/PrivateAssemblies/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "10", "Team%20Tools/Dynamic Code Coverage/net461/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "11", "Team%20Tools/Dynamic Code Coverage/netstandard2.0/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "4", "PackageWithRelationships.vsix"))}"">
  <Authenticode>VsixSHA2</Authenticode>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "TestSpaces.vsix"))}"">
  <Authenticode>VsixSHA2</Authenticode>
</FilesToSign>
"
        });
    }

    [Fact]
    public void VsixPackage_DuplicateVsixBefore()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("PackageWithRelationships.vsix")),
            new ItemToSign(GetResourcePath("test.vsix"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'PackageWithRelationships.vsix' Certificate='VsixSHA2'",
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'test.vsix' Certificate='VsixSHA2'",
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "Contents/Common7/IDE/PrivateAssemblies/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "7", "lib/net461/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "8", "lib/netstandard2.0/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "PackageWithRelationships.vsix"))}"">
  <Authenticode>VsixSHA2</Authenticode>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.vsix"))}"">
  <Authenticode>VsixSHA2</Authenticode>
</FilesToSign>
"
        });
    }

    [Fact]
    public void VsixPackage_DuplicateVsixBeforeAndAfter()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("PackageWithRelationships.vsix", relativePath: "A"), "123"),
            new ItemToSign(GetResourcePath("test.vsix"), "123"),
            new ItemToSign(GetResourcePath("PackageWithRelationships.vsix", relativePath: "B"), "123")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'PackageWithRelationships.vsix' Certificate='VsixSHA2'",
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'test.vsix' Certificate='VsixSHA2'",
        },
        new[]
        {
            $"{Path.Combine(_tmpDir, "A", "PackageWithRelationships.vsix")} -> {Path.Combine(_tmpDir, "B", "PackageWithRelationships.vsix")}"
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "Contents/Common7/IDE/PrivateAssemblies/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "7", "lib/net461/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "8", "lib/netstandard2.0/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "A", "PackageWithRelationships.vsix"))}"">
  <Authenticode>VsixSHA2</Authenticode>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "test.vsix"))}"">
  <Authenticode>VsixSHA2</Authenticode>
</FilesToSign>
"
        });
    }

    [Fact]
    public void VsixPackageWithRelationships()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("PackageWithRelationships.vsix"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'PackageWithRelationships.vsix' Certificate='VsixSHA2'"
        });

        ValidateGeneratedProject(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "ContainerSigning", "2", "Contents/Common7/IDE/PrivateAssemblies/ProjectOne.dll"))}"">
  <Authenticode>3PartySHA2</Authenticode>
  <StrongName>ArcadeStrongTest</StrongName>
</FilesToSign>",

$@"
<FilesToSign Include=""{Uri.EscapeDataString(Path.Combine(_tmpDir, "PackageWithRelationships.vsix"))}"">
  <Authenticode>VsixSHA2</Authenticode>
</FilesToSign>"
        });
    }

    [Fact]
    public void ZeroLengthFilesShouldNotBeSigned()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("ZeroLengthPythonFile.py"))
        };
        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();
        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("ZeroLengthPythonFile.py"), new FileSignInfoEntry("3PartySHA2") }
        };
        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, Array.Empty<string>());
    }

    [Fact]
    public void CheckFileExtensionSignInfo()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(CreateTestResource("dynalib.dylib"), "123"),
            new ItemToSign(CreateTestResource("javatest.jar"), "123"),
            new ItemToSign(CreateTestResource("power.ps1"), "123"),
            new ItemToSign(CreateTestResource("powerc.psc1"), "123"),
            new ItemToSign(CreateTestResource("powerd.psd1"), "123"),
            new ItemToSign(CreateTestResource("powerm.psm1"), "123"),
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'dynalib.dylib' Certificate='DylibCertificate'",
            "File 'javatest.jar' Certificate='JARCertificate'",
            "File 'power.ps1' Certificate='PSCertificate'",
            "File 'powerc.psc1' Certificate='PSCCertificate'",
            "File 'powerd.psd1' Certificate='PSDCertificate'",
            "File 'powerm.psm1' Certificate='PSMCertificate'",
        });
    }

    [Fact]
    public void ValidateParseFileExtensionEntriesForSameCollisionPriorityIdFails()
    {
        var fileExtensionSignInfo = new List<ITaskItem>();

        // Validate that multiple entries will collide and fail
        fileExtensionSignInfo.Add(new TaskItem(".ps1", new Dictionary<string, string>
        {
            { "CertificateName", "PS1Certificate" },
            { "CollisionPriorityId", "123" }
        }));
        fileExtensionSignInfo.Add(new TaskItem(".ps1", new Dictionary<string, string>{
            { "CertificateName", "None" },
            { "CollisionPriorityId", "123" }
        }));

        runTask(fileExtensionSignInfo: fileExtensionSignInfo.ToArray()).Should().BeFalse();
    }

    [Fact]
    public void ValidateParseFileExtensionEntriesForDifferentCollisionPriorityIdSucceeds()
    {
        var fileExtensionSignInfo = new List<ITaskItem>();

        // Validate that multiple entries will collide and fail
        fileExtensionSignInfo.Add(new TaskItem(".ps1", new Dictionary<string, string>
        {
            { "CertificateName", "PS1Certificate" },
            { "CollisionPriorityId", "123" }
        }));
        fileExtensionSignInfo.Add(new TaskItem(".ps1", new Dictionary<string, string>{
            { "CertificateName", "None" }
        }));
        fileExtensionSignInfo.Add(new TaskItem(".ps1", new Dictionary<string, string>
        {
            { "CertificateName", "PS1Certificate" },
            { "CollisionPriorityId", "456" }
        }));

        runTask(fileExtensionSignInfo: fileExtensionSignInfo.ToArray()).Should().BeTrue();
    }

    [Fact]
    public void ValidateParseFileExtensionEntriesForTarGzExtensionPasses()
    {
        var fileExtensionSignInfo = new List<ITaskItem>();

        fileExtensionSignInfo.Add(new TaskItem(".tar.gz", new Dictionary<string, string>
        {
            { "CertificateName", "None" }
        }));

        runTask(fileExtensionSignInfo: fileExtensionSignInfo.ToArray()).Should().BeTrue();
    }

    [Fact]
    public void ValidateParseFileExtensionEntriesForSymbolsNupkgExtensionPasses()
    {
        var fileExtensionSignInfo = new List<ITaskItem>();

        fileExtensionSignInfo.Add(new TaskItem(".nupkg", new Dictionary<string, string>
        {
            { "CertificateName", "NuGet" }
        }));
        fileExtensionSignInfo.Add(new TaskItem(".symbols.nupkg", new Dictionary<string, string>
        {
            { "CertificateName", "None" }
        }));

        runTask(fileExtensionSignInfo: fileExtensionSignInfo.ToArray()).Should().BeTrue();
    }

    // Given:
    // - "SameFiles1.zip" contains "Simple1.exe" and "Simple2.exe"
    // - "SameFiles2.zip" contains "Simple1.exe"
    // - "Simple1.exe" and "Simple2.exe" have identical contents
    // This test shows that:
    // - even though Simple1 and Simple2 have identical contents, they are treated as unique files
    // - Simple1 from SameFiles1.zip and Simple1 from SameFiles2.zip are treated as the same files because they have the
    //   same content and the same name
    [Fact]
    public void FilesAreUniqueByName()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("SameFiles1.zip"), "123"),
            new ItemToSign(GetResourcePath("SameFiles2.zip"), "123"),
        };

        ValidateFileSignInfos(itemsToSign, new Dictionary<string, List<SignInfo>>(), new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>(), s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'Simple1.exe' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='Microsoft400'",
            "File 'Simple2.exe' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='Microsoft400'",
            "File 'SameFiles1.zip'",
            "File 'SameFiles2.zip'",
        },
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "0", "Simple1.exe")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "1", "Simple2.exe")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''."
        });
    }

    /// <summary>
    /// This test is intended to validate that the argument parsing which occurs
    /// in the SignToolTask class are properly parsed before they are passed
    /// to sign tool.
    /// </summary>
    [Fact]
    public void ValidateSignToolTaskParsing()
    {
        // List of files to be considered for signing
        var itemsToSign = new ITaskItem[]
        {
            // Unsigned package
            new TaskItem(GetResourcePath("ContainerOne.1.0.0.nupkg"), new Dictionary<string, string>
            {
                { SignToolConstants.CollisionPriorityId, "123" }
            }),
            // Signed pe file
            new TaskItem(GetResourcePath("SignedLibrary.dll"), new Dictionary<string, string>
            {
                { SignToolConstants.CollisionPriorityId, "123" }
            }),
            // Sign a test.zip
            new TaskItem(GetResourcePath("test.zip"), new Dictionary<string, string>
            {
                { SignToolConstants.CollisionPriorityId, "123" }
            })
        };

        var strongNameSignInfo = new ITaskItem[]
        {
            new TaskItem("ArcadeStrongTest", new Dictionary<string, string>
            {
                { "CertificateName", "3PartySHA2" },
                { "PublicKeyToken", "581d91ccdfc4ea9c" },
                { "CollisionPriorityId", "123" }
            })
        };

        // Overriding file signing information
        var fileSignInfo = new ITaskItem[]
        {
            new TaskItem("ProjectOne.dll", new Dictionary<string, string>
            {
                { "TargetFramework", ".NETStandard,Version=v2.0" },
                { "CertificateName", "OverrideCertificateName" },
                { "PublicKeyToken", "581d91ccdfc4ea9c" },
                { "CollisionPriorityId", "123" }
            }),
            new TaskItem("SignedLibrary.dll", new Dictionary<string, string>
            {
                { "TargetFramework", ".NETCoreApp,Version=v2.0" },
                { "CertificateName", "DualSignCertificate" },
                { "PublicKeyToken", "31bf3856ad364e35" },
                { "CollisionPriorityId", "123" }
            }),
            new TaskItem("test.zip", new Dictionary<string, string>
            {
                { "CertificateName", "DetachedArchiveCert" },
                { "CollisionPriorityId", "123" }
            })
        };

        // Enable dual signing for signed library
        var certificatesSignInfo = new ITaskItem[]
        {
            new TaskItem("DualSignCertificate", new Dictionary<string, string>
            {
                { "DualSigningAllowed", "true" },
                { "CollisionPriorityId", "123" }
            }),
            new TaskItem("MacDeveloperHardenWithNotarization", new Dictionary<string, string>
            {
                { "MacCertificate", "MacDeveloperHarden" },
                { "MacNotarizationAppName", "com.microsoft.dotnet" },
                { "CollisionPriorityId", "123" }
            }),
            new TaskItem("DetachedArchiveCert", new Dictionary<string, string>
            {
                { "SupportsDetachedSignature", "true" }
            }),
        };

        var task = new SignToolTask
        {
            BuildEngine = new FakeBuildEngine(_output),
            ItemsToSign = itemsToSign,
            StrongNameSignInfo = strongNameSignInfo,
            FileExtensionSignInfo = s_fileExtensionSignInfoPostBuild,
            FileSignInfo = fileSignInfo,
            CertificatesSignInfo = certificatesSignInfo,
            LogDir = "LogDir",
            TempDir = "TempDir",
            DryRun = true,
            DotNetPath = CreateTestResource("dotnet.fake"),
            MicroBuildCorePath = "MicroBuildCorePath",
            DoStrongNameCheck = false,
            SNBinaryPath = null,
            PkgToolPath = s_pkgToolPath,
        };

        task.Execute().Should().BeTrue();

        var expected = new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='OverrideCertificateName' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.1.0.0.nupkg' Certificate='NuGet'",
            "File 'SignedLibrary.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='DualSignCertificate'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'Nested.NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'Nested.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'test.zip' Certificate='DetachedArchiveCert'"
        };
        task.ParsedSigningInput.FilesToSign.Select(f => f.ToString()).Should().BeEquivalentTo(expected);
    }

    private bool runTask(ITaskItem[] itemsToSign = null, ITaskItem[] strongNameSignInfo = null, ITaskItem[] fileExtensionSignInfo = null)
    {
        var task = new SignToolTask
        {
            BuildEngine = new FakeBuildEngine(_output),
            ItemsToSign = itemsToSign ?? Array.Empty<ITaskItem>(),
            StrongNameSignInfo = strongNameSignInfo ?? Array.Empty<ITaskItem>(),
            FileExtensionSignInfo = fileExtensionSignInfo ?? Array.Empty<ITaskItem>(),
            LogDir = "LogDir",
            TempDir = "TempDir",
            DryRun = true,
            DotNetPath = CreateTestResource("dotnet.fake"),
            DoStrongNameCheck = false,
            SNBinaryPath = null,
        };

        return task.Execute();
    }

    [Fact]
    public void ValidateAppendingCertificate()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("SignedLibrary.dll")),
        };

        const string dualCertName = "DualCertificateName";
        var additionalCertInfo = new Dictionary<string, List<AdditionalCertificateInformation>>()
        {
            {dualCertName, new List<AdditionalCertificateInformation>(){new AdditionalCertificateInformation() { DualSigningAllowed = true } } },
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "31bf3856ad364e35", new List<SignInfo>{ new SignInfo(certificate: dualCertName, strongName: null) } }
        };

        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            $"File 'SignedLibrary.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='{dualCertName}'",
        },
        additionalCertificateInfo: additionalCertInfo);
    }

    [Fact]
    public void ValidateCertNotAppendedWithNonMatchingCollisionId()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("SignedLibrary.dll")),
        };

        const string dualCertName = "DualCertificateName";
        var additionalCertInfo = new Dictionary<string, List<AdditionalCertificateInformation>>()
        {
            { dualCertName, new List<AdditionalCertificateInformation>(){new AdditionalCertificateInformation()
            {
                DualSigningAllowed = true,
                CollisionPriorityId = "123"
            } } },
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "31bf3856ad364e35", new List<SignInfo>{ new SignInfo(certificate: dualCertName, strongName: null) } }
        };

        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new string[] { }, additionalCertificateInfo: additionalCertInfo);
    }

    [Fact]
    public void PackageWithZipFile()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign( GetResourcePath("PackageWithZip.nupkg"), "123")
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'test.zip'",
            "File 'PackageWithZip.nupkg' Certificate='NuGet'",
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "2", "NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''."
        }*/);
    }

    [Fact]
    public void NestedZipFile()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign( GetResourcePath("NestedZip.zip"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'InnerZipFile.zip'",
            "File 'Mid.SOS.NETCore.dll' TargetFramework='.NETCoreApp,Version=v1.0' Certificate='Microsoft400'",
            "File 'MidNativeLibrary.dll' Certificate='Microsoft400'",
            "File 'NestedZip.zip'",
        }/*,
        Reenable after https://github.com/dotnet/arcade/issues/10293,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "0", "NativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "4", "MidNativeLibrary.dll")}' with Microsoft certificate 'Microsoft400'. The library is considered 3rd party library due to its copyright: ''."
        }*/);
    }

    [Fact]
    public void SpecificFileSignInfos()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(CreateTestResource("test.jar"), "123"),
            new ItemToSign(CreateTestResource("test.ps1"), "123"),
            new ItemToSign(CreateTestResource("test.psd1"), "123"),
            new ItemToSign(CreateTestResource("test.psm1"), "123"),
            new ItemToSign(CreateTestResource("test.psc1"), "123"),
            new ItemToSign(CreateTestResource("test.dylib"), "123"),
            new ItemToSign(GetResourcePath("EmptyPKT.dll"), "123"),
            new ItemToSign(GetResourcePath("test.vsix"), "123"),
            new ItemToSign(GetResourcePath("Simple.nupkg"), "123"),
            // This symbols nupkg has the same hash as Simple.nupkg.
            // It should still get signed with a different signature.
            new ItemToSign(GetResourcePath("Simple.symbols.nupkg"), "123"),
            // A few extra interesting cases. This has no file extension
            new ItemToSign(GetResourcePath("filewithoutextension"), "123"),
            // This will be marked as not having any cert.
            new ItemToSign(GetResourcePath("SPCNoPKT.dll"), "123"),
            // This will be marked to have hardening and notarization
            new ItemToSign(GetResourcePath("Simple.exe"), "1234")
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo> {new SignInfo(certificate: "ArcadeCertTest", strongName: "StrongNameValue", collisionPriorityId: "123") } },
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("test.jar", collisionPriorityId: "123"), new FileSignInfoEntry("JARCertificate") },
            { new ExplicitSignInfoKey("test.ps1", collisionPriorityId: "123"), new FileSignInfoEntry("PS1Certificate") },
            { new ExplicitSignInfoKey("test.psd1", collisionPriorityId: "123"), new FileSignInfoEntry("PSD1Certificate") },
            { new ExplicitSignInfoKey("test.psm1", collisionPriorityId: "123"), new FileSignInfoEntry("PSM1Certificate") },
            { new ExplicitSignInfoKey("test.psc1", collisionPriorityId: "123"), new FileSignInfoEntry("PSC1Certificate") },
            { new ExplicitSignInfoKey("test.dylib", collisionPriorityId: "123"), new FileSignInfoEntry("DYLIBCertificate") },
            { new ExplicitSignInfoKey("EmptyPKT.dll", collisionPriorityId: "123"), new FileSignInfoEntry("DLLCertificate") },
            { new ExplicitSignInfoKey("test.vsix", collisionPriorityId: "123"), new FileSignInfoEntry("VSIXCertificate") },
            { new ExplicitSignInfoKey("PackageWithRelationships.vsix", collisionPriorityId: "123"), new FileSignInfoEntry("VSIXCertificate2") },
            { new ExplicitSignInfoKey("Simple.dll", collisionPriorityId: "123"), new FileSignInfoEntry("DLLCertificate2") },
            { new ExplicitSignInfoKey("Simple.nupkg", collisionPriorityId: "123"), new FileSignInfoEntry("NUPKGCertificate") },
            { new ExplicitSignInfoKey("Simple.symbols.nupkg", collisionPriorityId: "123"), new FileSignInfoEntry("NUPKGCertificate2") },
            { new ExplicitSignInfoKey("ProjectOne.dll", "581d91ccdfc4ea9c", ".NETFramework,Version=v4.6.1", "123"), new FileSignInfoEntry("DLLCertificate3") },
            { new ExplicitSignInfoKey("ProjectOne.dll", "581d91ccdfc4ea9c", ".NETStandard,Version=v2.0", "123"), new FileSignInfoEntry("DLLCertificate4") },
            { new ExplicitSignInfoKey("ProjectOne.dll", "581d91ccdfc4ea9c", ".NETCoreApp,Version=v2.0", "123"), new FileSignInfoEntry("DLLCertificate5") },
            { new ExplicitSignInfoKey("filewithoutextension", collisionPriorityId: "123"), new FileSignInfoEntry("MacDeveloperHarden") },
            { new ExplicitSignInfoKey("SPCNoPKT.dll", collisionPriorityId: "123"), new FileSignInfoEntry("None") },
            { new ExplicitSignInfoKey("Simple.exe", collisionPriorityId: "1234"), new FileSignInfoEntry("MacDeveloperHardenWithNotarization") },
        };

        // Set up the cert to allow for signing and notarization.
        var certificatesSignInfo = new Dictionary<string, List<AdditionalCertificateInformation>>()
        {
            {  "MacDeveloperHardenWithNotarization",
                new List<AdditionalCertificateInformation>() {
                    new AdditionalCertificateInformation() { MacNotarizationAppName = "dotnet", MacSigningOperation = "MacDeveloperHarden" }
                }
            }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'test.jar' Certificate='JARCertificate'",
            "File 'test.ps1' Certificate='PS1Certificate'",
            "File 'test.psd1' Certificate='PSD1Certificate'",
            "File 'test.psm1' Certificate='PSM1Certificate'",
            "File 'test.psc1' Certificate='PSC1Certificate'",
            "File 'test.dylib' Certificate='DYLIBCertificate'",
            "File 'EmptyPKT.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='DLLCertificate'",
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='DLLCertificate3' StrongName='StrongNameValue'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='DLLCertificate4' StrongName='StrongNameValue'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='DLLCertificate5' StrongName='StrongNameValue'",
            "File 'PackageWithRelationships.vsix' Certificate='VSIXCertificate2'",
            "File 'test.vsix' Certificate='VSIXCertificate'",
            "File 'Simple.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='DLLCertificate2'",
            "File 'Simple.nupkg' Certificate='NUPKGCertificate'",
            "File 'Simple.symbols.nupkg' Certificate='NUPKGCertificate2'",
            "File 'filewithoutextension' Certificate='MacDeveloperHarden'",
            "File 'Simple.exe' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='MacDeveloperHarden' NotarizationAppName='dotnet'",
        },
        additionalCertificateInfo: certificatesSignInfo,
        expectedWarnings: new[]
        {
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "EmptyPKT.dll")}' with Microsoft certificate 'DLLCertificate'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "8", "lib/net461/ProjectOne.dll")}' with Microsoft certificate 'DLLCertificate3'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "9", "lib/netstandard2.0/ProjectOne.dll")}' with Microsoft certificate 'DLLCertificate4'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "15", "Contents/Common7/IDE/PrivateAssemblies/ProjectOne.dll")}' with Microsoft certificate 'DLLCertificate5'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "ContainerSigning", "22", "Simple.dll")}' with Microsoft certificate 'DLLCertificate2'. The library is considered 3rd party library due to its copyright: ''.",
            $@"SIGN004: Signing 3rd party library '{Path.Combine(_tmpDir, "Simple.exe")}' with Microsoft certificate 'MacDeveloperHarden'. The library is considered 3rd party library due to its copyright: ''."
        });
    }

    [Fact]
    public void ExecutableTypeFileSignInfos()
    {
        // Create test executables with different formats
        var peFile = GetResourcePath("windows-exe.exe");
        var elfFile = GetResourcePath("linux-elf");
        var machoFile = GetResourcePath("macos-macho");

        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(peFile, "123"),
            new ItemToSign(elfFile, "123"),
            new ItemToSign(machoFile, "123")
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();

        // File-specific signing information with ExecutableType
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("windows-exe.exe", executableType: ExecutableType.PE, collisionPriorityId: "123"), new FileSignInfoEntry("WindowsCertificate") },
            { new ExplicitSignInfoKey("linux-elf", executableType: ExecutableType.ELF, collisionPriorityId: "123"), new FileSignInfoEntry("LinuxCertificate") },
            { new ExplicitSignInfoKey("macos-macho", executableType: ExecutableType.MachO, collisionPriorityId: "123"), new FileSignInfoEntry("MacDeveloperHarden") },
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfo, new[]
        {
            "File 'windows-exe.exe' Certificate='WindowsCertificate'",
            "File 'linux-elf' Certificate='LinuxCertificate'",
            "File 'macos-macho' Certificate='MacDeveloperHarden'",
        });
    }

    [Fact]
    public void SkipMachOFilesSignedByMicrosoft()
    {
        const string Microsoft = "Developer ID Application: Microsoft Corporation (UBF8T346G9)";

        var itemsToSign = new List<ItemToSign>()
        {
            CreateMachO("microsoft.dylib", Microsoft),
            CreateMachO("thirdparty.dylib", "Developer ID Application: Contoso (ABCDE12345)"),
            CreateMachO("adhoc.dylib", signer: null),
            CreateMachO("modified.dylib", Microsoft, file => file[24]++),
            CreateMachO("modifieddirectory.dylib", Microsoft, file => file[88]++),
            CreateMachO("invalidlength.dylib", Microsoft, file => file.AsSpan(156, 4).Clear()),
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>();
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'thirdparty.dylib' Certificate='DylibCertificate'",
            "File 'adhoc.dylib' Certificate='DylibCertificate'",
            "File 'modified.dylib' Certificate='DylibCertificate'",
            "File 'modifieddirectory.dylib' Certificate='DylibCertificate'",
            "File 'invalidlength.dylib' Certificate='DylibCertificate'",
        });
    }

    [Fact]
    public void ModifiedMachOSignatureIsNotSigned()
    {
        const string Microsoft = "Developer ID Application: Microsoft Corporation (UBF8T346G9)";

        // The signature starts at offset 48 with its magic number, length and blob count. The index of the blobs follows.
        var modifications = new Dictionary<string, Action<byte[]>>()
        {
            { "magic", file => file[48]++ },
            { "length", file => file.AsSpan(52, 4).Clear() },
            { "requirements", file => file[48 + BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(80)) + 8]++ },
            { "entitlements", file => file[48 + BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(88)) + 8]++ },
            { "removedblob", file => file[59]-- },
            { "renamedblob", file => BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(84), 0x1000) },
        };

        VerifySignatures.IsSignedMachO(CreateMachO("unmodified", Microsoft, specialSlots: true).FullPath).Should().Be(SigningStatus.Signed);
        foreach (var (name, modify) in modifications)
        {
            VerifySignatures.IsSignedMachO(CreateMachO(name, Microsoft, modify, specialSlots: true).FullPath).Should().NotBe(SigningStatus.Signed, name);
        }
    }

    [Theory]
    [InlineData(36)]
    [InlineData(37)]
    [InlineData(38)]
    [InlineData(39)]
    public void TruncatedMachOCodeDirectoryIsNotSigned(int length)
    {
        const string Microsoft = "Developer ID Application: Microsoft Corporation (UBF8T346G9)";
        var file = CreateMachO($"truncated{length}.dylib", Microsoft, codeDirectoryLength: length);
        Assert.NotEqual(SigningStatus.Signed, VerifySignatures.IsSignedMachO(file.FullPath));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(180, true)]
    [InlineData(-180, true)]
    [InlineData(181, false)]
    [InlineData(-181, false)]
    [InlineData(null, false)]
    public void MachOWithWrongTimestampIsNotSigned(int? timestampOffset, bool isSigned)
    {
        const string Microsoft = "Developer ID Application: Microsoft Corporation (UBF8T346G9)";
        var file = CreateMachO("timestamp.dylib", Microsoft, timestampOffset: timestampOffset);
        Assert.Equal(isSigned ? SigningStatus.Signed : SigningStatus.NotSigned, VerifySignatures.IsSignedMachO(file.FullPath));
    }

    /// <summary>
    /// Creates a minimal Mach-O file with a code signature. Without a signer, the signature is ad-hoc. The offset is the
    /// number of seconds between the signing time and the timestamp. If it's null, there is no timestamp.
    /// </summary>
    private ItemToSign CreateMachO(string name, string signer, Action<byte[]> modifyAfterSigning = null, bool specialSlots = false, int codeDirectoryLength = 0, int? timestampOffset = 0)
    {
        const int CodeSize = 48;
        const int SignatureSize = 4096;

        // 64-bit header and a single load command, LC_CODE_SIGNATURE, that points to the data after it
        byte[] code = GetBytes(bigEndian: false, 0xFEEDFACF, 0x0100000C, 0, 6, 1, 16, 0, 0, 0x1D, 16, CodeSize, SignatureSize);

        // The first slot has the hash of an embedded Info.plist. It has no blob, because it's part of the code.
        byte[] requirements = GetBytes(bigEndian: true, 0xFADE0C01, 12, 1);
        byte[] entitlements = GetBytes(bigEndian: true, 0xFADE7171, 12, 1);
        byte[] specialHashes = specialSlots
            ? [.. SHA256.HashData(entitlements), .. new byte[64], .. SHA256.HashData(requirements), .. SHA256.HashData([1])]
            : [];
        int hashOffset = 44 + specialHashes.Length;
        byte[] codeDirectory = [.. GetBytes(bigEndian: true, 0xFADE0C02, (uint)(hashOffset + 32), 0x20100, 0, (uint)hashOffset, 0, specialSlots ? 5u : 0u, 1, CodeSize, 0x2002000C, 0), .. specialHashes, .. SHA256.HashData(code)];
        if (codeDirectoryLength != 0)
        {
            Array.Resize(ref codeDirectory, codeDirectoryLength);
            BinaryPrimitives.WriteInt32BigEndian(codeDirectory.AsSpan(4), codeDirectoryLength);
        }

        byte[] cms = [];
        if (signer != null)
        {
            using var key = RSA.Create(2048);
            using var certificate = new CertificateRequest($"CN={signer}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
                .CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
            var signingTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var cmsSigner = new CmsSigner(certificate) { IncludeOption = X509IncludeOption.EndCertOnly };
            cmsSigner.SignedAttributes.Add(new Pkcs9SigningTime(signingTime));
            if (timestampOffset != null)
            {
                byte[] token = CreateTimestampToken(certificate, signingTime.AddSeconds(timestampOffset.Value));
                cmsSigner.UnsignedAttributes.Add(new AsnEncodedData("1.2.840.113549.1.9.16.2.14", token));
            }

            var signedCms = new SignedCms(new ContentInfo(codeDirectory), detached: true);
            signedCms.ComputeSignature(cmsSigner);
            cms = signedCms.Encode();
        }

        // The code signature starts with an index of its blobs.
        int blobCount = specialSlots ? 4 : 2;
        int directoryOffset = 12 + blobCount * 8;
        int cmsOffset = directoryOffset + codeDirectory.Length;
        int requirementsOffset = cmsOffset + 8 + cms.Length;
        int entitlementsOffset = requirementsOffset + requirements.Length;
        int signatureLength = specialSlots ? entitlementsOffset + entitlements.Length : requirementsOffset;
        byte[] file =
        [
            .. code,
            .. GetBytes(bigEndian: true, 0xFADE0CC0, (uint)signatureLength, (uint)blobCount, 0, (uint)directoryOffset, 0x10000, (uint)cmsOffset),
            .. (specialSlots ? GetBytes(bigEndian: true, 2, (uint)requirementsOffset, 5, (uint)entitlementsOffset) : []),
            .. codeDirectory,
            .. GetBytes(bigEndian: true, 0xFADE0B01, (uint)(8 + cms.Length)),
            .. cms,
            .. (specialSlots ? requirements : []),
            .. (specialSlots ? entitlements : []),
        ];
        Array.Resize(ref file, CodeSize + SignatureSize);
        modifyAfterSigning?.Invoke(file);

        string path = Path.Combine(_tmpDir, name);
        File.WriteAllBytes(path, file);
        return new ItemToSign(path, "123");

        static byte[] GetBytes(bool bigEndian, params uint[] values)
            => values.SelectMany(value => BitConverter.GetBytes(bigEndian ? BinaryPrimitives.ReverseEndianness(value) : value)).ToArray();

        static byte[] CreateTimestampToken(X509Certificate2 certificate, DateTimeOffset time)
        {
            var info = new Rfc3161TimestampTokenInfo(new Oid("1.2.3"), new Oid("2.16.840.1.101.3.4.2.1"), new byte[32], new byte[] { 1 }, time);

            // The token needs an attribute with the hash of its certificate, which is nested in three DER sequences.
            byte[] certificateId = [0x30, 38, 0x30, 36, 0x30, 34, 0x04, 32, .. SHA256.HashData(certificate.RawData)];
            var signer = new CmsSigner(certificate) { IncludeOption = X509IncludeOption.None };
            signer.SignedAttributes.Add(new AsnEncodedData("1.2.840.113549.1.9.16.2.47", certificateId));

            var token = new SignedCms(new ContentInfo(new Oid("1.2.840.113549.1.9.16.1.4"), info.Encode()));
            token.ComputeSignature(signer);
            return token.Encode();
        }
    }

    [Fact]
    public void GetExecutableType_DetectsCorrectFormats()
    {
        // Test PE file format
        var peFile = GetResourcePath("windows-exe.exe");

        Assert.Equal(ExecutableType.PE, ContentUtil.GetExecutableType(peFile));

        var elfFile = GetResourcePath("linux-elf");
        
        Assert.Equal(ExecutableType.ELF, ContentUtil.GetExecutableType(elfFile));

        // Test Mach-O file format (32-bit)
        var machoFile = GetResourcePath("macos-macho");
        
        Assert.Equal(ExecutableType.MachO, ContentUtil.GetExecutableType(machoFile));

        // Test unknown format
        var unknownFile = CreateTestResource("test_unknown");
        File.WriteAllBytes(unknownFile, new byte[] { 0x12, 0x34, 0x56, 0x78 });
        
        Assert.Equal(ExecutableType.None, ContentUtil.GetExecutableType(unknownFile));

        // Test empty file
        var emptyFile = CreateTestResource("test_empty");
        File.WriteAllBytes(emptyFile, new byte[0]);
        
        Assert.Equal(ExecutableType.None, ContentUtil.GetExecutableType(emptyFile));

        // Test a PE file is just the DOS header
        var smallPeFile = CreateTestResource("test_small_pe");
        File.WriteAllBytes(smallPeFile, new byte[] { 0x4D, 0x5A }); // Just the DOS header

        Assert.Equal(ExecutableType.None, ContentUtil.GetExecutableType(smallPeFile));

        // Test a PE file that doesn't have a full PE header (no offset)
        var incompletePeFile = CreateTestResource("test_incomplete_pe");
        File.WriteAllBytes(incompletePeFile, new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00 }); // DOS header with no PE header

        Assert.Equal(ExecutableType.None, ContentUtil.GetExecutableType(incompletePeFile));
    }

    [Theory]
    [MemberData(nameof(GetSignableExtensions))]
    public void MissingCertificateName(string extension)
    {
        var needContent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".dll", "EmptyPKT.dll" },
            { ".vsix", "Simple.vsix" },
            { ".nupkg", "Simple.nupkg" },
            { ".exe", "Simple.exe" },
            { ".deb", "test.deb" }
        };

        var task = new SignToolTask { BuildEngine = new FakeBuildEngine() };

        var inputFilePath = needContent.TryGetValue(extension, out var resourcePath) ?
            GetResourcePath(resourcePath) :
            CreateTestResource("test" + extension);
        
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(inputFilePath)
        };

        new Configuration(_tmpDir,
            itemsToSign,
            new Dictionary<string, List<SignInfo>>(),
            new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>(),
            new Dictionary<string, List<SignInfo>>(),
            new(),
            null,
            pkgToolPath: s_pkgToolPath,
            snPath: s_snPath,
            task.Log)
            .GenerateListOfFiles();

        task.Log.HasLoggedErrors.Should().BeTrue();
    }

    [Theory]
    [MemberData(nameof(GetSignableExtensions))]
    public void MissingCertificateNameButExtensionIsIgnored(string extension)
    {
        //  test.deb contains symbolic links which aren't supported on windows.
        if (extension == ".deb" && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        var needContent = new Dictionary<string, (string, string[])>(StringComparer.OrdinalIgnoreCase)
        {
            { ".dll", ("EmptyPKT.dll", []) },
            { ".vsix", ("Simple.vsix", []) },
            { ".nupkg", ("Simple.nupkg", []) },
            { ".exe", ("Simple.exe", []) },
            { ".deb", ("test.deb", [".dll"]) }
        };

        var task = new SignToolTask { BuildEngine = new FakeBuildEngine() };

        needContent.TryGetValue(extension, out (string ResourcePath, string[] AdditionalExtensions) value);
        var inputFilePath = value.ResourcePath != null ?
            GetResourcePath(value.ResourcePath) :
            CreateTestResource("test" + extension);

        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(inputFilePath)
        };

        var extensionSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { extension, new List<SignInfo> { SignInfo.Ignore } }
        };

        foreach (var additionalExtension in value.AdditionalExtensions ?? [])
        {
            extensionSignInfo.Add(additionalExtension, new List<SignInfo> { SignInfo.Ignore });
        }

        new Configuration(_tmpDir,
            itemsToSign,
            new Dictionary<string, List<SignInfo>>(),
            new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>(),
            extensionSignInfo,
            new(),
            null,
            pkgToolPath: s_pkgToolPath,
            snPath: s_snPath,
            task.Log)
            .GenerateListOfFiles();

        task.Log.HasLoggedErrors.Should().BeFalse();
    }

    [Fact]
    public void CrossGeneratedLibraryWithoutPKT()
    {
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("SPCNoPKT.dll"), "123")
        };

        ValidateFileSignInfos(
            itemsToSign, 
            new Dictionary<string, List<SignInfo>>(), 
            new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>(), 
            s_fileExtensionSignInfoWithCollisionId, 
            new string[0]);

        ValidateGeneratedProject(
            itemsToSign, 
            new Dictionary<string, List<SignInfo>>(), 
            new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>(), 
            s_fileExtensionSignInfoWithCollisionId, 
            new string[0]);
    }

    /// <summary>
    /// Verify that running the wixpack returns passing result and that the expected output file
    /// is created, or a negative result if the wix tool fails.
    /// </summary>
    [WindowsOnlyTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "SkipWhenLiveUnitTesting")]
    public void RunWixToolRunsOrFailsProperly(bool deleteWxsBeforeRunningTool)
    {
        var task = new SignToolTask { BuildEngine = new FakeBuildEngine() };

        const string expectedExe = "MsiBootstrapperModernWix.exe";
        const string wixPack = "MsiBootstrapperModernWix.exe.wixpack.zip";
        var wixToolsPath = GetWixToolPath();
        var wixpackPath = GetResourcePath(wixPack);
        var tempDir = Path.GetTempPath();
        string workingDir = Path.Combine(tempDir, "extract", Guid.NewGuid().ToString());
        string outputDir = Path.Combine(tempDir, "output", Guid.NewGuid().ToString());
        string createFileName = Path.Combine(workingDir, "create.cmd");
        string outputFileName = Path.Combine(outputDir, expectedExe);
        Directory.CreateDirectory(outputDir);

        try
        {
            // Unzip the wixpack zip, run the tool, and check the exit code
            ZipFile.ExtractToDirectory(wixpackPath, workingDir);

            if (deleteWxsBeforeRunningTool)
            {
                File.Delete(Path.Combine(workingDir, "bundle.wxs"));
            }

            BatchSignUtil.RunWixTool(createFileName, outputDir, workingDir, wixToolsPath, task.Log).Should().Be(!deleteWxsBeforeRunningTool);
            File.Exists(outputFileName).Should().Be(!deleteWxsBeforeRunningTool);
        }
        finally
        {
            Directory.Delete(workingDir, true);
            Directory.Delete(outputDir, true);
        }
    }

    /// <summary>
    /// Run a wix tool, but with an empty wix path.
    /// </summary>
    [Fact]
    public void RunWixToolThrowsErrorIfNoWixToolsProvided()
    {
        var fakeBuildEngine = new FakeBuildEngine();
        var task = new SignToolTask { BuildEngine = fakeBuildEngine };

        BatchSignUtil.RunWixTool("create.cmd", "foodir", "bardir", null, task.Log).Should().BeFalse();
        task.Log.HasLoggedErrors.Should().BeTrue();
        fakeBuildEngine.LogErrorEvents.Should().Contain(e => e.Message.Contains("WixToolsPath must be defined to run WiX tooling"));
    }

    /// <summary>
    /// If attempting to repack a wix container, but a wix path was not
    /// provided
    /// </summary>
    [Fact]
    public void RunWixToolThrowsErrorIfWixToolsProvidedButDirDoesNotExist()
    {
        const string totalWixToolDir = "totally/wix/tools";
        var fakeBuildEngine = new FakeBuildEngine();
        var task = new SignToolTask { BuildEngine = fakeBuildEngine };

        BatchSignUtil.RunWixTool("create.cmd", "foodir", "bardir", "totally/wix/tools", task.Log).Should().BeFalse();
        task.Log.HasLoggedErrors.Should().BeTrue();
        fakeBuildEngine.LogErrorEvents.Should().Contain(e => e.Message.Contains($"WixToolsPath '{totalWixToolDir}' not found."));
    }

    [Fact]
    public void MissingStrongNameSignaturesDoNotValidate()
    {
        StrongNameHelper.IsSigned(GetResourcePath("AspNetCoreCrossLib.dll")).Should().BeFalse();
        StrongNameHelper.IsSigned(GetResourcePath("CoreLibCrossARM.dll")).Should().BeFalse();
        StrongNameHelper.IsSigned(GetResourcePath("EmptyPKT.dll")).Should().BeFalse();
        StrongNameHelper.IsSigned(GetResourcePath("DelaySigned.dll")).Should().BeFalse();
        StrongNameHelper.IsSigned(GetResourcePath("ProjectOne.dll")).Should().BeFalse();
    }

    /// <summary>
    /// Add one to a byte in the input stream and write to the output stream. Both streams are left open.
    /// </summary>
    /// <param name="inputStream"></param>
    /// <param name="outputStream"></param>
    /// <param name="offset"></param>
    private void FlipBit(Stream inputStream, Stream outputStream, int offset, byte flipz)
    {
        using BinaryReader reader = new BinaryReader(inputStream, System.Text.Encoding.Default, true);
        using BinaryWriter writer = new BinaryWriter(outputStream, System.Text.Encoding.Default, true);

        // Read up to the checksum and write to the binary
        var bytesBeforeOffset = reader.ReadBytes(offset);
        writer.Write(bytesBeforeOffset);

        // Toggle a bit and write it out
        // Cast to byte explicitly to avoid writing an int.
        byte b = reader.ReadByte();
        byte f = (byte)(b ^ flipz);
        writer.Write(f);

        // Then write the read
        var bytesAfterChecksum = reader.ReadBytes((int)inputStream.Length - offset - 1);
        writer.Write(bytesAfterChecksum);

        outputStream.Position = 0;
        inputStream.Position = 0;
    }

    private void WriteBytesToLocation(Stream inputStream, Stream outputStream, int offset, uint bytez)
    {
        using BinaryReader reader = new BinaryReader(inputStream, System.Text.Encoding.Default, true);
        using BinaryWriter writer = new BinaryWriter(outputStream, System.Text.Encoding.Default, true);

        // Read up to the checksum and write to the binary
        var bytesBeforeOffset = reader.ReadBytes(offset);
        writer.Write(bytesBeforeOffset);

        // Toggle a bit and write it out
        // Cast to byte explicitly to avoid writing an int.
        writer.Write(bytez);
        // Advance the reader.
        reader.ReadUInt32();

        // Then write the read
        var bytesAfterChecksum = reader.ReadBytes((int)inputStream.Length - offset - sizeof(uint));
        writer.Write(bytesAfterChecksum);

        outputStream.Position = 0;
        inputStream.Position = 0;
    }

    /// <summary>
    /// Verify that flipbit works properly by flipping twice.
    /// </summary>
    [ConditionalFact(nameof(PlatformSupportsStrongNameAlgorithm))]
    public void NoFlipButWriteShouldVerify()
    {
        // We're going to open the file and flip a bit in the checksum
        using var inputStream = File.OpenRead(GetResourcePath("SignedLibrary.dll"));
        using MemoryStream outputStream = new();

        PEHeaders peHeaders = new PEHeaders(inputStream);
        inputStream.Position = 0;
        int checksumStart = peHeaders.PEHeaderStartOffset + Microsoft.DotNet.StrongName.Constants.ChecksumOffsetInPEHeader;
        WriteBytesToLocation(inputStream, outputStream, checksumStart, peHeaders.PEHeader.CheckSum);
        StrongNameHelper.IsSigned(outputStream).Should().BeTrue();
    }

    [Fact]
    public void IncorrectChecksumsDoNotValidate()
    {
        // We're going to open the file and flip a bit in the checksum
        using var inputStream = File.OpenRead(GetResourcePath("SignedLibrary.dll"));
        using MemoryStream outputStream = new();

        PEHeaders peHeaders = new PEHeaders(inputStream);
        inputStream.Position = 0;
        int checksumStart = peHeaders.PEHeaderStartOffset + Microsoft.DotNet.StrongName.Constants.ChecksumOffsetInPEHeader;
        WriteBytesToLocation(inputStream, outputStream, checksumStart, peHeaders.PEHeader.CheckSum ^ 0x1);
        StrongNameHelper.IsSigned(outputStream).Should().BeFalse();
    }

    // This binary has had a resource added after it was strong name. This invalidated the checksum too,
    // so we write the expected checksum.
    [ConditionalFact(nameof(PlatformSupportsStrongNameAlgorithm))]
    public void InvalidatedSNSignatureDoesNotValidate()
    {
        using var inputStream = File.OpenRead(GetResourcePath("InvalidatedStrongName.dll"));
        using MemoryStream outputStream = new();

        PEHeaders peHeaders = new PEHeaders(inputStream);
        inputStream.Position = 0;

        int checksumStart = peHeaders.PEHeaderStartOffset + Microsoft.DotNet.StrongName.Constants.ChecksumOffsetInPEHeader;
        // Write the checksum that would be expected after editing the binary.
        WriteBytesToLocation(inputStream, outputStream, checksumStart, 110286);

        StrongNameHelper.IsSigned(outputStream).Should().BeFalse();
    }

    [ConditionalFact(nameof(PlatformSupportsStrongNameAlgorithm))]
    public void ValidStrongNameSignaturesValidate()
    {
        StrongNameHelper.IsSigned(GetResourcePath("SignedLibrary.dll")).Should().BeTrue();
        StrongNameHelper.IsSigned(GetResourcePath("StrongNamedWithEcmaKey.dll")).Should().BeTrue();
    }

    [WindowsOnlyFact]
    public void ValidStrongNameSignaturesValidateWithFallback()
    {
        StrongNameHelper.IsSigned_Legacy(GetResourcePath("SignedLibrary.dll"), s_snPath).Should().BeTrue();
        StrongNameHelper.IsSigned_Legacy(GetResourcePath("StrongNamedWithEcmaKey.dll"), s_snPath).Should().BeTrue();
    }

    [ConditionalTheory(nameof(PlatformSupportsStrongNameAlgorithm))]
    [InlineData("OpenSigned.dll", "OpenSignedCorrespondingKey.snk", true)]
    [InlineData("DelaySignedWithOpen.dll", "OpenSignedCorrespondingKey.snk", false)]
    public void SigningSignsAsExpected(string file, string key, bool initiallySigned)
    {
        // Make sure this is unique
        string resourcePath = GetResourcePath(file, Guid.NewGuid().ToString());
        StrongNameHelper.IsSigned(resourcePath).Should().Be(initiallySigned);
        StrongNameHelper.Sign(resourcePath, GetResourcePath(key));
        StrongNameHelper.IsSigned(resourcePath).Should().BeTrue();

        // Legacy sn verification works on on Windows only
        StrongNameHelper.IsSigned_Legacy(resourcePath, s_snPath).Should().Be(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows));
    }

    [WindowsOnlyTheory]
    [InlineData("OpenSigned.dll", "OpenSignedCorrespondingKey.snk", true)]
    [InlineData("DelaySignedWithOpen.dll", "OpenSignedCorrespondingKey.snk", false)]
    [Trait("Category", "SkipWhenLiveUnitTesting")]
    public void SigningSignsAsExpectedWithLegacyAndVerifiesWithNonLegacy(string file, string key, bool initiallySigned)
    {
        // Make sure this is unique
        string resourcePath = GetResourcePath(file, Guid.NewGuid().ToString());
        StrongNameHelper.IsSigned_Legacy(resourcePath, s_snPath).Should().Be(initiallySigned);
        // Unset the strong name bit first
        StrongNameHelper.ClearStrongNameSignedBit(resourcePath);
        StrongNameHelper.Sign_Legacy(resourcePath, GetResourcePath(key), s_snPath).Should().BeTrue();
        StrongNameHelper.IsSigned(resourcePath).Should().BeTrue();
    }

    [Fact]
    public void CannotSignWithTheEcmaKey()
    {
        // Using stream variant so that legacy fallback doesn't swallow the exception.
        using (var inputStream = File.OpenRead(GetResourcePath("StrongNamedWithEcmaKey.dll")))
        {
            Action shouldFail = () => StrongNameHelper.Sign(inputStream, GetResourcePath("OpenSignedCorrespondingKey.snk"));
            shouldFail.Should().Throw<NotImplementedException>();
        }
    }

    [Fact]
    public void DelaySignedBinaryFailsToSignWithDifferentKey()
    {
        // Using stream variant so that legacy fallback doesn't swallow the exception.
        using (var inputStream = File.OpenRead(GetResourcePath("DelaySigned.dll")))
        {
            Action shouldFail = () => StrongNameHelper.Sign(inputStream, GetResourcePath("OpenSignedCorrespondingKey.snk"));
            shouldFail.Should().Throw<InvalidOperationException>();
        }
    }

    [Fact]
    public void ExecutableTypeValidation()
    {
        // Test valid ExecutableType values
        var task = new SignToolTask
        {
            BuildEngine = new FakeBuildEngine(),
            ItemsToSign = Array.Empty<ITaskItem>(),
            StrongNameSignInfo = Array.Empty<ITaskItem>(),
            FileSignInfo = new ITaskItem[]
            {
                new TaskItem("dotnet.exe", new Dictionary<string, string>()
                {
                    { "ExecutableType", "PE"},
                    { "CertificateName", "TestCert" }
                }),
                new TaskItem("dotnet", new Dictionary<string, string>()
                {
                    { "ExecutableType", "ELF"},
                    { "CertificateName", "TestCert" }
                }),
                new TaskItem("dotnet", new Dictionary<string, string>()
                {
                    { "ExecutableType", "MachO"},
                    { "CertificateName", "TestCert" }
                })
            },
            LogDir = "LogDir",
            TempDir = "TempDir",
            DryRun = true,
            TestSign = true,
            DotNetPath = CreateTestResource("dotnet.fake"),
            AllowEmptySignList = true
        };
        
        task.Execute().Should().BeTrue();
        task.Log.HasLoggedErrors.Should().BeFalse();

        // Test invalid ExecutableType value
        task = new SignToolTask
        {
            BuildEngine = new FakeBuildEngine(),
            ItemsToSign = Array.Empty<ITaskItem>(),
            StrongNameSignInfo = Array.Empty<ITaskItem>(),
            FileSignInfo = new ITaskItem[]
            {
                new TaskItem("test.exe", new Dictionary<string, string>()
                {
                    { "ExecutableType", "INVALID" },
                    { "CertificateName", "TestCert" }
                })
            },
            LogDir = "LogDir",
            TempDir = "TempDir", 
            DryRun = true,
            TestSign = true,
            DotNetPath = CreateTestResource("dotnet.fake"),
            AllowEmptySignList = true
        };
        
        task.Execute().Should().BeFalse();
        task.Log.HasLoggedErrors.Should().BeTrue();
    }

    [Fact]
    public void TestSignShouldNotValidateNuGetSignatures()
    {
        // Create SignToolArgs for test signing
        var testSignArgs = new SignToolArgs(
            tempPath: _tmpDir,
            microBuildCorePath: "MockPath",
            testSign: true,  // This is the key - TestSign should be true
            dotnetPath: "MockDotNetPath",
            msbuildVerbosity: "quiet",
            logDir: "MockLogDir",
            enclosingDir: "MockEnclosingDir",
            snBinaryPath: "MockSnPath",
            wix3ToolsPath: null,
            wixToolsPath: null,
            pkgToolPath: null,
            dotnetTimeout: 300000);

        var fakeBuildEngine = new FakeBuildEngine(_output);
        var fakeLog = new TaskLoggingHelper(fakeBuildEngine, "TestLog");

        var testSignTool = new RealSignTool(testSignArgs, fakeLog);

        // Use any nupkg file from the test resources (doesn't matter if it's actually signed or not)
        string nupkgPath = GetResourcePath("Simple.nupkg");

        // When TestSign is true, VerifySignedNuGet should return Signed without actually validating
        var testSignResult = testSignTool.VerifySignedNuGet(nupkgPath);
        testSignResult.Should().Be(SigningStatus.Signed, "TestSign mode should return Signed without validation");
    }

    [Fact]
    public void ContainerSigningWithDoNotUnpackViaFileSignInfo()
    {
        // Test DoNotUnpack for both top-level and nested containers
        // Uses NestedContainer.1.0.0.nupkg which contains ContainerOne.1.0.0.nupkg
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("NestedContainer.1.0.0.nupkg"), collisionPriorityId: "123")
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo> {new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } }
        };

        // Test 1: Set DoNotUnpack=true on top-level container without certificate (uses default from extension)
        // Result: Only the top-level container is signed, nested container is not extracted
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("NestedContainer.1.0.0.nupkg", collisionPriorityId: "123"), new FileSignInfoEntry(doNotUnpack: true) }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'NestedContainer.1.0.0.nupkg' Certificate='NuGet'",
        });

        // Test 2: Set DoNotUnpack=true on nested container with explicit certificate, but allow top-level to unpack
        // Result: Top-level is unpacked and its contents signed, but nested container is signed without unpacking
        fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("ContainerOne.1.0.0.nupkg", collisionPriorityId: "123"), new FileSignInfoEntry("NuGet", doNotUnpack: true) }
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, s_fileExtensionSignInfoWithCollisionId, new[]
        {
            "File 'NativeLibrary.dll' Certificate='Microsoft400'",
            "File 'ProjectOne.dll' TargetFramework='.NETFramework,Version=v4.6.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerTwo.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETCoreApp,Version=v2.1' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ProjectOne.dll' TargetFramework='.NETStandard,Version=v2.0' Certificate='3PartySHA2' StrongName='ArcadeStrongTest'",
            "File 'ContainerOne.1.0.0.nupkg' Certificate='NuGet'",
            "File 'NestedContainer.1.0.0.nupkg' Certificate='NuGet'",
        });
    }

    [Fact]
    public void ContainerSigningWithDoNotUnpackViaFileExtensionSignInfo()
    {
        // Test DoNotUnpack for both top-level and nested containers
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("NestedContainer.1.0.0.nupkg"), collisionPriorityId: "123")
        };

        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo> {new SignInfo(certificate: "3PartySHA2", strongName: "ArcadeStrongTest", collisionPriorityId: "123") } }
        };

        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>();

        // Configure DoNotUnpack via FileExtensionSignInfo for all .nupkg files
        // Result: Only the top-level container is signed because DoNotUnpack=true prevents extraction
        var extensionSignInfoWithDoNotUnpack = new Dictionary<string, List<SignInfo>>()
        {
            { ".nupkg", new List<SignInfo>{ new SignInfo("NuGet", collisionPriorityId: "123", doNotUnpack: true) } },
            { ".dll", new List<SignInfo>{ new SignInfo("Microsoft400", collisionPriorityId: "123") } },
        };

        ValidateFileSignInfos(itemsToSign, strongNameSignInfo, fileSignInfo, extensionSignInfoWithDoNotUnpack, new[]
        {
            "File 'NestedContainer.1.0.0.nupkg' Certificate='NuGet'",
        });
    }

    [Fact]
    public void NotarizationRetriesOnFailure()
    {
        // List of files to be considered for signing
        var itemsToSign = new List<ItemToSign>()
        {
            new ItemToSign(GetResourcePath("test.pkg"))
        };

        // Default signing information
        var strongNameSignInfo = new Dictionary<string, List<SignInfo>>()
        {
            { "581d91ccdfc4ea9c", new List<SignInfo>{ new SignInfo(certificate: "ArcadeCertTest", strongName: "ArcadeStrongTest") } }
        };

        // Set up the cert to allow for signing and notarization.
        var additionalCertificateInfo = new Dictionary<string, List<AdditionalCertificateInformation>>()
        {
            {  "MacDeveloperHardenWithNotarization",
                new List<AdditionalCertificateInformation>() {
                    new AdditionalCertificateInformation() { MacNotarizationAppName = "dotnet", MacSigningOperation = "MacDeveloperHarden" }
                }
            }
        };

        // Overriding information
        var fileSignInfo = new Dictionary<ExplicitSignInfoKey, FileSignInfoEntry>()
        {
            { new ExplicitSignInfoKey("test.pkg"), new FileSignInfoEntry("MacDeveloperHardenWithNotarization") }
        };

        var configuration = new Configuration(_tmpDir,
            itemsToSign,
            strongNameSignInfo,
            fileSignInfo,
            s_fileExtensionSignInfo,
            additionalCertificateInfo,
            itemsToSkip3rdPartyCheck: null,
            pkgToolPath: null,
            snPath: null,
            new TaskLoggingHelper(new FakeBuildEngine(_output), "SignToolTests"),
            telemetry: null);

        var parsedSigningInput = configuration.GenerateListOfFiles();

        // Create a fake build engine to track build calls
        var fakeBuildEngine = new FakeBuildEngineWithFailures(_output, failNotarizationCount: 3);
        var fakeLog = new TaskLoggingHelper(fakeBuildEngine, "SignToolTests");

        var args = new SignToolArgs(
            tempPath: _tmpDir,
            microBuildCorePath: CreateTestResource("MicroBuild.Core"),
            testSign: true,
            dotnetPath: null,
            msbuildVerbosity: "quiet",
            logDir: _tmpDir,
            enclosingDir: "",
            snBinaryPath: null,
            wix3ToolsPath: null,
            wixToolsPath: null,
            pkgToolPath: null,
            dotnetTimeout: -1);

        var signTool = new FakeSignTool(args, fakeLog);

        var util = new BatchSignUtil(
            fakeBuildEngine,
            fakeLog,
            signTool,
            parsedSigningInput,
            Array.Empty<string>(),
            null);

        util.Go(false);

        // Verify that notarization was retried
        fakeBuildEngine.NotarizationAttempts.Should().Be(4, "Notarization should succeed on the 4th attempt after 3 failures");
    }
}

/// <summary>
/// Fake build engine that can simulate notarization failures
/// </summary>
internal class FakeBuildEngineWithFailures : IBuildEngine
{
    private readonly int _failNotarizationCount;
    private int _notarizationAttemptsSoFar = 0;
    private readonly FakeBuildEngine _innerEngine;

    public int NotarizationAttempts => _notarizationAttemptsSoFar;

    public FakeBuildEngineWithFailures(ITestOutputHelper output, int failNotarizationCount)
    {
        _failNotarizationCount = failNotarizationCount;
        _innerEngine = new FakeBuildEngine(output);
    }

    public bool BuildProjectFile(string projectFileName, string[] targetNames, System.Collections.IDictionary globalProperties, System.Collections.IDictionary targetOutputs)
    {
        // Check if this is a notarization project
        if (projectFileName.Contains("Notarize"))
        {
            _notarizationAttemptsSoFar++;
            
            // Fail the first N attempts
            if (_notarizationAttemptsSoFar <= _failNotarizationCount)
            {
                return false;
            }
        }

        // Otherwise use the inner engine implementation
        return _innerEngine.BuildProjectFile(projectFileName, targetNames, globalProperties, targetOutputs);
    }

    public int ColumnNumberOfTaskNode => _innerEngine.ColumnNumberOfTaskNode;
    public bool ContinueOnError { get => _innerEngine.ContinueOnError; set => _innerEngine.ContinueOnError = value; }
    public int LineNumberOfTaskNode => _innerEngine.LineNumberOfTaskNode;
    public string ProjectFileOfTaskNode => _innerEngine.ProjectFileOfTaskNode;

    public void LogCustomEvent(CustomBuildEventArgs e) => _innerEngine.LogCustomEvent(e);
    public void LogErrorEvent(BuildErrorEventArgs e) => _innerEngine.LogErrorEvent(e);
    public void LogMessageEvent(BuildMessageEventArgs e) => _innerEngine.LogMessageEvent(e);
    public void LogWarningEvent(BuildWarningEventArgs e) => _innerEngine.LogWarningEvent(e);
}
