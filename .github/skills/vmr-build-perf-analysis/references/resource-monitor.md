# Resource monitor (`resource-usage.jsonl`)

Source: `eng/resource-monitor/resource-monitor.cs`. It is a BCL-only file-based app started by the build script, and it never fails the build. The sampler itself costs ≤0.11% CPU.

## Enabling it

| Where | How |
|---|---|
| CI | On by default for every VMR build job: `eng/pipelines/templates/jobs/vmr-build.yml` passes `$(commandPrefix)resourceMonitor` in the base build args. The output is published with `<jobName>_BuildLogs_Attempt<N>` |
| Local Windows | `.\build.cmd -bl -resourceMonitor` (`eng/build.ps1 [switch]$resourceMonitor`) |
| Local Linux/macOS | `./build.sh -bl --resource-monitor` |
| Anything else | `dotnet run --file eng/resource-monitor/resource-monitor.cs -- --output <f.jsonl> [--summary <f.txt>] [--stop-file <f>] [--pid-file <f>] [--parent-pid <pid>] [--repo-root <dir>] [--label <text>] [--interval <s>] [--peak-interval <s>] [--max-duration-hours <h>]` |

Option defaults:
- `--interval` 15 s (minimum 1).
- `--peak-interval` 2 s (minimum 0.25; 0 disables between-sample peaks).
- `--max-duration-hours` 10.
- The monitor stops on the stop file, when the parent process exits, or on a signal. On Windows the script stops it before `-prepareMachine` kills `dotnet` processes.

Outputs go to `artifacts/log/<Configuration>/`:
- `resource-usage.jsonl`: one JSON record per line.
- `resource-usage-summary.txt`: human summary, also printed at the end of the console log.
- `resource-usage.log`: the monitor's own stdout.
- With `-test`/`--test`, every file gets a `-test` suffix (`resource-usage-test.jsonl`, `resource-usage-summary-test.txt`) and `label` is `test` instead of `build`.

## Record types

Every line has a `type`: one `start`, then a `sample` every interval, then one `summary`. If the job was killed there is no `summary`; recompute from the samples, and the dashboard marks such runs `complete: false`.

Metrics the platform can't provide are **omitted, not 0**. Don't impute zeros when a field is missing.

### `start`

| Field | Meaning |
|---|---|
| `version` | Record format version, currently `2` (it stayed 2 when peaks and priority were added; check for `peak_interval_s`/`priority_scale` instead) |
| `ts` | UTC ISO-8601 start time |
| `label` | `build` or `test` |
| `os`, `arch`, `process_arch` | Machine identity |
| `machine` | Machine identity |
| `cpu_count`, `cpu_limit_cores` | Cores; `cpu_limit_cores` is the cgroup/job limit if any |
| **`cpu_model`** | Mixed agent pools; see [pitfalls](pitfalls.md#platform-and-hardware) |
| `container`, `filesystem` | Environment |
| `agent{ImageOS, ImageVersion, AGENT_NAME, AGENT_MACHINENAME, AGENT_OS, AGENT_OSARCHITECTURE}` | CI agent identity (whichever are set) |
| `interval_s` | Sampling interval |
| `peak_interval_s` | Between-sample memory peak interval (absent if disabled or on older monitors) |
| `priority_scale` | `nice` (Linux/macOS) or `windows_base_priority` |
| `repo_root`, `pid`, `parent_pid` | Monitor process context |

### `sample`

- **Timing:**
  - `ts` (UTC, end of the interval)
  - `t_s` (seconds since monitor start)
  - `interval_s` (actual length of this interval; it can exceed 15 under load)
- **CPU:**
  - `cpu_busy_pct`
  - Linux: `cpu_iowait_pct`, `cpu_steal_pct`, `runnable`, `blocked`, `process_starts_per_s`
  - Linux/macOS: `load_1m`/`5m`/`15m`
  - Windows: `runnable` (processor queue), `processes`
- **Memory:**
  - `mem_total_bytes`, `mem_available_bytes`, `mem_used_bytes`
  - `mem_used_max_bytes`: peak between samples
  - `swap_total_bytes`, `swap_used_bytes`, `swap_in_bytes_per_s`, `swap_out_bytes_per_s`, `mem_dirty_bytes`
  - Faults: `major_faults_per_s` (Linux `pgmajfault`, macOS pageins) or `hard_faults_per_s` (Windows)
  - Windows: `commit_bytes`, `commit_limit_bytes`
  - macOS: `mem_compressed_bytes`, `mem_pressure_level` (1 normal, 2 warn, 4 critical)
  - Linux cgroup: `cgroup_memory_bytes`, `cgroup_memory_max_bytes`, `cgroup_cpu_throttled_pct`
- **Pressure (Linux PSI):** `psi_{cpu|memory|io}_{some|full}_pct`
- **Disk:**
  - `disk_read_bytes_per_s`, `disk_write_bytes_per_s`, `disk_busy_pct`, `disk_avg_queue`, `disk_free_bytes`
  - Windows: `disk_queue_depth` (instantaneous)
  - `disks{<name>{read_bytes_per_s, write_bytes_per_s, busy_pct, avg_queue, queue_depth}}`
- **Network:** `net_rx_bytes_per_s`, `net_tx_bytes_per_s`
- **Windows build Job Object:**
  - `build_cpu_cores`, `build_procs`, `build_process_starts_per_s`
  - `build_io_read_bytes_per_s`, `build_io_write_bytes_per_s`
  - `build_commit_peak_bytes`
  - `build_unattributed_cpu_cores`
- **Attribution leftovers:** `unaccounted_cpu_cores`: machine CPU no process explained.
- **`groups{<name>{...}}`** (ordered by CPU):
  - `cpu_cores`, `rss_bytes`, `rss_max_bytes`
  - `procs`, `new_procs`
  - `io_read_bytes_per_s`, `io_write_bytes_per_s`
  - Windows: `job_cpu_cores`, `job_process_starts`
- **`top_other[{name, pid, cpu_cores}]`:** up to 5 non-build processes using ≥0.05 cores.
- **`compiler_servers[{pid, cpu_cores, rss_bytes}]`**

### `summary`

- **Totals:**
  - `duration_s`, `samples`, `cpu_count`
  - `cpu_busy_avg_pct`
  - `cpu_saturated_pct`: % of time ≥90% busy
  - `cpu_oversubscribed_pct`: runnable > cores
  - `process_starts`, `sampler_cpu_s`
- **Memory peaks:**
  - `mem_used_peak_bytes`, `mem_available_min_bytes`
  - `swap_used_peak_bytes`, `commit_peak_bytes`, `commit_limit_bytes`
  - `mem_compressed_peak_bytes`, `mem_pressure_peak_level`, `mem_pressure_warn_pct`
  - `swap_in_bytes`, `swap_out_bytes`, `major_faults`
- **Disk:** `disk_read_bytes`, `disk_write_bytes`, `disk_busy_peak_pct`, `disk_avg_queue_peak`, `disk_free_min_bytes`
- **Pressure:** `psi_memory_full_peak_pct`, `psi_io_full_peak_pct`
- **Network:** `net_rx_bytes`, `net_tx_bytes`
- **Build Job Object (Windows):** `build_cpu_s`, `build_unattributed_cpu_s`, `build_process_starts`, `build_io_read_bytes`, `build_io_write_bytes`, `build_commit_peak_bytes`
- **`unaccounted_cpu_s`**
- **`groups{<name>{...}}`:**
  - `cpu_s`, `rss_peak_bytes`, `active_s`, `new_procs`
  - `job_cpu_s`, `job_process_starts`
  - `io_read_bytes`, `io_write_bytes`
  - `cpu_s_by_priority{"<priority>": cpu_s}`
  - `top_processes[{name, cpu_s}]`: 10 entries, 20 for `_other`
- **`compiler_servers[{pid, command_line, path, cpu_s, rss_peak_bytes, first_seen_s, last_seen_s}]`**
  - `command_line` is capped at 1000 chars.
  - `path` is normalized, so `binfx/../bincore` collapses to `bincore`.

## Groups (CPU attribution)

| Group | What it is |
|---|---|
| `<repo>` (e.g. `runtime`, `aspnetcore`) | Build-tree processes whose command line contains `src/<repo>`, else whose current directory is under it (re-read every sample, because reused MSBuild nodes move between repos; Linux/macOS only), else inherited from the nearest attributed ancestor |
| `_compiler-server` | `VBCSCompiler` processes. **Shared by every repo building at the time** |
| `_vmr` | Build-tree processes not attributable to a repo, mainly the orchestrating MSBuild (`build.proj`, `repo-projects/*.proj`) and VMR-level tooling |
| `_other` | Everything outside the build tree: OS, antivirus (`MsMpEng` on Windows), agent, telemetry. See `top_other` / `top_processes` |

`_build-unattributed` and `_unattributed` **are not monitor groups**. The telemetry extractor synthesizes them from `build_unattributed_cpu_cores` / `unaccounted_cpu_cores` and shows them as contenders.

### Windows Job Objects

On Windows the monitor puts the build process tree in a kernel **Job Object**. This is not the AzDO job: it uses `BREAKAWAY_OK` and has no limits. It also assigns per-repo job objects.

The kernel accounts every process, including ones that start and exit between two samples (e.g. thousands of short `cl.exe`, `csc`, `ilasm` runs). Polling misses those.
- `build_*` and `groups.<repo>.job_cpu_*` come from that accounting.
- Prefer `job_cpu_cores`/`job_cpu_s` (dashboard `jobCpuMinutes`) over sampled `cpu_cores` on Windows. They can differ by ~2×: for runtime, 139 job CPU-min vs 76 sampled.
- Per-repo job assignment is polled, so a process can be accounted up to one interval late.
- `build_unattributed_cpu_*` is build-job CPU no repo job claimed.

Linux and macOS have no job objects. There, sampled CPU includes reaped children through the parent's cumulative child counters.

### Priority

Low-priority repos (`RepoBuildLowPriority=true` in `repo-projects/<repo>.proj`) are roslyn, fsharp, msbuild, nuget-client and vstest on `main`. Release branches can have a different list, or none. They run through Exec's `ProcessPriority` parameter: `Idle` (nice 19) on Unix and `BelowNormal` on Windows. It is off for source-only builds, so SB jobs show 0% lowered.

- `cpu_s_by_priority` buckets a process's **own** CPU by its priority: Windows base priority, or Unix nice. Lowered means Windows `<8` or nice `>0`.
- On Linux/macOS, reaped-children CPU has no priority. Bucket coverage is therefore only ~40–65% of `cpu_s` there, versus 100% on Windows. Compute "% lowered" over the **bucket sum**, not over `cpu_s`. The text summary does this ("N% of sampled CPU at lowered priority"), and the dashboard's `loweredPriorityPct` does too.
- Low priority only matters under contention. It doesn't make low-priority work free: in one scheduled run, low-priority repos were still ~35–40% (Windows) to ~63% (Linux) of the CPU competing with critical-path repos.
- Windows `VBCSCompiler` starts at normal priority regardless of which client launched it. On Unix it inherits the client's nice value.

### Compiler servers

- One server per distinct compiler directory **text**, because the pipe name hashes it. Concurrent servers can result from equivalent but differently written paths (e.g. `Roslyn\binfx\..\bincore` vs `Roslyn\bincore`) or from build stages using different bootstrap/toolset compiler revisions; their presence alone doesn't establish a problem. Compare `path`/`command_line` and the active stages/revisions to determine whether they are expected.
- WPF uses its own toolset-package compiler (`BuildWithNetFrameworkHostedCompiler=true` in `src/wpf/Directory.Build.props`).
- If the same `path` appears with non-overlapping `first_seen_s`/`last_seen_s`, the server was restarted after its idle timeout (~10 min). It is not a duplicate.
- The dashboard splits server CPU across concurrently active repos in proportion to their CPU. That split is exact only while one repo builds alone (`soloPct`). Never charge the whole `_compiler-server` group to a single repo.

### Peaks and sampling

- CPU and I/O are averages over the interval, so a 15 s sample can hide a 3 s spike or a short serial gap.
- Memory peaks (`mem_used_max_bytes`, `rss_max_bytes`) are read every `peak_interval_s` (2 s). They are still **lower bounds**. Older runs without `peak_interval_s` saw only every 15 s.
- `major_faults` means different things per OS (`majorFaultsKind` in the dashboard). Only compare within one OS and job.

## Reading contention

For each critical-path window (from the root binlog or the dashboard):
1. Read machine `cpu_busy_pct`. ≥90% means CPU-bound and <~40% means latency- or dependency-bound. Linux `runnable` > `cpu_count` or `psi_cpu_some_pct` confirms oversubscription.
2. Read the critical repo's own cores (`groups.<repo>.job_cpu_cores` on Windows, `cpu_cores` elsewhere), plus `_compiler-server` and the other groups. Contention = cores used by others while the critical repo is CPU-bound.
3. Before blaming CPU, rule out memory and I/O:
   - memory: `mem_available_bytes`, swap, PSI memory
   - disk: `disk_busy_pct`, `disk_avg_queue`, PSI io
   - In past runs memory was never the bottleneck: ≤70% used and no swap.
4. Look at `_other`. On Windows, Defender (`MsMpEng`) was ~15 CPU-min in a sampled Windows_x64 job.

Quick per-repo summary from the JSONL, in Python, which avoids PowerShell date conversion:

```python
import json, collections
cores = collections.Counter()
for line in open('resource-usage.jsonl'):
    r = json.loads(line)
    if r['type'] == 'start': print(r.get('cpu_model'), r['cpu_count'], r.get('priority_scale'))
    if r['type'] != 'sample': continue
    for g, v in r.get('groups', {}).items():
        cores[g] += v.get('job_cpu_cores', v.get('cpu_cores', 0)) * r['interval_s'] / 60
for g, m in cores.most_common(12): print(f'{g:20} {m:7.1f} CPU-min')
```

To see how the shares change over time, count them in windows of 10 minutes. For that, replace the last two lines:

```python
        cores[int(r['t_s'] // 600) * 10, g] += v.get('job_cpu_cores', v.get('cpu_cores', 0)) * r['interval_s'] / 60
for (start, g), m in sorted(cores.items()):
    if m >= 1: print(f'from {start:3} min  {g:20} {m:7.1f} CPU-min')
```

To overlay samples on a binlog window, use [`scripts/binlog-timeline.cs`](../scripts/binlog-timeline.cs) `--monitor <jsonl> --group <repo>`. Machine and group averages use only intervals where each measurement is available; `-` means no data, while an absent group in a successfully sampled group map counts as zero.
