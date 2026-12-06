// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;
using System.Collections.Generic;

using Microsoft.VisualStudio.TestPlatform.CommandLine.Internal;
using Microsoft.VisualStudio.TestPlatform.Common.Logging;
using Microsoft.VisualStudio.TestPlatform.ObjectModel.Logging;
using Microsoft.VisualStudio.TestPlatform.Utilities;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Moq;

namespace vstest.console.UnitTests.Internal;

[TestClass]
public class MSBuildLoggerTests
{
    private readonly List<string> _output = [];
    private readonly MSBuildLogger _logger;

    public MSBuildLoggerTests()
    {
        var mockOutput = new Mock<IOutput>();
        mockOutput.Setup(o => o.WriteLine(It.IsAny<string>(), It.IsAny<OutputLevel>()))
            .Callback<string, OutputLevel>((message, _) =>
            {
                lock (_output)
                {
                    _output.Add(message);
                }
            });
        _logger = new MSBuildLogger(mockOutput.Object);
    }

    [TestMethod]
    [DataRow("quiet", false)]
    [DataRow("minimal", false)]
    [DataRow("Minimal", false)]
    [DataRow("normal", true)]
    [DataRow("detailed", true)]
    [DataRow(null, true)]
    [DataRow("diagnostic", true)]
    public void InformationalMessageIsForwardedOnlyAtNormalVerbosityOrHigher(string? verbosity, bool expectedForwarded)
    {
        RaiseMessages(verbosity, new TestRunMessageEventArgs(TestMessageLevel.Informational, "Informational123"));

        Assert.AreSequenceEqual(
            expectedForwarded ? [MSBuildLogger.FormatMessage("output-info", "Informational123")] : Array.Empty<string>(),
            _output);
    }

    [TestMethod]
    [DataRow("quiet")]
    [DataRow("minimal")]
    public void WarningsAndErrorsAreForwardedAtLowVerbosity(string verbosity)
    {
        RaiseMessages(
            verbosity,
            new TestRunMessageEventArgs(TestMessageLevel.Warning, "Warning123"),
            new TestRunMessageEventArgs(TestMessageLevel.Warning, "Skipped123 [SKIP]"),
            new TestRunMessageEventArgs(TestMessageLevel.Error, "Error123"));

        Assert.AreSequenceEqual(
            new[]
            {
                MSBuildLogger.FormatMessage("output-warning", "Warning123"),
                MSBuildLogger.FormatMessage("output-info", "Skipped123 [SKIP]"),
                MSBuildLogger.FormatMessage("output-error", "Error123"),
            },
            _output);
    }

    private void RaiseMessages(string? verbosity, params TestRunMessageEventArgs[] messages)
    {
        using var loggerEvents = new InternalTestLoggerEvents(TestSessionMessageLogger.Instance);
        loggerEvents.EnableEvents();

        var parameters = new Dictionary<string, string?>();
        if (verbosity is not null)
        {
            parameters[ConsoleLogger.VerbosityParam] = verbosity;
        }

        _logger.Initialize(loggerEvents, parameters);

        foreach (var message in messages)
        {
            loggerEvents.RaiseTestRunMessage(message);
        }

        loggerEvents.WaitForEventCompletion();
    }
}
