// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using Microsoft.Build.Framework;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using TaskLoggingHelper = Microsoft.Build.Utilities.TaskLoggingHelper;

namespace Microsoft.DotNet.SignTool;

internal sealed class BatchSignUtil
{
    private readonly TaskLoggingHelper _log;
    private readonly IBuildEngine _buildEngine;
    private readonly BatchSignInput _batchData;
    private readonly SignTool _signTool;
    private readonly string[] _itemsToSkipStrongNameCheck;
    private readonly Dictionary<SignedFileContentKey, string> _hashToCollisionIdMap;
    private Telemetry _telemetry;
    private readonly int _repackParallelism;
    private readonly long _maximumParallelFileSizeInBytes;
    private readonly SignedFileStore _signedFileStore;

    internal BatchSignUtil(IBuildEngine buildEngine,
        TaskLoggingHelper log,
        SignTool signTool,
        BatchSignInput batchData,
        string[] itemsToSkipStrongNameCheck,
        Dictionary<SignedFileContentKey, string> hashToCollisionIdMap,
        int repackParallelism = 0,
        long maximumParallelFileSizeInBytes = 0,
        Telemetry telemetry = null,
        SignedFileStore signedFileStore = null)
    {
        _signTool = signTool;
        _batchData = batchData;
        _log = log;
        _buildEngine = buildEngine;
        _itemsToSkipStrongNameCheck = itemsToSkipStrongNameCheck ?? Array.Empty<string>();
        _telemetry = telemetry;
        _hashToCollisionIdMap = hashToCollisionIdMap;
        _repackParallelism = repackParallelism > 0 ? repackParallelism : Environment.ProcessorCount;
        _maximumParallelFileSizeInBytes = maximumParallelFileSizeInBytes > 0 ?
            maximumParallelFileSizeInBytes : 2048L * 1024 * 1024 / _repackParallelism;
        _signedFileStore = signedFileStore;
    }

    internal void Go(bool doStrongNameCheck)
    {
        VerifyCertificates(_log);

        if (_log.HasLoggedErrors)
        {
            return;
        }

        // Remove strong name signing, as sn.exe would choke on already signed binaries.
        // Our new signing infra is more resilient, but sn.exe may be used as a backup
        // or when not signing locally.
        RemoveStrongNameSigning();

        // Next sign all of the files
        if (!SignFiles())
        {
            _log.LogError("Error during execution of signing process.");
            return;
        }

        if (!CopyFiles())
        {
            return;
        }

        // Check that all files have a strong name signature
        if (doStrongNameCheck)
        {
            VerifyStrongNameSigning();
        }

        // Validate the signing worked and produced actual signed binaries in all locations.
        // This is a recursive process since we process nested containers.
        foreach (var file in _batchData.FilesToSign)
        {
            VerifyAfterSign(_log, file);
        }

        if (_log.HasLoggedErrors)
        {
            return;
        }

        _log.LogMessage(MessageImportance.High, "Build artifacts signed and validated.");
    }

    private void RemoveStrongNameSigning()
    {
        foreach (var fileSignInfo in _batchData.FilesToSign.Where(x => x.IsPEFile() && !x.IsSignedByDependency))
        {
            if (fileSignInfo.SignInfo.ShouldStrongName)
            {
                _log.LogMessage($"Removing strong name signing from: '{fileSignInfo.FileName}'");
                _signTool.RemoveStrongNameSign(fileSignInfo.FullPath);
            }
        }
    }

    /// <summary>
    /// Actually sign all of the described files.
    /// </summary>
    private bool SignFiles()
    {
        // Generate the list of signed files in a deterministic order. Makes it easier to track down
        // bugs if repeated runs use the same ordering.
        var toProcessList = _batchData.FilesToSign.ToList();
        var toRepackSet = _batchData.FilesToSign.Where(x => x.ShouldRepack)?.Select(x => x.FullPath)?.ToHashSet();
        var round = 0;
        var trackedSet = new HashSet<SignedFileContentKey>();

        // Given a list of files that need signing, sign them in a batch.
        bool signGroup(IReadOnlyCollection<FileSignInfo> filesToSign, int signingRound)
        {
            var filesToNotarize = filesToSign.Where(fileInfo => fileInfo.SignInfo.ShouldNotarize).ToArray();
            if (filesToSign.Count == 0) return true;

            _log.LogMessage(MessageImportance.High, $"Round {signingRound}: Signing {filesToSign.Count} files" +
                $"{(filesToNotarize.Length > 0? $", Notarizing {filesToNotarize.Length} files" : "")}");

            foreach (var file in filesToSign)
            {
                string collisionIdInfo = string.Empty;
                if(_hashToCollisionIdMap != null)
                {
                    if(_hashToCollisionIdMap.TryGetValue(file.FileContentKey, out string collisionPriorityId) &&
                        !string.IsNullOrEmpty(collisionPriorityId))
                    {
                        collisionIdInfo = $"Collision Id='{collisionPriorityId}'";
                    }
                    
                }
                _log.LogMessage(MessageImportance.Low, $"{file} {collisionIdInfo}");
            }

            if (!_signTool.Sign(_buildEngine, signingRound, filesToSign))
            {
                return false;
            }

            if (_signedFileStore != null)
            {
                Parallel.ForEach(filesToSign, _signedFileStore.Add);
            }

            return true;
        }

        // Is this file a wix bundle? The installer engine of a bundle has to be signed before the bundle itself.
        bool isBundle(FileSignInfo file) => file.IsUnpackableWixContainer() && Path.GetExtension(file.FullPath) == ".exe";

        // Given a list of bundles that need signing, sign their installer engines.
        bool signEngines(IReadOnlyCollection<FileSignInfo> bundles, int signingRound)
        {
            if (bundles.Count == 0)
            {
                return true;
            }

            _log.LogMessage(MessageImportance.High, $"Round {signingRound}: Signing {bundles.Count} engines.");

            Dictionary<SignedFileContentKey, FileSignInfo> engines = new Dictionary<SignedFileContentKey, FileSignInfo>();
            var workingDirectory = Path.Combine(_signTool.TempDir, "engines");
            int engineContainer = 0;
            // extract engines
            foreach (var file in bundles)
            {
                string engineFileName = $"{Path.Combine(workingDirectory, $"{engineContainer}", file.FileName)}{SignToolConstants.MsiEngineExtension}";
                _log.LogMessage(MessageImportance.Normal, $"Extracting engine from {file.FullPath}");
                if (!RunWixTool("wix.exe", $"burn detach {file.FullPath} -engine {engineFileName}",
                    workingDirectory, _signTool.WixToolsPath, _log))
                {
                    _log.LogError($"Failed to extract engine from {file.FullPath}");
                    return false;
                }

                var fileUniqueKey = new SignedFileContentKey(file.ContentHash, engineFileName);

                engines.Add(fileUniqueKey, file);
                engineContainer++;
            }

            // sign engines
            bool signResult = _signTool.Sign(_buildEngine, signingRound, engines.Select(engine =>
                new FileSignInfo(new PathWithHash(engine.Key.FileName, engine.Value.ContentHash), engine.Value.SignInfo)));
            if(!signResult)
            {
                _log.LogError($"Failed to sign engines");
                return signResult;
            }

            // attach engines
            foreach (var engine in engines)
            {
                _log.LogMessage(MessageImportance.Normal, $"Attaching engine {engine.Key.FileName} to {engine.Value.FullPath}");

                try
                {
                    if (!RunWixTool("wix.exe",
                        $"burn reattach {engine.Value.FullPath} -engine {engine.Key.FileName} -o {engine.Value.FullPath}", workingDirectory,
                        _signTool.WixToolsPath, _log))
                    {
                        _log.LogError($"Failed to attach engine to {engine.Value.FullPath}");
                        return false;
                    }
                }
                finally
                {
                    // cleanup engines (they fail signing verification if they stay in the drop
                    File.Delete(engine.Key.FileName);
                }
            }
            return true;
        }

        // Given a group of file that are ready for processing,
        // repack those files that are containers.
        void repackGroup(IEnumerable<FileSignInfo> files, out int repackCount)
        {
            var repackList = files.Where(w => toRepackSet.Contains(w.FullPath)).ToList();

            repackCount = repackList.Count();

            if (repackCount == 0)
            {
                return;
            }
            _log.LogMessage(MessageImportance.High, $"Repacking {repackCount} containers.");

            // Repacking a container can need memory proportional to its size, so repacking many large
            // containers at once could cause OOMs. Bound the combined size of the containers being repacked
            // at the same time by the parallelism degree times the maximum parallel file size (2GB by default).
            long sizeBudget = _repackParallelism * _maximumParallelFileSizeInBytes;

            var costedRepackList = repackList.Select(file => (Item: file, Cost: new FileInfo(file.FullPath).Length)).ToList();

            _log.LogMessage(MessageImportance.High, $"Repacking {repackCount} containers in parallel, " +
                $"{costedRepackList.Count(item => item.Cost > _maximumParallelFileSizeInBytes)} of them large.");

            RunWithCostBudget(costedRepackList, _repackParallelism, sizeBudget, file =>
            {
                repackContainer(file);

                lock (toRepackSet)
                {
                    toRepackSet.Remove(file.FullPath);
                }
            });
        }

        void repackContainer(FileSignInfo file)
        {
            if (file.IsUnpackableContainer())
            {
                if (_batchData.ZipDataMap.TryGetValue(file.FileContentKey, out var zipData))
                {
                    _log.LogMessage($"Repacking container: '{file.FileName}'");
                    zipData.Repack(_log, _signTool.TempDir, _signTool.Wix3ToolsPath, _signTool.WixToolsPath, _signTool.PkgToolPath);
                }
                else
                {
                    if (!file.SignInfo.DoNotUnpack)
                    {
                        _log.LogError($"No zip data found for file '{file.FullPath}' to repack.");
                    }
                }
            }
            else
            {
                _log.LogError($"Don't know how to repack file '{file.FullPath}'");
            }
        }

        // Is this file ready to be signed or repackaged? That is are all of the items that it depends on already
        // signed, don't need signing, and are repacked.
        bool isReady(FileSignInfo file)
        {
            if (file.IsSignedByDependency)
            {
                if (!_signedFileStore.TryUseSignedContent(file))
                {
                    return false;
                }

                // It's signed already, so the containers that it's nested in don't have to wait for the next round.
                trackedSet.Add(file.FileContentKey);
                return true;
            }

            if (_batchData.ZipDataMap.TryGetValue(file.FileContentKey, out var zipData))
            {
                return zipData.NestedParts.Values.All(x => (!x.FileSignInfo.SignInfo.ShouldSign ||
                    trackedSet.Contains(x.FileSignInfo.FileContentKey)) && !toRepackSet.Contains(x.FileSignInfo.FullPath)
                    );
            }
            return true;
        }

        // Identify the next set of files that should be signed or repacked.
        // This is the set of files for which all of the dependencies have been signed,
        // are already signed, are repacked, etc.
        List<FileSignInfo> identifyNextGroup()
        {
            var list = new List<FileSignInfo>();
            var i = 0;
            while (i < toProcessList.Count)
            {
                var current = toProcessList[i];
                if (isReady(current))
                {
                    list.Add(current);
                    toProcessList.RemoveAt(i);
                }
                else
                {
                    i++;
                }
            }

            return list;
        }

        // Telemetry data
        double telemetryTotalFilesSigned = 0;
        double telemetryTotalFilesRepacked = 0;
        Stopwatch telemetrySignedTime = new Stopwatch();
        Stopwatch telemetryRepackedTime = new Stopwatch();

        try
        {
            // Core algorithm of batch signing.
            // While there are files left to process,
            //  Identify which files are ready for processing (ready to repack or sign)
            //  Repack those of that set that are containers
            //  Repeat these two steps until no more files become ready. A container that isn't signed itself is done
            //  once it's repacked, so the container that it's nested in can still be part of this round.
            //  Sign any of those files that need signing. Bundles take two steps, as their engine needs to be signed
            //  first. Do that in parallel with the other files, so that those don't have to wait for the engines.
            while (toProcessList.Count > 0)
            {
                var trackList = new List<FileSignInfo>();

                telemetryRepackedTime.Start();
                for (var readyList = identifyNextGroup(); readyList.Count > 0; readyList = identifyNextGroup())
                {
                    repackGroup(readyList, out int repackedCount);
                    telemetryTotalFilesRepacked += repackedCount;
                    trackList.AddRange(readyList);
                }
                telemetryRepackedTime.Stop();

                if (trackList.Count == 0)
                {
                    var filesOfDependencies = toProcessList.Where(file => file.IsSignedByDependency).ToArray();
                    if (filesOfDependencies.Length == 0)
                    {
                        throw new InvalidOperationException("No progress made on signing which indicates a bug");
                    }

                    _log.LogMessage(MessageImportance.High, $"Waiting for {filesOfDependencies.Length} files that dependencies sign.");
                    _signedFileStore.WaitForAny(filesOfDependencies);
                    continue;
                }

                var filesToSign = trackList.Where(file => file.SignInfo.ShouldSign && !file.IsSignedByDependency).ToArray();
                var bundles = filesToSign.Where(isBundle).ToArray();
                var otherFiles = filesToSign.Where(file => !isBundle(file)).ToArray();

                int otherFilesRound = otherFiles.Length > 0 ? round++ : round;
                int enginesRound = bundles.Length > 0 ? round++ : round;
                int bundlesRound = bundles.Length > 0 ? round++ : round;

                bool otherFilesSigned = false;
                bool bundlesSigned = false;

                telemetrySignedTime.Start();
                try
                {
                    Parallel.Invoke(
                        () => otherFilesSigned = signGroup(otherFiles, otherFilesRound),
                        () => bundlesSigned = signEngines(bundles, enginesRound) && signGroup(bundles, bundlesRound));
                }
                finally
                {
                    telemetrySignedTime.Stop();
                }

                if (!otherFilesSigned || !bundlesSigned)
                {
                    return false;
                }

                telemetryTotalFilesSigned += filesToSign.Length + bundles.Length;
                trackList.ForEach(x => trackedSet.Add(x.FileContentKey));
            }
        }
        finally
        {
            if (_telemetry != null)
            {
                _telemetry.AddMetric("Signed file count", telemetryTotalFilesSigned);
                _telemetry.AddMetric("Repacked file count", telemetryTotalFilesRepacked);
                _telemetry.AddMetric("Signing duration (s)", telemetrySignedTime.ElapsedMilliseconds / 1000);
                _telemetry.AddMetric("Repacking duration (s)", telemetryRepackedTime.ElapsedMilliseconds / 1000);
            }
        }

        return true;
    }

    /// <summary>
    /// Runs <paramref name="action"/> for each item, with at most <paramref name="parallelism"/> items at a time and
    /// the combined cost of the running items within <paramref name="costBudget"/>. Items whose cost is at least the
    /// budget run alone. The most expensive items that fit the remaining budget start first, as they usually take the
    /// longest. After an action throws, no further items start.
    /// </summary>
    internal static void RunWithCostBudget<T>(IEnumerable<(T Item, long Cost)> items, int parallelism, long costBudget, Action<T> action)
    {
        long costInFlight = 0;
        bool faulted = false;
        object costLock = new object();

        var pendingItems = items
            .Select(item => (item.Item, Cost: Math.Min(item.Cost, costBudget)))
            .OrderByDescending(item => item.Cost)
            .ToList();

        // Each worker takes the most expensive pending item that fits the remaining budget, so that a worker never
        // holds a slot waiting for budget while a cheaper item could run.
        Parallel.For(0, parallelism, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, _ =>
        {
            while (true)
            {
                (T Item, long Cost) item;
                lock (costLock)
                {
                    int index;
                    while (true)
                    {
                        if (faulted || pendingItems.Count == 0)
                        {
                            return;
                        }

                        index = pendingItems.FindIndex(pending => costInFlight == 0 || costInFlight + pending.Cost <= costBudget);
                        if (index >= 0)
                        {
                            break;
                        }

                        Monitor.Wait(costLock);
                    }

                    item = pendingItems[index];
                    pendingItems.RemoveAt(index);
                    costInFlight += item.Cost;
                }

                bool succeeded = false;
                try
                {
                    action(item.Item);
                    succeeded = true;
                }
                finally
                {
                    lock (costLock)
                    {
                        costInFlight -= item.Cost;
                        faulted |= !succeeded;
                        Monitor.PulseAll(costLock);
                    }
                }
            }
        });
    }

    internal static bool RunWixTool(string toolName, string arguments, string workingDirectory, string wixToolsPath, TaskLoggingHelper log)
    {
        if (wixToolsPath == null)
        {
            log.LogError("WixToolsPath must be defined to run WiX tooling. Wixpacks are used to produce signed msi's during post-build signing. If this repository is using in-build signing, remove '*.wixpack.zip' from ItemsToSign.");
            return false;
        }

        if (!Directory.Exists(wixToolsPath))
        {
            log.LogError($"WixToolsPath '{wixToolsPath}' not found.");
            return false;
        }

        if (!Directory.Exists(workingDirectory))
        {
            Directory.CreateDirectory(workingDirectory);
        }

        var processStartInfo = new ProcessStartInfo()
        {
            FileName = "cmd.exe",
            UseShellExecute = false,
            Arguments = $"/c {toolName} {arguments}",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        string path = processStartInfo.EnvironmentVariables["PATH"];
        path = $"{wixToolsPath};{path}";
        processStartInfo.EnvironmentVariables.Remove("PATH");
        processStartInfo.EnvironmentVariables.Add("PATH", path);

        var process = Process.Start(processStartInfo);
        // Read stdout/stderr to avoid deadlock when the pipe buffer fills up.
        string standardOutput = process.StandardOutput.ReadToEnd();
        string standardError = process.StandardError.ReadToEnd();
        process.WaitForExit();

        if (!string.IsNullOrWhiteSpace(standardOutput))
        {
            log.LogMessage(MessageImportance.Low, standardOutput);
        }
        if (!string.IsNullOrWhiteSpace(standardError))
        {
            log.LogMessage(MessageImportance.Low, standardError);
        }

        return process.ExitCode == 0;
    }

    private bool CopyFiles()
    {
        bool success = true;
        foreach (var entry in _batchData.FilesToCopy)
        {
            var src = entry.Key;
            var dst = entry.Value;

            try
            {
                _log.LogMessage($"Updating '{dst}' with signed content");
                File.Copy(src, dst, overwrite: true);
            }
            catch (Exception e)
            {
                _log.LogError($"Updating '{dst}' with signed content failed: '{e.Message}'");
                success = false;
            }
        }

        return success;
    }

    /// <summary>
    /// Sanity check the certificates that are attached to the various items. Ensure we aren't using, say, a VSIX
    /// certificate on a DLL for example.
    /// </summary>
    private void VerifyCertificates(TaskLoggingHelper log)
    {
        foreach (var fileName in _batchData.FilesToSign.Where(x => !x.IsSignedByDependency).OrderBy(x => x.FullPath))
        {
            bool isVsixCert = (!string.IsNullOrEmpty(fileName.SignInfo.Certificate) && IsVsixCertificate(fileName.SignInfo.Certificate)) ||
                                fileName.SignInfo.IsAlreadySigned && fileName.HasSignableParts;

            bool isInvalidEmptyCertificate = fileName.SignInfo.Certificate == null && !fileName.HasSignableParts && !fileName.SignInfo.IsAlreadySigned;

            if (fileName.IsPEFile())
            {
                if (isVsixCert)
                {
                    log.LogError($"Assembly {fileName} cannot be signed with a VSIX certificate");
                }
            }
            else if (fileName.IsVsix())
            {
                if (!isVsixCert)
                {
                    log.LogError($"VSIX {fileName} must be signed with a VSIX certificate");
                }

                if (fileName.SignInfo.StrongName != null)
                {
                    log.LogError($"VSIX {fileName} cannot be strong name signed.");
                }
            }
            else if (fileName.IsDeb())
            {
                if (isInvalidEmptyCertificate)
                {
                    log.LogError($"Deb package {fileName} should have a certificate name.");
                }
                if (!IsLinuxSignCertificate(fileName.SignInfo.Certificate))
                {
                    log.LogError($"Deb package {fileName} must be signed with a LinuxSign certificate.");
                }
            }
            else if (fileName.IsRpm())
            {
                if (isInvalidEmptyCertificate)
                {
                    log.LogError($"Rpm package {fileName} should have a certificate name.");
                }
                if (!IsLinuxSignCertificate(fileName.SignInfo.Certificate))
                {
                    log.LogError($"Rpm package {fileName} must be signed with a LinuxSign certificate.");
                }
            }
            else if (fileName.IsNupkg())
            {
                if(isInvalidEmptyCertificate)
                {
                    log.LogError($"Nupkg {fileName} should have a certificate name.");
                }

                if (fileName.SignInfo.StrongName != null)
                {
                    log.LogError($"Nupkg {fileName} cannot be strong name signed.");
                }
            }
            else if (fileName.IsPkg())
            {
                if(isInvalidEmptyCertificate)
                {
                    log.LogError($"Pkg {fileName} should have a certificate name.");
                }

                if (fileName.SignInfo.StrongName != null)
                {
                    log.LogError($"Pkg {fileName} cannot be strong name signed.");
                }
            }
            else if (fileName.IsAppBundle())
            {
                if (isInvalidEmptyCertificate)
                {
                    log.LogError($"AppBundle {fileName} should have a certificate name.");
                }

                if (fileName.SignInfo.StrongName != null)
                {
                    log.LogError($"AppBundle {fileName} cannot be strong name signed.");
                }
            }
            else if (fileName.IsZip())
            {
                // Zip files can't be signed without a detached signature. If a certificate is provided but the signature is not detached.
                if (!fileName.SignInfo.GeneratesDetachedSignature && fileName.SignInfo.Certificate != null)
                {
                    log.LogError($"'{fileName}' may only be signed with a detached signature. '{fileName.SignInfo.Certificate}' does not produce a detached signature");
                }

                if (fileName.SignInfo.StrongName != null)
                {
                    log.LogError($"Zip {fileName} cannot be strong name signed.");
                }
            }
            else if (fileName.IsTarGZip())
            {
                // Tar.gz files can't be signed without a detached signature. If a certificate is provided but the signature is not detached.
                if (!fileName.SignInfo.GeneratesDetachedSignature && fileName.SignInfo.Certificate != null)
                {
                    log.LogError($"'{fileName}' may only be signed with a detached signature. '{fileName.SignInfo.Certificate}' does not produce a detached signature");
                }
                
                if (fileName.SignInfo.StrongName != null)
                {
                    log.LogError($"TarGZip {fileName} cannot be strong name signed.");
                }
            }
            if (fileName.IsExecutableWixContainer())
            {
                if (isInvalidEmptyCertificate)
                {
                    log.LogError($"Wix file {fileName} should have a certificate name.");
                }

                if (fileName.SignInfo.StrongName != null)
                {
                    log.LogError($"Wix file {fileName} cannot be strong name signed.");
                }
            }
        }
    }

    /// <summary>
    /// Recursively verify that files are signed properly.
    /// </summary>
    /// <param name="log"></param>
    /// <param name="file"></param>
    private void VerifyAfterSign(TaskLoggingHelper log, FileSignInfo file)
    {
        // No need to check if the file should not have been signed.
        if (file.SignInfo.ShouldSign)
        {
            // For files with detached signatures, verify the .sig file exists
            if (file.SignInfo.GeneratesDetachedSignature)
            {
                string sigFilePath = file.DetachedSignatureFullPath;
                if (!File.Exists(sigFilePath))
                {
                    _log.LogError($"Detached signature file {sigFilePath} does not exist for {file.FullPath}");
                }
                else
                {
                    var fileInfo = new FileInfo(sigFilePath);
                    if (fileInfo.Length == 0)
                    {
                        _log.LogError($"Detached signature file {sigFilePath} is empty.");
                    }
                    else
                    {
                        _log.LogMessage(MessageImportance.Low, $"Detached signature file {sigFilePath} exists and is non-empty.");
                    }
                }
            }
            else if (file.IsPEFile())
            {
                using (var stream = File.OpenRead(file.FullPath))
                {
                    var status = _signTool.VerifySignedPEFile(stream);
                    LogSigningStatus(file, status, "PE file");
                }
            }
            else if (file.IsDeb())
            {
                var status = _signTool.VerifySignedDeb(log, file.FullPath);
                LogSigningStatus(file, status, "Debian package");
            }
            else if (file.IsRpm())
            {
                var status = _signTool.VerifySignedRpm(log, file.FullPath);
                LogSigningStatus(file, status, "RPM package");
            }
            else if (file.IsPowerShellScript())
            {
                var status = _signTool.VerifySignedPowerShellFile(file.FullPath);
                LogSigningStatus(file, status, "Powershell file");
            }
            else if (file.IsPkg() || file.IsAppBundle())
            {
                var status = _signTool.VerifySignedPkgOrAppBundle(_log, file.FullPath, _signTool.PkgToolPath);
                LogSigningStatus(file, status, "Pkg or app");
            }
            else if (file.IsNupkg())
            {
                var status = _signTool.VerifySignedNuGet(file.FullPath);
                LogSigningStatus(file, status, "Nuget package");
            } 
            else if (file.IsVsix())
            {
                var status = _signTool.VerifySignedVSIX(file.FullPath);
                LogSigningStatus(file, status, "VSIX package");
            }
        }

        if (_batchData.ZipDataMap.TryGetValue(file.FileContentKey, out var zipData))
        {
            foreach (var nestedPart in zipData.NestedParts.Values)
            {
                VerifyAfterSign(log, nestedPart.FileSignInfo);
            }
        }

        void LogSigningStatus(FileSignInfo file, SigningStatus status, string fileType)
        {
            if (status == SigningStatus.NotSigned)
            {
                _log.LogError($"{fileType} {file.FullPath} is not signed properly.");
            }
            else if (status == SigningStatus.Unknown)
            {
                _log.LogMessage(MessageImportance.Low, $"Signing status of {file.FullPath} could not be determined.");
            }
            else
            {
                _log.LogMessage(MessageImportance.Low, $"{fileType} {file.FullPath} is signed properly");
            }
        }
    }

    private void VerifyStrongNameSigning()
    {
        foreach (var file in _batchData.FilesToSign)
        {
            if (_itemsToSkipStrongNameCheck.Contains(file.FileName))
            {
                _log.LogMessage($"Skipping strong-name validation for {file.FullPath}.");
                continue;
            }

            if (file.IsManaged() && !file.IsCrossgened())
            {
                if (_signTool.VerifyStrongNameSign(file.FullPath) != SigningStatus.Signed)
                {
                    _log.LogError($"Assembly {file.FullPath} is not strong-name signed correctly.");
                }
                else
                {
                    _log.LogMessage(MessageImportance.Low, $"Assembly {file.FullPath} strong-name signature is valid.");
                }
            }
        }
    }

    private static bool IsVsixCertificate(string certificate) => certificate.StartsWith("Vsix", StringComparison.OrdinalIgnoreCase);

    private static bool IsLinuxSignCertificate(string certificate) => certificate.StartsWith("LinuxSign", StringComparison.OrdinalIgnoreCase);
}
