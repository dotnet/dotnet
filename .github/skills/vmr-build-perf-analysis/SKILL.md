---
name: vmr-build-perf-analysis
description: Analyze and improve build time of the dotnet/dotnet VMR. USE FOR finding why a VMR CI job (Windows_x64, SB_*, Linux, macOS, Shortstack) got slower or where its time goes, repo critical paths and RepoBuild timelines, reading the resource monitor's resource-usage.jsonl (CPU/memory/disk contention, per-repo groups, compiler server, priority), using the VMR build-time dashboard, task-concurrency analysis of per-repo binlogs, finding new build-time savings, measuring or reviewing a build-perf PR against the noise band (also PR builds and release branches), backporting build-perf changes, and signing time (SignTool rounds) in official builds. DO NOT USE FOR build or test failures (use ci-analysis), source-build prebuilts (use source-build-investigation), codeflow health (use flow-analysis), or generic single-repo MSBuild performance outside the VMR (use build-perf-diagnostics).
---

# VMR Build Performance Analysis

Workflow and gotchas for finding and proving build-time wins in the VMR. The VMR build is an MSBuild orchestration (`build.proj` → `repo-projects/dotnet.proj` → one `RepoBuild` per repo, ordered by `RepositoryReference`), so a job's wall clock = repo critical path + pipeline steps around the build. Most of the cost comes from a few repos (runtime, aspnetcore, sdk) and from CPU contention between repos that build concurrently.

## Where the data lives

| Question | Source | Details |
|---|---|---|
| Trend, noise band, critical path, contention per job across scheduled builds | [Dashboard](https://aka.ms/dotnet/vmr-build-dashboard) (internal only, needs a Microsoft sign-in) | [data-sources.md](references/data-sources.md#dashboard) |
| When each repo built in one job | Root `artifacts/log/Release/Build.binlog` (`RepoBuild` targets) | [binlog-analysis.md](references/binlog-analysis.md#root-binlog) |
| CPU, memory, disk, per-repo cores, compiler server, priority over time | `artifacts/log/Release/resource-usage.jsonl` (+ `resource-usage-summary.txt`) | [resource-monitor.md](references/resource-monitor.md) |
| What a repo did inside its window | `artifacts/log/Release/<repo>/Build.binlog` (runtime also `bootstrap.binlog`) | [binlog-analysis.md](references/binlog-analysis.md#inner-binlogs) |
| Pipeline step and queue times | AzDO timeline API | [data-sources.md](references/data-sources.md#azdo-rest-api) |
| Noise band of PR builds and release branches | [`scripts/job-baseline.cs`](scripts/job-baseline.cs) | [data-sources.md](references/data-sources.md#noise-band-for-pr-builds-and-release-branches) |
| Which files a repo signs, and in which rounds | `artifacts/log/Release/<repo>/<repo>.log` and the repo's `Build.binlog` | [signed-builds.md](references/signed-builds.md) |

All CI files come from the job's `<jobName>_BuildLogs_Attempt<N>` artifact in `dnceng-public/public`. Definition **278** (`dotnet-unified-build`) runs PRs in the *lite* scope and the daily scheduled `main` build in the *full* scope. The dashboard only ingests the scheduled builds. Definition **303** (`dotnet-unified-build-full`) is the on-demand full-scope run for PRs.

## Workflow

1. **Frame the question on the dashboard.** Open it, then add `?pipeline=public&job=<jobName>&tab=selected` to the address (Job insights). The short link itself drops parameters. Check the trend against the noise band, the critical path, underused windows, and the resource cards. For a regression, use `?pipeline=public&tab=compare&compare=<id>&base=<id>`. Without access to the dashboard, start with `scripts/job-baseline.cs`. To look for new savings, start with the [patterns in the playbook](references/playbook.md#finding-opportunities).
2. **Decide what is critical.** Only time on the job's critical chain shortens a PR. Find the repo critical path (dashboard, or `RepoBuild` targets in the root binlog) and the pipeline steps around `Build`. Which leg is critical changes as fixes land and differs between [release branches](references/playbook.md#release-branches), so recheck it.
3. **Classify every slow critical-path window** with the resource monitor:
   - **CPU-bound:** machine CPU ≥90% busy. Look at the other groups: is it the repo itself, low-priority repos, `_compiler-server`, or `_other`?
   - **Latency- or dependency-bound:** low machine CPU while one repo builds.
   - **I/O- or memory-bound:** disk busy or queue, PSI, `mem_available_bytes`.
4. **Explain the window with the repo's inner binlog.** Use per-window task concurrency, long tasks and their targets. Run [`scripts/binlog-timeline.cs`](scripts/binlog-timeline.cs) with `--monitor` to overlay CPU. Read the actual MSBuild batching and dependency semantics before proposing parallelism.
5. **Propose the simplest change with a quantified estimate (E).** Decide whether it belongs upstream (`src/<repo>` changes go to that repo's owners) or is VMR-only (`repo-projects/`, `eng/`, pipelines).
6. **Measure (M)** following the [playbook](references/playbook.md): same job, same `cpu_model`, in-job step times, against the scheduled noise band. Report n and the label: E for estimated, M for measured.

## Top pitfalls (read [pitfalls.md](references/pitfalls.md) before concluding anything)

- **Internal data.** This repo is public. Never copy timings, logs, IDs or other details of internal builds into this skill, PRs, issues or comments. See [signed-builds.md](references/signed-builds.md#keep-internal-data-internal).
- **Timestamps.** Binlog timestamps are the agent's local wall clock, and their `DateTimeKind` is unreliable. Never call `ToUniversalTime()`. PowerShell `ConvertFrom-Json` turns `...Z` strings into local time. macOS CI agents are on Pacific time.
- **Sampling.** Monitor samples are 15 s averages. Memory peaks (2 s) are lower bounds. A missing field means "not measured", not zero. `_build-unattributed` and `_unattributed` are dashboard constructs, not monitor groups.
- **Compiler server.** `_compiler-server` CPU is shared by every repo and must not be charged to one. Concurrent servers can reflect different path text or bootstrap/toolset revisions; inspect their commands and active build stages before treating them as anomalous.
- **MSBuild order.** Batches run sequentially in first-appearance order, and `BuildInParallel=true` only parallelizes within one `MSBuild` task call. Runtime subsets default to `BuildInParallel=false`.
- **Noise.** Agent CPU models differ by 1.35–1.6× on unrelated steps, and queue time is pool saturation, not build cost. Compare like with like. A result inside the p10–p90 band is "no measurable change"; claim a win only when it falls outside the band.
- **Hidden ordering.** Before parallelizing serial steps, check suspected duplicate project instances against their inputs and output paths; different global properties can be intentional for multi-targeting or distinct configurations. Also look for shared generated files and task assemblies needed at first invocation. Express real dependencies as `ProjectReference`s.
- **Complexity.** Reviewers reject complexity for small gains, so don't re-propose ideas listed as ruled out in the [playbook](references/playbook.md#ruled-out-or-rejected).

## References

- [data-sources.md](references/data-sources.md): the dashboard (tabs, URL parameters) and what to use without it, noise bands, comparing builds, AzDO API patterns, artifact paths, and lite vs full pipelines.
- [resource-monitor.md](references/resource-monitor.md): how to enable the monitor locally and in CI, the JSONL `start`/`sample`/`summary` schema, groups, Windows Job Objects, priority, peaks, and how to read contention.
- [binlog-analysis.md](references/binlog-analysis.md): critical path from the root binlog, inner binlogs, task concurrency, MSBuild scheduling semantics, and replay tooling.
- [pitfalls.md](references/pitfalls.md): every gotcha hit so far, grouped by area.
- [playbook.md](references/playbook.md): finding opportunities, measuring a PR, which legs exercise what, release branches and backports, the bar for complexity, and ideas already ruled out.
- [signed-builds.md](references/signed-builds.md): how signing works in the VMR, what public builds show about it, how to check a change, and what must stay internal.
