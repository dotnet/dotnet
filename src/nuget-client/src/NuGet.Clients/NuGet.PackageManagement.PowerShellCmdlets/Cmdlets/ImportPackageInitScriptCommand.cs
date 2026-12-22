// Copyright (c) .NET Foundation. All rights reserved.
// Licensed under the Apache License, Version 2.0. See License.txt in the project root for license information.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using NuGet.PackageManagement.VisualStudio;
using NuGet.VisualStudio;
using NuGet.VisualStudio.Common.Telemetry.PowerShell;

namespace NuGet.PackageManagement.PowerShellCmdlets
{
    [Cmdlet(VerbsData.Import, "PackageInitScript", DefaultParameterSetName = "All")]
    public sealed class ImportPackageInitScriptCommand : NuGetPowerShellBaseCommand
    {
        private readonly HashSet<string> _selectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly IScriptExecutor _scriptExecutor;
        private IReadOnlyList<PowerShellPackageInitScript>? _scripts;

        public ImportPackageInitScriptCommand()
        {
            var componentModel = NuGetUIThreadHelper.JoinableTaskFactory.Run(ServiceLocator.GetComponentModelAsync);
            _scriptExecutor = componentModel.GetService<IScriptExecutor>();
        }

        [Parameter(ParameterSetName = "Packages")]
        [ValidateNotNullOrEmpty]
        public string[]? Packages { get; set; }

        protected override bool IsLoggingTimeDisabled => true;

        [Parameter(Mandatory = true, Position = 0, ValueFromPipeline = true, ValueFromPipelineByPropertyName = true, ParameterSetName = "Paths")]
        [Alias("Path")]
        [System.Management.Automation.AllowNull]
        [AllowEmptyCollection]
        public object[]? FullName { get; set; }

        protected override void BeginProcessing()
        {
            PackageInitScriptHelper.EnsureFeatureEnabled(this);
            base.BeginProcessing();
        }

        // Collects the list of scripts to run; EndProcessing runs them, once each, in dependency order.
        // Called once per piped object (e.g. once per script for `Get-PackageInitScript | Import-PackageInitScript`),
        // or once if nothing is piped. FullName and Packages can each contain multiple values, so loop over them.
        protected override void ProcessRecordCore()
        {
            if (ParameterSetName != "Paths")
            {
                foreach (var script in PackageInitScriptHelper.GetMatchingScripts(GetScripts(), Packages, WriteError))
                {
                    _selectedPaths.Add(script.FullName);
                }
                return;
            }

            if (FullName == null)
            {
                return;
            }

            foreach (var input in FullName)
            {
                if (input == null)
                {
                    continue;
                }

                var wrapped = PSObject.AsPSObject(input);
                string? path;
                if (wrapped.BaseObject is string baseObjectPath)
                {
                    path = baseObjectPath;
                }
                else if (wrapped.Properties["FullName"]?.Value is string fullName)
                {
                    path = fullName;
                }
                else
                {
                    path = null;
                }

                string? fullPath = null;
                if (!string.IsNullOrWhiteSpace(path) &&
                    PSPathUtility.TryTranslatePSPath(SessionState, path, out var resolvedPath, out _, out _))
                {
                    fullPath = resolvedPath;
                }
                var script = GetScripts().FirstOrDefault(candidate =>
                    StringComparer.OrdinalIgnoreCase.Equals(candidate.FullName, fullPath));

                if (script == null)
                {
                    WriteError(new ErrorRecord(
                        new ArgumentException(string.Format(CultureInfo.CurrentCulture, Resources.InitScript_InvalidPath, path ?? input.ToString())),
                        NuGetErrorId.InvalidPackageInitScript, ErrorCategory.InvalidArgument, input));
                }
                else
                {
                    _selectedPaths.Add(script.FullName);
                }
            }
        }

        // Runs the scripts selected by ProcessRecordCore. Iterates the discovered script list (rather than the
        // selection set) so scripts run in dependency order regardless of the order they were passed in.
        // A failing script doesn't stop later scripts. The cmdlet collects script failures and reports
        // them as a single terminating error after processing the selection.
        // Scripts already marked as visited are skipped, including scripts that failed on an earlier attempt.
        [SuppressMessage("Microsoft.Design", "CA1031:DoNotCatchGeneralExceptionTypes", Justification = "Report script failures through the cmdlet error handler.")]
        protected override void EndProcessing()
        {
            try
            {
                if (_selectedPaths.Count > 0)
                {
                    var scriptExceptions = new List<Exception>();
                    foreach (var script in GetScripts().Where(script => _selectedPaths.Contains(script.FullName)))
                    {
                        Token.ThrowIfCancellationRequested();
                        if (!_scriptExecutor.TryMarkVisited(script.Identity, PackageInitPS1State.FoundAndExecuted))
                        {
                            WriteVerbose(string.Format(
                                CultureInfo.CurrentCulture,
                                Resources.Cmdlet_SkippingScript,
                                script.FullName));
                            continue;
                        }

                        var request = new ScriptExecutionRequest(script.FullName, script.InstallPath, script.Identity, project: null);
                        AddToolsPath(request.ToolsPath);
                        NuGetPowerShellUsage.RaiseInitPs1LoadEvent(isPMC: true);
                        WriteVerbose(string.Format(CultureInfo.CurrentCulture, Resources.Cmdlet_ExecutingScript, script.FullName));
                        try
                        {
                            InvokeCommand.InvokeScript(request.BuildCommand(), false,
                                PipelineResultTypes.Output | PipelineResultTypes.Error,
                                new ArrayList(request.BuildInput()));
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException && ex is not PipelineStoppedException)
                        {
                            scriptExceptions.Add(ex);
                        }
                        finally
                        {
                            SessionState.PSVariable.Remove("__pc_args");
                        }
                    }

                    if (scriptExceptions.Count > 0)
                    {
                        throw new AggregateException(
                            string.Join(Environment.NewLine, scriptExceptions.Select(exception => exception.Message)),
                            scriptExceptions);
                    }
                }
            }
            catch (Exception ex)
            {
                ExceptionHelper.WriteErrorToActivityLog(ex);
                ErrorHandler.HandleException(ex, terminating: true);
            }
            finally
            {
                base.EndProcessing();
            }
        }

        // Discovers all init scripts in the solution, in dependency order. The result is cached, so the
        // discovery cost is paid once per cmdlet invocation even though both ProcessRecordCore and
        // EndProcessing call this.
        private IReadOnlyList<PowerShellPackageInitScript> GetScripts()
        {
            if (_scripts == null)
            {
                CheckSolutionState();
                _scripts = PackageInitScriptHelper.GetScripts(VsSolutionManager, ConfigSettings, PackageManager, Token);
            }

            return _scripts;
        }

        private void AddToolsPath(string toolsPath)
        {
            var currentPath = SessionState.PSVariable.GetValue("env:PATH") is string currentPathValue
                ? currentPathValue
                : string.Empty;
            if (!currentPath.Split(Path.PathSeparator).Any(path =>
                StringComparer.OrdinalIgnoreCase.Equals(path.Trim(), toolsPath)))
            {
                SessionState.PSVariable.Set("env:PATH", currentPath + Path.PathSeparator + toolsPath);
            }
        }
    }
}
