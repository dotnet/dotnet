// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using Microsoft.SignCheck.Verification;

namespace Microsoft.SignCheck.Logging;

public class Log : ILogger
{
    private List<ILogger> _loggers;

    // Files are verified concurrently and the loggers aren't thread-safe.
    private readonly object _syncRoot = new object();

    public bool HasLoggedErrors
    {
        get
        {
            return _loggers.Any(l => l.HasLoggedErrors);
        }
    }

    public LogVerbosity Verbosity
    {
        get;
        private set;
    }

    public Log(string logFile, string errorFile, string resultsFile, LogVerbosity verbosity, bool consoleOutput = true)
    {
        _loggers = new List<ILogger>();
        Add(new FileLogger(verbosity, logFile, errorFile, resultsFile));
        if (consoleOutput)
        {
            Add(new ConsoleLogger(verbosity));
        }
        Verbosity = verbosity;
    }

    public void Add(ILogger logger)
    {
        _loggers.Add(logger);
    }

    public void WriteMessage(string message)
    {
        lock (_syncRoot)
        {
            _loggers.ForEach(p => p.WriteMessage(message));
        }
    }

    public void WriteMessage(LogVerbosity verbosity, string message)
    {
        lock (_syncRoot)
        {
            _loggers.ForEach(p => p.WriteMessage(verbosity, message));
        }
    }

    public void WriteMessage(LogVerbosity verbosity, string message, params object[] values)
    {
        lock (_syncRoot)
        {
            _loggers.ForEach(p => p.WriteMessage(verbosity, message, values));
        }
    }

    public void WriteError(string message)
    {
        lock (_syncRoot)
        {
            _loggers.ForEach(p => p.WriteError(message));
        }
    }

    public void WriteError(LogVerbosity verbosity, string message)
    {
        lock (_syncRoot)
        {
            _loggers.ForEach(p => p.WriteError(verbosity, message));
        }
    }

    public void WriteError(LogVerbosity verbosity, string message, params object[] values)
    {
        lock (_syncRoot)
        {
            _loggers.ForEach(p => p.WriteError(verbosity, message, values));
        }
    }

    public void WriteLine()
    {
        lock (_syncRoot)
        {
            _loggers.ForEach(p => p.WriteLine());
        }
    }

    public void WriteStartResult(SignatureVerificationResult result, string outcome)
    {
        _loggers.OfType<FileLogger>().FirstOrDefault().WriteStartResult(result, outcome);
    }

    public void WriteEndResult()
    {
        _loggers.OfType<FileLogger>().FirstOrDefault().WriteEndResult();
    }

    public void Close()
    {
        _loggers.ForEach(p => p.Close());
    }
}
