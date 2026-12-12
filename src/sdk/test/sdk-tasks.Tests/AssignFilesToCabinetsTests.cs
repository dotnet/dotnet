// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Xml.Linq;
using Microsoft.DotNet.Build.Tasks;

namespace Microsoft.CoreSdkTasks.Tests;

[TestClass]
public class AssignFilesToCabinetsTests : SdkTest
{
#if !NETFRAMEWORK
    private static readonly XNamespace s_wix = "http://wixtoolset.org/schemas/v4/wxs";

    [TestMethod]
    public void IdenticalFilesShareACabinet()
    {
        var testDir = TestAssetsManager.CreateTestDirectory().Path;
        CreateFile(testDir, @"a\lib.dll", 10);
        CreateFile(testDir, @"b\lib.dll", 10);
        CreateFile(testDir, @"c\other.dll", 8, seed: 1);
        var wxs = CreateWxs(testDir, @"a\lib.dll", @"b\lib.dll", @"c\other.dll");

        var task = CreateTask(wxs, testDir, cabinetCount: 2);

        task.Execute().Should().BeTrue();
        var diskIds = GetDiskIds(wxs);
        diskIds[@"a\lib.dll"].Should().Be(diskIds[@"b\lib.dll"]);
        diskIds[@"c\other.dll"].Should().NotBe(diskIds[@"a\lib.dll"]);
    }

    [TestMethod]
    public void UniqueContentIsBalancedAcrossCabinets()
    {
        var testDir = TestAssetsManager.CreateTestDirectory().Path;
        CreateFile(testDir, "4.dll", 4, seed: 4);
        CreateFile(testDir, "3.dll", 3, seed: 3);
        CreateFile(testDir, "2.dll", 2, seed: 2);
        CreateFile(testDir, "1.dll", 1, seed: 1);
        var wxs = CreateWxs(testDir, "1.dll", "2.dll", "3.dll", "4.dll");

        var task = CreateTask(wxs, testDir, cabinetCount: 2);

        task.Execute().Should().BeTrue();
        var diskIds = GetDiskIds(wxs);
        diskIds.Values.Should().OnlyContain(id => id == "1" || id == "2");
        diskIds["4.dll"].Should().Be(diskIds["1.dll"]);
        diskIds["3.dll"].Should().Be(diskIds["2.dll"]);
        diskIds["4.dll"].Should().NotBe(diskIds["3.dll"]);
    }

    private static void CreateFile(string root, string relativePath, int length, int seed = 0)
    {
        var path = Path.Combine(root, "payload", relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Enumerable.Range(seed, length).Select(i => (byte)i).ToArray());
    }

    private static string CreateWxs(string root, params string[] files)
    {
        var path = Path.Combine(root, "harvest.wxs");
        new XDocument(
            new XElement(s_wix + "Wix",
                new XElement(s_wix + "Fragment",
                    new XElement(s_wix + "DirectoryRef", new XAttribute("Id", "ROOT"),
                        files.Select((file, i) =>
                            new XElement(s_wix + "Component", new XAttribute("Id", $"cmp{i}"),
                                new XElement(s_wix + "File", new XAttribute("Id", $"fil{i}"), new XAttribute("Source", $@"$(Src)\{file}")))))))).Save(path);
        return path;
    }

    private static Dictionary<string, string> GetDiskIds(string wxs) =>
        XDocument.Load(wxs).Descendants(s_wix + "Component").ToDictionary(
            c => ((string)c.Element(s_wix + "File")!.Attribute("Source")!).Substring(@"$(Src)\".Length),
            c => (string)c.Attribute("DiskId")!);

    private static AssignFilesToCabinets CreateTask(string wxs, string root, int cabinetCount) => new()
    {
        WixSourceFile = wxs,
        PreprocessorVariable = "Src",
        SourceDirectory = Path.Combine(root, "payload"),
        CabinetCount = cabinetCount,
        BuildEngine = new MockBuildEngine(),
    };
#endif
}
