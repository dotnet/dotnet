# Adding Workload Packs to the VMR Build

This document explains how workload packs are built in the VMR (specifically the MSI wrapper
generation for Windows) and provides a checklist for adding new workload packs.

## Background

.NET SDK workloads install optional components via NuGet packages. On Windows, these packages are
wrapped in MSI installers for integration with the Windows installer infrastructure and Visual
Studio. The VMR build pipeline handles this wrapping automatically — but only for packs that are
explicitly registered in the build configuration.

## How Workload MSI Generation Works

The MSI wrapping process is driven by `src/sdk/src/Workloads/VSInsertion/workloads.csproj`. The
high-level flow is:

1. **Pack registration** — Runtime packs, shared SDKs and templates are listed in
   `RuntimeWorkloadPacksToDownload` (for example, `Microsoft.NETCore.App.Runtime.browser-wasm`).
   Emscripten toolchain packages are listed in `EmsdkWorkloadPacksToDownload`.

2. **Pack acquisition** — During the workloads build pass, registered packs are resolved from the
   build's package artifacts (either downloaded or found in previously-built artifacts).

3. **MSI generation** — The `BuildWorkloadMsis` target processes each pack into three MSI nupkgs:
   - `<PackId>.Msi.x64`
   - `<PackId>.Msi.x86`
   - `<PackId>.Msi.arm64`

4. **Exclusions** — Packs with `ExcludeAsMsi="true"` skip MSI generation (used for Windows-native
   runtimes like `win-x64`, `win-x86`, `win-arm64` that are included directly in the SDK).

## How the Pipeline Artifact Flow Works

The VMR splits the workload build across jobs (defined in
`eng/pipelines/templates/stages/vmr-verticals.yml`) with the `WorkloadBuildMode` property:

- **`Vertical`** (`Windows_x64`, `Windows_arm64`, build pass 1): each Windows vertical builds the
  workload manifest MSIs for its own architecture, its VS drop (using the emsdk pack MSIs published
  by dotnet/emsdk) and its SDK bundle. These jobs don't build any runtime pack MSIs.
- **`Packs`** (`Windows_Shortstack_Workloads`, build pass 2): builds the pack MSIs for the packs in
  `RuntimeWorkloadPacksToDownload`. Packs marked `ExcludeAsMsi="true"` are skipped. This job only
  depends on the short-stack jobs, so it doesn't wait for the Windows verticals.

No other VMR job sets `WorkloadBuildMode`, and those jobs don't build workloads. When the property is
unset, `workloads.csproj` keeps its original all-in-one behavior and builds the manifest MSIs, pack
MSIs and VS components for all architectures in a single invocation. The dotnet/sdk official build
and local VMR builds with `/p:BuildWorkloads=true` use that mode.

The `Windows_Shortstack_Workloads` job declares the short-stack jobs it needs in
`reuseBuildArtifactsFrom` (e.g., `Browser_Shortstack_wasm`, `Android_Shortstack_arm64`,
`iOS_Shortstack_arm64`). This makes their packages available as if they were built locally, so
`workloads.csproj` can find and wrap them. Packages from the Windows verticals are **not**
available to this job.

### Non-1xx SDK bands

Non-1xx bands (2xx, 3xx, ...) don't build the runtime or the short-stack jobs
(`excludeRuntimeDependentJobs`), so they have no `Windows_Shortstack_Workloads` job. Their Windows
verticals still use `WorkloadBuildMode=Vertical`, and `repo-projects/sdk.proj` adds
`DownloadWorkloadMsis=true` because they don't build the shared components. These verticals
download the workload manifest MSI packages for their own architecture from the 1xx build
(`DotNet1xxWorkloadManifestVersion`, `DotNet1xxWorkloadManifestPackageIdSuffix`) and chain them
into their SDK bundle in build pass 1. They don't build pack MSIs or VS drops, and they don't
republish the downloaded MSI packages.

## Short-Stack Builds

Short-stack builds produce runtime packages for platforms that can't be built as part of the
full SDK build (mobile, WASM). Each short-stack job builds only the runtime repo and its
dependencies for a specific target. Key examples:

| Job Name | What It Builds |
|----------|---------------|
| `Browser_Shortstack_wasm` | Browser WebAssembly runtime, SDKs and templates |
| `Wasi_Shortstack_wasm` | WASI runtime and SDK |
| `Android_Shortstack_arm64` | Android ARM64 runtime |
| `iOS_Shortstack_arm64` | iOS ARM64 runtime |

## Checklist: Adding a New Workload Pack

When a workload manifest adds a new pack that requires an MSI installer on Windows, you must
update **two** files in the VMR:

### 1. Register the pack for MSI generation

**File:** `src/sdk/src/Workloads/VSInsertion/workloads.csproj`

Add the pack to the appropriate `*WorkloadPacksToDownload` item group:

```xml
<RuntimeWorkloadPacksToDownload Include="Microsoft.NETCore.App.Runtime.browser-wasm" />
```

Use `RuntimeWorkloadPacksToDownload` for runtime packs and runtime-produced SDKs/templates,
or `EmsdkWorkloadPacksToDownload` for the Emscripten toolchain.

If the pack should NOT get an MSI wrapper (e.g., it targets the same OS the SDK runs on),
add `ExcludeAsMsi="true"`.

### 2. Ensure the pipeline can access the pack's build artifacts

**File:** `eng/pipelines/templates/stages/vmr-verticals.yml`

The job that produces the new pack must be listed in the `reuseBuildArtifactsFrom` section of the
`Windows_Shortstack_Workloads` job (build pass 2).

Look for the `Windows_Shortstack_Workloads` job definition (search for `buildName: Windows_Shortstack_Workloads`)
and add the producing job to `reuseBuildArtifactsFrom`:

```yaml
reuseBuildArtifactsFrom:
- Browser_Shortstack_wasm
- Wasi_Shortstack_wasm
# ... other short-stack jobs
```

> **Note:** Don't add the Windows verticals (`Windows_x64`, `Windows_x86`, `Windows_arm64`) or
> other full SDK jobs to this list. That would make the job wait for them and put it back on the
> build's critical path. A pack that needs an MSI must come from a short-stack job. Packs produced
> only by the Windows verticals (e.g., the `win-*` runtime packs) must be marked
> `ExcludeAsMsi="true"`.

### 3. Verify the workload manifest includes the pack

The current workload manifest
(`src/sdk/src/Workloads/Manifests/Microsoft.NET.Workload.Mono.Toolchain.Current.Manifest/WorkloadManifest.json.in`)
must define the pack with appropriate alias mappings. This is usually done by the team adding
the workload in their upstream repo.

## Troubleshooting

**Symptom:** `package <PackId>.msi.-x64 not found` when installing a workload on Windows.

**Diagnosis:**
1. Check if the pack is listed in `workloads.csproj` — if not, that's your problem.
2. Check the VMR build logs for the `Windows_Shortstack_Workloads` job to see if the NuGet package is
   available during the workloads build pass.
3. If the pack IS listed but not found during build, check that the producing job is in
   `reuseBuildArtifactsFrom`.

**Symptom:** Workload installs fine on non-Windows but fails on Windows.

**Diagnosis:** This is almost certainly a missing MSI wrapper. The non-Windows install uses
the NuGet package directly, while Windows needs the `.Msi.x64` variant. Follow the checklist
above.
