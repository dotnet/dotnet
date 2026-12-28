// Streams an MSBuild binary log and prints where the wall-clock time went, optionally overlaid with the VMR resource
// monitor's samples (artifacts/log/<config>/resource-usage.jsonl). Works on huge binlogs (100+ MB) because it
// replays events instead of building a tree in memory.
//
// Usage (run from a directory outside the VMR, whose global.json pins an SDK you may not have):
//   dotnet run binlog-timeline.cs -- <file.binlog> [options]
//
// Examples:
//   # When did each repo build in the VMR root binlog, and how busy was the machine?
//   dotnet run binlog-timeline.cs -- Build.binlog --target RepoBuild --monitor resource-usage.jsonl --min-task 100000
//   # runtime subsets, tasks >= 60 s, and task concurrency in a low-CPU window, with runtime's own cores
//   dotnet run binlog-timeline.cs -- runtime.Build.binlog --depth 2 --min-task 60 --monitor resource-usage.jsonl --group runtime --from 800 --to 1300 --bucket 20
//   # how long a repo trims and signs, and when SignTool starts each of its rounds
//   dotnet run binlog-timeline.cs -- runtime.Build.binlog --task-totals ILLink,SignToolTask --messages "Round \d+: "
//
// Options:
//   --monitor <resource-usage.jsonl>  Overlay machine CPU busy % and the group's cores on every window.
//   --group <name>                    Monitor group to overlay (a repo under src/, e.g. runtime). Default: none.
//   --utc-offset <hours>              Offset of the binlog's clock from UTC. Binlog timestamps hold the agent's
//                                     local wall clock: 0 on Linux/Windows CI agents, -8 (PST) / -7 (PDT) on macOS
//                                     CI agents, your own offset for local builds. Default: 0.
//   --target <name>                   List every run of this target instead of project windows. Use RepoBuild on the
//                                     VMR root binlog: repo projects start early and mostly wait for their
//                                     RepositoryReferences, so only the RepoBuild target shows when a repo really built.
//   --depth <n>                       Project depth to list (0 = entry project, i.e. Arcade's toolset Build.proj in
//                                     inner repo binlogs). runtime: 1 = runtime/Build.proj, 2 = subset projects
//                                     (coreclr/runtime.proj, libraries/sfx.proj, ...). VMR root binlog: 3 =
//                                     repo-projects/*.proj. Default: 1.
//   --min-project <s>                 Only list projects/targets that took at least this long. Default: 5.
//   --min-task <s>                    List leaf tasks that took at least this long, with their command line. Default: 30.
//   --from <s> --to <s>               Print task concurrency for this window (seconds since build start).
//   --bucket <s>                      Bucket size for the concurrency table. Default: 10.
//   --task-totals <name,name>         For each of these tasks: the number of runs, their total time, and the wall-clock
//                                     time in which at least one of them ran.
//   --messages <regex>                List the messages, warnings and errors that match, with their time.
//
// Task concurrency = sum of leaf-task time overlapping a bucket / bucket size. MSBuild and CallTarget tasks are
// excluded because they only wait for other projects/targets. ~1 with low machine CPU = a serial dependency chain;
// high machine CPU with low task concurrency = a single tool (Exec of a native build, ILCompiler, crossgen) that
// parallelizes internally, so check the monitor's cores before calling it serial.

#:package Microsoft.Build@18.*
#:property PublishAot=false

using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;

var opt = Options.Parse(args);
if (opt is null)
{
    Console.Error.WriteLine("Usage: dotnet run binlog-timeline.cs -- <file.binlog> [--monitor <jsonl>] [--group <repo>] [--utc-offset <h>] [--target <name>] [--depth <n>] [--min-project <s>] [--min-task <s>] [--from <s> --to <s> [--bucket <s>]] [--task-totals <name,name>] [--messages <regex>]");
    return 1;
}

DateTime buildStart = default, buildEnd = default;
var projects = new Dictionary<int, Proj>();
var targets = new Dictionary<(int Ctx, int Target), string>();
var targetRuns = new List<(int Ctx, DateTime Start, DateTime End)>();
var targetStarts = new Dictionary<(int Ctx, int Target), DateTime>();
var running = new Dictionary<(int Ctx, int Task), (DateTime Start, string Name, int Target, int Node)>();
var commandLines = new Dictionary<(int Ctx, int Task), string>();
var tasks = new List<TaskRun>();
var messages = new List<(DateTime Time, string Text)>();

var source = new BinaryLogReplayEventSource();
source.AnyEventRaised += (_, e) =>
{
    if (opt.Messages is not null && e is BuildMessageEventArgs or BuildWarningEventArgs or BuildErrorEventArgs && e.Message is { } text && opt.Messages.IsMatch(text))
    {
        messages.Add((e.Timestamp, text));
    }

    switch (e)
    {
        case BuildStartedEventArgs:
            buildStart = e.Timestamp;
            break;
        case BuildFinishedEventArgs:
            buildEnd = e.Timestamp;
            break;
        case ProjectStartedEventArgs ps when ps.BuildEventContext is { } c:
            // The entry project's parent context is BuildEventContext.Invalid (ProjectContextId -2).
            int parent = ps.ParentProjectBuildEventContext?.ProjectContextId ?? BuildEventContext.InvalidProjectContextId;
            projects[c.ProjectContextId] = new Proj(ps.Timestamp, ps.ProjectFile ?? "", ps.TargetNames ?? "", parent < 0 ? -1 : parent, c.NodeId);
            break;
        case ProjectFinishedEventArgs pf when pf.BuildEventContext is { } c && projects.TryGetValue(c.ProjectContextId, out Proj? p):
            p.End = pf.Timestamp;
            break;
        case TargetStartedEventArgs ts when ts.BuildEventContext is { } c:
            targets[(c.ProjectContextId, c.TargetId)] = ts.TargetName;
            if (string.Equals(ts.TargetName, opt.Target, StringComparison.OrdinalIgnoreCase))
            {
                targetStarts[(c.ProjectContextId, c.TargetId)] = ts.Timestamp;
            }

            break;
        case TargetFinishedEventArgs tf when tf.BuildEventContext is { } c && targetStarts.Remove((c.ProjectContextId, c.TargetId), out DateTime targetStart):
            targetRuns.Add((c.ProjectContextId, targetStart, tf.Timestamp));
            break;
        case TaskStartedEventArgs ts when ts.BuildEventContext is { } c:
            running[(c.ProjectContextId, c.TaskId)] = (ts.Timestamp, ts.TaskName, c.TargetId, c.NodeId);
            break;
        case TaskCommandLineEventArgs cl when cl.BuildEventContext is { } c:
            commandLines[(c.ProjectContextId, c.TaskId)] = cl.CommandLine ?? "";
            break;
        case TaskFinishedEventArgs tf when tf.BuildEventContext is { } c && running.Remove((c.ProjectContextId, c.TaskId), out var t):
            if (t.Name is not ("MSBuild" or "CallTarget"))
            {
                commandLines.Remove((c.ProjectContextId, c.TaskId), out string? cmd);
                tasks.Add(new TaskRun(c.ProjectContextId, t.Name, targets.GetValueOrDefault((c.ProjectContextId, t.Target), "?"), t.Node, t.Start, tf.Timestamp, cmd));
            }
            break;
    }
};
source.Replay(opt.Binlog);

if (buildEnd == default)
{
    buildEnd = projects.Values.Select(p => p.End).Concat(tasks.Select(t => t.End)).DefaultIfEmpty(buildStart).Max();
}

double Rel(DateTime t) => (t - buildStart).TotalSeconds;
// Binlog DateTime.Kind is unreliable (often Local while holding the agent's UTC clock): never call ToUniversalTime().
DateTime ToUtc(DateTime t) => DateTime.SpecifyKind(t, DateTimeKind.Unspecified).AddHours(-opt.UtcOffsetHours);

// Depth of each project below the entry project, and its ancestor at the requested depth.
int Depth(int ctx)
{
    int depth = 0;
    for (int cur = ctx; projects.TryGetValue(cur, out Proj? p) && p.Parent >= 0 && depth < 500; cur = p.Parent)
    {
        depth++;
    }

    return depth;
}

int AncestorAtDepth(int ctx)
{
    int cur = ctx;
    for (int d = Depth(ctx); d > opt.Depth && projects.TryGetValue(cur, out Proj? p); d--)
    {
        cur = p.Parent;
    }

    return cur;
}

var monitor = opt.Monitor is null ? null : Monitor.Load(opt.Monitor, opt.Group);

Console.WriteLine($"Binlog: {opt.Binlog}");
Console.WriteLine($"Build start (binlog clock): {buildStart:yyyy-MM-dd HH:mm:ss}, UTC: {ToUtc(buildStart):yyyy-MM-dd HH:mm:ss}, duration {(buildEnd - buildStart).TotalMinutes:F1} min, {projects.Count} project instances, {tasks.Count} leaf tasks");
if (monitor is not null)
{
    double lead = (ToUtc(buildStart) - monitor.Start).TotalSeconds;
    Console.WriteLine($"Monitor: {monitor.Samples.Count} samples from {monitor.Start:HH:mm:ss} UTC, {monitor.CpuCount} cores, {monitor.CpuModel}; binlog starts {lead:F0} s after the monitor");
    if (lead < -60 || lead > 6 * 3600)
    {
        Console.WriteLine("WARNING: the binlog doesn't start within the monitored interval. Check --utc-offset (the difference should be seconds for the root binlog, and the repo's RepoBuild start for an inner one).");
    }
}

string Overlay(DateTime start, DateTime end)
{
    if (monitor is null)
    {
        return "";
    }

    (double busy, double cores) = monitor.Average(ToUtc(start), ToUtc(end));
    string machine = double.IsNaN(busy) ? "     -" : $" {busy,4:F0}%";
    string group = double.IsNaN(cores) ? "      -" : FormattableString.Invariant($" {cores,5:F1}c");
    return opt.Group is null ? machine : machine + group;
}

string Header() => monitor is null ? "" : opt.Group is null ? "  cpu%" : $"  cpu% {opt.Group}";

// 1. Target runs or project windows.
Console.WriteLine();
if (opt.Target is not null)
{
    Console.WriteLine($"== Target {opt.Target} taking >= {opt.MinProject} s (start/end in s since build start)");
    Console.WriteLine($"  start    end    dur{Header()}  project");
    foreach (var r in targetRuns.Where(r => (r.End - r.Start).TotalSeconds >= opt.MinProject).OrderBy(r => r.Start))
    {
        string file = projects.TryGetValue(r.Ctx, out Proj? p) ? Short(p.File) : "?";
        Console.WriteLine($"{Rel(r.Start),7:F0} {Rel(r.End),6:F0} {(r.End - r.Start).TotalSeconds,6:F0}{Overlay(r.Start, r.End)}  {file}");
    }
}
else
{
    Console.WriteLine($"== Projects at depth {opt.Depth} taking >= {opt.MinProject} s (start/end in s since build start; includes waiting for referenced projects)");
    Console.WriteLine($"  start    end    dur{Header()}  project [targets]");
}

foreach ((int ctx, Proj p) in projects.Where(p => opt.Target is null && Depth(p.Key) == opt.Depth && p.Value.End != default && (p.Value.End - p.Value.Start).TotalSeconds >= opt.MinProject).OrderBy(p => p.Value.Start))
{
    var own = tasks.Where(t => AncestorAtDepth(t.Ctx) == ctx).GroupBy(t => t.Name).Select(g => (g.Key, Sum: g.Sum(t => t.Seconds), N: g.Count())).OrderByDescending(g => g.Sum).Take(3);
    Console.WriteLine($"{Rel(p.Start),7:F0} {Rel(p.End),6:F0} {(p.End - p.Start).TotalSeconds,6:F0}{Overlay(p.Start, p.End)}  {Short(p.File)} [{Trim(p.Targets, 40)}]  #{ctx}");
    Console.WriteLine($"{"",22}tasks: {string.Join(", ", own.Select(g => $"{g.Key} {g.Sum:F0}s/{g.N}"))}");
}

// 2. Long leaf tasks.
Console.WriteLine();
Console.WriteLine($"== Leaf tasks taking >= {opt.MinTask} s");
Console.WriteLine($"  start    end    dur{Header()}  node task (target) project :: command line");
foreach (TaskRun t in tasks.Where(t => t.Seconds >= opt.MinTask).OrderBy(t => t.Start))
{
    string file = projects.TryGetValue(t.Ctx, out Proj? p) ? Short(p.File) : "?";
    Console.WriteLine($"{Rel(t.Start),7:F0} {Rel(t.End),6:F0} {t.Seconds,6:F0}{Overlay(t.Start, t.End)}  n{t.Node} {t.Name} ({t.Target}) {file}{(t.CommandLine is null ? "" : " :: " + Trim(t.CommandLine, 140))}");
}

// 3. Task concurrency per bucket.
if (opt.From is double from && opt.To is double to)
{
    Console.WriteLine();
    Console.WriteLine($"== Task concurrency {from:F0}-{to:F0} s, {opt.Bucket:F0} s buckets (leaf task-seconds / bucket)");
    Console.WriteLine($"  start  tasks{Header()}  busiest tasks");
    for (double s = from; s < to; s += opt.Bucket)
    {
        double len = Math.Min(opt.Bucket, to - s);
        DateTime a = buildStart.AddSeconds(s), b = buildStart.AddSeconds(s + len);
        var byName = tasks
            .Select(t => (t.Name, Overlap: Math.Max(0, (Min(t.End, b) - Max(t.Start, a)).TotalSeconds)))
            .Where(x => x.Overlap > 0)
            .GroupBy(x => x.Name)
            .Select(g => (Name: g.Key, Conc: g.Sum(x => x.Overlap) / len))
            .OrderByDescending(g => g.Conc)
            .ToList();
        Console.WriteLine($"{s,7:F0} {byName.Sum(g => g.Conc),6:F2}{Overlay(a, b)}  {string.Join(", ", byName.Take(4).Select(g => $"{g.Name} {g.Conc:F2}"))}");
    }
}

// 4. Totals per task name.
if (opt.TaskTotals.Length > 0)
{
    Console.WriteLine();
    Console.WriteLine("== Task totals (total = sum of all runs; wall = time in which at least one of them ran)");
    Console.WriteLine("   runs  total   wall  task");
    foreach (string name in opt.TaskTotals)
    {
        // Task names can contain the namespace.
        List<TaskRun> runs = tasks.Where(t => t.Name.Split('.')[^1].Equals(name, StringComparison.OrdinalIgnoreCase)).OrderBy(t => t.Start).ToList();
        double wall = 0;
        DateTime covered = DateTime.MinValue;
        foreach (TaskRun t in runs)
        {
            wall += Math.Max(0, (t.End - Max(t.Start, covered)).TotalSeconds);
            covered = Max(covered, t.End);
        }

        Console.WriteLine($"{runs.Count,7} {runs.Sum(t => t.Seconds),6:F0} {wall,6:F0}  {name}");
    }
}

// 5. Matching messages.
if (opt.Messages is not null)
{
    Console.WriteLine();
    Console.WriteLine($"== Messages matching {opt.Messages}");
    Console.WriteLine("   time  message");
    foreach ((DateTime time, string text) in messages.OrderBy(m => m.Time))
    {
        Console.WriteLine($"{Rel(time),7:F0}  {Trim(text, 200)}");
    }
}

return 0;

static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;
static string Trim(string s, int max)
{
    s = s.ReplaceLineEndings(" ");
    return s.Length <= max ? s : s[..(max - 3)] + "...";
}

static string Short(string path)
{
    string p = path.Replace('\\', '/');
    int i = p.LastIndexOf("/src/", StringComparison.OrdinalIgnoreCase);
    return i >= 0 ? p[(i + 5)..] : Path.GetFileName(p);
}

sealed class Proj(DateTime start, string file, string targets, int parent, int node)
{
    public DateTime Start = start;
    public DateTime End;
    public string File = file;
    public string Targets = targets;
    public int Parent = parent;
    public int Node = node;
}

sealed record TaskRun(int Ctx, string Name, string Target, int Node, DateTime Start, DateTime End, string? CommandLine)
{
    public double Seconds => (End - Start).TotalSeconds;
}

sealed class Monitor
{
    public DateTime Start;
    public int CpuCount;
    public string CpuModel = "?";
    // Each sample covers (Ts - IntervalSeconds, Ts]. Ts is UTC.
    public readonly List<(DateTime Ts, double Interval, double Busy, double Cores)> Samples = new();

    public static Monitor Load(string path, string? group)
    {
        var m = new Monitor();
        foreach (string line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement r = doc.RootElement;
            string? type = r.GetProperty("type").GetString();
            if (type == "start")
            {
                m.Start = r.GetProperty("ts").GetDateTimeOffset().UtcDateTime;
                m.CpuCount = r.TryGetProperty("cpu_count", out JsonElement c) ? c.GetInt32() : 0;
                m.CpuModel = r.TryGetProperty("cpu_model", out JsonElement cm) ? cm.GetString() ?? "?" : "?";
            }
            else if (type == "sample")
            {
                double busy = r.TryGetProperty("cpu_busy_pct", out JsonElement cpu) && cpu.ValueKind == JsonValueKind.Number
                    ? cpu.GetDouble() : double.NaN;
                double cores = double.NaN;
                if (group is not null && r.TryGetProperty("groups", out JsonElement groups) && groups.ValueKind == JsonValueKind.Object)
                {
                    if (!groups.TryGetProperty(group, out JsonElement g))
                    {
                        cores = 0;
                    }
                    else if (g.ValueKind == JsonValueKind.Object)
                    {
                        // Windows Job Object CPU includes processes that started and exited between samples.
                        cores = g.TryGetProperty("job_cpu_cores", out JsonElement job) && job.ValueKind == JsonValueKind.Number ? job.GetDouble()
                            : g.TryGetProperty("cpu_cores", out JsonElement cc) && cc.ValueKind == JsonValueKind.Number ? cc.GetDouble() : double.NaN;
                    }
                }

                m.Samples.Add((r.GetProperty("ts").GetDateTimeOffset().UtcDateTime, r.GetProperty("interval_s").GetDouble(), busy, cores));
            }
        }

        return m;
    }

    // Overlap-weighted averages of machine CPU busy % and the group's cores over [start, end).
    public (double Busy, double Cores) Average(DateTime start, DateTime end)
    {
        double busyWeight = 0, coresWeight = 0, busy = 0, cores = 0;
        foreach (var s in Samples)
        {
            DateTime sampleStart = s.Ts.AddSeconds(-s.Interval);
            double overlap = ((s.Ts < end ? s.Ts : end) - (sampleStart > start ? sampleStart : start)).TotalSeconds;
            if (overlap > 0)
            {
                if (!double.IsNaN(s.Busy))
                {
                    busyWeight += overlap;
                    busy += overlap * s.Busy;
                }

                if (!double.IsNaN(s.Cores))
                {
                    coresWeight += overlap;
                    cores += overlap * s.Cores;
                }
            }
        }

        return (busyWeight > 0 ? busy / busyWeight : double.NaN, coresWeight > 0 ? cores / coresWeight : double.NaN);
    }
}

sealed class Options
{
    public string Binlog = "";
    public string? Monitor;
    public string? Group;
    public string? Target;
    public double UtcOffsetHours;
    public int Depth = 1;
    public double MinProject = 5;
    public double MinTask = 30;
    public double? From;
    public double? To;
    public double Bucket = 10;
    public string[] TaskTotals = [];
    public Regex? Messages;

    public static Options? Parse(string[] args)
    {
        if (args.Length == 0 || !File.Exists(args[0]))
        {
            return null;
        }

        var o = new Options { Binlog = args[0] };
        for (int i = 1; i + 1 < args.Length; i += 2)
        {
            string v = args[i + 1];
            double D() => double.Parse(v, CultureInfo.InvariantCulture);
            switch (args[i])
            {
                case "--monitor": o.Monitor = v; break;
                case "--group": o.Group = v; break;
                case "--target": o.Target = v; break;
                case "--utc-offset": o.UtcOffsetHours = D(); break;
                case "--depth": o.Depth = int.Parse(v, CultureInfo.InvariantCulture); break;
                case "--min-project": o.MinProject = D(); break;
                case "--min-task": o.MinTask = D(); break;
                case "--from": o.From = D(); break;
                case "--to": o.To = D(); break;
                case "--bucket": o.Bucket = Math.Max(1, D()); break;
                case "--task-totals": o.TaskTotals = v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries); break;
                case "--messages": o.Messages = new Regex(v, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant); break;
                default: return null;
            }
        }

        return o;
    }
}
