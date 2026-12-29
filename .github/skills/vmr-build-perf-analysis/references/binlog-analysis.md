# Binlog analysis

## Root binlog

`artifacts/log/Release/Build.binlog` (~3 MB) is the VMR orchestration: `build.proj` → `repo-projects/dotnet.proj` → `repo-projects/<repo>.proj`.

- **The `RepoBuild` target in each `<repo>.proj` is when the repo actually built.** Its `Exec` runs the repo's own build script (`src/<repo>/build.cmd ...` or `eng/common/build.sh ...`), and its command line shows the arguments. It also logs `[HH:mm:ss.ff] Building <repo>`.
- A `<repo>.proj` project starts within seconds of the build start and then waits for its `RepositoryReference`s. **Project start/end spans are not build windows.** For example, aspnetcore.proj "ran" from 11 s to 3992 s, but its `RepoBuild` ran from 3115 s to 3992 s.
- **Critical path:** take the repo that finished last, then repeatedly step to the `RepositoryReference` (from `repo-projects/<repo>.proj`) that finished last. A gap between a dependency's end and the next `RepoBuild` start is orchestration overhead.
- Build passes: some repos build again later (runtime pass 2, aspnetcore pass 2). Scheduled full-scope runs have extra pass-2/3 jobs. Lite PR runs don't.

```text
dotnet run binlog-timeline.cs -- Build.binlog --target RepoBuild --monitor resource-usage.jsonl --min-task 100000
  start    end    dur  cpu%  project
     97   2975   2878   72%  runtime.proj
   3115   3992    878   75%  aspnetcore.proj
   3994   4649    655   43%  sdk.proj
```

## Inner binlogs

`artifacts/log/Release/<repo>/Build.binlog` is the repo's own build log. On `main`, runtime builds in one pass and publishes its NativeAOT tools (ILCompiler, crossgen2, ilasm, ildasm, cDAC) after the libraries, against the packs of the same build (`UseLivePacks` in `eng/Subsets.props`). Release branches build a separate bootstrap pass first. It has its own `runtime/bootstrap.binlog`, and runtime's `Build.binlog` starts when it ends.

- The entry project is Arcade's toolset `Build.proj` (depth 0). It builds the `ProjectToBuild` items. For runtime, depth 1 is `runtime/Build.proj` and depth 2 is the subsets: `coreclr/runtime.proj`, `libraries/sfx.proj`, `libraries/oob.proj`, `native/corehost/corehost.proj`, `installer/...`.
- `ParentProjectBuildEventContext.ProjectContextId` is `-2` (invalid) for root projects. Treat negative values as "no parent".
- **A long project span ≠ work.** Projects block in `MSBuild` tasks while their references build. For example, a VB project spanned 168 s, of which 105 s was waiting. Use **leaf task** time, exclusive target time, or the union of intervals, never the sum of inclusive durations.
- To align with the monitor: inner binlogs use the same agent clock, so the inner `BuildStarted` falls inside the repo's `RepoBuild` window in the root binlog. See [pitfalls](pitfalls.md#clocks-and-timestamps).

### Task concurrency per window

This separates dependency-chain-bound from CPU-bound phases.
1. Collect leaf task intervals. Exclude `MSBuild` and `CallTarget`, which only wait, and also exclude retry/wait wrappers (e.g. `ExecWithRetries` sleeping).
2. For each bucket (10–20 s), concurrency = sum of task-time overlapping the bucket / bucket length.
3. Join with the monitor: the machine's `cpu_busy_pct` and the repo group's cores for the same bucket.

| Task concurrency | Machine CPU | Meaning | Lever |
|---|---|---|---|
| ~1–2 | low (<40%) | Serial dependency chain or latency (ILLink closure chain, signing, packing, downloads) | Reorder or parallelize the chain, or remove the work |
| ~1 | high | One task parallelizes internally (Exec of cmake/ninja native build, ILCompiler, crossgen2) | Reduce the work, or overlap with something else under a CPU budget |
| high | high | Genuinely CPU-bound | Less work or more cores; parallelizing doesn't help |
| any | high, but low repo cores | Contention from other repos, the compiler server or `_other` | Priority or ordering |

Run [`scripts/binlog-timeline.cs`](../scripts/binlog-timeline.cs) with `--from/--to/--bucket` and `--monitor ... --group <repo>`. Example output from runtime's sfx phase on Windows: concurrency 1.0–1.5 at 22–40% CPU, ILLink-dominated, i.e. chain-bound.

`Csc` task time includes waiting on the shared compiler server. The CPU shows up in `_compiler-server`, not in the repo group.

Two more options of the script help to compare builds:
- `--task-totals ILLink,Csc` prints how often these tasks ran, their total time, and the wall-clock time in which at least one of them ran. Only the last number shows how much the build could gain at most.
- `--messages <regex>` lists matching messages with their time, for example `"Round \d+: "` for the [signing rounds](signed-builds.md#what-a-public-build-shows) or `"CompilerServer: server failed"` for compilations without the compiler server.

## MSBuild scheduling semantics (verify before proposing parallelism)

- **Batches run sequentially, in order of first appearance**, not sorted by value. A target or task batched on `%(Item.Metadata)` runs one bucket after another.
- **`BuildInParallel="true"` only parallelizes the projects within one `MSBuild` task invocation**, and only up to `-m` nodes. Separate batches stay serial.
- Arcade `toolset/Build.proj`:
  - ItemDefinition defaults are `BuildStep=1` and `BuildInParallel=true`.
  - `ExecuteBuildTargets` target-batches on `%(ProjectToBuild.BuildStep)`, then task-batches the `MSBuild` call on `%(BuildInParallel)`.
- **runtime** `eng/Subsets.props` defaults `ProjectToBuild` to `BuildInParallel=false`, so subsets build serially in item order. Only a few groups (host tools, host and packs tests) are parallel. Runtime doesn't use `BuildStep`. To find the real order without building, run `dotnet msbuild Build.proj -getItem:ProjectToBuild -p:Configuration=Release -p:TargetOS=windows -p:TargetArchitecture=x64` from `src/runtime` with the VMR's `.dotnet`. Add `-p:DotNetBuild=true` to match VMR builds.
- `Microsoft.Build.Traversal` batches on `BuildInParallel`, `Targets`, `SetConfiguration`, `SetPlatform` and `SetTargetFramework`. `ResolveProjectReferences` batches on reference metadata. Differing metadata silently creates serial batches. Collapsing them gave no measurable gain in one investigation.
- `BuildInParallel=true` is unsafe when projects share `obj`/`bin`, e.g. multiple MSI or installer projects writing the same intermediate dirs.
- `DependsOnTargets` run before `BeforeTargets` hooks. Targets skipped as up to date still run output inference, so their output items and properties exist. Targets skipped because their condition is false do not: they produce nothing, and their `DependsOnTargets` don't run.
- A non-yielding long `Exec` holds its node. `YieldDuringToolExecution="true"` frees it for other projects.

## Known hot spots (re-measure; they move)

- **runtime clr native build** (`build-runtime.cmd`/`.sh` via `coreclr/runtime.proj`, ~9–12 min): CPU-saturated. On Windows the 8-core agent is ~100% busy for ~25 min of runtime's window.
- **runtime sfx/oob**: low CPU, chain-bound by ILLink, mostly the reference-closure targets (`_GetILLinkReferencedImplementations`). In one SB run: ILLink n=217, 568 s total, closure 511 s.
  - Each library `ILLink` run takes ~2.6 s (median; ≥1.5 s even for a facade). That is linker work, not JIT: ReadyToRun-compiling illink and Mono.Cecil did not change it in a local test.
- **crossgen2/ILCompiler publish** (clr.tools): crossgen2 defaults to `--parallelism` = min(24, cores). When running it concurrently with other work, budget threads instead of assuming free cores.
- **sdk tail on Windows**: zip, tar.gz and toolset MSI (WiX) run serially, then a dry-run `SignToolTask` (~2–3 min). It is low CPU and sits at the end of the critical path.
- **source-build-assets** (first minutes of SB): thousands of `ilasm` runs. This is legitimate CPU work.

## Tooling

- **Streaming replay** (any size): a file-based app with `#:package Microsoft.Build@18.*` and `#:property PublishAot=false`, `new BinaryLogReplayEventSource()`, `AnyEventRaised`, then `Replay(path)`. It keeps memory flat for 100+ MB binlogs. MSBuild must be new enough for the binlog format: 17.14 can't read format 28, so use 18.x.
- **`MSBuild.StructuredLogger`** builds the full tree, which is convenient but memory-heavy.
  - The `Project` node has no `ProjectContextId` or `TargetNames`.
  - `Task` is ambiguous with `System.Threading.Tasks.Task`; fully qualify `Microsoft.Build.Logging.StructuredLogger.Task`.
- **Binlog MCP tools** (binlog / mcp-binlog-tool servers) work for small binlogs such as the root one. They need ~57× the file size in memory and fail on runtime or aspnetcore inner binlogs.
- **Replay to text:** `dotnet msbuild x.binlog -noconlog "-flp:v=diag;logfile=x.log"`, then grep.
- **Run file-based apps outside the VMR checkout.** The VMR `global.json` pins a bootstrap SDK that is often not installed: "A compatible .NET SDK was not found".
- Local runtime-only binlog: `src/runtime/build.cmd -bl` writes `artifacts/log/<config>/Build.binlog`. `-bl:<path>` is not supported.
