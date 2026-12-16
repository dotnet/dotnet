// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Samples machine-wide and per-repository resource usage while the VMR builds, so that build time regressions
// can be split into "a repository did more work" and "a repository was slowed down by contention with the
// repositories that built in parallel on the same machine".
//
// Started in the background by build.sh / eng/build.ps1 via `dotnet run --file`. Writes one JSON object per line
// and stops when the stop file appears, the parent build process exits or a termination signal arrives.
// The monitor must never fail or slow down the build: sampling errors are swallowed and the build scripts ignore
// its exit code.
//
// Only the BCL is used, so that building the app doesn't restore any packages.

// File-based apps default to PublishAot=true, which would restore the Native AOT compiler and runtime packs.
#:property PublishAot=false
// The [LibraryImport] source generator emits unsafe code.
#:property AllowUnsafeBlocks=true

using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

Options? options = Options.Parse(args);
if (options is null)
{
    Console.Error.WriteLine(Options.Usage);
    return;
}

new ResourceMonitor(options).Run();

sealed class Options
{
    public const string Usage =
        "Usage: resource-monitor --output <file.jsonl> [--summary <file.txt>] [--stop-file <file>] [--pid-file <file>]" + "\n" +
        "                        [--parent-pid <pid>] [--repo-root <dir>] [--interval <seconds>] [--label <text>]" + "\n" +
        "                        [--max-duration-hours <hours>] [--peak-interval <seconds>]";

    public string Output = "";
    public string? Summary;
    public string? StopFile;
    public string? PidFile;
    public int ParentPid;
    public string? RepoRoot;
    public double IntervalSeconds = 15;
    // Memory is also read in between samples, so that short peaks (e.g. parallel crossgen) aren't missed. 0 disables it.
    public double PeakIntervalSeconds = 2;
    public double MaxDurationHours = 10;
    public string? Label;

    public static Options? Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i + 1 < args.Length; i += 2)
        {
            string value = args[i + 1];
            switch (args[i].ToLowerInvariant())
            {
                case "--output": o.Output = value; break;
                case "--summary": o.Summary = value; break;
                case "--stop-file": o.StopFile = value; break;
                case "--pid-file": o.PidFile = value; break;
                case "--parent-pid": int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out o.ParentPid); break;
                case "--repo-root": o.RepoRoot = value; break;
                case "--interval": if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double s) && s >= 1) { o.IntervalSeconds = s; } break;
                case "--peak-interval": if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double p) && (p == 0 || p >= 0.25)) { o.PeakIntervalSeconds = p; } break;
                case "--max-duration-hours": if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double h) && h > 0) { o.MaxDurationHours = h; } break;
                case "--label": o.Label = value; break;
                default: return null;
            }
        }

        return string.IsNullOrEmpty(o.Output) ? null : o;
    }
}

sealed class ResourceMonitor
{
    const string VmrGroup = "_vmr";
    const string CompilerServerGroup = "_compiler-server";
    const string OtherGroup = "_other";

    readonly Options _options;
    readonly Platform _platform;
    readonly Attributor _attributor;
    readonly Summary _summary;
    readonly int _selfPid = Environment.ProcessId;
    readonly int _launcherPid;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly string? _diskFreePath;
    volatile bool _signaled;
    Process? _parent;
    long _parentStartKey = -1;
    Dictionary<(int Pid, long Start), ProcState>? _previousProcesses;
    Dictionary<(int Pid, long Start), (double Cpu, long IoRead, long IoWrite)>? _carriedDeductions;
    List<(int Pid, double Cores, long RssBytes)> _compilerServers = new();
    // The job objects of build processes (Windows), e.g. a compiler server whose CPU time is included in the job of the
    // repository that started it.
    Dictionary<(int Pid, long Start), JobMembership> _jobMemberships = new();
    Dictionary<string, double> _foreignJobCpu = new(StringComparer.Ordinal);
    // The group of each process seen in the last sample or peak reading, and the peaks since the last sample.
    Dictionary<(int Pid, long Start), string?> _knownGroups = new();
    double _memUsedMax = double.NaN;
    Dictionary<string, long>? _groupRssMax;

    public ResourceMonitor(Options options)
    {
        _options = options;
        _diskFreePath = Safe(() => Path.GetDirectoryName(Path.GetFullPath(options.Output)), null);
        _platform = Platform.Create(_diskFreePath ?? Environment.CurrentDirectory);
        _attributor = new Attributor(options.RepoRoot, _platform);
        _summary = new Summary(_platform.CpuCount, _platform.IsLoweredPriority);
        _launcherPid = Safe(() => _platform.GetParentPid(_selfPid), 0);
    }

    public void Run()
    {
        TryWriteFile(_options.PidFile, _selfPid.ToString(CultureInfo.InvariantCulture));
        var registrations = new List<IDisposable>();
        try
        {
            RegisterSignals(registrations);
            OpenParent();
            if (_parent is not null)
            {
                try { _platform.TrackBuild(_options.ParentPid, [_selfPid, _launcherPid]); } catch { }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_options.Output))!);
            using var output = new FileStream(_options.Output, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

            WriteRecord(output, WriteStartRecord);

            // Prime the cumulative counters so that the first sample reports rates over a full interval.
            TakeSample(0, null);

            double interval = _options.IntervalSeconds;
            double peakInterval = _options.PeakIntervalSeconds > 0 && _options.PeakIntervalSeconds < interval ? _options.PeakIntervalSeconds : 0;
            double maxDuration = _options.MaxDurationHours * 3600;
            double last = 0;
            double next = interval;
            double nextPeak = peakInterval > 0 ? peakInterval : double.PositiveInfinity;
            while (true)
            {
                bool stop = ShouldStop();
                double now = _clock.Elapsed.TotalSeconds;
                if (stop || now >= maxDuration || now >= next)
                {
                    if (now - last >= 0.5)
                    {
                        double elapsed = now - last;
                        WriteRecord(output, w => TakeSample(elapsed, w));
                        last = now;
                    }

                    if (stop || now >= maxDuration)
                    {
                        break;
                    }

                    next += interval;
                    if (next <= now)
                    {
                        next = now + interval;
                    }

                    nextPeak = peakInterval > 0 ? _clock.Elapsed.TotalSeconds + peakInterval : double.PositiveInfinity;
                    continue;
                }

                if (now >= nextPeak)
                {
                    ReadPeaks();
                    nextPeak = _clock.Elapsed.TotalSeconds + peakInterval;
                    continue;
                }

                Thread.Sleep(TimeSpan.FromSeconds(Math.Clamp(Math.Min(next, nextPeak) - now, 0.05, 1.0)));
            }

            WriteRecord(output, WriteSummaryRecord);
            if (_options.Summary is not null)
            {
                TryWriteFile(_options.Summary, _summary.ToText(_options));
            }
        }
        finally
        {
            foreach (IDisposable registration in registrations)
            {
                registration.Dispose();
            }

            if (_options.PidFile is not null)
            {
                try { File.Delete(_options.PidFile); } catch { }
            }
        }
    }

    void RegisterSignals(List<IDisposable> registrations)
    {
        try
        {
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                _signaled = true;
            };
        }
        catch { }

        foreach (PosixSignal signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT, PosixSignal.SIGHUP, PosixSignal.SIGQUIT })
        {
            try
            {
                registrations.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    context.Cancel = true;
                    _signaled = true;
                }));
            }
            catch { }
        }
    }

    void OpenParent()
    {
        if (_options.ParentPid <= 0)
        {
            return;
        }

        try
        {
            _parent = Process.GetProcessById(_options.ParentPid);
            _parentStartKey = _platform.GetStartKey(_options.ParentPid);
        }
        catch
        {
            _signaled = true;
        }
    }

    bool ShouldStop()
    {
        if (_signaled)
        {
            return true;
        }

        if (_options.StopFile is not null && File.Exists(_options.StopFile))
        {
            return true;
        }

        if (_parent is not null)
        {
            try
            {
                if (_parent.HasExited)
                {
                    return true;
                }

                // Process.HasExited doesn't detect zombies or PID reuse of non-child processes on all platforms.
                if (_parentStartKey >= 0 && _platform.GetStartKey(_options.ParentPid) != _parentStartKey)
                {
                    return true;
                }
            }
            catch
            {
                return true;
            }
        }

        return false;
    }

    void WriteStartRecord(Utf8JsonWriter w)
    {
        w.WriteString("type", "start");
        w.WriteNumber("version", 2);
        w.WriteString("ts", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        if (_options.Label is not null)
        {
            w.WriteString("label", _options.Label);
        }

        w.WriteString("os", RuntimeInformation.OSDescription);
        w.WriteString("arch", RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant());
        w.WriteString("process_arch", RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());
        w.WriteString("machine", Safe(() => Environment.MachineName, ""));
        w.WriteNumber("cpu_count", _platform.CpuCount);
        if (Safe(() => _platform.CpuModel, null) is string cpuModel)
        {
            w.WriteString("cpu_model", cpuModel);
        }

        if (Safe<double?>(() => _platform.CpuLimitCores, null) is double cpuLimit)
        {
            WriteNumber(w, "cpu_limit_cores", cpuLimit);
        }

        if (Safe<bool?>(() => _platform.IsContainer, null) is bool container)
        {
            w.WriteBoolean("container", container);
        }

        if (_diskFreePath is not null && Safe(() => new DriveInfo(_diskFreePath).DriveFormat, null) is string filesystem)
        {
            w.WriteString("filesystem", filesystem);
        }

        // Identifies the CI agent image, so that changes in build time can be correlated with image updates.
        var agent = new[] { "ImageOS", "ImageVersion", "AGENT_NAME", "AGENT_MACHINENAME", "AGENT_OS", "AGENT_OSARCHITECTURE" }
            .Select(name => (Name: name, Value: Environment.GetEnvironmentVariable(name)))
            .Where(v => !string.IsNullOrEmpty(v.Value))
            .ToList();
        if (agent.Count > 0)
        {
            w.WriteStartObject("agent");
            foreach ((string name, string? value) in agent)
            {
                w.WriteString(name, value);
            }

            w.WriteEndObject();
        }

        w.WriteNumber("interval_s", _options.IntervalSeconds);
        if (_options.PeakIntervalSeconds > 0 && _options.PeakIntervalSeconds < _options.IntervalSeconds)
        {
            WriteNumber(w, "peak_interval_s", _options.PeakIntervalSeconds);
        }

        if (_platform.PriorityScale is string priorityScale)
        {
            w.WriteString("priority_scale", priorityScale);
        }

        if (_options.RepoRoot is not null)
        {
            w.WriteString("repo_root", _options.RepoRoot);
        }

        w.WriteNumber("pid", _selfPid);
        w.WriteNumber("parent_pid", _options.ParentPid);
    }

    void WriteSummaryRecord(Utf8JsonWriter w)
    {
        w.WriteString("type", "summary");
        w.WriteString("ts", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        _summary.Write(w, SelfCpuSeconds());
    }

    double SelfCpuSeconds() => Safe(() => Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds, 0);

    // Takes one sample. A null writer primes the cumulative counters without producing output.
    void TakeSample(double interval, Utf8JsonWriter? w)
    {
        var machine = new Metrics();
        var disks = new SortedDictionary<string, Metrics>(StringComparer.Ordinal);
        Dictionary<string, GroupSample>? groups = null;
        List<(string Name, int Pid, double Cores)>? topOther = null;

        try { groups = SampleProcesses(interval, machine, out topOther); } catch { }
        try { AddGroupJobs(groups, _platform.ReadGroups(priming: w is null)); } catch { }
        try { _platform.ReadMachine(machine, disks, interval); } catch { }
        try { _platform.ReadBuild(machine, interval); } catch { }
        try { _platform.ReadNetwork(machine, interval); } catch { }

        if (w is null)
        {
            ResetPeaks();
            return;
        }

        double? diskFree = _diskFreePath is null ? null : Safe<double?>(() => new DriveInfo(_diskFreePath).AvailableFreeSpace, null);
        machine.Add("disk_free_bytes", diskFree);

        // The peaks since the last sample, including this sample's values.
        if (PeaksEnabled && machine.Get("mem_used_bytes") is double memUsed)
        {
            machine.Add("mem_used_max_bytes", double.IsNaN(_memUsedMax) ? memUsed : Math.Max(memUsed, _memUsedMax));
        }

        if (groups is not null && _groupRssMax is not null)
        {
            foreach ((string name, GroupSample g) in groups)
            {
                g.RssMaxBytes = Math.Max(g.RssBytes, _groupRssMax.GetValueOrDefault(name));
            }
        }

        double attributedCores = groups?.Values.Sum(g => g.CpuSeconds) / interval ?? 0;
        if (groups is not null && machine.Get("cpu_busy_pct") is double busy)
        {
            machine.Add("unaccounted_cpu_cores", Math.Max(0, busy / 100 * _platform.CpuCount - attributedCores));
        }

        // The build's CPU time (Windows job accounting) includes processes that started and exited between two
        // samples, which per-process sampling can't see.
        if (groups is not null && machine.Get("build_cpu_cores") is double buildCores)
        {
            double buildAttributedCores = groups.Sum(g => g.Value.BuildCpuSeconds(g.Key == OtherGroup)) / interval;
            machine.Add("build_unattributed_cpu_cores", Math.Max(0, buildCores - buildAttributedCores));
        }

        _summary.Add(interval, machine, disks, groups);
        _summary.AddGroupPeaks(_groupRssMax);

        // Groups whose processes all exited before this sample still get their peak in the timeline. They are added
        // after the summary so that they don't count as active in this sample.
        if (groups is not null && _groupRssMax is not null)
        {
            foreach ((string name, long bytes) in _groupRssMax)
            {
                if (bytes > 0 && !groups.ContainsKey(name))
                {
                    groups[name] = new GroupSample { RssMaxBytes = bytes };
                }
            }
        }

        ResetPeaks();

        w.WriteString("type", "sample");
        w.WriteString("ts", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        WriteNumber(w, "t_s", _clock.Elapsed.TotalSeconds);
        WriteNumber(w, "interval_s", interval);
        foreach ((string name, double value) in machine.Values)
        {
            WriteNumber(w, name, value);
        }

        if (disks.Count > 0)
        {
            w.WriteStartObject("disks");
            foreach ((string name, Metrics metrics) in disks)
            {
                w.WriteStartObject(name);
                foreach ((string metric, double value) in metrics.Values)
                {
                    WriteNumber(w, metric, value);
                }

                w.WriteEndObject();
            }

            w.WriteEndObject();
        }

        if (groups is not null)
        {
            w.WriteStartObject("groups");
            foreach ((string name, GroupSample g) in groups.OrderByDescending(g => g.Value.CpuSeconds).ThenBy(g => g.Key, StringComparer.Ordinal))
            {
                w.WriteStartObject(name);
                WriteNumber(w, "cpu_cores", g.CpuSeconds / interval);
                w.WriteNumber("rss_bytes", g.RssBytes);
                if (g.RssMaxBytes > 0)
                {
                    w.WriteNumber("rss_max_bytes", g.RssMaxBytes);
                }

                w.WriteNumber("procs", g.Processes);
                if (g.NewProcesses > 0)
                {
                    w.WriteNumber("new_procs", g.NewProcesses);
                }

                if (!double.IsNaN(g.JobCpuSeconds))
                {
                    WriteNumber(w, "job_cpu_cores", g.JobCpuSeconds / interval);
                    w.WriteNumber("job_process_starts", g.JobProcessStarts);
                }

                if (g.HasIo)
                {
                    WriteNumber(w, "io_read_bytes_per_s", g.IoReadBytes / interval);
                    WriteNumber(w, "io_write_bytes_per_s", g.IoWriteBytes / interval);
                }

                w.WriteEndObject();
            }

            w.WriteEndObject();
        }

        if (topOther is { Count: > 0 })
        {
            w.WriteStartArray("top_other");
            foreach ((string name, int pid, double cores) in topOther)
            {
                w.WriteStartObject();
                w.WriteString("name", name);
                w.WriteNumber("pid", pid);
                WriteNumber(w, "cpu_cores", cores);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        // Each compiler server instance serves the repositories that use the same compiler (toolset) path. The
        // summary maps the PIDs to their command lines.
        if (groups is not null && _compilerServers.Count > 0)
        {
            w.WriteStartArray("compiler_servers");
            foreach ((int pid, double cores, long rss) in _compilerServers)
            {
                w.WriteStartObject();
                w.WriteNumber("pid", pid);
                WriteNumber(w, "cpu_cores", cores);
                w.WriteNumber("rss_bytes", rss);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }
    }

    static bool IsRepositoryGroup(string group) => !group.StartsWith('_');

    bool PeaksEnabled => _options.PeakIntervalSeconds > 0 && _options.PeakIntervalSeconds < _options.IntervalSeconds;

    void ResetPeaks()
    {
        _memUsedMax = double.NaN;
        _groupRssMax = null;
    }

    // Reads the machine's used memory and the resident memory of each group in between two samples. Only cheap
    // readings: processes keep the group they had in the last sample, and only new processes are classified.
    void ReadPeaks()
    {
        try
        {
            if (_platform.ReadMemoryUsed() is double used && (double.IsNaN(_memUsedMax) || used > _memUsedMax))
            {
                _memUsedMax = used;
            }
        }
        catch { }

        try
        {
            if (_previousProcesses is null || _platform.ReadProcessMemory() is not List<ProcInfo> processes)
            {
                return;
            }

            var byPid = new Dictionary<int, ProcInfo>(processes.Count);
            foreach (ProcInfo p in processes)
            {
                byPid[p.Pid] = p;
            }

            _attributor.BeginSample(byPid);
            var rss = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (ProcInfo p in processes)
            {
                var key = (p.Pid, p.StartKey);
                if (!_knownGroups.TryGetValue(key, out string? group))
                {
                    group = p.Pid == _selfPid || p.Pid == _launcherPid ? null : _attributor.Classify(p, _options.ParentPid);
                    _knownGroups[key] = group;
                }

                if (group is not null)
                {
                    rss[group] = rss.GetValueOrDefault(group) + p.RssBytes;
                }
            }

            _groupRssMax ??= new Dictionary<string, long>(StringComparer.Ordinal);
            foreach ((string group, long bytes) in rss)
            {
                _groupRssMax[group] = Math.Max(bytes, _groupRssMax.GetValueOrDefault(group));
            }
        }
        catch { }
    }

    // Adds the CPU time of each repository's job (Windows), minus that of the processes in the job that belong to
    // another group, e.g. a compiler server started by the repository that also serves other repositories.
    void AddGroupJobs(Dictionary<string, GroupSample>? groups, Dictionary<string, (double CpuSeconds, int ProcessStarts)>? jobs)
    {
        if (groups is null || jobs is null)
        {
            return;
        }

        foreach ((string name, (double cpu, int starts)) in jobs)
        {
            double jobCpu = Math.Max(0, cpu - _foreignJobCpu.GetValueOrDefault(name));
            if (!groups.TryGetValue(name, out GroupSample? g))
            {
                // A repository that has finished keeps its job; don't report it as active.
                if (jobCpu <= 0 && starts == 0)
                {
                    continue;
                }

                groups[name] = g = new GroupSample();
            }

            g.JobCpuSeconds = jobCpu;
            g.JobProcessStarts = starts;
        }
    }

    Dictionary<string, GroupSample>? SampleProcesses(double interval, Metrics machine, out List<(string Name, int Pid, double Cores)>? topOther)
    {
        topOther = null;
        _compilerServers = new();
        List<ProcInfo>? processes = _platform.ReadProcesses(machine, interval);
        if (processes is null)
        {
            return null;
        }

        var byPid = new Dictionary<int, ProcInfo>(processes.Count);
        foreach (ProcInfo p in processes)
        {
            byPid[p.Pid] = p;
        }

        // CPU time and I/O of processes that exited since the last sample are accounted to their parent's cumulative
        // children time and I/O counters when they are reaped (Linux; CPU only on macOS). Subtract what was already counted while they
        // were alive. When a whole chain of processes exits, it rolls up to the nearest ancestor that is still alive.
        Dictionary<int, (double Cpu, long IoRead, long IoWrite)>? countedChildren = null;
        if (_platform.IncludesReapedChildren && _previousProcesses is not null)
        {
            countedChildren = new Dictionary<int, (double Cpu, long IoRead, long IoWrite)>();
            var previousByPid = new Dictionary<int, (long Start, ProcState State)>(_previousProcesses.Count);
            foreach (((int pid, long start), ProcState state) in _previousProcesses)
            {
                previousByPid[pid] = (start, state);
            }

            bool IsAlive(int pid, long start) => byPid.TryGetValue(pid, out ProcInfo? current) && current.StartKey == start;

            foreach (((int pid, long start), ProcState state) in _previousProcesses)
            {
                if (IsAlive(pid, start))
                {
                    continue;
                }

                int ancestor = state.ParentPid;
                for (int hops = 0; hops < 64 && previousByPid.TryGetValue(ancestor, out var parent) && !IsAlive(ancestor, parent.Start); hops++)
                {
                    ancestor = parent.State.ParentPid;
                }

                // A deduction carried over for this process covers children it reaped after its counters were last
                // read, which its counters (now part of the ancestor's) include but the stored state doesn't.
                var carried = _carriedDeductions?.GetValueOrDefault((pid, start)) ?? default;
                var counted = countedChildren.GetValueOrDefault(ancestor);
                countedChildren[ancestor] = (
                    counted.Cpu + state.CpuSeconds + state.ChildCpuSeconds + carried.Cpu,
                    counted.IoRead + Math.Max(0, state.IoReadBytes) + carried.IoRead,
                    counted.IoWrite + Math.Max(0, state.IoWriteBytes) + carried.IoWrite);
            }
        }

        var groups = new Dictionary<string, GroupSample>(StringComparer.Ordinal);
        var others = new List<(string Name, int Pid, double Cores)>();
        var next = new Dictionary<(int Pid, long Start), ProcState>(processes.Count);
        var nextCarried = new Dictionary<(int Pid, long Start), (double Cpu, long IoRead, long IoWrite)>();
        var nextJobMemberships = new Dictionary<(int Pid, long Start), JobMembership>();
        var nextKnownGroups = new Dictionary<(int Pid, long Start), string?>(processes.Count);
        _foreignJobCpu = new Dictionary<string, double>(StringComparer.Ordinal);
        bool primed = _previousProcesses is not null;
        _attributor.BeginSample(byPid);

        foreach (ProcInfo p in processes)
        {
            var key = (p.Pid, p.StartKey);
            ProcState? previous = null;
            _previousProcesses?.TryGetValue(key, out previous);

            string? group = p.Pid == _selfPid || p.Pid == _launcherPid ? null : _attributor.Classify(p, _options.ParentPid);
            // Peak sampling can observe a new build process while its short-lived parent is still
            // alive. Do not lose that positive attribution when the full sample later sees the
            // surviving process without enough ancestry, command-line or working-directory evidence.
            if (group == OtherGroup &&
                _knownGroups.TryGetValue(key, out string? knownGroup) &&
                knownGroup is not null and not OtherGroup)
            {
                group = knownGroup;
            }
            nextKnownGroups[key] = group;
            if (group is not null && group != OtherGroup)
            {
                _platform.ReadIo(p);
            }

            JobMembership? membership = null;
            // Also for new "_other" processes: a worker that inherited a repository's job can outlive its parent before
            // it is first seen.
            if (previous is null && group is not null)
            {
                membership = Safe(() => _platform.TrackGroupProcess(p, IsRepositoryGroup(group) ? group : null), null);
            }
            else if (_jobMemberships.TryGetValue(key, out JobMembership known))
            {
                membership = known;
            }

            // Keep every known membership, also when it matches the current group: the process can be reclassified
            // later (e.g. to "_other" when its repository's build process exited) and still be in the repository's job.
            if (membership is JobMembership m)
            {
                nextJobMemberships[key] = m;
            }

            string? jobGroup = membership?.Group is string mg && mg != group ? mg : null;

            // A child can exit and be reaped after its parent's counters were read, so the parent's counters may not
            // include it yet. Carry the unused part of the deduction over to the next sample (once).
            var reaped = countedChildren?.GetValueOrDefault(p.Pid) ?? default;
            var carried = _carriedDeductions?.GetValueOrDefault(key) ?? default;
            if (previous is not null && (reaped.Cpu > 0 || reaped.IoRead > 0 || reaped.IoWrite > 0))
            {
                var unused = (
                    Cpu: Math.Max(0, reaped.Cpu - Math.Max(0, p.ChildCpuSeconds - previous.ChildCpuSeconds - carried.Cpu)),
                    IoRead: UnusedIo(reaped.IoRead, p.IoReadBytes, previous.IoReadBytes, carried.IoRead),
                    IoWrite: UnusedIo(reaped.IoWrite, p.IoWriteBytes, previous.IoWriteBytes, carried.IoWrite));
                if (unused.Cpu > 0 || unused.IoRead > 0 || unused.IoWrite > 0)
                {
                    nextCarried[key] = unused;
                }
            }

            var deduction = (Cpu: reaped.Cpu + carried.Cpu, IoRead: reaped.IoRead + carried.IoRead, IoWrite: reaped.IoWrite + carried.IoWrite);

            // Keep the last known I/O when it can't be read (e.g. a zombie), plus what was already counted for the
            // children it reaped since then, so that all of it is still subtracted once this process is reaped.
            next[key] = new ProcState(
                p.PPid,
                p.CpuSeconds,
                p.ChildCpuSeconds,
                RetainIo(p.IoReadBytes, previous?.IoReadBytes, deduction.IoRead),
                RetainIo(p.IoWriteBytes, previous?.IoWriteBytes, deduction.IoWrite));
            if (!primed || group is null)
            {
                continue;
            }

            // Only the process's own CPU time has a known priority (and process name): reaped children can have run
            // at another priority.
            double ownCpu = Math.Max(0, p.CpuSeconds - (previous?.CpuSeconds ?? 0));
            double cpu = ownCpu;
            if (_platform.IncludesReapedChildren)
            {
                cpu += Math.Max(0, p.ChildCpuSeconds - (previous?.ChildCpuSeconds ?? 0) - deduction.Cpu);
            }

            if (!groups.TryGetValue(group, out GroupSample? g))
            {
                groups[group] = g = new GroupSample();
            }

            g.CpuSeconds += cpu;
            g.RssBytes += p.RssBytes;
            g.Processes++;
            if (p.Priority is int priority && ownCpu > 0)
            {
                g.CpuByPriority ??= new Dictionary<int, double>();
                g.CpuByPriority[priority] = g.CpuByPriority.GetValueOrDefault(priority) + ownCpu;
            }
            if (previous is null)
            {
                g.NewProcesses++;
            }

            if (jobGroup is not null)
            {
                _foreignJobCpu[jobGroup] = _foreignJobCpu.GetValueOrDefault(jobGroup) + cpu;
            }

            if (membership is JobMembership jm)
            {
                if (jm.Group != group)
                {
                    g.OutsideJobCpuSeconds += cpu;
                }

                if (jm.InBuild)
                {
                    g.InBuildCpuSeconds += cpu;
                }
                else
                {
                    g.OutsideBuildCpuSeconds += cpu;
                }
            }

            // "_other" can include build processes that outlived their repository's process; keep them out of the
            // lists of processes outside of the build.
            bool listed = group != OtherGroup || membership is not { InBuild: true };
            if (listed)
            {
                _summary.AddProcess(group, p.Name, ownCpu);
            }

            if (group == CompilerServerGroup && _attributor.IsCompilerServer(p))
            {
                _summary.AddCompilerServer(key, () => _platform.ReadCommandLine(p), () => _platform.ReadCompilerPath(p), cpu, p.RssBytes, _clock.Elapsed.TotalSeconds);
                _compilerServers.Add((p.Pid, interval > 0 ? cpu / interval : 0, p.RssBytes));
            }

            if (p.IoReadBytes >= 0 && p.IoWriteBytes >= 0)
            {
                g.HasIo = true;
                g.IoReadBytes += Math.Max(0, p.IoReadBytes - (previous is { IoReadBytes: >= 0 } ? previous.IoReadBytes : 0) - deduction.IoRead);
                g.IoWriteBytes += Math.Max(0, p.IoWriteBytes - (previous is { IoWriteBytes: >= 0 } ? previous.IoWriteBytes : 0) - deduction.IoWrite);
            }

            if (group == OtherGroup && listed && interval > 0 && ownCpu / interval >= 0.05)
            {
                others.Add((p.Name, p.Pid, ownCpu / interval));
            }
        }

        _previousProcesses = next;
        _carriedDeductions = nextCarried;
        _jobMemberships = nextJobMemberships;
        _knownGroups = nextKnownGroups;
        _attributor.EndSample(next.Keys);
        topOther = others.OrderByDescending(o => o.Cores).Take(5).ToList();
        return primed ? groups : null;
    }

    // The I/O counters also include the process's own I/O, so this can only detect a deduction that exceeds the
    // whole increase.
    static long UnusedIo(long reaped, long current, long previous, long carried) =>
        reaped > 0 && current >= 0 && previous >= 0 ? Math.Max(0, reaped - Math.Max(0, current - previous - carried)) : 0;

    static long RetainIo(long current, long? previous, long reaped) =>
        current >= 0 ? current :
        previous is >= 0 || reaped > 0 ? Math.Max(0, previous ?? 0) + reaped :
        -1;

    static void WriteRecord(FileStream output, Action<Utf8JsonWriter> write)
    {
        try
        {
            using var buffer = new MemoryStream();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                write(w);
                w.WriteEndObject();
            }

            buffer.WriteByte((byte)'\n');
            output.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
            output.Flush();
        }
        catch { }
    }

    internal static void WriteNumber(Utf8JsonWriter w, string name, double value)
    {
        if (double.IsFinite(value))
        {
            w.WriteNumber(name, Math.Round(value, value is > -100 and < 100 ? 3 : 1));
        }
    }

    static void TryWriteFile(string? path, string content)
    {
        if (path is null)
        {
            return;
        }

        try
        {
            File.WriteAllText(path, content);
        }
        catch { }
    }

    internal static T Safe<T>(Func<T> func, T fallback)
    {
        try
        {
            return func();
        }
        catch
        {
            return fallback;
        }
    }
}

sealed class ProcInfo
{
    public int Pid;
    public int PPid;
    public long StartKey;
    public bool IsZombie;
    public bool IsDead;
    public string Name = "";
    public double CpuSeconds;
    public double ChildCpuSeconds;
    public long RssBytes;
    public long IoReadBytes = -1;
    public long IoWriteBytes = -1;
    // The scheduling priority, see Platform.PriorityScale.
    public int? Priority;
}

sealed record ProcState(int ParentPid, double CpuSeconds, double ChildCpuSeconds, long IoReadBytes, long IoWriteBytes);

sealed class GroupSample
{
    public double CpuSeconds;
    public long RssBytes;
    // The peak of the summed resident memory since the last sample, from the readings in between samples.
    public long RssMaxBytes;
    public int Processes;
    public int NewProcesses;
    public Dictionary<int, double>? CpuByPriority;
    public bool HasIo;
    public double IoReadBytes;
    public double IoWriteBytes;
    // From the repository's job object (Windows), which includes processes that exited between two samples.
    public double JobCpuSeconds = double.NaN;
    public int JobProcessStarts;
    // The sampled CPU time of processes that are known to be inside or outside of the build's job object (Windows).
    public double InBuildCpuSeconds;
    public double OutsideBuildCpuSeconds;
    // The sampled CPU time of the group's processes that are known not to be in the group's own job (Windows), e.g.
    // processes outside of the build, in another repository's job or that couldn't be added to the job. The job's CPU
    // time doesn't include them, so it is added to the job's. Processes whose membership is unknown are assumed to be
    // in the job.
    public double OutsideJobCpuSeconds;

    public double EffectiveCpuSeconds => double.IsNaN(JobCpuSeconds) ? CpuSeconds : Math.Max(CpuSeconds, JobCpuSeconds + OutsideJobCpuSeconds);

    // The part of the group's CPU time that is included in the build's job accounting. Processes whose membership is
    // unknown are assumed to be part of the build, except in the "_other" group.
    public double BuildCpuSeconds(bool isOther)
    {
        if (isOther)
        {
            return InBuildCpuSeconds;
        }

        // Processes outside of the build are also outside of the group's job.
        double inBuild = Math.Max(0, CpuSeconds - OutsideBuildCpuSeconds);
        return double.IsNaN(JobCpuSeconds) ? inBuild : Math.Max(inBuild, JobCpuSeconds + Math.Max(0, OutsideJobCpuSeconds - OutsideBuildCpuSeconds));
    }

    // The sampled CPU time of processes outside of the build's job accounting.
    public double NonBuildCpuSeconds(bool isOther) => isOther ? Math.Max(0, CpuSeconds - InBuildCpuSeconds) : OutsideBuildCpuSeconds;
}

// The job objects (Windows) that include a process: whether it is part of the build and the repository group whose job
// accounting includes it, if any.
readonly record struct JobMembership(bool InBuild, string? Group);

sealed class Metrics
{
    public readonly List<(string Name, double Value)> Values = new();

    public void Add(string name, double? value)
    {
        if (value is double v && double.IsFinite(v))
        {
            Values.Add((name, v));
        }
    }

    public double? Get(string name)
    {
        foreach ((string n, double v) in Values)
        {
            if (n == name)
            {
                return v;
            }
        }

        return null;
    }
}

// Maps processes to the VMR repository (src/<repo>) they build for, based on their command line, working directory
// and ancestors. Processes started by the build that can't be mapped go to "_vmr", the rest of the machine to "_other".
sealed class Attributor
{
    readonly Platform _platform;
    readonly string? _root;
    readonly Regex? _repoRegex;
    readonly HashSet<string>? _repos;
    readonly StringComparison _comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    readonly Dictionary<(int Pid, long Start), Own> _own = new();
    readonly Dictionary<(int Pid, long Start), Own> _cwdOwn = new();
    Dictionary<int, ProcInfo> _byPid = new();

    readonly record struct Own(string? Group, bool TouchesRoot, string Name);

    public Attributor(string? repoRoot, Platform platform)
    {
        _platform = platform;
        var options = RegexOptions.CultureInvariant | (OperatingSystem.IsLinux() ? RegexOptions.None : RegexOptions.IgnoreCase);
        string prefix = "";
        try
        {
            if (!string.IsNullOrEmpty(repoRoot))
            {
                string root = Path.GetFullPath(repoRoot).TrimEnd('/', '\\');
                _root = root.Replace('\\', '/');
                prefix = string.Join("[/\\\\]+", _root.Split('/').Select(Regex.Escape));
                string src = Path.Combine(root, "src");
                if (Directory.Exists(src))
                {
                    _repos = new HashSet<string>(Directory.GetDirectories(src).Select(Path.GetFileName)!, OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
                }
            }

            _repoRegex = new Regex(prefix + "[/\\\\]+src[/\\\\]+([A-Za-z0-9._-]+)", options);
        }
        catch { }
    }

    public void BeginSample(Dictionary<int, ProcInfo> byPid)
    {
        _byPid = byPid;
        _cwdOwn.Clear();
    }

    public void EndSample(IEnumerable<(int Pid, long Start)> alive)
    {
        var aliveSet = new HashSet<(int, long)>(alive);
        foreach (var key in _own.Keys.Where(k => !aliveSet.Contains(k)).ToList())
        {
            _own.Remove(key);
        }
    }

    public string Classify(ProcInfo p, int buildPid)
    {
        bool vmr = false;
        ProcInfo? current = p;
        for (int depth = 0; current is not null && depth < 64; depth++)
        {
            if (buildPid > 0 && current.Pid == buildPid)
            {
                return "_vmr";
            }

            Own own = GetOwn(current);
            if (own.Group is not null)
            {
                return own.Group;
            }

            vmr |= own.TouchesRoot;
            if (current.PPid <= 0 || current.PPid == current.Pid || !_byPid.TryGetValue(current.PPid, out ProcInfo? parent))
            {
                break;
            }

            // The parent PID may have been reused by an unrelated, younger process.
            if (_platform.StartKeyIsTime && parent.StartKey > current.StartKey)
            {
                break;
            }

            current = parent;
        }

        return vmr ? "_vmr" : "_other";
    }

    // Whether the process itself is a compiler server, rather than e.g. a child process of one.
    public bool IsCompilerServer(ProcInfo p) => _own.TryGetValue((p.Pid, p.StartKey), out Own own) && own.Group == "_compiler-server";

    Own GetOwn(ProcInfo p)
    {
        // The command line only changes on exec, which also changes the name. The working directory can change at
        // any time (e.g. reused MSBuild nodes move between repositories), so it is read again in every sample.
        var key = (p.Pid, p.StartKey);
        if (!_own.TryGetValue(key, out Own own) || own.Name != p.Name)
        {
            own = new Own(null, false, p.Name);
            try
            {
                string? commandLine = null;
                if (p.Name.StartsWith("VBCSCompiler", StringComparison.OrdinalIgnoreCase) ||
                    ((commandLine = _platform.ReadCommandLine(p))?.Contains("VBCSCompiler.dll", StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    own = own with { Group = "_compiler-server" };
                }
                else
                {
                    own = own with { Group = MatchRepo(commandLine), TouchesRoot = TouchesRoot(commandLine) };
                }
            }
            catch { }

            _own[key] = own;
        }

        if (own.Group is not null)
        {
            return own;
        }

        if (!_cwdOwn.TryGetValue(key, out Own current))
        {
            current = own;
            try
            {
                string? cwd = _platform.ReadCwd(p);
                current = own with { Group = MatchRepo(cwd is null ? null : cwd + "/"), TouchesRoot = own.TouchesRoot || TouchesRoot(cwd) };
            }
            catch { }

            _cwdOwn[key] = current;
        }

        return current;
    }

    bool TouchesRoot(string? text) => _root is not null && text is not null && text.Replace('\\', '/').Contains(_root, _comparison);

    string? MatchRepo(string? text)
    {
        if (text is null || _repoRegex is null)
        {
            return null;
        }

        foreach (Match match in _repoRegex.Matches(text))
        {
            string name = match.Groups[1].Value;
            if (_repos is null || _repos.Contains(name))
            {
                return _repos?.TryGetValue(name, out string? actual) == true ? actual : name;
            }
        }

        return null;
    }
}

sealed class Summary
{
    readonly int _cpuCount;
    int _samples;
    double _seconds;
    double _busySeconds;
    double _busyWeighted;
    double _saturatedSeconds;
    double _oversubscribedSeconds;
    double _runnableSeconds;
    double _peakMemUsed = double.NaN;
    double _minMemAvailable = double.NaN;
    double _memTotal = double.NaN;
    double _peakSwapUsed = double.NaN;
    double _peakCommit = double.NaN;
    double _commitLimit = double.NaN;
    double _swapIn = double.NaN;
    double _swapOut = double.NaN;
    double _majorFaults = double.NaN;
    double _diskRead = double.NaN;
    double _diskWrite = double.NaN;
    double _unaccountedCpu = double.NaN;
    double _peakDiskBusy = double.NaN;
    double _peakPsiMemFull = double.NaN;
    double _peakPsiIoFull = double.NaN;
    double _minDiskFree = double.NaN;
    double _peakDiskQueue = double.NaN;
    double _netRx = double.NaN;
    double _netTx = double.NaN;
    double _processStarts = double.NaN;
    double _buildCpu = double.NaN;
    double _buildUnattributedCpu = double.NaN;
    double _buildProcessStarts = double.NaN;
    double _buildIoRead = double.NaN;
    double _buildIoWrite = double.NaN;
    double _peakBuildCommit = double.NaN;
    double _peakMemCompressed = double.NaN;
    double _peakMemPressure = double.NaN;
    double _memPressureSeconds;
    double _memPressureWarnSeconds;
    double _otherUnattributedCpu;
    readonly Dictionary<string, GroupTotals> _groups = new(StringComparer.Ordinal);
    readonly Dictionary<string, Dictionary<string, double>> _processCpu = new(StringComparer.Ordinal);
    readonly Dictionary<(int Pid, long Start), CompilerServer> _compilerServers = new();

    sealed class CompilerServer
    {
        public int Pid;
        public string? CommandLine;
        public string? Path;
        public double CpuSeconds;
        public double PeakRssBytes;
        public double FirstSeenSeconds;
        public double LastSeenSeconds;
    }

    sealed class GroupTotals
    {
        public double CpuSeconds;
        public double PeakRssBytes;
        public double ActiveSeconds;
        public int NewProcesses;
        public double IoReadBytes;
        public double IoWriteBytes;
        public bool HasIo;
        public double JobCpuSeconds = double.NaN;
        public int JobProcessStarts;
        public double EffectiveCpuSeconds;
        public Dictionary<int, double>? CpuByPriority;
    }

    readonly Func<int, bool> _isLoweredPriority;

    public Summary(int cpuCount, Func<int, bool> isLoweredPriority)
    {
        _cpuCount = cpuCount;
        _isLoweredPriority = isLoweredPriority;
    }

    public void Add(double interval, Metrics m, SortedDictionary<string, Metrics> disks, Dictionary<string, GroupSample>? groups)
    {
        _samples++;
        _seconds += interval;
        if (m.Get("cpu_busy_pct") is double busy)
        {
            _busySeconds += interval;
            _busyWeighted += busy * interval;
            if (busy >= 90)
            {
                _saturatedSeconds += interval;
            }
        }

        if (m.Get("runnable") is double runnable)
        {
            _runnableSeconds += interval;
            if (runnable > _cpuCount)
            {
                _oversubscribedSeconds += interval;
            }
        }

        Max(ref _peakMemUsed, m.Get("mem_used_bytes"));
        Max(ref _peakMemUsed, m.Get("mem_used_max_bytes"));
        Min(ref _minMemAvailable, m.Get("mem_available_bytes"));
        Min(ref _minMemAvailable, m.Get("mem_total_bytes") - m.Get("mem_used_max_bytes"));
        Max(ref _memTotal, m.Get("mem_total_bytes"));
        Max(ref _peakSwapUsed, m.Get("swap_used_bytes"));
        Max(ref _peakCommit, m.Get("commit_bytes"));
        Max(ref _commitLimit, m.Get("commit_limit_bytes"));
        Max(ref _peakDiskBusy, m.Get("disk_busy_pct"));
        Max(ref _peakPsiMemFull, m.Get("psi_memory_full_pct"));
        Max(ref _peakPsiIoFull, m.Get("psi_io_full_pct"));
        Min(ref _minDiskFree, m.Get("disk_free_bytes"));
        Sum(ref _swapIn, m.Get("swap_in_bytes_per_s") * interval);
        Sum(ref _swapOut, m.Get("swap_out_bytes_per_s") * interval);
        Sum(ref _majorFaults, (m.Get("major_faults_per_s") ?? m.Get("hard_faults_per_s")) * interval);
        Sum(ref _diskRead, m.Get("disk_read_bytes_per_s") * interval);
        Sum(ref _diskWrite, m.Get("disk_write_bytes_per_s") * interval);
        Sum(ref _unaccountedCpu, m.Get("unaccounted_cpu_cores") * interval);
        Max(ref _peakDiskQueue, m.Get("disk_avg_queue"));
        Sum(ref _netRx, m.Get("net_rx_bytes_per_s") * interval);
        Sum(ref _netTx, m.Get("net_tx_bytes_per_s") * interval);
        Sum(ref _processStarts, m.Get("process_starts_per_s") * interval);
        Sum(ref _buildCpu, m.Get("build_cpu_cores") * interval);
        Sum(ref _buildUnattributedCpu, m.Get("build_unattributed_cpu_cores") * interval);
        Sum(ref _buildProcessStarts, m.Get("build_process_starts_per_s") * interval);
        Sum(ref _buildIoRead, m.Get("build_io_read_bytes_per_s") * interval);
        Sum(ref _buildIoWrite, m.Get("build_io_write_bytes_per_s") * interval);
        Max(ref _peakBuildCommit, m.Get("build_commit_peak_bytes"));
        Max(ref _peakMemCompressed, m.Get("mem_compressed_bytes"));
        if (m.Get("mem_pressure_level") is double pressure)
        {
            Max(ref _peakMemPressure, pressure);
            _memPressureSeconds += interval;
            if (pressure >= 2)
            {
                _memPressureWarnSeconds += interval;
            }
        }

        if (groups is null)
        {
            return;
        }

        // Busy CPU that is neither the build's (job accounting) nor that of a sampled process outside of the build.
        if (m.Get("build_cpu_cores") is double buildCores && m.Get("cpu_busy_pct") is double busyPct)
        {
            double otherSampled = groups.Sum(g => g.Value.NonBuildCpuSeconds(g.Key == "_other"));
            _otherUnattributedCpu += Math.Max(0, (busyPct / 100 * _cpuCount - buildCores) * interval - otherSampled);
        }

        foreach ((string name, GroupSample g) in groups)
        {
            if (!_groups.TryGetValue(name, out GroupTotals? t))
            {
                _groups[name] = t = new GroupTotals();
            }

            t.CpuSeconds += g.CpuSeconds;
            t.EffectiveCpuSeconds += g.EffectiveCpuSeconds;
            if (!double.IsNaN(g.JobCpuSeconds))
            {
                t.JobCpuSeconds = (double.IsNaN(t.JobCpuSeconds) ? 0 : t.JobCpuSeconds) + g.JobCpuSeconds;
                t.JobProcessStarts += g.JobProcessStarts;
            }

            t.PeakRssBytes = Math.Max(t.PeakRssBytes, Math.Max(g.RssBytes, g.RssMaxBytes));
            t.ActiveSeconds += interval;
            t.NewProcesses += g.NewProcesses;
            t.IoReadBytes += g.IoReadBytes;
            t.IoWriteBytes += g.IoWriteBytes;
            t.HasIo |= g.HasIo;
            if (g.CpuByPriority is not null)
            {
                t.CpuByPriority ??= new Dictionary<int, double>();
                foreach ((int priority, double cpu) in g.CpuByPriority)
                {
                    t.CpuByPriority[priority] = t.CpuByPriority.GetValueOrDefault(priority) + cpu;
                }
            }
        }
    }

    // The peaks of groups that were read in between samples, including groups whose processes exited before the
    // next sample.
    public void AddGroupPeaks(Dictionary<string, long>? peaks)
    {
        if (peaks is null)
        {
            return;
        }

        foreach ((string name, long bytes) in peaks)
        {
            if (!_groups.TryGetValue(name, out GroupTotals? t))
            {
                _groups[name] = t = new GroupTotals();
            }

            t.PeakRssBytes = Math.Max(t.PeakRssBytes, bytes);
        }
    }

    // Cumulative CPU time per process name, e.g. to find out which tools a repository spends its time in, or which
    // processes outside of the build compete with it.
    public void AddProcess(string group, string name, double cpuSeconds)
    {
        if (cpuSeconds <= 0)
        {
            return;
        }

        if (!_processCpu.TryGetValue(group, out Dictionary<string, double>? names))
        {
            _processCpu[group] = names = new Dictionary<string, double>(StringComparer.Ordinal);
        }

        names[name] = names.GetValueOrDefault(name) + cpuSeconds;
    }

    public void AddCompilerServer((int Pid, long Start) key, Func<string?> readCommandLine, Func<string?> readPath, double cpuSeconds, long rssBytes, double now)
    {
        if (!_compilerServers.TryGetValue(key, out CompilerServer? server))
        {
            _compilerServers[key] = server = new CompilerServer
            {
                Pid = key.Pid,
                CommandLine = ResourceMonitor.Safe(readCommandLine, null),
                Path = ResourceMonitor.Safe(readPath, null),
                FirstSeenSeconds = now,
            };
        }

        server.CpuSeconds += cpuSeconds;
        server.PeakRssBytes = Math.Max(server.PeakRssBytes, rssBytes);
        server.LastSeenSeconds = now;
    }

    // The full path of the compiler server's executable or assembly with "." and ".." segments resolved, so that
    // servers that were started through different relative paths to the same compiler can be told apart from servers
    // of different compilers. A flattened command line is ambiguous when an unquoted path contains spaces; platforms
    // that can read the arguments separately use CompilerPathFromArguments instead.
    internal static string? CompilerPath(string? commandLine)
    {
        if (commandLine is null)
        {
            return null;
        }

        Match match = Regex.Match(commandLine, "\"([^\"]*VBCSCompiler(?:\\.dll|\\.exe)?)\"|(\\S*VBCSCompiler(?:\\.dll|\\.exe)?)(?=\\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            return null;
        }

        return NormalizeCompilerPath(match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value);
    }

    internal static string? CompilerPathFromArguments(IEnumerable<string> arguments)
    {
        foreach (string argument in arguments)
        {
            string name = System.IO.Path.GetFileName(argument);
            if (name.Equals("VBCSCompiler", StringComparison.OrdinalIgnoreCase)
                || name.Equals("VBCSCompiler.dll", StringComparison.OrdinalIgnoreCase)
                || name.Equals("VBCSCompiler.exe", StringComparison.OrdinalIgnoreCase))
            {
                return NormalizeCompilerPath(argument);
            }
        }

        return null;
    }

    static string NormalizeCompilerPath(string path) =>
        System.IO.Path.IsPathFullyQualified(path) ? System.IO.Path.GetFullPath(path) : path;

    public void Write(Utf8JsonWriter w, double samplerCpuSeconds)
    {
        ResourceMonitor.WriteNumber(w, "duration_s", _seconds);
        w.WriteNumber("samples", _samples);
        w.WriteNumber("cpu_count", _cpuCount);
        ResourceMonitor.WriteNumber(w, "cpu_busy_avg_pct", _busySeconds > 0 ? _busyWeighted / _busySeconds : double.NaN);
        ResourceMonitor.WriteNumber(w, "cpu_saturated_pct", _busySeconds > 0 ? 100 * _saturatedSeconds / _busySeconds : double.NaN);
        ResourceMonitor.WriteNumber(w, "cpu_oversubscribed_pct", _runnableSeconds > 0 ? 100 * _oversubscribedSeconds / _runnableSeconds : double.NaN);
        ResourceMonitor.WriteNumber(w, "mem_total_bytes", _memTotal);
        ResourceMonitor.WriteNumber(w, "mem_used_peak_bytes", _peakMemUsed);
        ResourceMonitor.WriteNumber(w, "mem_available_min_bytes", _minMemAvailable);
        ResourceMonitor.WriteNumber(w, "swap_used_peak_bytes", _peakSwapUsed);
        ResourceMonitor.WriteNumber(w, "commit_peak_bytes", _peakCommit);
        ResourceMonitor.WriteNumber(w, "commit_limit_bytes", _commitLimit);
        ResourceMonitor.WriteNumber(w, "swap_in_bytes", _swapIn);
        ResourceMonitor.WriteNumber(w, "swap_out_bytes", _swapOut);
        ResourceMonitor.WriteNumber(w, "major_faults", _majorFaults);
        ResourceMonitor.WriteNumber(w, "disk_read_bytes", _diskRead);
        ResourceMonitor.WriteNumber(w, "disk_write_bytes", _diskWrite);
        ResourceMonitor.WriteNumber(w, "disk_busy_peak_pct", _peakDiskBusy);
        ResourceMonitor.WriteNumber(w, "disk_avg_queue_peak", _peakDiskQueue);
        ResourceMonitor.WriteNumber(w, "disk_free_min_bytes", _minDiskFree);
        ResourceMonitor.WriteNumber(w, "psi_memory_full_peak_pct", _peakPsiMemFull);
        ResourceMonitor.WriteNumber(w, "psi_io_full_peak_pct", _peakPsiIoFull);
        ResourceMonitor.WriteNumber(w, "mem_compressed_peak_bytes", _peakMemCompressed);
        ResourceMonitor.WriteNumber(w, "mem_pressure_peak_level", _peakMemPressure);
        ResourceMonitor.WriteNumber(w, "mem_pressure_warn_pct", _memPressureSeconds > 0 ? 100 * _memPressureWarnSeconds / _memPressureSeconds : double.NaN);
        ResourceMonitor.WriteNumber(w, "net_rx_bytes", _netRx);
        ResourceMonitor.WriteNumber(w, "net_tx_bytes", _netTx);
        ResourceMonitor.WriteNumber(w, "process_starts", _processStarts);
        ResourceMonitor.WriteNumber(w, "build_cpu_s", _buildCpu);
        ResourceMonitor.WriteNumber(w, "build_unattributed_cpu_s", _buildUnattributedCpu);
        ResourceMonitor.WriteNumber(w, "build_process_starts", _buildProcessStarts);
        ResourceMonitor.WriteNumber(w, "build_io_read_bytes", _buildIoRead);
        ResourceMonitor.WriteNumber(w, "build_io_write_bytes", _buildIoWrite);
        ResourceMonitor.WriteNumber(w, "build_commit_peak_bytes", _peakBuildCommit);
        ResourceMonitor.WriteNumber(w, "unaccounted_cpu_s", _unaccountedCpu);
        ResourceMonitor.WriteNumber(w, "sampler_cpu_s", samplerCpuSeconds);
        w.WriteStartObject("groups");
        foreach ((string name, GroupTotals t) in _groups.OrderByDescending(g => g.Value.CpuSeconds))
        {
            w.WriteStartObject(name);
            ResourceMonitor.WriteNumber(w, "cpu_s", t.CpuSeconds);
            ResourceMonitor.WriteNumber(w, "rss_peak_bytes", t.PeakRssBytes);
            ResourceMonitor.WriteNumber(w, "active_s", t.ActiveSeconds);
            w.WriteNumber("new_procs", t.NewProcesses);
            if (!double.IsNaN(t.JobCpuSeconds))
            {
                ResourceMonitor.WriteNumber(w, "job_cpu_s", t.JobCpuSeconds);
                w.WriteNumber("job_process_starts", t.JobProcessStarts);
            }
            if (t.HasIo)
            {
                ResourceMonitor.WriteNumber(w, "io_read_bytes", t.IoReadBytes);
                ResourceMonitor.WriteNumber(w, "io_write_bytes", t.IoWriteBytes);
            }

            if (t.CpuByPriority is { Count: > 0 })
            {
                w.WriteStartObject("cpu_s_by_priority");
                foreach ((int priority, double cpu) in t.CpuByPriority.OrderByDescending(p => p.Value))
                {
                    ResourceMonitor.WriteNumber(w, priority.ToString(CultureInfo.InvariantCulture), cpu);
                }

                w.WriteEndObject();
            }

            var top = TopProcesses(name, name == "_other" ? 20 : 10);
            if (top.Count > 0)
            {
                w.WriteStartArray("top_processes");
                foreach ((string process, double cpu) in top)
                {
                    w.WriteStartObject();
                    w.WriteString("name", process);
                    ResourceMonitor.WriteNumber(w, "cpu_s", cpu);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
            }

            w.WriteEndObject();
        }

        w.WriteEndObject();

        if (_compilerServers.Count > 0)
        {
            w.WriteStartArray("compiler_servers");
            foreach (CompilerServer s in _compilerServers.Values.OrderBy(s => s.FirstSeenSeconds))
            {
                w.WriteStartObject();
                w.WriteNumber("pid", s.Pid);
                if (s.CommandLine is not null)
                {
                    w.WriteString("command_line", s.CommandLine.Length > 1000 ? s.CommandLine[..1000] : s.CommandLine);
                }

                if (s.Path is not null)
                {
                    w.WriteString("path", s.Path);
                }

                ResourceMonitor.WriteNumber(w, "cpu_s", s.CpuSeconds);
                ResourceMonitor.WriteNumber(w, "rss_peak_bytes", s.PeakRssBytes);
                ResourceMonitor.WriteNumber(w, "first_seen_s", s.FirstSeenSeconds);
                ResourceMonitor.WriteNumber(w, "last_seen_s", s.LastSeenSeconds);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        }
    }

    List<(string Name, double CpuSeconds)> TopProcesses(string group, int count) =>
        _processCpu.TryGetValue(group, out Dictionary<string, double>? names)
            ? names.Where(n => n.Value >= 1).OrderByDescending(n => n.Value).Take(count).Select(n => (n.Key, n.Value)).ToList()
            : [];

    public string ToText(Options options)
    {
        var sb = new StringBuilder();
        string label = options.Label is null ? "" : $" ({options.Label})";
        sb.AppendLine($"Resource usage summary{label}: {Duration(_seconds)} sampled every {options.IntervalSeconds:0.#}s, details in {options.Output}");
        if (_busySeconds > 0)
        {
            sb.Append($"  CPU:    {_cpuCount} cores, {_busyWeighted / _busySeconds:0}% busy on average, >= 90% busy {100 * _saturatedSeconds / _busySeconds:0}% of the time");
            if (_runnableSeconds > 0)
            {
                sb.Append($", more runnable threads than cores {100 * _oversubscribedSeconds / _runnableSeconds:0}% of the time");
            }

            sb.AppendLine();
        }

        if (!double.IsNaN(_peakMemUsed))
        {
            sb.Append($"  Memory: {Bytes(_memTotal)} total, peak used {Bytes(_peakMemUsed)}, min available {Bytes(_minMemAvailable)}");
            if (!double.IsNaN(_peakSwapUsed))
            {
                sb.Append($", peak swap used {Bytes(_peakSwapUsed)}, swapped in/out {Bytes(_swapIn)}/{Bytes(_swapOut)}");
            }

            if (!double.IsNaN(_peakCommit))
            {
                sb.Append($", peak commit {Bytes(_peakCommit)} of {Bytes(_commitLimit)}");
            }

            if (!double.IsNaN(_peakPsiMemFull))
            {
                sb.Append($", peak memory stall {_peakPsiMemFull:0.#}%");
            }

            if (!double.IsNaN(_peakMemCompressed))
            {
                sb.Append($", peak compressed {Bytes(_peakMemCompressed)}");
            }

            if (_memPressureSeconds > 0)
            {
                sb.Append($", memory pressure warning or critical {100 * _memPressureWarnSeconds / _memPressureSeconds:0}% of the time");
            }

            sb.AppendLine();
        }

        var disk = new List<string>();
        if (!double.IsNaN(_diskRead) || !double.IsNaN(_diskWrite))
        {
            disk.Add($"read {Bytes(double.IsNaN(_diskRead) ? 0 : _diskRead)}, written {Bytes(double.IsNaN(_diskWrite) ? 0 : _diskWrite)}");
        }

        if (!double.IsNaN(_peakDiskBusy))
        {
            disk.Add($"peak busy {_peakDiskBusy:0}%");
        }

        if (!double.IsNaN(_peakDiskQueue))
        {
            disk.Add($"peak avg queue {_peakDiskQueue:0.#}");
        }

        if (!double.IsNaN(_minDiskFree))
        {
            disk.Add($"min free space {Bytes(_minDiskFree)}");
        }

        if (disk.Count > 0)
        {
            sb.AppendLine($"  Disk:   {string.Join(", ", disk)}");
        }

        if (!double.IsNaN(_netRx) || !double.IsNaN(_netTx))
        {
            sb.AppendLine($"  Network: received {Bytes(double.IsNaN(_netRx) ? 0 : _netRx)}, sent {Bytes(double.IsNaN(_netTx) ? 0 : _netTx)}");
        }

        if (!double.IsNaN(_buildCpu))
        {
            sb.Append($"  Build processes: {Duration(_buildCpu)} CPU");
            if (!double.IsNaN(_buildProcessStarts))
            {
                sb.Append($", {_buildProcessStarts:0} processes started");
            }

            if (!double.IsNaN(_peakBuildCommit))
            {
                sb.Append($", peak commit {Bytes(_peakBuildCommit)}");
            }

            sb.AppendLine();
        }

        var top = _groups.Where(g => g.Value.EffectiveCpuSeconds > 0).OrderByDescending(g => g.Value.EffectiveCpuSeconds).Take(15).ToList();
        if (top.Count > 0)
        {
            sb.AppendLine("  CPU time by repository (peak RSS):");
            foreach ((string name, GroupTotals t) in top)
            {
                double total = t.CpuByPriority?.Values.Sum() ?? 0;
                double lowered = t.CpuByPriority?.Where(p => _isLoweredPriority(p.Key)).Sum(p => p.Value) ?? 0;
                string priority = total > 0 && lowered / total >= 0.01 ? $", {100 * lowered / total:0}% of sampled CPU at lowered priority" : "";
                sb.AppendLine($"    {name,-28} {Duration(t.EffectiveCpuSeconds),10}  ({Bytes(t.PeakRssBytes)}{priority})");
            }

            if (!double.IsNaN(_buildUnattributedCpu))
            {
                sb.AppendLine($"    {"(build, not attributed)",-28} {Duration(_buildUnattributedCpu),10}  (build processes that started and exited between samples)");
                if (_otherUnattributedCpu > 0)
                {
                    sb.AppendLine($"    {"(other, not attributed)",-28} {Duration(_otherUnattributedCpu),10}  (busy CPU not seen in any sampled process)");
                }
            }
            else if (_unaccountedCpu > 0)
            {
                sb.AppendLine($"    {"(not attributed)",-28} {Duration(_unaccountedCpu),10}  (busy CPU not seen in any sampled process, e.g. short-lived processes)");
            }
        }

        var otherProcesses = TopProcesses("_other", 5);
        if (otherProcesses.Count > 0)
        {
            sb.AppendLine($"  Busiest processes outside of the build: {string.Join(", ", otherProcesses.Select(p => $"{p.Name} {Duration(p.CpuSeconds)}"))}");
        }

        return sb.ToString();
    }

    static void Sum(ref double field, double? value)
    {
        if (value is double v && !double.IsNaN(v))
        {
            field = double.IsNaN(field) ? v : field + v;
        }
    }

    static void Max(ref double field, double? value)
    {
        if (value is double v && (double.IsNaN(field) || v > field))
        {
            field = v;
        }
    }

    static void Min(ref double field, double? value)
    {
        if (value is double v && (double.IsNaN(field) || v < field))
        {
            field = v;
        }
    }

    static string Bytes(double bytes) =>
        double.IsNaN(bytes) ? "n/a" :
        bytes >= 1L << 30 ? $"{bytes / (1L << 30):0.0} GiB" :
        bytes >= 1L << 20 ? $"{bytes / (1L << 20):0} MiB" :
        $"{bytes / 1024:0} KiB";

    static string Duration(double seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : t.TotalMinutes >= 1 ? $"{t.Minutes}m {t.Seconds:00}s" : $"{t.TotalSeconds:0}s";
    }
}

abstract class Platform
{
    readonly Dictionary<string, double> _previous = new(StringComparer.Ordinal);

    public static Platform Create(string outputDirectory) =>
        OperatingSystem.IsWindows() ? new WindowsPlatform(outputDirectory) :
        OperatingSystem.IsLinux() ? new LinuxPlatform() :
        OperatingSystem.IsMacOS() ? new MacPlatform() :
        new FallbackPlatform();

    public virtual int CpuCount => Environment.ProcessorCount;

    // Whether ProcInfo.ChildCpuSeconds and the I/O counters include exited (reaped) children.
    public virtual bool IncludesReapedChildren => false;

    // Whether ProcInfo.StartKey is a start time that can be compared between processes.
    public virtual bool StartKeyIsTime => true;

    public abstract void ReadMachine(Metrics m, SortedDictionary<string, Metrics> disks, double interval);

    public abstract List<ProcInfo>? ReadProcesses(Metrics m, double interval);

    // Cheap readings in between samples, without side effects on the counters of the samples.
    public virtual double? ReadMemoryUsed() => null;

    // Processes with PID, parent PID, start key, name and resident memory only.
    public virtual List<ProcInfo>? ReadProcessMemory() => null;

    // What ProcInfo.Priority means: the nice value (lower is higher priority) or the Windows base priority (higher is
    // higher priority, 8 is normal).
    public virtual string? PriorityScale => null;

    public virtual bool IsLoweredPriority(int priority) => false;

    public virtual string? ReadCommandLine(ProcInfo p) => null;

    public virtual string? ReadCompilerPath(ProcInfo p) => Summary.CompilerPath(ReadCommandLine(p));

    public virtual string? ReadCwd(ProcInfo p) => null;

    public virtual void ReadIo(ProcInfo p) { }

    public virtual string? CpuModel => null;

    // The CPU quota of the build's container or cgroup, if any.
    public virtual double? CpuLimitCores => null;

    public virtual bool? IsContainer => null;

    // Starts tracking the total resource usage of the build's process tree, including processes that start and exit
    // between two samples. Processes in the excluded list (and their descendants) aren't tracked.
    public virtual void TrackBuild(int buildPid, int[] excludedPids) { }

    public virtual void ReadBuild(Metrics m, double interval) { }

    // Called once for each new build process. Starts tracking the total resource usage of the process and of the
    // processes it starts under the repository group, if there is one. Returns whether the process is part of the
    // build's job and the repository group whose usage includes the process, which can differ from its own group (e.g.
    // a compiler server started by a repository), or null if unknown.
    public virtual JobMembership? TrackGroupProcess(ProcInfo p, string? repositoryGroup) => null;

    // The CPU time and process starts of each tracked repository group since the last call, including processes that
    // started and exited between two samples.
    public virtual Dictionary<string, (double CpuSeconds, int ProcessStarts)>? ReadGroups(bool priming) => null;

    static readonly string[] s_virtualNetworkPrefixes = ["veth", "docker", "br-", "virbr", "vEthernet", "cni", "flannel"];

    // The interface that the interface is a port of, if any, e.g. a bridge, a bond or the synthetic interface of an
    // accelerated networking VF on Azure. The master's counters include the port's traffic.
    protected virtual string? NetworkMaster(string name) => null;

    public void ReadNetwork(Metrics m, double interval)
    {
        // Skip virtual interfaces that forward traffic which is also counted on a physical interface.
        List<NetworkInterface> included = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) &&
                nic.OperationalStatus == OperationalStatus.Up &&
                !s_virtualNetworkPrefixes.Any(p => nic.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var names = new HashSet<string>(included.Select(nic => nic.Name), StringComparer.Ordinal);

        double rx = 0, tx = 0;
        bool any = false;
        foreach (NetworkInterface nic in included)
        {
            // Skip a port only if its master is counted, e.g. not a port of an excluded "br-" bridge.
            if (ResourceMonitor.Safe(() => NetworkMaster(nic.Name), null) is string master && names.Contains(master))
            {
                continue;
            }

            try
            {
                IPInterfaceStatistics statistics = nic.GetIPStatistics();
                double? r = Rate("net.rx." + nic.Id, statistics.BytesReceived, interval);
                double? t = Rate("net.tx." + nic.Id, statistics.BytesSent, interval);
                if (r is double received && t is double sent)
                {
                    rx += received;
                    tx += sent;
                    any = true;
                }
            }
            catch { }
        }

        if (any)
        {
            m.Add("net_rx_bytes_per_s", rx);
            m.Add("net_tx_bytes_per_s", tx);
        }
    }
    // Orders processes so that each parent comes before its descendants.
    protected static List<ProcInfo> ParentsFirst(List<ProcInfo> processes)
    {
        var byPid = new Dictionary<int, ProcInfo>(processes.Count);
        foreach (ProcInfo p in processes)
        {
            byPid[p.Pid] = p;
        }

        var depth = new Dictionary<int, int>(processes.Count);
        var chain = new List<int>();
        int Depth(int pid)
        {
            chain.Clear();
            int current = pid;
            while (chain.Count < 64 && !depth.ContainsKey(current) && byPid.TryGetValue(current, out ProcInfo? p))
            {
                chain.Add(current);
                current = p.PPid;
            }

            int d = depth.GetValueOrDefault(current, -1);
            for (int i = chain.Count - 1; i >= 0; i--)
            {
                depth[chain[i]] = ++d;
            }

            return depth.GetValueOrDefault(pid);
        }

        return processes.OrderBy(p => Depth(p.Pid)).ToList();
    }

    public virtual int GetParentPid(int pid) => 0;

    public virtual long GetStartKey(int pid) => -1;

    // Returns the increase of a cumulative counter since the previous call, or null on the first call.
    protected double? Delta(string key, double current)
    {
        bool had = _previous.TryGetValue(key, out double old);
        _previous[key] = current;
        return had && current >= old ? current - old : null;
    }

    protected double? Rate(string key, double current, double interval) =>
        Delta(key, current) is double d && interval > 0 ? d / interval : null;

    protected static void Try(Action action)
    {
        try { action(); } catch { }
    }

    protected static long ParseLong(string s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : 0;

    protected static string? RunTool(string fileName, string arguments)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(fileName, arguments)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    Environment = { ["LC_ALL"] = "C" },
                },
            };
            process.Start();
            process.StandardInput.Close();
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();

            // Read asynchronously so that a hung tool can't block the sampling loop past the timeout.
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(10_000) || !output.Wait(1_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            return process.ExitCode == 0 ? output.Result : null;
        }
        catch
        {
            return null;
        }
    }
}

sealed class FallbackPlatform : Platform
{
    public override void ReadMachine(Metrics m, SortedDictionary<string, Metrics> disks, double interval) { }

    public override List<ProcInfo>? ReadProcesses(Metrics m, double interval) => null;
}

sealed class LinuxPlatform : Platform
{
    // USER_HZ, the unit of the times in /proc/<pid>/stat, is 100 on all architectures .NET supports.
    const double ClockTicksPerSecond = 100;
    const long SectorSize = 512;
    static readonly string[] s_virtualDiskPrefixes = ["loop", "ram", "zram", "dm-", "md", "sr", "fd", "nbd"];
    readonly long _pageSize = Environment.SystemPageSize;
    int _cpuCount;

    public override int CpuCount => _cpuCount > 0 ? _cpuCount : Environment.ProcessorCount;

    public override bool IncludesReapedChildren => true;

    // The cgroup v2 directory of the build (the monitor inherits it). /sys/fs/cgroup is only the build's cgroup inside
    // a cgroup namespace; e.g. a systemd service sees the whole hierarchy and runs in a nested cgroup.
    readonly string? _cgroupDirectory = ResourceMonitor.Safe<string?>(ResolveCgroupDirectory, null);

    static string? ResolveCgroupDirectory()
    {
        string? path = File.ReadLines("/proc/self/cgroup").FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal))?[3..];
        foreach (string line in File.ReadLines("/proc/self/mountinfo"))
        {
            // <id> <parent> <major:minor> <root> <mount point> ... - <type> <source> <options>; see proc_pid_mountinfo(5).
            int separator = line.IndexOf(" - ", StringComparison.Ordinal);
            if (separator < 0 || !line.AsSpan(separator + 3).StartsWith("cgroup2 ", StringComparison.Ordinal))
            {
                continue;
            }

            string[] f = line[..separator].Split(' ');
            if (f.Length < 5)
            {
                continue;
            }

            string mountRoot = f[3].TrimEnd('/');
            string mountPoint = f[4].TrimEnd('/');
            if (path is not null && (mountRoot.Length == 0 || path == mountRoot || path.StartsWith(mountRoot + "/", StringComparison.Ordinal)))
            {
                string candidate = mountPoint + path[mountRoot.Length..].TrimEnd('/') + "/";
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
            }

            return mountPoint + "/";
        }

        return "/sys/fs/cgroup/";
    }

    // The cgroup v1 directory of the build's "cpu" controller, e.g. when a systemd service runs in a nested cgroup.
    readonly string? _cgroupV1CpuDirectory = ResourceMonitor.Safe<string?>(ResolveCgroupV1CpuDirectory, null);

    static string? ResolveCgroupV1CpuDirectory()
    {
        // <id>:<controllers>:<path>; see cgroups(7).
        string? path = null;
        foreach (string line in File.ReadLines("/proc/self/cgroup"))
        {
            string[] f = line.Split(':', 3);
            if (f.Length == 3 && f[1].Split(',').Contains("cpu"))
            {
                path = f[2].TrimEnd('/');
                break;
            }
        }

        string? fallback = null;
        foreach (string line in File.ReadLines("/proc/self/mountinfo"))
        {
            int separator = line.IndexOf(" - ", StringComparison.Ordinal);
            if (separator < 0)
            {
                continue;
            }

            string[] s = line[(separator + 3)..].Split(' ');
            string[] f = line[..separator].Split(' ');
            if (s.Length < 3 || s[0] != "cgroup" || !s[2].Split(',').Contains("cpu") || f.Length < 5)
            {
                continue;
            }

            string mountRoot = f[3].TrimEnd('/');
            string mountPoint = f[4].TrimEnd('/');
            if (path is not null && (mountRoot.Length == 0 || path == mountRoot || path.StartsWith(mountRoot + "/", StringComparison.Ordinal)))
            {
                string candidate = mountPoint + path[mountRoot.Length..] + "/";
                if (File.Exists(candidate + "cpu.cfs_quota_us"))
                {
                    return candidate;
                }
            }

            fallback ??= mountPoint + "/";
        }

        return fallback;
    }

    public LinuxPlatform()
    {
        Try(() => _cpuCount = File.ReadLines("/proc/stat").Count(l => l.StartsWith("cpu", StringComparison.Ordinal) && char.IsDigit(l, 3)));
    }

    public override void ReadMachine(Metrics m, SortedDictionary<string, Metrics> disks, double interval)
    {
        Try(() => ReadStat(m, interval));
        Try(() => ReadLoadAverage(m));
        Try(() => ReadMemInfo(m));
        Try(() => ReadVmStat(m, interval));
        Try(() => ReadDiskStats(m, disks, interval));
        Try(() => ReadPressure(m, interval));
        Try(() => ReadCgroup(m, interval));
    }

    void ReadStat(Metrics m, double interval)
    {
        foreach (string line in File.ReadLines("/proc/stat"))
        {
            string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length == 0)
            {
                continue;
            }

            if (f[0] == "cpu" && f.Length >= 9)
            {
                double user = ParseLong(f[1]), nice = ParseLong(f[2]), system = ParseLong(f[3]), idle = ParseLong(f[4]),
                    iowait = ParseLong(f[5]), irq = ParseLong(f[6]), softirq = ParseLong(f[7]), steal = ParseLong(f[8]);
                double? total = Delta("cpu.total", user + nice + system + idle + iowait + irq + softirq + steal);
                double? idleDelta = Delta("cpu.idle", idle);
                double? iowaitDelta = Delta("cpu.iowait", iowait);
                double? stealDelta = Delta("cpu.steal", steal);
                if (total is double t && t > 0 && idleDelta is double i && iowaitDelta is double w && stealDelta is double s)
                {
                    m.Add("cpu_busy_pct", 100 * (t - i - w) / t);
                    m.Add("cpu_iowait_pct", 100 * w / t);
                    m.Add("cpu_steal_pct", 100 * s / t);
                }
            }
            else if (f[0] == "procs_running" && f.Length > 1)
            {
                m.Add("runnable", ParseLong(f[1]));
            }
            else if (f[0] == "procs_blocked" && f.Length > 1)
            {
                m.Add("blocked", ParseLong(f[1]));
            }
            else if (f[0] == "processes" && f.Length > 1)
            {
                // Forks since boot, including short-lived processes that are never seen by a sample.
                m.Add("process_starts_per_s", Rate("processes", ParseLong(f[1]), interval));
            }
        }
    }

    public override string? CpuModel
    {
        get
        {
            string? implementer = null, part = null;
            foreach (string line in File.ReadLines("/proc/cpuinfo"))
            {
                int colon = line.IndexOf(':');
                if (colon <= 0)
                {
                    continue;
                }

                string key = line[..colon].Trim();
                string value = line[(colon + 1)..].Trim();
                if (key == "model name")
                {
                    return value;
                }

                // Arm64 doesn't report a model name.
                if (key == "CPU implementer")
                {
                    implementer ??= value;
                }
                else if (key == "CPU part")
                {
                    part ??= value;
                }
            }

            return implementer is not null ? $"implementer {implementer} part {part}" : null;
        }
    }

    // The tightest CPU quota of the build's cgroup and its ancestors, which limit it too.
    public override double? CpuLimitCores
    {
        get
        {
            // "<quota> <period>" or "max <period>"; see the cgroup v2 documentation. Every cgroup v2 directory has a
            // cgroup.controllers file, which stops the walk at the mount point.
            var (v2Found, v2Cores) = TightestCpuQuota(_cgroupDirectory ?? "/sys/fs/cgroup/", "cgroup.controllers", dir =>
            {
                string path = dir + "cpu.max";
                string[] f = File.Exists(path) ? File.ReadAllText(path).Split(' ', StringSplitOptions.RemoveEmptyEntries) : [];
                return f.Length == 2 ? (true, f[0] != "max" && ParseLong(f[1]) > 0 ? (double)ParseLong(f[0]) / ParseLong(f[1]) : null) : (false, null);
            });
            if (v2Found)
            {
                return v2Cores;
            }

            // cgroup v1: a quota of -1 means no limit.
            return TightestCpuQuota(_cgroupV1CpuDirectory ?? "/sys/fs/cgroup/cpu/", "cpu.cfs_quota_us", dir =>
            {
                if (!File.Exists(dir + "cpu.cfs_period_us"))
                {
                    return (false, null);
                }

                long quota = ParseLong(File.ReadAllText(dir + "cpu.cfs_quota_us").Trim());
                long period = ParseLong(File.ReadAllText(dir + "cpu.cfs_period_us").Trim());
                return (true, quota > 0 && period > 0 ? (double)quota / period : null);
            }).Cores;
        }
    }

    // Walks from the directory up to the root of the cgroup hierarchy (while the marker file exists). Returns whether
    // any quota file was found and the smallest limit.
    static (bool Found, double? Cores) TightestCpuQuota(string directory, string marker, Func<string, (bool Found, double? Cores)> read)
    {
        bool found = false;
        double? tightest = null;
        for (string? d = directory.TrimEnd('/'); !string.IsNullOrEmpty(d) && File.Exists(d + "/" + marker); d = Path.GetDirectoryName(d))
        {
            (bool f, double? cores) = read(d + "/");
            found |= f;
            if (cores is double c && (tightest is null || c < tightest))
            {
                tightest = c;
            }
        }

        return (found, tightest);
    }

    public override bool? IsContainer => File.Exists("/.dockerenv") || File.Exists("/run/.containerenv");

    protected override string? NetworkMaster(string name) =>
        new DirectoryInfo("/sys/class/net/" + name + "/master").LinkTarget is string target ? Path.GetFileName(target) : null;

    static void ReadLoadAverage(Metrics m)
    {
        string[] f = File.ReadAllText("/proc/loadavg").Split(' ');
        m.Add("load_1m", double.Parse(f[0], CultureInfo.InvariantCulture));
        m.Add("load_5m", double.Parse(f[1], CultureInfo.InvariantCulture));
        m.Add("load_15m", double.Parse(f[2], CultureInfo.InvariantCulture));
    }

    static void ReadMemInfo(Metrics m)
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines("/proc/meminfo"))
        {
            int colon = line.IndexOf(':');
            if (colon > 0)
            {
                string[] f = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length > 0)
                {
                    values[line[..colon]] = ParseLong(f[0]) * 1024;
                }
            }
        }

        if (values.TryGetValue("MemTotal", out long total) && values.TryGetValue("MemAvailable", out long available))
        {
            m.Add("mem_total_bytes", total);
            m.Add("mem_available_bytes", available);
            m.Add("mem_used_bytes", total - available);
        }

        if (values.TryGetValue("SwapTotal", out long swapTotal) && values.TryGetValue("SwapFree", out long swapFree))
        {
            m.Add("swap_total_bytes", swapTotal);
            m.Add("swap_used_bytes", swapTotal - swapFree);
        }

        if (values.TryGetValue("Dirty", out long dirty))
        {
            m.Add("mem_dirty_bytes", dirty);
        }
    }

    void ReadVmStat(Metrics m, double interval)
    {
        foreach (string line in File.ReadLines("/proc/vmstat"))
        {
            int space = line.IndexOf(' ');
            if (space <= 0)
            {
                continue;
            }

            string name = line[..space];
            long value = ParseLong(line[(space + 1)..]);
            switch (name)
            {
                case "pswpin": m.Add("swap_in_bytes_per_s", Rate(name, value * _pageSize, interval)); break;
                case "pswpout": m.Add("swap_out_bytes_per_s", Rate(name, value * _pageSize, interval)); break;
                case "pgmajfault": m.Add("major_faults_per_s", Rate(name, value, interval)); break;
            }
        }
    }

    void ReadDiskStats(Metrics m, SortedDictionary<string, Metrics> disks, double interval)
    {
        double read = 0, write = 0, busy = double.NaN, queue = 0;
        bool any = false;
        bool haveSysBlock = Directory.Exists("/sys/block");
        foreach (string line in File.ReadLines("/proc/diskstats"))
        {
            string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 14)
            {
                continue;
            }

            string name = f[2];
            bool isDisk = haveSysBlock ? Directory.Exists("/sys/block/" + name) : Regex.IsMatch(name, "^(sd[a-z]+|vd[a-z]+|xvd[a-z]+|hd[a-z]+|nvme[0-9]+n[0-9]+)$");
            if (!isDisk || s_virtualDiskPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
            {
                continue;
            }

            double? readRate = Rate("disk.r." + name, ParseLong(f[5]) * SectorSize, interval);
            double? writeRate = Rate("disk.w." + name, ParseLong(f[9]) * SectorSize, interval);
            double? ioTicks = Delta("disk.t." + name, ParseLong(f[12]));
            double? queueTicks = Delta("disk.q." + name, ParseLong(f[13]));
            if (readRate is not double r || writeRate is not double w || ioTicks is not double t || queueTicks is not double q || interval <= 0)
            {
                continue;
            }

            double busyPct = Math.Min(100, 100 * t / (interval * 1000));
            double avgQueue = q / (interval * 1000);
            var disk = new Metrics();
            disk.Add("read_bytes_per_s", r);
            disk.Add("write_bytes_per_s", w);
            disk.Add("busy_pct", busyPct);
            disk.Add("avg_queue", avgQueue);
            disks[name] = disk;

            any = true;
            read += r;
            write += w;
            queue += avgQueue;
            busy = double.IsNaN(busy) ? busyPct : Math.Max(busy, busyPct);
        }

        if (any)
        {
            m.Add("disk_read_bytes_per_s", read);
            m.Add("disk_write_bytes_per_s", write);
            m.Add("disk_busy_pct", busy);
            m.Add("disk_avg_queue", queue);
        }
    }

    void ReadPressure(Metrics m, double interval)
    {
        foreach (string resource in new[] { "cpu", "memory", "io" })
        {
            string path = "/proc/pressure/" + resource;
            if (!File.Exists(path))
            {
                return;
            }

            foreach (string line in File.ReadLines(path))
            {
                string[] f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                string? total = f.FirstOrDefault(x => x.StartsWith("total=", StringComparison.Ordinal));
                if (f.Length == 0 || total is null || (resource == "cpu" && f[0] == "full"))
                {
                    continue;
                }

                string key = $"psi_{resource}_{f[0]}_pct";
                if (Delta(key, ParseLong(total["total=".Length..])) is double stalledMicroseconds && interval > 0)
                {
                    m.Add(key, Math.Min(100, stalledMicroseconds / (interval * 10_000)));
                }
            }
        }
    }

    void ReadCgroup(Metrics m, double interval)
    {
        string? root = _cgroupDirectory;
        if (root is null || !File.Exists(root + "memory.current"))
        {
            return;
        }

        m.Add("cgroup_memory_bytes", ParseLong(File.ReadAllText(root + "memory.current").Trim()));
        string max = File.Exists(root + "memory.max") ? File.ReadAllText(root + "memory.max").Trim() : "max";
        if (max != "max")
        {
            m.Add("cgroup_memory_max_bytes", ParseLong(max));
        }

        if (File.Exists(root + "cpu.stat"))
        {
            foreach (string line in File.ReadLines(root + "cpu.stat"))
            {
                if (line.StartsWith("throttled_usec ", StringComparison.Ordinal) &&
                    Delta("cgroup.throttled", ParseLong(line["throttled_usec ".Length..])) is double throttled && interval > 0)
                {
                    m.Add("cgroup_cpu_throttled_pct", Math.Min(100, throttled / (interval * 10_000)));
                }
            }
        }
    }

    public override List<ProcInfo>? ReadProcesses(Metrics m, double interval)
    {
        var list = new List<ProcInfo>(512);
        foreach (string dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
            {
                continue;
            }

            try
            {
                if (ParseStat(pid, File.ReadAllText(dir + "/stat")) is ProcInfo p)
                {
                    list.Add(p);
                }
            }
            catch { }
        }

        // A child reaped between reading its own counters and its parent's would be counted twice, because the
        // parent's children CPU time and I/O then include it. So read the children CPU time (above) and the I/O of
        // parents before the own CPU time and I/O of their children, then drop processes that have been reaped since
        // then. Their last known usage is deducted from the parent's counters instead.
        foreach (ProcInfo p in ParentsFirst(list))
        {
            ReadIoCounters(p);
        }

        list.RemoveAll(p => !RereadOwnCpu(p));
        return list;
    }

    bool RereadOwnCpu(ProcInfo p)
    {
        try
        {
            // 'X' (dead) is set when the parent starts reaping it, before the parent's counters are updated.
            string stat = File.ReadAllText($"/proc/{p.Pid}/stat");
            if (ParseStat(p.Pid, stat) is ProcInfo current && current.StartKey == p.StartKey && !current.IsDead)
            {
                p.CpuSeconds = current.CpuSeconds;
                p.IsZombie = current.IsZombie;
                return true;
            }
        }
        catch { }

        return false;
    }

    ProcInfo? ParseStat(int pid, string stat)
    {
        int open = stat.IndexOf('(');
        int close = stat.LastIndexOf(')');
        if (open < 0 || close < open)
        {
            return null;
        }

        // Fields after the command name, starting with field 3 (state). See proc_pid_stat(5).
        string[] f = stat[(close + 2)..].Split(' ');
        if (f.Length < 22)
        {
            return null;
        }

        return new ProcInfo
        {
            Pid = pid,
            Name = stat[(open + 1)..close],
            PPid = (int)ParseLong(f[1]),
            CpuSeconds = (ParseLong(f[11]) + ParseLong(f[12])) / ClockTicksPerSecond,
            ChildCpuSeconds = (ParseLong(f[13]) + ParseLong(f[14])) / ClockTicksPerSecond,
            StartKey = ParseLong(f[19]),
            IsZombie = f[0] == "Z",
            IsDead = f[0] == "X" || f[0] == "x",
            RssBytes = ParseLong(f[21]) * _pageSize,
            Priority = (int)ParseLong(f[16]),
        };
    }

    public override double? ReadMemoryUsed()
    {
        var m = new Metrics();
        ReadMemInfo(m);
        return m.Get("mem_used_bytes");
    }

    public override List<ProcInfo>? ReadProcessMemory()
    {
        var list = new List<ProcInfo>(512);
        foreach (string dir in Directory.EnumerateDirectories("/proc"))
        {
            if (int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out int pid))
            {
                try
                {
                    if (ParseStat(pid, File.ReadAllText(dir + "/stat")) is ProcInfo { IsDead: false } p)
                    {
                        list.Add(p);
                    }
                }
                catch { }
            }
        }

        return list;
    }

    public override string PriorityScale => "nice";

    public override bool IsLoweredPriority(int priority) => priority > 0;

    public override string? ReadCommandLine(ProcInfo p)
    {
        string? commandLine = null;
        Try(() => commandLine = File.ReadAllText($"/proc/{p.Pid}/cmdline").Replace('\0', ' ').TrimEnd());
        return commandLine;
    }

    // The arguments are NUL-separated, so a path with spaces stays intact.
    public override string? ReadCompilerPath(ProcInfo p)
    {
        string? path = null;
        Try(() => path = Summary.CompilerPathFromArguments(File.ReadAllText($"/proc/{p.Pid}/cmdline").Split('\0', StringSplitOptions.RemoveEmptyEntries)));
        return path;
    }

    public override string? ReadCwd(ProcInfo p)
    {
        string? cwd = null;
        Try(() => cwd = new DirectoryInfo($"/proc/{p.Pid}/cwd").LinkTarget);
        return cwd;
    }

    // Read for all processes in ReadProcesses.
    public override void ReadIo(ProcInfo p) { }

    void ReadIoCounters(ProcInfo p)
    {
        Try(() =>
        {
            foreach (string line in File.ReadLines($"/proc/{p.Pid}/io"))
            {
                if (line.StartsWith("read_bytes: ", StringComparison.Ordinal))
                {
                    p.IoReadBytes = ParseLong(line["read_bytes: ".Length..]);
                }
                else if (line.StartsWith("write_bytes: ", StringComparison.Ordinal))
                {
                    p.IoWriteBytes = ParseLong(line["write_bytes: ".Length..]);
                }
            }
        });
    }

    public override int GetParentPid(int pid) => ParseStat(pid, File.ReadAllText($"/proc/{pid}/stat"))?.PPid ?? 0;

    // Zombies report -2 so that an exited but not yet reaped parent is detected as gone. Sampling keeps the real
    // start time as the identity so that a process turning into a zombie isn't counted again as a new process.
    public override long GetStartKey(int pid)
    {
        try
        {
            return ParseStat(pid, File.ReadAllText($"/proc/{pid}/stat")) is { } p ? (p.IsZombie ? -2 : p.StartKey) : -3;
        }
        catch
        {
            return -3;
        }
    }
}

sealed partial class MacPlatform : Platform
{
    const int HOST_CPU_LOAD_INFO = 3;

    [LibraryImport("/usr/lib/libSystem.dylib")]
    private static partial uint mach_host_self();

    [LibraryImport("/usr/lib/libSystem.dylib")]
    private static partial int host_statistics(uint host, int flavor, [Out] int[] info, ref int count);

    [LibraryImport("/usr/lib/libSystem.dylib")]
    private static partial int host_statistics64(uint host, int flavor, [Out] int[] info, ref int count);

    const int HOST_VM_INFO64 = 4;
    const int HOST_VM_INFO64_COUNT = 38; // sizeof(vm_statistics64_data_t) / sizeof(integer_t)

    long _totalMemory = -1;

    [LibraryImport("/usr/lib/libSystem.dylib")]
    private static partial int getloadavg([Out] double[] loadavg, int count);

    [LibraryImport("/usr/lib/libSystem.dylib", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int sysctlbyname(string name, out long value, ref nint size, nint newValue, nint newSize);

    const int RUSAGE_INFO_V2 = 2;

    const int ESRCH = 3;

    [LibraryImport("/usr/lib/libSystem.dylib", SetLastError = true)]
    private static partial int proc_pid_rusage(int pid, int flavor, [Out] ulong[] buffer);

    [LibraryImport("/usr/lib/libSystem.dylib")]
    private static partial int mach_timebase_info([Out] uint[] info);

    double _secondsPerAbsTick = double.NaN;
    Dictionary<(int Pid, long Start), (double Cpu, double ChildCpu)> _lastRusage = new();

    public override bool StartKeyIsTime => false;

    // The CPU time of reaped children is read with proc_pid_rusage, which works for processes of the same user.
    public override bool IncludesReapedChildren => true;

    public override string PriorityScale => "nice";

    public override bool IsLoweredPriority(int priority) => priority > 0;

    // Like vm_stat, which ReadMachine uses: its "Pages free" plus "Pages speculative" is free_count, so available is
    // free_count plus inactive_count.
    public override double? ReadMemoryUsed()
    {
        if (_totalMemory < 0)
        {
            nint size = sizeof(long);
            _totalMemory = sysctlbyname("hw.memsize", out long total, ref size, 0, 0) == 0 ? total : 0;
        }

        int[] info = new int[HOST_VM_INFO64_COUNT];
        int count = info.Length;
        if (_totalMemory <= 0 || host_statistics64(mach_host_self(), HOST_VM_INFO64, info, ref count) != 0 || count < 3)
        {
            return null;
        }

        // natural_t free_count, active_count, inactive_count, ...
        long available = ((long)(uint)info[0] + (uint)info[2]) * Environment.SystemPageSize;
        return _totalMemory - available;
    }

    public override void ReadMachine(Metrics m, SortedDictionary<string, Metrics> disks, double interval)
    {
        Try(() =>
        {
            int[] ticks = new int[4];
            int count = ticks.Length;
            if (host_statistics(mach_host_self(), HOST_CPU_LOAD_INFO, ticks, ref count) == 0)
            {
                // user, system, idle, nice; the counters are 32-bit and wrap.
                double busy = (uint)ticks[0] + (double)(uint)ticks[1] + (uint)ticks[3];
                double? busyDelta = Delta("cpu.busy", busy);
                double? idleDelta = Delta("cpu.idle", (uint)ticks[2]);
                if (busyDelta is double b && idleDelta is double i && b + i > 0)
                {
                    m.Add("cpu_busy_pct", 100 * b / (b + i));
                }
            }
        });

        Try(() =>
        {
            double[] load = new double[3];
            if (getloadavg(load, 3) == 3)
            {
                m.Add("load_1m", load[0]);
                m.Add("load_5m", load[1]);
                m.Add("load_15m", load[2]);
            }
        });

        Try(() =>
        {
            nint size = sizeof(long);
            if (sysctlbyname("hw.memsize", out long total, ref size, 0, 0) != 0 || RunTool("/usr/bin/vm_stat", "") is not string vmStat)
            {
                return;
            }

            long pageSize = Environment.SystemPageSize;
            Match pageSizeMatch = Regex.Match(vmStat, @"page size of (\d+) bytes");
            if (pageSizeMatch.Success)
            {
                pageSize = ParseLong(pageSizeMatch.Groups[1].Value);
            }

            var pages = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (Match match in Regex.Matches(vmStat, @"^(.+?):\s+(\d+)\.?\s*$", RegexOptions.Multiline))
            {
                pages[match.Groups[1].Value.Trim().Trim('"')] = ParseLong(match.Groups[2].Value);
            }

            long available = (pages.GetValueOrDefault("Pages free") + pages.GetValueOrDefault("Pages inactive") + pages.GetValueOrDefault("Pages speculative")) * pageSize;
            m.Add("mem_total_bytes", total);
            m.Add("mem_available_bytes", available);
            m.Add("mem_used_bytes", total - available);
            if (pages.TryGetValue("Pages occupied by compressor", out long compressed))
            {
                m.Add("mem_compressed_bytes", compressed * pageSize);
            }

            m.Add("swap_in_bytes_per_s", Rate("swapins", pages.GetValueOrDefault("Swapins") * pageSize, interval));
            m.Add("swap_out_bytes_per_s", Rate("swapouts", pages.GetValueOrDefault("Swapouts") * pageSize, interval));
            m.Add("major_faults_per_s", Rate("pageins", pages.GetValueOrDefault("Pageins"), interval));
        });

        Try(() =>
        {
            // total = 2048.00M  used = 1024.00M  free = 1024.00M  (encrypted)
            if (RunTool("/usr/sbin/sysctl", "-n vm.swapusage") is string swap)
            {
                Match total = Regex.Match(swap, @"total = ([\d.]+)M");
                Match used = Regex.Match(swap, @"used = ([\d.]+)M");
                if (total.Success && used.Success)
                {
                    m.Add("swap_total_bytes", double.Parse(total.Groups[1].Value, CultureInfo.InvariantCulture) * 1024 * 1024);
                    m.Add("swap_used_bytes", double.Parse(used.Groups[1].Value, CultureInfo.InvariantCulture) * 1024 * 1024);
                }
            }
        });

        Try(() =>
        {
            // 1 = normal, 2 = warning, 4 = critical. The value is an int; the upper half of the buffer is ignored.
            long level = 0;
            nint size = sizeof(long);
            if (sysctlbyname("kern.memorystatus_vm_pressure_level", out level, ref size, 0, 0) == 0 && size >= sizeof(int))
            {
                m.Add("mem_pressure_level", (int)(level & 0xFFFFFFFF));
            }
        });

        Try(() => ReadDiskStatistics(m, disks, interval));
    }

    void ReadDiskStatistics(Metrics m, SortedDictionary<string, Metrics> disks, double interval)
    {
        // The statistics of each physical disk (and attached disk image), e.g.
        // "Statistics" = {"Operations (Write)"=1,"Bytes (Read)"=2,"Total Time (Read)"=3,...} with times in ns.
        if (RunTool("/usr/sbin/ioreg", "-c IOBlockStorageDriver -r -w 0") is not string ioreg)
        {
            return;
        }

        double Total(string name) =>
            Regex.Matches(ioreg, "\"" + Regex.Escape(name) + "\"=(\\d+)").Sum(match => (double)ParseLong(match.Groups[1].Value));

        double? read = Rate("disk.read", Total("Bytes (Read)"), interval);
        double? write = Rate("disk.write", Total("Bytes (Write)"), interval);
        double? time = Delta("disk.time", Total("Total Time (Read)") + Total("Total Time (Write)"));
        if (read is double r && write is double w && interval > 0)
        {
            var disk = new Metrics();
            disk.Add("read_bytes_per_s", r);
            disk.Add("write_bytes_per_s", w);
            m.Add("disk_read_bytes_per_s", r);
            m.Add("disk_write_bytes_per_s", w);

            // The sum of the I/O latencies over the interval is the average number of I/Os in flight, like
            // disk_avg_queue on Linux.
            if (time is double t)
            {
                disk.Add("avg_queue", t / 1e9 / interval);
                m.Add("disk_avg_queue", t / 1e9 / interval);
            }

            disks["all"] = disk;
        }
    }

    public override string? CpuModel => RunTool("/usr/sbin/sysctl", "-n machdep.cpu.brand_string")?.Trim() is { Length: > 0 } model ? model : null;

    readonly Dictionary<int, string> _commandLines = new();

    public override List<ProcInfo>? ReadProcesses(Metrics m, double interval)
    {
        if (RunTool("/bin/ps", "-axww -o pid=,ppid=,rss=,time=,nice=,lstart=,command=") is not string output)
        {
            return null;
        }

        var list = new List<ProcInfo>(512);
        _commandLines.Clear();
        ulong[] rusage = new ulong[20];
        var lastRusage = new Dictionary<(int Pid, long Start), (double Cpu, double ChildCpu)>();
        if (double.IsNaN(_secondsPerAbsTick))
        {
            _secondsPerAbsTick = 0;
            Try(() =>
            {
                uint[] timebase = new uint[2];
                if (mach_timebase_info(timebase) == 0 && timebase[1] != 0)
                {
                    _secondsPerAbsTick = (double)timebase[0] / timebase[1] / 1e9;
                }
            });
        }

        foreach (string line in output.Split('\n'))
        {
            // lstart is e.g. "Wed Dec  2 10:00:00 2026" (5 fields with LC_ALL=C).
            string[] f = line.Trim().Split(' ', 11, StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 11 || !int.TryParse(f[0], out int pid))
            {
                continue;
            }

            string command = f[10];
            string executable = command.Split(' ')[0];
            _commandLines[pid] = command;
            var p = new ProcInfo
            {
                Pid = pid,
                PPid = (int)ParseLong(f[1]),
                RssBytes = ParseLong(f[2]) * 1024,
                CpuSeconds = ParseCpuTime(f[3]),
                Priority = int.TryParse(f[4], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int nice) ? nice : null,
                Name = Path.GetFileName(executable),

                // The start time survives exec, unlike the command line.
                StartKey = DateTime.TryParseExact($"{f[6]} {f[7]} {f[8]} {f[9]}", "MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out DateTime start)
                    ? start.Ticks / TimeSpan.TicksPerSecond
                    : StringComparer.Ordinal.GetHashCode(command),
            };

            list.Add(p);
        }

        // rusage_info_v2: [2] user, [3] system, [10] start, [12] child user, [13] child system time in mach absolute
        // time units. A process that can't be read (another user's) keeps the ps time and no children time. As on
        // Linux, read the children CPU time of all parents before the own CPU time of their children, and drop
        // processes that have been reaped (or whose pid was reused) in between.
        if (_secondsPerAbsTick > 0)
        {
            var startTimes = new Dictionary<int, ulong>(list.Count);
            foreach (ProcInfo p in list)
            {
                if (proc_pid_rusage(p.Pid, RUSAGE_INFO_V2, rusage) == 0)
                {
                    p.ChildCpuSeconds = (rusage[12] + rusage[13]) * _secondsPerAbsTick;
                    startTimes[p.Pid] = rusage[10];
                }
            }

            list.RemoveAll(p =>
            {
                if (proc_pid_rusage(p.Pid, RUSAGE_INFO_V2, rusage) != 0)
                {
                    return Marshal.GetLastPInvokeError() == ESRCH;
                }

                if (startTimes.TryGetValue(p.Pid, out ulong startTime) && startTime != rusage[10])
                {
                    return true;
                }

                p.CpuSeconds = (rusage[2] + rusage[3]) * _secondsPerAbsTick;
                return false;
            });
        }

        // Never let the counters go backwards, e.g. for a zombie.
        foreach (ProcInfo p in list)
        {
            var key = (p.Pid, p.StartKey);
            _lastRusage.TryGetValue(key, out var last);
            p.CpuSeconds = Math.Max(p.CpuSeconds, last.Cpu);
            p.ChildCpuSeconds = Math.Max(p.ChildCpuSeconds, last.ChildCpu);
            lastRusage[key] = (p.CpuSeconds, p.ChildCpuSeconds);
        }

        _lastRusage = lastRusage;
        return list;
    }

    // [[dd-]hh:]mm:ss.cc
    static double ParseCpuTime(string value)
    {
        double days = 0;
        int dash = value.IndexOf('-');
        if (dash > 0)
        {
            days = ParseLong(value[..dash]);
            value = value[(dash + 1)..];
        }

        double seconds = 0;
        foreach (string part in value.Split(':'))
        {
            seconds = seconds * 60 + (double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0);
        }

        return days * 86400 + seconds;
    }

    public override string? ReadCommandLine(ProcInfo p) => _commandLines.GetValueOrDefault(p.Pid);

    public override int GetParentPid(int pid) =>
        RunTool("/bin/ps", $"-o ppid= -p {pid}") is string s && int.TryParse(s.Trim(), out int ppid) ? ppid : 0;
}

sealed partial class WindowsPlatform : Platform
{
    const int SystemProcessInformation = 5;
    const int ProcessCommandLineInformation = 60;
    const uint STATUS_INFO_LENGTH_MISMATCH = 0xC0000004;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const uint IOCTL_DISK_PERFORMANCE = 0x00070020;
    const uint PROCESS_TERMINATE = 0x0001;
    const uint PROCESS_SET_QUOTA = 0x0100;
    const int JobObjectBasicAccountingInformation = 1;
    const int JobObjectBasicAndIoAccountingInformation = 8;
    const int JobObjectExtendedLimitInformation = 9;
    const int JobObjectExtendedLimitInformationSize = 144;
    const uint JOB_OBJECT_LIMIT_BREAKAWAY_OK = 0x00000800;

    nint _buffer;
    nint _job;
    readonly Dictionary<string, GroupJob> _groupJobs = new(StringComparer.Ordinal);
    int _bufferSize;
    SafeFileHandle? _volume;
    bool _volumeOpened;
    readonly string? _volumePath;
    readonly Dictionary<(int, long), long> _hardFaults = new();

    public WindowsPlatform(string outputDirectory)
    {
        _volumePath = ResourceMonitor.Safe(() => Path.GetPathRoot(Path.GetFullPath(outputDirectory))?.TrimEnd('\\'), null);
    }

    public override void ReadMachine(Metrics m, SortedDictionary<string, Metrics> disks, double interval)
    {
        Try(() =>
        {
            if (GetSystemTimes(out long idle, out long kernel, out long user))
            {
                // Kernel time includes idle time.
                double? total = Delta("cpu.total", kernel + user);
                double? idleDelta = Delta("cpu.idle", idle);
                if (total is double t && t > 0 && idleDelta is double i)
                {
                    m.Add("cpu_busy_pct", Math.Clamp(100 * (t - i) / t, 0, 100));
                }
            }
        });

        Try(() =>
        {
            var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref status))
            {
                m.Add("mem_total_bytes", status.ullTotalPhys);
                m.Add("mem_available_bytes", status.ullAvailPhys);
                m.Add("mem_used_bytes", status.ullTotalPhys - status.ullAvailPhys);
                m.Add("commit_bytes", status.ullTotalPageFile - status.ullAvailPageFile);
                m.Add("commit_limit_bytes", status.ullTotalPageFile);
            }
        });

        Try(() => ReadDiskPerformance(m, disks, interval));
    }

    void ReadDiskPerformance(Metrics m, SortedDictionary<string, Metrics> disks, double interval)
    {
        if (!_volumeOpened)
        {
            _volumeOpened = true;
            if (_volumePath is { Length: 2 } && _volumePath[1] == ':')
            {
                var handle = CreateFileW(@"\\.\" + _volumePath, 0, 3 /* FILE_SHARE_READ | FILE_SHARE_WRITE */, 0, 3 /* OPEN_EXISTING */, 0, 0);
                if (!handle.IsInvalid)
                {
                    _volume = handle;
                }
            }
        }

        if (_volume is null)
        {
            return;
        }

        byte[] buffer = new byte[88]; // DISK_PERFORMANCE
        if (!DeviceIoControl(_volume, IOCTL_DISK_PERFORMANCE, 0, 0, buffer, buffer.Length, out _, 0))
        {
            return;
        }

        long bytesRead = BitConverter.ToInt64(buffer, 0);
        long bytesWritten = BitConverter.ToInt64(buffer, 8);
        long readTime = BitConverter.ToInt64(buffer, 16);
        long writeTime = BitConverter.ToInt64(buffer, 24);
        long idleTime = BitConverter.ToInt64(buffer, 32);
        uint queueDepth = BitConverter.ToUInt32(buffer, 48);
        long queryTime = BitConverter.ToInt64(buffer, 56);

        double? read = Rate("disk.read", bytesRead, interval);
        double? write = Rate("disk.write", bytesWritten, interval);
        double? ioTime = Delta("disk.time", readTime + writeTime);
        double? idle = Delta("disk.idle", idleTime);
        double? query = Delta("disk.query", queryTime);
        if (read is double r && write is double w)
        {
            var disk = new Metrics();
            disk.Add("read_bytes_per_s", r);
            disk.Add("write_bytes_per_s", w);
            m.Add("disk_read_bytes_per_s", r);
            m.Add("disk_write_bytes_per_s", w);
            if (idle is double i && query is double q && q > 0)
            {
                double busy = Math.Clamp(100 - 100 * i / q, 0, 100);
                disk.Add("busy_pct", busy);
                m.Add("disk_busy_pct", busy);
            }

            // The sum of the I/O latencies (100 ns units) over the interval is the average number of I/Os in flight,
            // like disk_avg_queue on Linux. queue_depth is the number in flight at the time of the sample.
            if (ioTime is double t && interval > 0)
            {
                disk.Add("avg_queue", t / 1e7 / interval);
                m.Add("disk_avg_queue", t / 1e7 / interval);
            }

            disk.Add("queue_depth", queueDepth);
            m.Add("disk_queue_depth", queueDepth);
            disks[_volumePath!] = disk;
        }
    }

    public override List<ProcInfo>? ReadProcesses(Metrics m, double interval)
    {
        if (IntPtr.Size != 8 || !QuerySystemProcessInformation())
        {
            return null;
        }

        // SYSTEM_PROCESS_INFORMATION and SYSTEM_THREAD_INFORMATION layouts for 64-bit processes.
        var list = new List<ProcInfo>(512);
        int runnable = 0;
        long hardFaultDelta = 0;
        var seen = new HashSet<(int, long)>();
        int offset = 0;
        while (true)
        {
            nint entry = _buffer + offset;
            int next = Marshal.ReadInt32(entry, 0x00);
            int threadCount = Marshal.ReadInt32(entry, 0x04);
            long hardFaults = (uint)Marshal.ReadInt32(entry, 0x10);
            long createTime = Marshal.ReadInt64(entry, 0x20);
            long userTime = Marshal.ReadInt64(entry, 0x28);
            long kernelTime = Marshal.ReadInt64(entry, 0x30);
            int nameLength = Marshal.ReadInt16(entry, 0x38) & 0xFFFF;
            nint nameBuffer = Marshal.ReadIntPtr(entry, 0x40);
            int basePriority = Marshal.ReadInt32(entry, 0x48);
            int pid = (int)Marshal.ReadIntPtr(entry, 0x50);
            int ppid = (int)Marshal.ReadIntPtr(entry, 0x58);
            long workingSet = Marshal.ReadInt64(entry, 0x90);
            long readTransfer = Marshal.ReadInt64(entry, 0xE8);
            long writeTransfer = Marshal.ReadInt64(entry, 0xF0);

            // The idle process (PID 0) has one "running" thread per idle processor.
            for (int t = 0; pid != 0 && t < threadCount; t++)
            {
                // KTHREAD_STATE: 1 = Ready, 2 = Running.
                int state = Marshal.ReadInt32(entry, 0x100 + t * 0x50 + 0x44);
                if (state is 1 or 2)
                {
                    runnable++;
                }
            }

            if (pid != 0)
            {
                string name = nameBuffer != 0 && nameLength > 0 ? Marshal.PtrToStringUni(nameBuffer, nameLength / 2) : "";
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    name = name[..^4];
                }

                list.Add(new ProcInfo
                {
                    Pid = pid,
                    PPid = ppid,
                    StartKey = createTime,
                    Name = name,
                    CpuSeconds = (userTime + kernelTime) / 1e7,
                    RssBytes = workingSet,
                    IoReadBytes = readTransfer,
                    IoWriteBytes = writeTransfer,
                    Priority = basePriority,
                });

                var key = (pid, createTime);
                seen.Add(key);
                hardFaultDelta += Math.Max(0, hardFaults - _hardFaults.GetValueOrDefault(key));
                _hardFaults[key] = hardFaults;
            }

            if (next == 0)
            {
                break;
            }

            offset += next;
        }

        foreach (var key in _hardFaults.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _hardFaults.Remove(key);
        }

        m.Add("runnable", runnable);
        m.Add("processes", list.Count);
        if (interval > 0)
        {
            m.Add("hard_faults_per_s", hardFaultDelta / interval);
        }

        return list;
    }

    // Base priority of the process's priority class: 4 idle, 6 below normal, 8 normal, 10 above normal, 13 high.
    public override string PriorityScale => "windows_base_priority";

    public override bool IsLoweredPriority(int priority) => priority < 8;

    public override double? ReadMemoryUsed()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref status) ? status.ullTotalPhys - status.ullAvailPhys : null;
    }

    public override List<ProcInfo>? ReadProcessMemory()
    {
        if (IntPtr.Size != 8 || !QuerySystemProcessInformation())
        {
            return null;
        }

        var list = new List<ProcInfo>(512);
        int offset = 0;
        while (true)
        {
            nint entry = _buffer + offset;
            int pid = (int)Marshal.ReadIntPtr(entry, 0x50);
            if (pid != 0)
            {
                int nameLength = Marshal.ReadInt16(entry, 0x38) & 0xFFFF;
                nint nameBuffer = Marshal.ReadIntPtr(entry, 0x40);
                string name = nameBuffer != 0 && nameLength > 0 ? Marshal.PtrToStringUni(nameBuffer, nameLength / 2) : "";
                list.Add(new ProcInfo
                {
                    Pid = pid,
                    PPid = (int)Marshal.ReadIntPtr(entry, 0x58),
                    StartKey = Marshal.ReadInt64(entry, 0x20),
                    Name = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name,
                    RssBytes = Marshal.ReadInt64(entry, 0x90),
                });
            }

            int next = Marshal.ReadInt32(entry, 0x00);
            if (next == 0)
            {
                break;
            }

            offset += next;
        }

        return list;
    }

    bool QuerySystemProcessInformation()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (_buffer == 0)
            {
                _bufferSize = Math.Max(_bufferSize, 1 << 20);
                _buffer = Marshal.AllocHGlobal(_bufferSize);
            }

            uint status = NtQuerySystemInformation(SystemProcessInformation, _buffer, _bufferSize, out int needed);
            if (status == 0)
            {
                return true;
            }

            if (status != STATUS_INFO_LENGTH_MISMATCH)
            {
                return false;
            }

            Marshal.FreeHGlobal(_buffer);
            _buffer = 0;
            _bufferSize = Math.Max(needed, _bufferSize) + (256 << 10);
        }

        return false;
    }

    public override string? CpuModel =>
        OperatingSystem.IsWindows()
            ? (Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0")?.GetValue("ProcessorNameString") as string)?.Trim()
            : null;

    // The build's process tree is put into a job object, whose accounting includes the CPU time, I/O and peak commit
    // of all processes in the job, including the ones that have exited. Processes started by processes in the job are
    // added to it automatically. Nesting the job in the build's existing job (e.g. the CI agent's) needs Windows 8.
    public override void TrackBuild(int buildPid, int[] excludedPids)
    {
        if (IntPtr.Size != 8 || excludedPids.Contains(buildPid))
        {
            return;
        }

        nint job = CreateJob();
        if (job == 0)
        {
            return;
        }

        // A member can start a child after the snapshot but before it is assigned to the job, so the child doesn't
        // inherit the job. Take another snapshot after each pass until all members are assigned; children started
        // after their parent was assigned are in the job already. Members from earlier passes stay ancestors in later
        // ones, also when they exited (e.g. a launcher that exited before it was assigned) or their parent did.
        bool tracked = false;
        var seen = new HashSet<(int Pid, long CreateTime)>();
        var known = new Dictionary<int, long>();
        for (int pass = 0; pass < 5; pass++)
        {
            List<(int Pid, long CreateTime)>? members = SnapshotBuildTree(buildPid, excludedPids, known);
            if (members is null || members.Count == 0)
            {
                break;
            }

            bool added = false;
            foreach ((int pid, long createTime) in members)
            {
                if (!seen.Add((pid, createTime)))
                {
                    continue;
                }

                added = true;
                known[pid] = createTime;
                nint process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_QUOTA | PROCESS_TERMINATE, false, pid);
                if (process != 0)
                {
                    bool inJob = IsProcessInJob(process, job, out bool result) && result;
                    tracked |= (inJob || AssignProcessToJobObject(job, process)) && pid == buildPid;
                    CloseHandle(process);
                }
            }

            if (!added)
            {
                break;
            }
        }

        if (tracked)
        {
            _job = job;
        }
        else
        {
            CloseHandle(job);
        }
    }

    // The build process and its descendants that are running, parents first. Known members (PID and creation time)
    // from earlier snapshots are ancestors too, unless their PID was reused.
    List<(int Pid, long CreateTime)>? SnapshotBuildTree(int buildPid, int[] excludedPids, Dictionary<int, long> known)
    {
        if (!QuerySystemProcessInformation())
        {
            return null;
        }

        var processes = new List<(int Pid, int PPid, long CreateTime)>();
        for (int offset = 0; ; )
        {
            nint entry = _buffer + offset;
            processes.Add(((int)Marshal.ReadIntPtr(entry, 0x50), (int)Marshal.ReadIntPtr(entry, 0x58), Marshal.ReadInt64(entry, 0x20)));
            int next = Marshal.ReadInt32(entry, 0x00);
            if (next == 0)
            {
                break;
            }

            offset += next;
        }

        // A parent must be older than its child, otherwise the parent PID was reused.
        var createTimes = new Dictionary<int, long>();
        foreach ((int pid, _, long createTime) in processes)
        {
            createTimes[pid] = createTime;
        }

        var members = new List<(int Pid, long CreateTime)>();
        var memberCreateTimes = new Dictionary<int, long>();
        if (createTimes.TryGetValue(buildPid, out long buildCreateTime))
        {
            members.Add((buildPid, buildCreateTime));
            memberCreateTimes[buildPid] = buildCreateTime;
        }

        foreach ((int pid, long createTime) in known)
        {
            if (!createTimes.TryGetValue(pid, out long current) || current == createTime)
            {
                memberCreateTimes[pid] = createTime;
            }
        }

        for (bool added = memberCreateTimes.Count > 0; added; )
        {
            added = false;
            foreach ((int pid, int ppid, long createTime) in processes)
            {
                if (!memberCreateTimes.ContainsKey(pid) && memberCreateTimes.TryGetValue(ppid, out long parentCreateTime) &&
                    parentCreateTime <= createTime && !excludedPids.Contains(pid))
                {
                    members.Add((pid, createTime));
                    memberCreateTimes[pid] = createTime;
                    added = true;
                }
            }
        }

        return members;
    }

    public override void ReadBuild(Metrics m, double interval)
    {
        if (_job == 0)
        {
            return;
        }

        // JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION: TotalUserTime, TotalKernelTime (100 ns), ..., TotalProcesses
        // at 36, ActiveProcesses at 40, followed by IO_COUNTERS at 48 (ReadTransferCount at 72, WriteTransferCount
        // at 80).
        byte[] accounting = new byte[96];
        if (QueryInformationJobObject(_job, JobObjectBasicAndIoAccountingInformation, accounting, accounting.Length, 0))
        {
            m.Add("build_cpu_cores", Rate("job.cpu", (BitConverter.ToInt64(accounting, 0) + BitConverter.ToInt64(accounting, 8)) / 1e7, interval));
            m.Add("build_procs", BitConverter.ToUInt32(accounting, 40));
            m.Add("build_process_starts_per_s", Rate("job.processes", BitConverter.ToUInt32(accounting, 36), interval));
            m.Add("build_io_read_bytes_per_s", Rate("job.read", BitConverter.ToUInt64(accounting, 72), interval));
            m.Add("build_io_write_bytes_per_s", Rate("job.write", BitConverter.ToUInt64(accounting, 80), interval));
        }

        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION.PeakJobMemoryUsed: the peak of the committed memory of all processes
        // in the job at the same time.
        byte[] limits = new byte[JobObjectExtendedLimitInformationSize];
        if (QueryInformationJobObject(_job, JobObjectExtendedLimitInformation, limits, limits.Length, 0))
        {
            m.Add("build_commit_peak_bytes", BitConverter.ToUInt64(limits, 136));
        }
    }

    // Each repository gets a job object nested in the build's job. Processes are added when they are first seen, and
    // the processes they start are added automatically, so the job's CPU time includes those that exit between two
    // samples. A process that is already in a repository's job stays there.
    public override JobMembership? TrackGroupProcess(ProcInfo p, string? repositoryGroup)
    {
        if (_job == 0)
        {
            return null;
        }

        uint access = PROCESS_QUERY_LIMITED_INFORMATION | (repositoryGroup is null ? 0 : PROCESS_SET_QUOTA | PROCESS_TERMINATE);
        nint process = OpenProcess(access, false, p.Pid);
        if (process == 0)
        {
            return null;
        }

        try
        {
            if (!IsProcessInJob(process, _job, out bool inBuild))
            {
                return null;
            }

            if (!inBuild)
            {
                return new JobMembership(false, null);
            }

            foreach ((string group, GroupJob job) in _groupJobs)
            {
                if (IsProcessInJob(process, job.Handle, out bool inGroup) && inGroup)
                {
                    return new JobMembership(true, group);
                }
            }

            if (repositoryGroup is null)
            {
                return new JobMembership(true, null);
            }

            if (!_groupJobs.TryGetValue(repositoryGroup, out GroupJob? groupJob))
            {
                nint handle = CreateJob();
                if (handle == 0)
                {
                    return new JobMembership(true, null);
                }

                _groupJobs[repositoryGroup] = groupJob = new GroupJob { Handle = handle };
            }

            return new JobMembership(true, AssignProcessToJobObject(groupJob.Handle, process) ? repositoryGroup : null);
        }
        finally
        {
            CloseHandle(process);
        }
    }

    public override Dictionary<string, (double CpuSeconds, int ProcessStarts)>? ReadGroups(bool priming)
    {
        if (_groupJobs.Count == 0)
        {
            return null;
        }

        // JOBOBJECT_BASIC_ACCOUNTING_INFORMATION: TotalUserTime, TotalKernelTime (100 ns), ..., TotalProcesses at 36.
        var result = new Dictionary<string, (double CpuSeconds, int ProcessStarts)>(StringComparer.Ordinal);
        byte[] accounting = new byte[48];
        foreach ((string group, GroupJob job) in _groupJobs)
        {
            if (!QueryInformationJobObject(job.Handle, JobObjectBasicAccountingInformation, accounting, accounting.Length, 0))
            {
                continue;
            }

            double cpu = (BitConverter.ToInt64(accounting, 0) + BitConverter.ToInt64(accounting, 8)) / 1e7;
            int processes = BitConverter.ToInt32(accounting, 36);
            if (!priming)
            {
                result[group] = (Math.Max(0, cpu - job.CpuSeconds), Math.Max(0, processes - job.Processes));
            }

            job.CpuSeconds = cpu;
            job.Processes = processes;
        }

        return result;
    }

    sealed class GroupJob
    {
        public nint Handle;
        public double CpuSeconds;
        public int Processes;
    }

    // Without BREAKAWAY_OK, processes that are started with CREATE_BREAKAWAY_FROM_JOB would fail to start.
    static nint CreateJob()
    {
        nint job = CreateJobObjectW(0, null);
        if (job == 0)
        {
            return 0;
        }

        byte[] limits = new byte[JobObjectExtendedLimitInformationSize];
        BitConverter.TryWriteBytes(limits.AsSpan(16), JOB_OBJECT_LIMIT_BREAKAWAY_OK);
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, limits, limits.Length))
        {
            CloseHandle(job);
            return 0;
        }

        return job;
    }

    public override string? ReadCommandLine(ProcInfo p)
    {
        nint process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, p.Pid);
        if (process == 0)
        {
            return null;
        }

        nint buffer = 0;
        try
        {
            NtQueryInformationProcess(process, ProcessCommandLineInformation, 0, 0, out int needed);
            if (needed <= 0 || needed > 1 << 20)
            {
                return null;
            }

            buffer = Marshal.AllocHGlobal(needed);
            if (NtQueryInformationProcess(process, ProcessCommandLineInformation, buffer, needed, out _) != 0)
            {
                return null;
            }

            // UNICODE_STRING followed by the string data.
            int length = Marshal.ReadInt16(buffer, 0) & 0xFFFF;
            nint data = Marshal.ReadIntPtr(buffer, IntPtr.Size);
            return data != 0 && length > 0 ? Marshal.PtrToStringUni(data, length / 2) : null;
        }
        finally
        {
            if (buffer != 0)
            {
                Marshal.FreeHGlobal(buffer);
            }

            CloseHandle(process);
        }
    }

    public override int GetParentPid(int pid)
    {
        if (IntPtr.Size == 8 && QuerySystemProcessInformation())
        {
            int offset = 0;
            while (true)
            {
                nint entry = _buffer + offset;
                if ((int)Marshal.ReadIntPtr(entry, 0x50) == pid)
                {
                    return (int)Marshal.ReadIntPtr(entry, 0x58);
                }

                int next = Marshal.ReadInt32(entry, 0);
                if (next == 0)
                {
                    break;
                }

                offset += next;
            }
        }

        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string fileName, uint access, uint share, nint securityAttributes, uint creationDisposition, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle device, uint ioControlCode, nint inBuffer, int inBufferSize, [Out] byte[] outBuffer, int outBufferSize, out int bytesReturned, nint overlapped);

    [LibraryImport("ntdll.dll")]
    private static partial uint NtQuerySystemInformation(int informationClass, nint buffer, int length, out int returnLength);

    [LibraryImport("ntdll.dll")]
    private static partial uint NtQueryInformationProcess(nint process, int informationClass, nint buffer, int length, out int returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObjectW(nint jobAttributes, string? name);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int informationClass, [In] byte[] information, int length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryInformationJobObject(nint job, int informationClass, [Out] byte[] information, int length, nint returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsProcessInJob(nint process, nint job, [MarshalAs(UnmanagedType.Bool)] out bool result);
}
