# Pitfalls

Mistakes that were actually made, or nearly made, while analyzing VMR build time. Check the relevant section before you publish a number.

## Clocks and timestamps

- **Binlog timestamps hold the agent's local wall clock.** That is UTC on Linux and Windows CI agents, **Pacific time on macOS CI agents**, and your own time zone for local builds. `DateTimeKind` is often `Local` or `Unspecified` regardless. Never call `.ToUniversalTime()` on them, because on your machine that shifts them by *your* offset. Use `DateTime.SpecifyKind(t, DateTimeKind.Utc)` and apply the agent's offset explicitly.
- **Aligning a binlog with the monitor:** the monitor's `ts` is real UTC. The root binlog's `BuildStarted` is within seconds of the monitor's `start` record. Compute the offset, then round it to the nearest 15 min; time-zone offsets are multiples of 15 min. The telemetry extractor does exactly this. If the residual is more than a minute, you picked the wrong files.
- **PowerShell converts dates.** `ConvertFrom-Json`, `Invoke-RestMethod` and `[datetime]` turn `...Z` strings into *local* `DateTime`, which caused a 1 h shift on a CET machine. Use `[DateTimeOffset]::Parse(...)`, or do the analysis in Python or Node.
- A sample's `ts` is the **end** of its interval, which is `(ts - interval_s, ts]`. `t_s` is relative to the monitor start, not the build start.
- AzDO timeline times are UTC. Job duration includes agent provisioning and checkout; the `Build` step doesn't.

## Monitor sampling and attribution

- A 15 s sample is an average. It hides short spikes and short serial gaps. Don't infer sub-15 s structure; use binlog task times for that.
- Memory peaks (`*_max_bytes`, every 2 s) are lower bounds. Older runs have no `peak_interval_s` and only saw every 15 s, so peak memory "increased" after the monitor upgrade without anything changing.
- **A missing field means not measured.** Fields differ per OS (PSI only on Linux, commit only on Windows, `mem_pressure_level` only on macOS). A `resourceUsage: null` job is missing data, not an idle job. Never average a missing value as 0.
- **Windows: use Job Object CPU** (`job_cpu_cores`, `job_cpu_s`, `jobCpuMinutes`). Sampled `cpu_cores` misses short-lived processes and was about half of the job CPU for runtime (76 vs 139 CPU-min).
- Linux/macOS priority buckets cover only ~40–65% of `cpu_s`, because reaped-children CPU has no priority. Compute "% lowered" over the bucket sum.
- The start record's `version` is still `2` after later monitor additions. Detect features by field presence (`peak_interval_s`, `priority_scale`).
- If the job was killed or timed out, there is no `summary` record. Recompute from the samples.
- `_build-unattributed` and `_unattributed` are dashboard or extractor constructs, not monitor groups. `_vmr` is the orchestrator and other unmappable build processes, not "the VMR's work".
- Repo attribution uses the command line, then (on Linux/macOS) the current directory, then the ancestor process. Reused MSBuild nodes move between repos. A node can be charged to the previous repo for up to one sample.
- Source-only (SB) builds don't lower priority, so 0% lowered there is expected.
- Memory was ruled out as a bottleneck across all jobs: at most ~70% used and no swap. Check it, but don't chase it without evidence.

## Compiler server

- `_compiler-server` CPU belongs to whichever repos were compiling. Don't add it to one repo, and don't subtract it from "contention" without saying so. The dashboard's proportional split is exact only when `soloPct` is high.
- **Concurrent servers aren't automatically duplicates or a regression.** The pipe name hashes the compiler directory text, so equivalent paths such as `Roslyn\binfx\..\bincore` and `Roslyn\bincore` can start separate servers. Different build stages may also require different bootstrap/toolset compiler revisions. Compare `compiler_servers[].command_line`, paths, and the stages/revisions active at the time before deciding whether the servers are unexpected.
- WPF intentionally uses its own toolset-package compiler. A second server during wpf/windowsdesktop is expected.
- The same `path` with non-overlapping lifetimes is an idle-timeout restart (~10 min), not a duplicate.
- Windows `VBCSCompiler` runs at normal priority even when the client is below normal, so low-priority repos' compilation isn't lowered. On Unix it inherits nice.
- `Csc` task duration includes waiting for the server, which may be busy with other repos.

## MSBuild scheduling semantics

- Target and task batches run **sequentially in first-appearance order**. Adding metadata can silently create serial batches. Item order defines build order.
- `BuildInParallel="true"` only parallelizes within one `MSBuild` task call and up to `-m` nodes. It doesn't make separate batches or separate targets concurrent.
- runtime `Subsets.props` defaults to `BuildInParallel=false`. Arcade's `BuildStep` batches are serial. Moving items between batches changes ordering assumptions that may not be visible as `ProjectReference`s, e.g. a later subset reads an earlier subset's layout on disk.
- Projects that share `obj`/`bin` (installers, MSIs) race when built in parallel.
- `DependsOnTargets` run before `BeforeTargets`. Up-to-date skipped targets still run output inference; condition-false targets don't (no outputs, no `DependsOnTargets`). A non-yielding `Exec` blocks its node.
- Summing inclusive project or target times double-counts waiting. Use leaf tasks, exclusive time, or interval unions.
- **Check suspected duplicate project instances before calling them waste.** Different global properties can be intentional, especially for multi-targeting or distinct configurations and architectures. Compare the effective inputs and output paths; investigate instances as accidental duplication when they repeat the same work, or as a race when they write shared `obj`/`bin` paths concurrently. A property that one caller sets, such as a runtime subset flag like `ClrCdacSubset`, can leak into a `ProjectReference` and create an unintended second instance. Group inner-binlog instances by path and compare their global properties, inputs, and outputs. Fix confirmed property leaks with `GlobalPropertiesToRemove`/`RemoveProperties`; in runtime, `NativeBuildPartitionPropertiesToRemove` serves this purpose.
- **Hidden ordering when parallelizing serial steps.** Serial item order often hides real dependencies:
  - A shared generated file, such as runtime's native `_version.h`, is written by whichever step runs first. Move its generation into its own project that consumers reference, so there is one instance and no race.
  - For a task assembly built in the same build, ensure the producer runs before the first task invocation. `UsingTask AssemblyFile=...` registers a task during evaluation but loads its assembly lazily. Check evaluation-time conditions and path expansion separately, and express the producer/consumer ordering as a project dependency.
  - Prefer `ProjectReference`s to manual ordering. MSBuild then builds a shared dependency (CoreLib, ILLink, a task project) exactly once, whenever the first consumer needs it.
- **Shared state when parallelizing a tool.** Look for static fields, single instances that keep data about the current file, and process-wide settings such as a redirected console. Then compare the complete output of the old and new version on real input, several times. An early parallel version of SignCheck reported a wrong result for a single file, which only that comparison showed (#12088).

## Toolchains (ILLink, crossgen2, ILCompiler, R2R)

- Runtime's low-CPU sfx/oob phases are dominated by ILLink **reference-closure** targets, not compilation. Each library trims inside its own build (`CompileDependsOn`), so its dependents wait for the trim.
  - dotnet/runtime#136495 made each trim also wait for the implementation closure of its references. That made `sfx.proj` +54–69 s (~30%) slower per leg without any extra builds (dotnet/runtime#138938).
  - The phase was already chain-bound before that change: the trim ran inside `CoreCompile`. Don't attribute the whole chain to one change.
- **Chain-bound vs CPU-bound:** a low-CPU window is not automatically "free CPU". Compute leaf-task concurrency per 10–20 s bucket (`scripts/binlog-timeline.cs --from/--to`). runtime sfx ran at ~1–2 concurrent tasks (mostly `ILLink`) on 8 cores while the machine was 66–84% busy with other repos. More `-m` nodes won't help there; only shortening the dependency chain or overlapping it with other work will.
- Bootstrap trimming feeds NativeAOT ILCompiler and crossgen2, so it's not a free skip.
- crossgen2 uses min(24, cores) threads by default. Parallelizing two crossgen or ILCompiler steps on an 8-core agent doesn't double throughput.
- **"Faster" can mean "did less work".** ReadyToRun compilation was once accidentally disabled under `CrossBuild=true`. Before you believe a speedup, compare the outputs: file sizes, R2R headers, package contents.

## Platform and hardware

- **Mixed agent CPUs:** the 8-core Windows and Linux pools mix AMD EPYC 7452 (Zen 2) and 7763 (Zen 3). Unrelated steps ran 1.35–1.6× slower on the 7452. Always check `cpu_model` in the `start` record (or `cpuModel` in the dashboard) before an n=1 comparison.
- Windows agents have 8 cores and are CPU-saturated for much of runtime's window. The SB arm64 agent has 2 vCPUs. Hosted macOS (e.g. MacCatalyst) has 4 cores. A finding on one leg rarely transfers unchanged.
- Windows Defender (`MsMpEng`) is a significant `_other` consumer. Windows has no cwd-based attribution, but it does have Job Objects.
- `major_faults` counts different events per OS. Compare it only within one OS and job.
- Low priority is `nice -n 19` on Unix; `nice 10` still let deferred work take ~1.4 cores from runtime. On Windows it's `start /belownormal`.
- Child processes inherit the low priority. On a busy machine they can run into timeouts of their own or of the tools that they talk to, so check those when you lower a repo's priority (#11812).

## Measuring and noise

- **Queue time is not build time.** Windows XL agents take ~7–8 min to start and Linux ~3 min, and public-pool saturation added over an hour once. Compare **in-job step times** (the `Build` step, or `RepoBuild` windows), not queue-to-finish.
- **Compare the same job, scope and hardware**: lite PR vs lite PR, or full vs scheduled (full). A PR's merge commit also contains everything that landed on main since the baseline.
- The noise band is p10–p90 of the last 14 passing scheduled runs. A result inside the band is "no measurable change", even when the median moved. A persisting regression becomes part of the band within about two weeks, so compare against the runs from before it started.
- Only the critical leg's chain shortens a PR's wall clock. Saving minutes on a non-critical repo or leg may change nothing. Which leg is critical shifts as fixes merge: SB was critical until it dropped to ~95 min, close to Windows_x64.
- **A shorter step can lose part of its gain again.** The next step starts earlier and then overlaps more with other repos. When runtime's bootstrap got 8 min shorter in PR builds of 11.0.1xx, runtime's main build got 4 min longer (#12143). So check who uses the CPU afterwards before you estimate the effect.
- Label numbers **E** (estimated) or **M** (measured), with n. Don't add up estimates across legs as if they were PR wall-clock savings.
- A merged change shows up in the **next** scheduled run (05:00 UTC, only if main changed). Check the build's `sourceVersion` before attributing a change in the trend.

## Dashboard data

- It contains only scheduled `main` builds of definition 278 (full scope). PR and manual runs of definition 278 can be compared with `collect.ps1 -BuildId` (or `comparison.js` on its output). The collector rejects definition 303 (`dotnet-unified-build-full`) runs, and they aren't in `data.js`: download their `BuildLogs` artifacts directly and analyze them with `scripts/binlog-timeline.cs` and the monitor JSONL.
- `builds[]` is ordered oldest first. Select by `buildId` or `finishTime`, not by index.
- Underused-window activities and expensive tasks exist only for the ~3 newest builds (inner binlogs are large).
- Triage verdicts (`contention`, `waiting`, ...) are correlations. Only an inner-binlog comparison proves what a repo did differently.

## CI, artifacts and local environment

- Pushing a new commit to a PR cancels its in-progress CI run, along with that run's measurements. Push fixes in batches, or wait until the legs you need have finished.
- Artifacts expire after about 4 weeks. Copy anything you need for a write-up.
- Download single files with `format=file&subPath=...`, not 400–550 MB zips. `Invoke-WebRequest` has truncated large downloads; use `curl.exe -sSL`. Every repo's inner binlog is named `Build.binlog`, so rename on download.
- Disk space: inner binlogs are 30–120 MB each and a local VMR build needs a lot of space. Delete downloads when you are done.
- Run file-based C# apps **outside the VMR** (its `global.json` pins an SDK you may not have). Use MSBuild 18.x to replay current binlogs.
- `-nodeReuse` leaves MSBuild nodes running after local experiments. Stop them by PID, never by name.

## Ownership, scope and review

- Changes under `src/<repo>/` belong upstream: open them in that repo, or make sure its owners agree. Then they flow in through codeflow. VMR-only changes (`repo-projects/`, `eng/`, pipelines) are fine for orchestration.
- **Reviewers reject complexity for small gains.** Parallel AOT tool publishing and parallel archive and MSI creation were closed for this reason. The bar is roughly ≥1–3 min on the critical leg for anything non-trivial. Check the [ruled-out list](playbook.md#ruled-out-or-rejected) before proposing.
- For pipeline or YAML changes, diff the expanded YAML with the preview API (old vs new, lite vs full) instead of reasoning about templates.
