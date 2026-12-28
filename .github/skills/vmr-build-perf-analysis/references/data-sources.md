# Data sources

## Dashboard

Live: https://viktorhofer.github.io/vmr-telemetry/ (source repo `viktorhofer/vmr-telemetry`). It covers **only completed scheduled `main` builds of definition 278** (`dotnet-unified-build`). Scheduled runs use the *full* scope (`buildScope: auto` → full on schedule), so the dashboard has jobs that PR (lite) runs don't, e.g. pass 2/3 and PGO legs. It does not include PR builds, manual runs or definition 303; see [below](#noise-band-for-pr-builds-and-release-branches) for a noise band of those. The data is refreshed by running the collector; check `Generated ...` in the page header for staleness.

### Tabs and URL parameters

| Tab (`?tab=`) | Answers |
|---|---|
| `selected` (default, "Job insights") | For one job (`?job=`, default `Windows_x64`): the duration trend against its noise band, the repo timeline lanes, the critical path, underused windows (hatched red), resource cards (CPU, memory, disk, monitor facts, lowered priority) and compiler server checks |
| `resources` | Pressure across all jobs of a build: KPIs, bubble chart and heatmap. Pick the build with `?resourceBuild=<buildId>` |
| `optimization` | Where to invest: the longest jobs stacked by step category, the repos most often on the critical path, a per-job critical-path chart, and tasks summed over the underused windows |
| `variance` | Signals (runs outside the band), noise bands per job and metric, triage verdicts, and investigation cards |
| `compare` | `?compare=<buildId>&base=<buildId>`: per job and per repo segment, slower / within noise / faster, plus a "Copy markdown" button |

Other parameters:
- `?build=<buildId>` selects a build in Job insights.
- `?metric=durationMinutes|buildMinutes` chooses between job wall time and the `Build` step only.
- `?days=7|14|30|60|90|all` sets the range (default 14), anchored to the newest build.

Example: `https://viktorhofer.github.io/vmr-telemetry/?job=SB_CentOSStream10_Online_MsftSdk_x64&metric=buildMinutes&days=30`.

### Fetching `data.js` directly (preferred for agents)

`https://viktorhofer.github.io/vmr-telemetry/data.js` is about 40 MB and contains `globalThis.vmrBuildTimeData = {...};`. Don't paste it into context. Load it with Node and print only what you need:

```powershell
curl.exe -sSL -o data.js https://viktorhofer.github.io/vmr-telemetry/data.js
@'
require('./data.js'); const d = globalThis.vmrBuildTimeData;
const b = d.builds.reduce((a, x) => x.buildId > a.buildId ? x : a);  // builds[] is NOT sorted newest-first
const j = b.jobs.find(j => j.jobName === 'Windows_x64');
console.log(b.buildId, j.durationMinutes, j.repoTimeline?.criticalPath.join(' > '));
console.log(JSON.stringify(j.resourceUsage?.repos.find(r => r.repository === 'runtime')));
'@ | node -
```

Without Node, take the text from the first `{` to the last `}` and parse it as JSON.

### `data.js` schema (main fields)

- Top level:
  - `generatedAt`
  - `pipeline{organization, project, definitionId, definitionName, branch, reason}`
  - `builds[]`
  - `signals[]`
  - `investigations[]`
- `builds[]`: `buildId`, `buildNumber`, `result`, `sourceVersion`, `queueTime`, `startTime`, `finishTime`, `passedJobs`, `totalJobs`, `jobPassRate`, `jobs[]`.
- `jobs[]`:
  - `jobName`, `agentName`, `result`, `startTime`, `finishTime`
  - `durationMinutes` (job), `buildMinutes` (the `Build` step)
  - `tasks[]{name, result, startTime, finishTime, durationMinutes}`: pipeline steps
  - `repoTimeline{wallMinutes, repos[]{repository, startMinute, durationMinutes}, criticalPath[]}`: from `RepoBuild` targets in the root binlog
  - `resourceUsage`: summary of `resource-usage.jsonl`. It is `null` when the jsonl was missing (old builds, expired artifacts, a job that failed before upload). Missing ≠ zero. Fields:
    - Machine: `schemaVersion`, `monitorVersion`, `os`, `arch`, `processArch`, `cpuCount`, `cpuModel`, `filesystem`, `samples`, `intervalSeconds`, `peakIntervalSeconds`, `priorityScale`, `complete`
    - CPU: `cpuBusyAvgPct`, `cpuSaturatedPct`, `cpuOversubscribedPct`, `runnablePeak`
    - Memory: `memUsedPeakGB`, `memAvailableMinGB`, `commitPeakGB`, `majorFaults` + `majorFaultsKind`
    - Disk and network: `disk*`, `net*`
    - CPU attribution: `unattributedCpuMinutes`, `compilerServerCpuMinutes`, `otherProcessesCpuMinutes`, `samplerCpuMinutes`, `loweredPriorityPct`, `buildCpuMinutes`, `buildUnattributedCpuMinutes`
    - Some fields only exist on some OSes (e.g. Linux `cpuIowaitAvgPct`, `psi*PeakPct`, `cgroup*`).
    - `groups[]{name, cpuMinutes, jobCpuMinutes, peakMemoryGB, loweredPriorityPct, activeMinutes, processStarts, readGB, writeGB}`
    - `repos[]`: one entry per repo window. Fields:
      - `cpuMinutes`, `jobCpuMinutes`
      - `compilerServerCpuMinutes` (proportional share)
      - `soloPct`: % of the window where the repo was the only one building
      - `machineBusyPct`, `otherCores`
      - `contenders{group: avg cores}`
      - `peakMemoryGB`, `loweredPriorityPct`, I/O
    - `compilerServers[]{toolset, cpuMinutes, peakMemoryGB, firstMinute, lastMinute, repos{}}`
    - `externalProcesses[]{name, cpuMinutes, peakCores}`: what `_other` was, e.g. `MsMpEng` (Defender) on Windows
  - `criticalPathInsights{schemaVersion, cpuThresholdPct, underusedMinutes, underusedWindows[], expensiveTasks[], innerBinlogs}`
    - `underusedWindows[]{repository, startMinute, durationMinutes, cpuBusyAvgPct, cpuBusyPeakPct, activities[]{task, target, project, minutes}}`
    - `expensiveTasks[]{repository, task, target, project, command, minutes, instances, startMinute, endMinute, cpuBusyAvgPct, ...}`
    - Activities and expensive tasks need inner binlogs, which are collected only for the newest ~3 builds (~250 MB per job). Older builds have windows without activities.
- `signals[]`: `{buildId, jobName, selectedMinutes, baselineMinutes, impactMinutes, thresholdMinutes, robustSigmaMinutes, baselineRunCount, persistence (transient/persisting), followUpImpactMinutes[], repoComparison{pattern}, analysisRecommendation}`.
- `investigations[]`: `{buildId, jobName, baselineBuildId, summary, causeSummary, taskAttribution, criticalPath[]{repository, selectedMinutes, baselineMinutes, impactMinutes}, ...}`.

### How the dashboard computes things

- **Noise band:** the last 14 passing scheduled runs of the same job (at least 5), p10–p90. A run is flagged only if it is outside the band **and** ≥1 min from the median (≥0.5 min for a repo segment). A regression that persists for two weeks becomes part of the band.
- **Critical path:** start at the last repo to finish, then repeatedly follow the `RepositoryReference` that finished last.
- **Underused window:**
  - The window lasts ≥1 min.
  - Exactly one repo is building, and it is on the critical path.
  - Machine CPU is ≤30% (one busier sample is bridged).
  - At most 8 windows per job.
- **Triage verdicts:**
  - `repo-work`, `contention`, `waiting`, `mixed`, `no-resource-data`, `insufficient-resource-baseline`
  - Recommendations: `pipeline-tasks`, `transient-skip`, `await-next-run`, `machine-wide`, `resource-contention`, `inner-binlog`, `root-binlog-review`
  - Only an inner-binlog comparison establishes repo-internal causality. The other verdicts are correlations.
- **Compiler server split:** `_compiler-server` CPU is split across the repos active at that time, in proportion to their CPU. It is exact only while a repo builds alone (`soloPct`).

### Collector and compare tooling (vmr-telemetry repo)

- `./collect.ps1` refreshes `data.js` incrementally. Switches:
  - `-RefreshAll`
  - `-SkipRepoTimelines`, `-BackfillRepoTimelines`
  - `-SkipInnerBinlogs`, `-BackfillInnerBinlogs`
  - Jobs whose extracted `schemaVersion` is below the current one are re-extracted.
- **Compare any def-278 build** (PR, manual or failed) against a baseline. Defaults to the newest suitable scheduled build:
  - `./collect.ps1 -BuildId <id> [-BaselineBuildId <id>]` writes `comparisons/comparison-<id>-vs-<base>.md` and `.json`, sized to paste into a PR comment.
  - Or offline: `node comparison.js --data data.js --selected <id|build.json> --baseline <id|build.json> [--markdown out.md] [--json out.json]`. Build IDs must be in `data.js`; otherwise pass a `comparisons/build-<id>.json` written by comparison mode.
- **Definition 303 runs aren't supported**: `collect.ps1 -BuildId` throws for any build that isn't definition 278, and `data.js` never contains them. Download the job's `BuildLogs` artifact (see below) and use `scripts/binlog-timeline.cs` plus `resource-usage.jsonl` directly.
- The extractor `tools/RepoTimeline.cs` is a file-based app using `MSBuild.StructuredLogger`. It reads `RepoBuild` targets from the root binlog and aligns them to monitor samples (see [pitfalls](pitfalls.md#clocks-and-timestamps)).

## Noise band for PR builds and release branches

[`scripts/job-baseline.cs`](../scripts/job-baseline.cs) computes the band from the builds in Azure DevOps and compares single builds with it:

```text
dotnet run job-baseline.cs -- --branch release/11.0.1xx --job "^Windows_x64$" --repos runtime,sdk --compare <buildId>
```

- By default it uses the PR builds that target the branch. `--branch-builds` uses builds of the branch itself, e.g. the scheduled ones.
- Set `--since` to a date after the last change that made the job faster or slower. Otherwise the band mixes both states.
- `--pipeline <org>/<project>/<id>` selects another pipeline, e.g. `dnceng-public/public/303`.

## AzDO REST API

Base: `https://dev.azure.com/dnceng-public/public/_apis/`. Public builds can be read anonymously. For higher rate limits, use a bearer token from `az account get-access-token --resource 499b84ac-1321-427f-aa17-267ca6975798 --query accessToken -o tsv`.

| Need | URL (append `api-version=7.1`) |
|---|---|
| Scheduled main builds | `build/builds?definitions=278&branchName=refs/heads/main&reasonFilter=schedule&statusFilter=completed&queryOrder=finishTimeDescending&$top=20` |
| PR builds | `build/builds?definitions=278&branchName=refs/pull/<n>/merge&queryOrder=queueTimeDescending` |
| Build | `build/builds/<id>` (check `definition.id`, `reason`, `sourceVersion`) |
| Steps, jobs, attempts | `build/builds/<id>/timeline`: records with `type` `Job`/`Task`, `startTime`, `finishTime`, `attempt`, `workerName` |
| Artifact | `build/builds/<id>/artifacts?artifactName=<jobName>_BuildLogs_Attempt<N>` → `resource.downloadUrl` |
| One file from an artifact | In `downloadUrl`, replace `format=zip` with `format=file&subPath=<escaped path>`, e.g. `%2Fartifacts%2Flog%2FRelease%2Fresource-usage.jsonl` |
| YAML expansion (which jobs and steps a scope runs) | `POST pipelines/<278\|303>/preview?api-version=7.1-preview.1` with `{"previewRun":true,"resources":{"repositories":{"self":{"refName":"refs/heads/main"}}},"templateParameters":{"buildScope":"full"}}` |

With `statusFilter=completed`, the API only accepts `queryOrder=finishTimeDescending` or `finishTimeAscending`.

Use `curl.exe -sSL -o <file> "<url>"`. `Invoke-WebRequest` has silently truncated large downloads. A whole BuildLogs zip is 400–550 MB, so download single files instead.

### Files in `<jobName>_BuildLogs_Attempt<N>`

| Path | Content |
|---|---|
| `artifacts/log/Release/Build.binlog` | Root orchestration binlog: `RepoBuild` per repo, ~3 MB |
| `artifacts/log/Release/<repo>/Build.binlog` | Inner repo build. All repos use the same file name, so rename on download. runtime ~120 MB, aspnetcore ~80 MB, sdk ~30 MB |
| `artifacts/log/Release/runtime/bootstrap.binlog` | runtime's bootstrap pass (not in runtime's `Build.binlog`) |
| `artifacts/log/Release/resource-usage.jsonl`, `resource-usage-summary.txt` | Resource monitor output for the build step. `-test` variants cover the test step |
| `artifacts/log/Release/<repo>/<repo>.log` | Console output of the repo's build, including [signing rounds](signed-builds.md#what-a-public-build-shows) |

Artifacts expire after about 4 weeks. Older builds only exist in `data.js`.

## Pipelines and legs

| Pipeline | Def | Trigger | Notes |
|---|---|---|---|
| `dotnet-unified-build` | 278 | PRs (`lite` scope); daily 05:00 UTC schedule on main, only if main changed (`full` scope) | `eng/pipelines/pr.yml`; `buildScope` parameter `auto\|lite\|full`. Scheduled runs feed the dashboard |
| `dotnet-unified-build-full` | 303 | `/azp run dotnet-unified-build-full` on a PR | Same YAML, `full` scope: pass 2/3, PGO, workloads, installers, more SB distros, Alpine/arm64, macOS PKG |

A lite PR run has these jobs:
- `Windows_x64`, the main Windows vertical, which is often co-critical.
- `Ubuntu2404_Ubuntu_BuildTests_x64`.
- `SB_CentOSStream10_Online_MsftSdk_x64` and `SB_CentOSStream10_Offline_CurrentSourceBuiltSdk_x64`. SB runs in 2 stages.
- `Android_Shortstack_arm64`, `Browser_Shortstack_wasm`, `iOSSimulator_Shortstack_arm64`.
- A validation job.

Job names can change, so confirm them with the build's timeline (`type == "Job"`), or with the YAML preview API to see which jobs and steps a scope runs.

## Running the build locally

`.\build.cmd -bl -resourceMonitor` or `./build.sh -bl --resource-monitor`. This produces the same root and inner binlogs and `resource-usage.jsonl` under `artifacts/log/<Configuration>/`. A local machine's core count, antivirus and other load differ from CI agents, so treat local numbers as relative only.
