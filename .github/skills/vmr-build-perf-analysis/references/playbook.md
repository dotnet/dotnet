# Playbook

## Investigating "job X got slower"

1. Open the dashboard: `?job=X&tab=selected&days=30`. Check whether the run is outside the band, whether the shift persists, and whether it comes from the `Build` step (`?metric=buildMinutes`) or from pipeline steps or queueing.
2. Open `?tab=compare&compare=<slow>&base=<last good>`. Note which repo segments moved and whether other jobs moved too. If all jobs moved, suspect a machine-wide cause (agent image, CPU model, compiler server) rather than a single repo.
3. Check `cpuModel`/`cpu_model` and the agent image for both builds. A Zen 2 vs Zen 3 agent alone explains 1.35–1.6×.
4. For the moved repo, compare its window in both runs:
   - Contention: repo cores vs others, `_compiler-server`, `_other`.
   - Inner binlogs: tasks ≥30 s, concurrency per window (`scripts/binlog-timeline.cs`).
5. Find the commit range between the two `sourceVersion`s (`src/source-manifest.json` diff shows which repos changed), and tie the slowdown to a change in the inner binlog: a new target, a task that got longer, or more invocations.

### Measuring a suspected upstream change

1. Find the VMR commit where the change arrived, i.e. the codeflow PR merge that moved `src/source-manifest.json` past the upstream commit. Then pick the scheduled builds (by `sourceVersion`) just before and just after it, at least two on each side.
2. Compare the same project windows (e.g. `sfx.proj`), the cumulative time of the suspect targets, and instance and task counts. Unchanged counts rule out extra invocations, not extra work within each invocation. Compare task inputs, CPU time and dependency changes to distinguish more work from additional waiting.
3. As a parallelism indicator, report the share of the window with at most one leaf task of interest running. For runtime libs that means `Csc`/`ILLink`; see [task concurrency](binlog-analysis.md#task-concurrency-per-window).
4. Scheduled builds from before the resource monitor have no `resource-usage.jsonl`, so their CPU model is unknown. State that, and the n, as a caveat.

## Measuring a perf PR

1. **Pick the leg that the change affects and that is critical.** Map changed files to jobs:
   - runtime-internal → every vertical, especially Windows_x64 and SB stage 1
   - sdk tail → Windows_x64, Linux_x64
   - SB-only code → `SB_*`
   - installers, PKG, pass 2/3, workloads → full scope only
2. **Lite PR CI covers** Windows_x64, Ubuntu BuildTests, the SB CentOS Stream Online/Offline legs and the Shortstack legs. **Only the full run (303, `/azp run dotnet-unified-build-full`) covers** macOS PKG/tarballs, Alpine/arm64, PreviousSourceBuiltSdk and other distros, pass 2/3, workloads and Linux installers.
3. **Baseline:** the same job in recent scheduled runs (the noise band), or the same job of a PR run on the base commit. Prefer the same `cpu_model`. Never use queue time.
4. **Metric:** the in-job duration of the affected unit (the repo's `RepoBuild` window, a step, a task), plus its effect on the job's critical path. Report both: "runtime −89 s (M, n=1, same CPU model); Windows_x64 Build step −1.5 min, within noise band".
5. **Automate the comparison** (definition 278 runs only; for 303 runs analyze the downloaded artifacts with `scripts/binlog-timeline.cs`) with `./collect.ps1 -BuildId <prBuild> [-BaselineBuildId <id>]` in the vmr-telemetry repo, which produces a paste-ready markdown table, or with `node comparison.js --data data.js --selected <id> --baseline <id> --markdown out.md`.
6. **Verify the outputs are unchanged** when the gain comes from skipping or parallelizing work. Compare package or archive listings, file sizes and R2R status against the baseline.
7. After merge, confirm in the next scheduled runs (dashboard trend). The band needs several runs before it reflects the change.

## Proposal checklist

- Evidence: binlog window, task concurrency and monitor CPU for at least one run, preferably two on different agents.
- Estimate (E) for the critical leg's wall clock, not CPU minutes saved.
- Simplest change that captures most of the gain. Is it upstream (`src/<repo>`, Arcade) or VMR-only?
- Risks: ordering and race assumptions (shared obj/bin, on-disk layouts), CPU oversubscription on 8-core agents, determinism and signing, source-build.
- Which CI legs prove it, and whether the full pipeline is needed.

## Ruled out or rejected

Don't re-propose these unless there is new evidence.

| Idea | Outcome |
|---|---|
| Run SB stage 2 only on codeflow PRs | Rejected (not the direction) |
| Skip container repack when signing is a dry run | Rejected (not the direction) |
| Parallel publishing of runtime AOT tools (ILCompiler/crossgen2) | Closed: complexity vs gain |
| Parallel sdk archives + MSI generation | Closed: complexity vs gain |
| Memory as a contention source | Ruled out: ≤70% used, no swap, even with 2 s peaks |
| source-build-assets IL builds (first minutes of SB) | Legitimate CPU work (~1,300 `ilasm` runs), no cheap win |
| Collapsing ProjectReference batches (metadata differences) | No measurable gain |
| Switching the Windows agent pool to cut provisioning time | Didn't help; provisioning is an infra matter |
| Further splitting of scenario-test classes beyond the current split | ≤1 min left; lanes already compete for CPU; below the bar |
| arm64 native build parallelism | Already saturated |

## Open structural items (need owners, not VMR tweaks)

- Runtime subsets build serially (`BuildInParallel=false`). Low-CPU chains after the clr native build: clr.tools, libs.native, sfx, oob, host and packs. This is a runtime infra change (a dependency-graph subset build), owned upstream. Prototype: dotnet/dotnet#11645 builds clr and libs as parallel lanes, with shared dependencies expressed as `ProjectReference`s.
- ILLink reference-closure chain in runtime sfx/oob: each library trims inside its own build, after its references' implementation builds, so the phase runs at ~1–2 tasks of concurrency (~2.6 s per ILLink × 200+ runs). R2R-compiling illink does not help (not JIT-bound). Owner: runtime/illink; see dotnet/runtime#138938.
- Agent provisioning time and the 2-vCPU arm64 SB agent: dnceng infra.
- Stage gating: source-only validation waits for the whole vertical stage, although its inputs are ready earlier. This is a VMR pipeline change.
