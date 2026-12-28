# Playbook

## Finding opportunities

Look at the failure rate first. A failed build costs a whole extra run, which is more than most speedups save. Then look for these patterns on the critical path:

| Pattern | How to find it | Example |
|---|---|---|
| Work whose result nobody uses | Compare the same step on two branches, or with the repo's own build | runtime's bootstrap build took 36 min in PR builds of 11.0.1xx and 8 min on `main`, because it also packed, signed and trimmed (#12143) |
| The same work done twice | List what two legs, repos or tools each do | Two source-build legs ran the same tests (#11590) |
| A tool that falls back to a slower mode | Search the binlogs for its fallback message, e.g. `CompilerServer: server failed` | The offline source-build legs compiled without the compiler server (#12119) |
| One process per file | Look for thousands of starts of the same small tool | RPM builds started `file` once per file (#11555) |
| A critical repo that gets little CPU | Compare its cores with the other groups in the resource monitor | runtime competed with repos that nothing was waiting for yet (#11551) |
| Steps that wait without a reason | Check what each step really needs from the one before | `npm ci` waited for the NuGet restore (#11592) |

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
3. **Baseline:** the same job in recent scheduled runs (the noise band), or the same job of a PR run on the base commit. Prefer the same `cpu_model`. Never use queue time. The dashboard has no band for PR builds and release branches, but [`scripts/job-baseline.cs`](../scripts/job-baseline.cs) can compute one.
4. **Metric:** the in-job duration of the affected unit (the repo's `RepoBuild` window, a step, a task), plus its effect on the job's critical path. Report both: "runtime −89 s (M, n=1, same CPU model); Windows_x64 Build step −1.5 min, within noise band".
5. **Automate the comparison** (definition 278 runs only; for 303 runs analyze the downloaded artifacts with `scripts/binlog-timeline.cs`) with `./collect.ps1 -BuildId <prBuild> [-BaselineBuildId <id>]` in the vmr-telemetry repo, which produces a paste-ready markdown table, or with `node comparison.js --data data.js --selected <id> --baseline <id> --markdown out.md`.
6. **Verify the outputs are unchanged** when the gain comes from skipping or parallelizing work. Compare package or archive listings, file sizes and R2R status against the baseline.
7. After merge, confirm in the next scheduled runs (dashboard trend). The band needs several runs before it reflects the change.

If CI doesn't show the effect of a change:

- **For legs that PR builds don't run,** add a temporary commit that reduces the pipeline to the legs you need. Link its run in the PR, then drop the commit.
- **For changed build arguments,** replace Arcade's build script with a stub that prints its arguments, and run the repo's build script before and after the change.
- **For signing,** see [signed-builds.md](signed-builds.md#checking-a-change).

## Release branches

- **Other repos can be critical there.** 1xx branches build everything. The other feature bands take the shared components, such as runtime and aspnetcore, from a 1xx build (`eng/VmrLayout.props`). So roslyn can be critical there, and lowering its priority would make those builds slower.
- **Not everything can be backported.** Release branches keep their SDK and MSBuild feature band. Changes that need a newer MSBuild (#11698, #11729) or a newer .NET API can't go there, but an earlier version of the same change sometimes can.
- **Check for conflicts without a checkout:** `git merge-tree --write-tree --merge-base=<commit>^ origin/<branch> <commit>`.
- **A merge without conflicts can still be wrong.** #11590 applied cleanly to the release branches, but would have changed a different leg than on `main`. Compare the expanded YAML before and after with the [preview API](data-sources.md#azdo-rest-api).
- **Measure on every branch.** The same change can have no effect elsewhere, because another step is critical there.
- **Changes in `src/<repo>` flow back** to the servicing branch of the product repo, so its owners need to agree.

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
| One signing pass for all repos at the end of the build | Rejected: a repo should build in the VMR the way it builds on its own, in a single phase |
| Signing every file as soon as it's ready instead of in rounds | Left out of #12099: little extra gain, and the rounds would differ from run to run |

## Open structural items (need owners, not VMR tweaks)

- Runtime subsets build serially (`BuildInParallel=false`). Low-CPU chains after the clr native build: clr.tools, libs.native, sfx, oob, host and packs. This is a runtime infra change (a dependency-graph subset build), owned upstream. Prototype: dotnet/dotnet#11645 builds clr and libs as parallel lanes, with shared dependencies expressed as `ProjectReference`s.
- ILLink reference-closure chain in runtime sfx/oob: each library trims inside its own build, after its references' implementation builds, so the phase runs at ~1–2 tasks of concurrency (~2.6 s per ILLink × 200+ runs). R2R-compiling illink does not help (not JIT-bound). Owner: runtime/illink; see dotnet/runtime#138938.
- Agent provisioning time and the 2-vCPU arm64 SB agent: dnceng infra.
- Stage gating: source-only validation waits for the whole vertical stage, although its inputs are ready earlier. This is a VMR pipeline change.
