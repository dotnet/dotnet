# Data sources

## Dashboard

https://aka.ms/dotnet/vmr-build-dashboard

**The dashboard is internal only.** It needs a Microsoft sign-in, and there is no public copy of its data. Agents usually can't sign in. Without access, use:
- [`job-baseline.cs`](#noise-band-for-pr-builds-and-release-branches) for the noise bands and comparisons of jobs and repos
- the job's [build logs](#files-in-jobname_buildlogs_attemptn) for the critical path, the resource use and the work inside a repo

With `?pipeline=public`, it covers **only completed scheduled `main` builds of definition 278** (`dotnet-unified-build`). Scheduled runs use the *full* scope (`buildScope: auto` → full on schedule), so the dashboard has jobs that PR (lite) runs don't, e.g. pass 2/3 and PGO legs. It does not include PR builds, manual runs or definition 303.

### Tabs and URL parameters

The short link drops URL parameters. Open it first, and then add them to the address that it leads to, e.g. `?pipeline=public&job=SB_CentOSStream10_Online_MsftSdk_x64&metric=buildMinutes&days=30`.

| Tab (`?tab=`) | Answers |
|---|---|
| `pipeline` ("Pipeline insights", the default) | Where to invest: the duration of whole builds, the longest jobs stacked by step category, the repos most often on the critical path, and the costliest tasks and underused windows of one build (`?pipelineBuild=<buildId>`) |
| `selected` ("Job insights", the default for links with `?job=`) | For one job: the duration trend against its noise band, the job's steps, the repo timeline with the critical path, underused windows (hatched red), resource cards (CPU, memory, disk, monitor facts, lowered priority) and compiler server checks |
| `resources` | Pressure across all jobs of a build: KPIs, bubble chart and heatmap. Pick the build with `?resourceBuild=<buildId>` |
| `variance` | Signals (runs outside the band), noise bands per job and metric, triage verdicts, and investigation cards |
| `compare` | `?compare=<buildId>&base=<buildId>`: per job and per repo segment, slower / within noise / faster, plus a "Copy markdown" button |

Other parameters:
- `?build=<buildId>` selects a build in Job insights.
- `?metric=durationMinutes|buildMinutes` chooses between job wall time and the `Build` step only.
- `?days=7|14|30|60|90|all` sets the range (default 7), anchored to the newest build.

### How the dashboard computes things

- **Noise band:** the last 14 passing runs of the same job (at least 5), p10–p90. A run is flagged only if it is outside the band **and** ≥1 min from the median (≥0.5 min for a repo segment). A regression that persists for two weeks becomes part of the band.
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

### Comparing builds

- **Two builds from the dashboard:** use its `compare` tab.
- **Any other build, e.g. a PR build:** use [`job-baseline.cs`](#noise-band-for-pr-builds-and-release-branches) with `--compare`. It compares jobs and repos. For critical paths and resources, analyze the build logs with `scripts/binlog-timeline.cs` and `resource-usage.jsonl`. If you have access to the dashboard's private repo, which the page links to, its README describes a command that does this for definition 278.

## Noise band for PR builds and release branches

[`scripts/job-baseline.cs`](../scripts/job-baseline.cs) computes the band from the builds in Azure DevOps and compares single builds with it:

```text
dotnet run job-baseline.cs -- --branch release/11.0.1xx --job "^Windows_x64$" --repos runtime,sdk --compare <buildId>
```

- By default it uses the PR builds that target the branch. `--branch-builds` uses builds of the branch itself, e.g. the scheduled ones.
- Set `--since` to a date after the last change that made the job faster or slower. Otherwise the band mixes both states.
- `--pipeline <org>/<project>/<id>` selects another pipeline, e.g. `dnceng-public/public/303`. For official builds, use `dnceng/internal/1330` and put an access token into the environment variable `AZURE_DEVOPS_TOKEN`.
- Signing and CodeQL make jobs much slower, so those jobs are listed separately, e.g. as `Windows_x64 (signed)`.

## AzDO REST API

Base: `https://dev.azure.com/dnceng-public/public/_apis/`. Public builds can be read anonymously. For higher rate limits, use a bearer token from `az account get-access-token --resource 499b84ac-1321-427f-aa17-267ca6975798 --query accessToken -o tsv`. Official builds are under `https://dev.azure.com/dnceng/internal/_apis/` and always need the token.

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
| `artifacts/log/Release/runtime/bootstrap.binlog` | Release branches only: runtime's bootstrap pass (not in runtime's `Build.binlog`) |
| `artifacts/log/Release/resource-usage.jsonl`, `resource-usage-summary.txt` | Resource monitor output for the build step. `-test` variants cover the test step |
| `artifacts/log/Release/<repo>/<repo>.log` | Console output of the repo's build, including [signing rounds](signed-builds.md#what-a-public-build-shows) |

Artifacts expire after about 4 weeks. Older builds only exist in the dashboard.

## Pipelines and legs

| Pipeline | Def | Trigger | Notes |
|---|---|---|---|
| `dotnet-unified-build` | 278 | PRs (`lite` scope); daily 05:00 UTC schedule on main, only if main changed (`full` scope) | `eng/pipelines/pr.yml`; `buildScope` parameter `auto\|lite\|full`. Scheduled runs feed the dashboard |
| `dotnet-unified-build-full` | 303 | `/azp run dotnet-unified-build-full` on a PR | Same YAML, `full` scope: pass 2/3, PGO, workloads, installers, more SB distros, Alpine/arm64, macOS PKG |
| `dotnet-unified-build` (official) | 1330 in `dnceng/internal` | Merges to `main` and to preview and RC branches; daily schedule on feature band branches, only if they changed | `eng/pipelines/official.yml`, `full` scope. Needs a Microsoft sign-in. Some of these builds [sign for real](signed-builds.md) |

A lite PR run has these jobs:
- `Windows_x64`, the main Windows vertical, which is often co-critical.
- `Ubuntu2404_Ubuntu_BuildTests_x64`.
- `SB_CentOSStream10_Online_MsftSdk_x64` and `SB_CentOSStream10_Offline_CurrentSourceBuiltSdk_x64`. SB runs in 2 stages.
- `Android_Shortstack_arm64`, `Browser_Shortstack_wasm`, `iOSSimulator_Shortstack_arm64`.
- A validation job.

Job names can change, so confirm them with the build's timeline (`type == "Job"`), or with the YAML preview API to see which jobs and steps a scope runs.

## Running the build locally

`.\build.cmd -bl -resourceMonitor` or `./build.sh -bl --resource-monitor`. This produces the same root and inner binlogs and `resource-usage.jsonl` under `artifacts/log/<Configuration>/`. A local machine's core count, antivirus and other load differ from CI agents, so treat local numbers as relative only.
