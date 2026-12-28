// Prints the noise band (p10, median, p90) of the jobs in recent builds of a branch, and compares builds with it.
// Works without access to the dashboard, and also for PR builds and release branches.
//
// Usage (run from a directory outside the VMR, whose global.json pins an SDK you may not have):
//   dotnet run job-baseline.cs -- --branch <name> [options]
//
// Examples:
//   # The band of the PR builds for a release branch, and where one PR build falls in it
//   dotnet run job-baseline.cs -- --branch release/11.0.1xx --job "^Windows_x64$" --repos runtime,sdk --compare <buildId>
//   # The band of the scheduled main builds
//   dotnet run job-baseline.cs -- --branch main --branch-builds
//   # The band of the official builds of a release branch
//   dotnet run job-baseline.cs -- --branch release/11.0.1xx --branch-builds --pipeline dnceng/internal/1330
//
// Options:
//   --branch <name>                   Target branch of the PRs, or the built branch with --branch-builds.
//   --branch-builds                   Use builds of the branch itself instead of PR builds.
//   --job <regex>                     Jobs to list. Default: all jobs with a Build step.
//   --repos <name,name>               Also list how long these repos took.
//   --since <yyyy-MM-dd>              Ignore older builds, for example those from before the last speedup. Default: 14 days ago.
//   --compare <id,id>                 Compare these builds with the band. They are never part of it.
//   --pipeline <org>/<project>/<id>   Default: dnceng-public/public/278. For pipelines that need a sign-in, put an access
//                                     token into the AZURE_DEVOPS_TOKEN environment variable.
//
// Only successful jobs count, also those from failed builds. Queue time isn't included.
// Signing and CodeQL make jobs of the same name much slower, so those jobs are listed separately.

#:property PublishAot=false

using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

const int MinBuildsForBand = 5;
const int MaxBuilds = 1000;

string branch = "", pipeline = "dnceng-public/public/278";
bool branchBuilds = false;
Regex? jobFilter = null;
string[] repos = [], compare = [];
DateTime since = DateTime.UtcNow.Date.AddDays(-14);

for (int i = 0; i < args.Length; i++)
{
    string Next() => ++i < args.Length ? args[i] : throw new ArgumentException($"Missing value for {args[i - 1]}");
    string[] List() => Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    switch (args[i])
    {
        case "--branch": branch = Next(); break;
        case "--branch-builds": branchBuilds = true; break;
        case "--job": jobFilter = new Regex(Next(), RegexOptions.IgnoreCase); break;
        case "--repos": repos = List(); break;
        case "--since": since = DateTime.ParseExact(Next(), "yyyy-MM-dd", CultureInfo.InvariantCulture); break;
        case "--compare": compare = List(); break;
        case "--pipeline": pipeline = Next(); break;
        default:
            Console.Error.WriteLine($"Unknown option {args[i]}");
            return 1;
    }
}

string[] pipelineParts = pipeline.Split('/');
if (branch == "" || pipelineParts.Length != 3)
{
    Console.Error.WriteLine("Usage: dotnet run job-baseline.cs -- --branch <name> [--branch-builds] [--job <regex>] [--repos <name,name>] [--since <yyyy-MM-dd>] [--compare <id,id>] [--pipeline <org>/<project>/<id>]");
    return 1;
}

string api = $"https://dev.azure.com/{pipelineParts[0]}/{pipelineParts[1]}/_apis/build/builds";
using var http = new HttpClient();
if (Environment.GetEnvironmentVariable("AZURE_DEVOPS_TOKEN") is { Length: > 0 } token)
{
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
}

string filter = branchBuilds ? $"branchName=refs/heads/{branch}" : "reasonFilter=pullRequest";
using JsonDocument list = await Get(
    $"{api}?definitions={pipelineParts[2]}&{filter}&statusFilter=completed&minTime={since:yyyy-MM-dd}T00:00:00Z&queryOrder=finishTimeDescending&$top={MaxBuilds}&api-version=7.1",
    text => JsonDocument.Parse(text));
JsonElement[] listed = list.RootElement.GetProperty("value").EnumerateArray().ToArray();
if (listed.Length == MaxBuilds)
{
    Console.WriteLine($"WARNING: there are more than {MaxBuilds} builds, so the oldest ones are missing. Use a later --since.");
}

string[] buildIds = listed
    .Where(b => branchBuilds || TargetBranch(b) == branch)
    .Select(b => b.GetProperty("id").ToString())
    .Except(compare)
    .ToArray();

var results = new ConcurrentDictionary<string, List<JobTimes>>();
await Parallel.ForEachAsync(buildIds.Concat(compare), new ParallelOptions { MaxDegreeOfParallelism = 6 },
    async (id, _) => results[id] = await ReadJobs(id));

Console.WriteLine($"{branch}: {buildIds.Length} {(branchBuilds ? "builds" : "PR builds")} since {since:yyyy-MM-dd}, times in minutes");
Console.WriteLine($"{"job",-52} {"unit",-12} {"n",4} {"p10",6} {"median",6} {"p90",6}{string.Concat(compare.Select(id => $"  {id,13}"))}");
bool tooFew = false;
foreach (string job in results.Values.SelectMany(jobs => jobs).Select(j => j.Name).Distinct().Order())
{
    foreach (string unit in (string[])["job", "Build step", .. repos])
    {
        double[] band = buildIds.Select(id => Time(id, job, unit)).OfType<double>().Order().ToArray();
        double?[] compared = compare.Select(id => Time(id, job, unit)).ToArray();
        if (band.Length == 0 && compared.All(value => value is null))
        {
            continue;
        }

        tooFew |= band.Length < MinBuildsForBand;
        string columns = string.Concat(compared.Select(value => $"  {Compare(value, band),13}"));
        Console.WriteLine(FormattableString.Invariant($"{job,-52} {unit,-12} {band.Length,4} {Percentile(band, 0.1),6:F1} {Percentile(band, 0.5),6:F1} {Percentile(band, 0.9),6:F1}{columns}"));
    }
}

if (compare.Length > 0)
{
    Console.WriteLine("Compared builds: time (difference to the median). * = outside the band.");
}

if (tooFew)
{
    Console.WriteLine($"NOTE: fewer than {MinBuildsForBand} builds aren't enough for a band.");
}

return 0;

double? Time(string id, string job, string unit)
    => results[id].FirstOrDefault(j => j.Name == job)?.Minutes.TryGetValue(unit, out double minutes) == true ? minutes : null;

static double Percentile(double[] sorted, double p)
    => sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];

static string Compare(double? value, double[] band)
{
    if (value is not double minutes)
    {
        return "-";
    }

    string outside = band.Length >= MinBuildsForBand && (minutes < Percentile(band, 0.1) || minutes > Percentile(band, 0.9)) ? "*" : "";
    return band.Length == 0
        ? FormattableString.Invariant($"{minutes:F1}")
        : FormattableString.Invariant($"{minutes:F1} ({minutes - Percentile(band, 0.5):+0.0;-0.0;0.0}){outside}");
}

static string TargetBranch(JsonElement build)
{
    if (!build.TryGetProperty("parameters", out JsonElement parameters) || parameters.GetString() is not { Length: > 0 } json)
    {
        return "";
    }

    using JsonDocument values = JsonDocument.Parse(json);
    string target = values.RootElement.TryGetProperty("system.pullRequest.targetBranch", out JsonElement value) ? value.GetString() ?? "" : "";
    return target.StartsWith("refs/heads/", StringComparison.Ordinal) ? target["refs/heads/".Length..] : target;
}

async Task<List<JobTimes>> ReadJobs(string id)
{
    // Builds that never started have no timeline.
    using JsonDocument? timeline = await Get($"{api}/{id}/timeline?api-version=7.1", text => text == "" ? null : JsonDocument.Parse(text));
    if (timeline is null)
    {
        return [];
    }

    JsonElement[] records = timeline.RootElement.GetProperty("records").EnumerateArray().ToArray();
    bool codeql = records.Any(r => Text(r, "name") == "Tag build with CodeQL" && Text(r, "result") == "succeeded");
    var jobs = new List<JobTimes>();
    foreach (JsonElement job in records.Where(r => Text(r, "type") == "Job" && Text(r, "result") == "succeeded"))
    {
        string name = Text(job, "name");
        JsonElement[] steps = records.Where(r => Text(r, "type") == "Task" && Text(r, "parentId") == Text(job, "id") && Text(r, "result") == "succeeded").ToArray();
        JsonElement step = steps.FirstOrDefault(r => Regex.IsMatch(Text(r, "name"), @"^Build( \(|$)"));
        if (step.ValueKind == JsonValueKind.Undefined || jobFilter?.IsMatch(name) == false)
        {
            continue;
        }

        name += steps.Any(r => Text(r, "name").StartsWith("Install MicroBuild plugin", StringComparison.Ordinal)) ? " (signed)" : "";
        name += codeql ? " (CodeQL)" : "";

        var minutes = new Dictionary<string, double> { ["job"] = Minutes(job), ["Build step"] = Minutes(step) };
        if (repos.Length > 0)
        {
            AddRepoTimes(await Get($"{api}/{id}/logs/{step.GetProperty("log").GetProperty("id")}?api-version=7.1", text => text), minutes);
        }

        jobs.Add(new JobTimes(name, minutes));
    }

    return jobs;
}

// The orchestration logs "[05:08:07.51] Building <repo>" and "[05:08:34.25] Building <repo>...done". Repos can build in several passes.
static void AddRepoTimes(string log, Dictionary<string, double> minutes)
{
    var started = new Dictionary<string, TimeSpan>();
    foreach (Match line in Regex.Matches(log, @"\[(\d\d:\d\d:\d\d\.\d+)\] Building ([\w-]+)(\.\.\.done)?"))
    {
        TimeSpan time = TimeSpan.Parse(line.Groups[1].Value, CultureInfo.InvariantCulture);
        string repo = line.Groups[2].Value;
        if (!line.Groups[3].Success)
        {
            started[repo] = time;
        }
        else if (started.Remove(repo, out TimeSpan start))
        {
            double duration = (time - start).TotalMinutes;
            minutes[repo] = minutes.GetValueOrDefault(repo) + (duration < 0 ? duration + 24 * 60 : duration);
        }
    }
}

static string Text(JsonElement record, string property)
    => record.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

static double Minutes(JsonElement record)
    => (record.GetProperty("finishTime").GetDateTimeOffset() - record.GetProperty("startTime").GetDateTimeOffset()).TotalMinutes;

// Azure DevOps sometimes times out or returns incomplete JSON, so parsing is part of the retry.
async Task<T> Get<T>(string url, Func<string, T> parse)
{
    for (int attempt = 1; ; attempt++)
    {
        try
        {
            using HttpResponseMessage response = await http.GetAsync(url);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentType?.MediaType == "text/html")
            {
                Console.Error.WriteLine("Azure DevOps asks for a sign-in. Set AZURE_DEVOPS_TOKEN.");
                Environment.Exit(1);
            }

            return parse(await response.Content.ReadAsStringAsync());
        }
        catch (Exception e) when (attempt < 4 && e is HttpRequestException or TaskCanceledException or JsonException)
        {
            await Task.Delay(TimeSpan.FromSeconds(attempt * 2));
        }
    }
}

sealed record JobTimes(string Name, Dictionary<string, double> Minutes);
