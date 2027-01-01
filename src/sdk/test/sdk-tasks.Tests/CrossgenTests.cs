// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.DotNet.Build.Tasks;

namespace Microsoft.CoreSdkTasks.Tests;

[TestClass]
public class CrossgenTests : SdkTest
{
#if !NETFRAMEWORK
    [TestMethod]
    public void CopiesWithTheSameReferencesAreCompiledOnce()
    {
        var testDir = TestAssetsManager.CreateTestDirectory().Path;
        var assembly = CreateAssembly(testDir, "a", "content");
        var copy = CreateAssembly(testDir, "b", "content");
        var copyWithOtherReferences = CreateAssembly(testDir, "c", "content");
        var otherAssembly = CreateAssembly(testDir, "d", "other content");

        var task = new Crossgen
        {
            Assemblies =
            [
                ToTaskItem(assembly, "references1"),
                ToTaskItem(copy, "references1"),
                ToTaskItem(copyWithOtherReferences, "references2"),
                ToTaskItem(otherAssembly, "references1"),
            ],
            BuildEngine = new MockBuildEngine(),
            CrossgenPath = CreateFakeCrossgen(testDir),
            MaxParallelism = 1,
            TargetArchitecture = "x64",
            TargetOS = "linux",
        };

        task.Execute().Should().BeTrue();

        File.ReadAllLines(Path.Combine(testDir, "compiled.txt"))
            .Should().BeEquivalentTo(assembly, copyWithOtherReferences, otherAssembly);

        File.ReadAllText(assembly).Trim().Should().Be("content compiled");
        File.ReadAllText(copy).Trim().Should().Be("content compiled");
        File.ReadAllText(copyWithOtherReferences).Trim().Should().Be("content compiled");
        File.ReadAllText(otherAssembly).Trim().Should().Be("other content compiled");
    }

    [TestMethod]
    public void ReferencesOfAnAssemblyComeBeforePlatformAssemblies()
    {
        var testDir = TestAssetsManager.CreateTestDirectory().Path;

        var task = new Crossgen
        {
            Assemblies = [ToTaskItem(CreateAssembly(testDir, "a", "content"), "references1;references2")],
            BuildEngine = new MockBuildEngine(),
            CrossgenPath = CreateFakeCrossgen(testDir),
            PlatformAssemblyPaths = [new TaskItem("platform1"), new TaskItem("platform2")],
            TargetArchitecture = "x64",
            TargetOS = "linux",
        };

        task.Execute().Should().BeTrue();

        // crossgen2 uses the first reference with a given name.
        File.ReadAllText(Path.Combine(testDir, "arguments.txt")).Replace('\\', '/')
            .Should().Contain("-r references1/*.dll -r references2/*.dll -r platform1/*.dll -r platform2/*.dll");
    }

    private static string CreateAssembly(string root, string subDir, string content)
    {
        var dir = Path.Combine(root, subDir);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "lib.dll");
        File.WriteAllText(path, content);
        return path;
    }

    private static ITaskItem ToTaskItem(string path, string referencePaths)
        => new TaskItem(path, new Dictionary<string, string> { ["ReferencePaths"] = referencePaths });

    /// <summary>
    /// Creates a script that is called with "assembly -o output ...". It appends " compiled" to the content and logs the assembly and all arguments.
    /// </summary>
    private static string CreateFakeCrossgen(string dir)
    {
        if (OperatingSystem.IsWindows())
        {
            var script = Path.Combine(dir, "crossgen2.cmd");
            File.WriteAllText(script, """
                @copy /y %1 %3 > nul
                @echo  compiled>> %3
                @echo %~1>> "%~dp0compiled.txt"
                @echo %*>> "%~dp0arguments.txt"
                """);
            return script;
        }
        else
        {
            var script = Path.Combine(dir, "crossgen2");
            File.WriteAllText(script, """
                #!/bin/sh
                cp "$1" "$3"
                echo " compiled" >> "$3"
                echo "$1" >> "$(dirname "$0")/compiled.txt"
                echo "$*" >> "$(dirname "$0")/arguments.txt"
                """.ReplaceLineEndings("\n"));
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return script;
        }
    }
#endif
}
