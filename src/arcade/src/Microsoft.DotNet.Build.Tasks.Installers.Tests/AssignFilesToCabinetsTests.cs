// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using AwesomeAssertions;
using Microsoft.Arcade.Test.Common;
using Xunit;

namespace Microsoft.DotNet.Build.Tasks.Installers.Tests;

public class AssignFilesToCabinetsTests : IDisposable
{
    private static readonly XNamespace s_wix = "http://wixtoolset.org/schemas/v4/wxs";
    private readonly string _tempDir;

    public AssignFilesToCabinetsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "assigncabinetstests-" + Guid.NewGuid().ToString("n"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void IdenticalFilesShareACabinet()
    {
        CreateFile(Path.Combine("a", "lib.dll"), length: 10);
        CreateFile(Path.Combine("b", "lib.dll"), length: 10);
        CreateFile("other.dll", length: 8, seed: 1);
        string wxs = CreateWxs(Path.Combine("a", "lib.dll"), Path.Combine("b", "lib.dll"), "other.dll");

        AssignFilesToCabinets task = CreateTask(wxs, maximumCabinetCount: 2);

        task.Execute().Should().BeTrue();
        task.CabinetCount.Should().Be(2);
        Dictionary<string, string> diskIds = GetDiskIds(wxs);
        diskIds[Path.Combine("a", "lib.dll")].Should().Be(diskIds[Path.Combine("b", "lib.dll")]);
        diskIds["other.dll"].Should().NotBe(diskIds[Path.Combine("a", "lib.dll")]);
    }

    [Fact]
    public void BalancesCabinetsAndAuthorsMediaOnce()
    {
        CreateFile("4.dll", length: 4, seed: 4);
        CreateFile("3.dll", length: 3, seed: 3);
        CreateFile("2.dll", length: 2, seed: 2);
        CreateFile("1.dll", length: 1, seed: 1);
        string wxs = CreateWxs("1.dll", "2.dll", "3.dll", "4.dll");

        CreateTask(wxs, maximumCabinetCount: 2).Execute().Should().BeTrue();
        string firstRun = File.ReadAllText(wxs);
        CreateTask(wxs, maximumCabinetCount: 2).Execute().Should().BeTrue();

        File.ReadAllText(wxs).Should().Be(firstRun);
        Dictionary<string, string> diskIds = GetDiskIds(wxs);
        diskIds["4.dll"].Should().Be(diskIds["1.dll"]);
        diskIds["3.dll"].Should().Be(diskIds["2.dll"]);
        diskIds["4.dll"].Should().NotBe(diskIds["3.dll"]);
        XDocument.Load(wxs).Descendants(s_wix + "Media").Select(m => (string)m.Attribute("Id")!).Should().Equal("1", "2");
    }

    [Fact]
    public void SmallInstallerUsesOneCabinet()
    {
        // 1.07 MiB of unique content doesn't fill two cabinets of at least 1 MiB.
        CreateFile("1.dll", length: 600 * 1024, seed: 1);
        CreateFile("2.dll", length: 500 * 1024, seed: 2);
        string wxs = CreateWxs("1.dll", "2.dll");

        AssignFilesToCabinets task = CreateTask(wxs, maximumCabinetCount: 8);
        task.MinimumCabinetSizeInMB = 1;

        task.Execute().Should().BeTrue();
        task.CabinetCount.Should().Be(1);
        GetDiskIds(wxs).Values.Should().OnlyContain(id => id == "1");
    }

    [Fact]
    public void AddsCabinetsToStayWithinTheMaximumSize()
    {
        // 1.9 MiB fits into two cabinets of at most 1 MiB on average, but no two of the 600 KiB files fit into one.
        CreateFile("1.dll", length: 600 * 1024, seed: 1);
        CreateFile("2.dll", length: 600 * 1024, seed: 2);
        CreateFile("3.dll", length: 600 * 1024, seed: 3);
        CreateFile("4.dll", length: 100 * 1024, seed: 4);
        string wxs = CreateWxs("1.dll", "2.dll", "3.dll", "4.dll");

        AssignFilesToCabinets task = CreateTask(wxs, maximumCabinetCount: 1);
        task.MaximumCabinetSizeInMB = 1;

        task.Execute().Should().BeTrue();
        task.CabinetCount.Should().Be(3);
        Dictionary<string, string> diskIds = GetDiskIds(wxs);
        new[] { diskIds["1.dll"], diskIds["2.dll"], diskIds["3.dll"] }.Should().OnlyHaveUniqueItems();
    }

    private void CreateFile(string relativePath, int length, int seed = 0)
    {
        string path = Path.Combine(_tempDir, "payload", relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Range(seed, length).Select(i => (byte)i).ToArray());
    }

    private string CreateWxs(params string[] files)
    {
        string path = Path.Combine(_tempDir, "harvest.wxs");
        new XDocument(
            new XElement(s_wix + "Wix",
                new XElement(s_wix + "Fragment",
                    new XElement(s_wix + "DirectoryRef", new XAttribute("Id", "ROOT"),
                        files.Select((file, i) =>
                            new XElement(s_wix + "Component", new XAttribute("Id", $"cmp{i}"),
                                new XElement(s_wix + "File", new XAttribute("Id", $"fil{i}"), new XAttribute("Source", $"$(var.Src)\\{file}")))))))).Save(path);
        return path;
    }

    private static Dictionary<string, string> GetDiskIds(string wxs) =>
        XDocument.Load(wxs).Descendants(s_wix + "Component").ToDictionary(
            c => ((string)c.Element(s_wix + "File")!.Attribute("Source")!).Substring("$(var.Src)\\".Length),
            c => (string)c.Attribute("DiskId")!);

    private AssignFilesToCabinets CreateTask(string wxs, int maximumCabinetCount) => new()
    {
        BuildEngine = new MockBuildEngine(),
        WixSourceFile = wxs,
        PreprocessorVariable = "Src",
        SourceDirectory = Path.Combine(_tempDir, "payload"),
        MaximumCabinetCount = maximumCabinetCount,
        MinimumCabinetSizeInMB = 0,
    };
}
