// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Framework;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit.Abstractions;

namespace Microsoft.DotNet.SignTool.Tests;

class FakeBuildEngine : IBuildEngine
{
    // It's just a test helper so public fields is fine.
    public List<BuildErrorEventArgs> LogErrorEvents = new List<BuildErrorEventArgs>();

    public List<BuildMessageEventArgs> LogMessageEvents =
        new List<BuildMessageEventArgs>();

    public List<CustomBuildEventArgs> LogCustomEvents =
        new List<CustomBuildEventArgs>();

    public List<BuildWarningEventArgs> LogWarningEvents =
        new List<BuildWarningEventArgs>();

    public readonly List<(int Round, ImmutableArray<XElement> Files)> FilesToSign = new List<(int, ImmutableArray<XElement>)>();

    // Called at the start of each signing round.
    public Action<int> OnSigningRound;

    // SignTool logs and signs on multiple threads.
    private readonly object _lock = new object();
    private readonly ITestOutputHelper _output;

    public FakeBuildEngine()
    {
    }

    public FakeBuildEngine(ITestOutputHelper output)
    {
        _output = output;
    }

    public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs)
    {
        var xml = XDocument.Load(projectFileName);

        var itemGroupNode = xml.Descendants("ItemGroup");

        if (itemGroupNode.Count() == 0)
        {
            LogErrorEvent(new BuildErrorEventArgs(string.Empty, string.Empty, string.Empty, 0, 0, 0, 0, "Didn't find a project node.", "", ""));
            return false;
        }
        else if (itemGroupNode.Count() > 1)
        {
            LogErrorEvent(new BuildErrorEventArgs(string.Empty, string.Empty, string.Empty, 0, 0, 0, 0, "Only one <ItemGroup> is expected on this file.", "", ""));
            return false;
        }
        else
        {
            int round = int.Parse(Regex.Match(Path.GetFileName(projectFileName), @"^Round(\d+)-").Groups[1].Value);
            OnSigningRound?.Invoke(round);

            var filesToSign = itemGroupNode.Descendants("FilesToSign").ToImmutableArray();
            lock (_lock)
            {
                FilesToSign.Add((round, filesToSign));
            }

            foreach (var file in filesToSign)
            {
                FakeSignTool.SignFile(file.Attribute("Include").Value);
            }

            return true;
        }
    }

    public int ColumnNumberOfTaskNode
    {
        get { return 0; }
    }

    public bool ContinueOnError
    {
        get; set;
    }

    public int LineNumberOfTaskNode
    {
        get { return 0; }
    }

    public void LogCustomEvent(CustomBuildEventArgs e)
    {
        if (_output != null)
        {
            _output.WriteLine(e.Message ?? string.Empty);
        }

        lock (_lock)
        {
            LogCustomEvents.Add(e);
        }
    }

    public void LogErrorEvent(BuildErrorEventArgs e)
    {
        if (_output != null)
        {
            _output.WriteLine($"error {e.Code}: {e.Message}");
        }

        lock (_lock)
        {
            LogErrorEvents.Add(e);
        }
    }

    public void LogMessageEvent(BuildMessageEventArgs e)
    {
        if (_output != null)
        {
            _output.WriteLine(e.Message ?? string.Empty);
        }

        lock (_lock)
        {
            LogMessageEvents.Add(e);
        }
    }

    public void LogWarningEvent(BuildWarningEventArgs e)
    {
        if (_output != null)
        {
            _output.WriteLine($"warning {e.Code}: {e.Message}");
        }

        lock (_lock)
        {
            LogWarningEvents.Add(e);
        }
    }

    public string ProjectFileOfTaskNode
    {
        get { return "fake ProjectFileOfTaskNode"; }
    }

}
