// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Linq;
using Microsoft.Arcade.Test.Common;
using Microsoft.Build.Utilities;
using Xunit;

namespace Microsoft.DotNet.Build.Tasks.VisualStudio.UnitTests;

public sealed class AddSbomToSetupManifestTests : IDisposable
{
    private readonly string _directory;

    public AddSbomToSetupManifestTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    private string WriteFile(string relativePath, string content)
    {
        var path = Path.Combine(_directory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, content);
        return path;
    }

    private static TaskItem CreateManifestItem(string manifestPath, string sbomPath)
    {
        var item = new TaskItem(manifestPath);
        if (sbomPath != null)
        {
            item.SetMetadata("SBOMFileLocation", sbomPath);
        }

        return item;
    }

    private const string SbomContent = "{\"spdxVersion\":\"SPDX-2.2\"}";

    private const string Manifest = """
        {
          "manifestVersion": "1.1",
          "info": {
            "id": "Test.Swix,version=1.0.0.0"
          },
          "packages": [
            {
              "id": "Test.Swix",
              "version": "1.0.0.0",
              "type": "Vsix",
              "productArch": "neutral",
              "payloads": [
                {
                  "fileName": "Test.Swix.vsix",
                  "size": 1554,
                  "sha256": "AB"
                }
              ],
              "installSizes": {
                "targetDrive": 7
              }
            },
            {
              "id": "Test.Native",
              "version": "1.0.0.0",
              "type": "Vsix",
              "language": "en-US",
              "productArch": "x64",
              "chip": "x64",
              "machineArch": "arm64"
            }
          ]
        }
        """;

    /// <summary>
    /// An SBOM payload is added to each package and the SBOM is copied next to the manifest under a name derived from
    /// the package identity, omitting neutral values and chip equal to productArch. Other manifest content is preserved.
    /// </summary>
    [Fact]
    public void AddsSbomPayloadToEachPackage()
    {
        var manifestPath = WriteFile(Path.Combine("setup", "Test.Swix.json"), Manifest);
        var sbomPath = WriteFile(Path.Combine("sbom", "manifest.spdx.json"), SbomContent);

        var engine = new MockEngine();
        var task = new AddSbomToSetupManifest()
        {
            BuildEngine = engine,
            Manifests = [CreateManifestItem(manifestPath, sbomPath)],
        };

        Assert.True(task.Execute());
        Assert.Empty(engine.Errors);

        var expectedSbomFiles = new[]
        {
            Path.Combine(_directory, "setup", "Test.Swix_sbom.json"),
            Path.Combine(_directory, "setup", "Test.Native.en-US.x64.arm64_sbom.json"),
        };

        AssertEx.Equal(expectedSbomFiles, task.SbomFiles.Select(i => i.ItemSpec));

        foreach (var file in expectedSbomFiles)
        {
            Assert.Equal(SbomContent, File.ReadAllText(file));
        }

        AssertEx.AssertEqualToleratingWhitespaceDifferences($$"""
            {
              "manifestVersion": "1.1",
              "info": {
                "id": "Test.Swix,version=1.0.0.0"
              },
              "packages": [
                {
                  "id": "Test.Swix",
                  "version": "1.0.0.0",
                  "type": "Vsix",
                  "productArch": "neutral",
                  "payloads": [
                    {
                      "fileName": "Test.Swix.vsix",
                      "size": 1554,
                      "sha256": "AB"
                    },
                    {
                      "fileName": "Test.Swix_sbom.json",
                      "size": {{SbomContent.Length}}
                    }
                  ],
                  "installSizes": {
                    "targetDrive": 7
                  }
                },
                {
                  "id": "Test.Native",
                  "version": "1.0.0.0",
                  "type": "Vsix",
                  "language": "en-US",
                  "productArch": "x64",
                  "chip": "x64",
                  "machineArch": "arm64",
                  "payloads": [
                    {
                      "fileName": "Test.Native.en-US.x64.arm64_sbom.json",
                      "size": {{SbomContent.Length}}
                    }
                  ]
                }
              ]
            }
            """, File.ReadAllText(manifestPath));
    }

    /// <summary>
    /// Running the task again on a manifest that already lists the SBOM payload does not add a duplicate payload,
    /// and updates the payload size when the SBOM content changed.
    /// </summary>
    [Fact]
    public void RerunUpdatesExistingSbomPayload()
    {
        var manifestPath = WriteFile("Test.Swix.json", Manifest);
        var sbomPath = WriteFile(Path.Combine("sbom", "manifest.spdx.json"), SbomContent);

        var task = new AddSbomToSetupManifest()
        {
            BuildEngine = new MockEngine(),
            Manifests = [CreateManifestItem(manifestPath, sbomPath)],
        };

        Assert.True(task.Execute());
        var manifestAfterFirstRun = File.ReadAllText(manifestPath);

        Assert.True(task.Execute());
        Assert.Equal(manifestAfterFirstRun, File.ReadAllText(manifestPath));

        var newSbomContent = SbomContent + "    ";
        File.WriteAllText(sbomPath, newSbomContent);

        Assert.True(task.Execute());

        var manifest = File.ReadAllText(manifestPath);
        Assert.Equal(manifestAfterFirstRun.Replace($"\"size\": {SbomContent.Length}", $"\"size\": {newSbomContent.Length}"), manifest);
        Assert.Equal(newSbomContent, File.ReadAllText(Path.Combine(_directory, "Test.Swix_sbom.json")));
    }

    /// <summary>
    /// Manifests without SBOMFileLocation metadata are left unchanged.
    /// </summary>
    [Fact]
    public void ManifestWithoutSbomFileLocationIsSkipped()
    {
        var manifestPath = WriteFile("Test.Swix.json", Manifest);

        var engine = new MockEngine();
        var task = new AddSbomToSetupManifest()
        {
            BuildEngine = engine,
            Manifests = [CreateManifestItem(manifestPath, sbomPath: null)],
        };

        Assert.True(task.Execute());
        Assert.Empty(engine.Errors);
        Assert.Empty(task.SbomFiles);
        Assert.Equal(Manifest, File.ReadAllText(manifestPath));
        AssertEx.Equal(new[] { "Test.Swix.json" }, Directory.GetFiles(_directory).Select(Path.GetFileName));
    }

    /// <summary>
    /// An error is reported when the SBOM file specified by SBOMFileLocation metadata does not exist.
    /// </summary>
    [Fact]
    public void MissingSbomFileReportsError()
    {
        var manifestPath = WriteFile("Test.Swix.json", Manifest);
        var sbomPath = Path.Combine(_directory, "sbom", "manifest.spdx.json");

        var engine = new MockEngine { ContinueOnError = true };
        var task = new AddSbomToSetupManifest()
        {
            BuildEngine = engine,
            Manifests = [CreateManifestItem(manifestPath, sbomPath)],
        };

        Assert.False(task.Execute());
        AssertEx.Equal(new[] { $"SBOM file specified for manifest '{manifestPath}' not found: '{sbomPath}'." }, engine.Errors.Select(e => e.Message));
        Assert.Equal(Manifest, File.ReadAllText(manifestPath));
    }
}
