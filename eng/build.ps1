[CmdletBinding(PositionalBinding=$false)]
Param(
  # Common settings
  [switch][Alias('bl')]$binaryLog,
  [string][Alias('c')]$configuration = "Release",
  [string][Alias('rid')]$targetRid,
  [string][Alias('os')]$targetOS,
  [string][Alias('arch')]$targetArch,
  [string][Alias('v')]$verbosity = "minimal",
  [Parameter()][ValidateSet("repodefault", "unstable", "preview", "release")]
  [string]$branding,
  [Parameter()][ValidatePattern("^\d{8}\.\d{1,3}$")]
  [string][Alias('obid')]$officialBuildId,

  # Actions
  [switch]$clean,
  [switch]$sign,
  [switch][Alias('h')]$help,
  [switch][Alias('t')]$test,

  # Advanced settings
  [switch]$buildCheck = $false,
  [switch]$buildRepoTests,
  [switch]$ci,
  [switch][Alias('cwb')]$cleanWhileBuilding,
  [switch][Alias('nobl')]$excludeCIBinarylog,
  [bool]$nodeReuse,
  [bool][Alias('mt')]$msbuildMultiThreaded = $true,
  [switch]$resourceMonitor,
  [switch]$prepareMachine,
  [string]$projects,
  [bool] $warnAsError = $true,
  [Parameter(ValueFromRemainingArguments=$true)][String[]]$properties
)

function Get-Usage() {
  Write-Host "Common settings:"
  Write-Host "  -binaryLog                       Output binary log (short: -bl)"
  Write-Host "  -configuration <value>           Build configuration: 'Debug' or 'Release' (short: -c). [Default: Release]"
  Write-Host "  -rid, -targetRid <value>         Overrides the rid that is produced by the build. e.g. win-arm64, win-x64"
  Write-Host "  -os, -targetOS <value>           Target operating system: e.g. windows."
  Write-Host "  -arch, -targetArch <value>       Target architecture: e.g. x64, x86, arm64, arm, riscv64"
  Write-Host "  -verbosity <value>               Msbuild verbosity: q[uiet], m[inimal], n[ormal], d[etailed], and diag[nostic] (short: -v)"
  Write-Host "  -branding                        Specify the branding suffix for shipping packages/assets. By default uses VMR branding defaults (RepoDotNetFinalVersionKind property in eng/Versions.props)"
  Write-Host "                                   for release branch builds or otherwise repo branding defaults."
  Write-Host "    <repodefault>                  'repodefault' uses the repo branding defaults."
  Write-Host "    <unstable>                     'unstable' produces assets with the repo specified branding suffix."
  Write-Host "    <preview>                      'preview' produces assets with a '.final' branding suffix."
  Write-Host "    <release>                      'release' produces assets without a branding suffix."
  Write-Host "  -officialBuildId <YYYYMMDD.X>    Official build ID to use for the build. This is used to set the OfficialBuildId MSBuild property."
  Write-Host ""

  Write-Host "Actions:"
  Write-Host "  -clean                      Clean the solution"
  Write-Host "  -sign                       Sign the build."
  Write-Host "  -help                       Print help and exit (short: -h)"
  Write-Host "  -test                       Run tests (repo tests omitted by default) (short: -t)"
  Write-Host ""

  Write-Host "Advanced settings:"
  Write-Host "  -buildCheck                 Sets /check msbuild parameter"
  Write-Host "  -buildRepoTests             Build repository tests"
  Write-Host "  -ci                         Set when running on CI server"
  Write-Host "  -cleanWhileBuilding         Cleans each repo after building (reduces disk space usage, short: -cwb)"
  Write-Host "  -excludeCIBinarylog         Don't output binary log (short: -nobl)"
  Write-Host "  -nodeReuse <value>          Sets nodereuse msbuild parameter ('true' or 'false')"
  Write-Host "  -msbuildMultiThreaded <value> Sets MSBuild's multi-threaded mode, i.e. the -mt switch ('1' or '0') (short: -mt)"
  Write-Host "  -resourceMonitor            Sample machine and per-repository resource usage during the build and write it"
  Write-Host "                              to artifacts/log/<configuration>/resource-usage.jsonl"
  Write-Host "  -prepareMachine             Prepare machine for CI run, clean up processes after build"
  Write-Host "  -projects <value>           Project or solution file to build"
  Write-Host "  -warnAsError <value>        Sets warnaserror msbuild parameter ('true' or 'false')"
  Write-Host ""
}

. $PSScriptRoot\common\tools.ps1

if ($help) {
  Get-Usage
  exit 0
}

$actions = @("/p:Restore=true", "/p:Build=true", "/p:Publish=true")

if ($test) {
  $actions = @("/p:Restore=true", "/p:Build=true", "/p:Test=true", "/p:IsTestRun=true")
}

$arguments = @()
# Default properties
$arguments += "/p:RepoRoot=$RepoRoot"
$arguments += "/p:Configuration=$configuration"

if ($projects) { $arguments += "/p:Projects=$projects" }
if ($targetRid) { $arguments += "/p:TargetRid=$targetRid" }
if ($targetOS) {  $arguments += "/p:TargetOS=$targetOS" }
if ($targetArch) { $arguments += "/p:TargetArchitecture=$targetArch" }
if ($sign) {
  $arguments += "/p:DotNetBuildSign=true"
  # Repositories get signed while others build. Signing mostly waits, so do that in addition to the usual number of builds.
  $arguments += "/m:$([Environment]::ProcessorCount + 8)"
}
if ($buildRepoTests) { $arguments += "/p:DotNetBuildTests=true" }
if ($cleanWhileBuilding) { $arguments += "/p:CleanWhileBuilding=true" }
if ($branding) { $arguments += "/p:RepoDotNetFinalVersionKind=$branding" }
if ($officialBuildId) { $arguments += "/p:OfficialBuildId=$officialBuildId" }
# Flow the explicit choices down to the individual repo builds as well.
if ($PSBoundParameters.ContainsKey('msbuildMultiThreaded')) { $arguments += "/p:DotNetBuildMT=$msbuildMultiThreaded" }
if ($PSBoundParameters.ContainsKey('nodeReuse')) { $arguments += "/p:DotNetBuildNodeReuse=$nodeReuse" }

# Samples machine-wide and per-repository resource usage in the background while the build runs and writes it
# next to the binlog (see eng/resource-monitor/resource-monitor.cs). Must never fail or block the build.
$script:resourceMonitorState = $null

function Start-ResourceMonitor {
  if (-not $resourceMonitor) {
    return
  }

  try {
    $dotnetRoot = InitializeDotNetCli -install:$restore
    $suffix = if ($test) { '-test' } else { '' }
    $state = @{
      StopFile = Join-Path $LogDir "resource-usage$suffix.stop"
      PidFile = Join-Path $LogDir "resource-usage$suffix.pid"
      SummaryFile = Join-Path $LogDir "resource-usage-summary$suffix.txt"
    }

    Create-Directory $LogDir
    Remove-Item -Force -ErrorAction SilentlyContinue $state.StopFile, $state.PidFile, $state.SummaryFile

    $label = if ($test) { 'test' } else { 'build' }
    $monitorArgs = @(
      'run', '--file', (Join-Path $RepoRoot 'eng\resource-monitor\resource-monitor.cs'), '--',
      '--output', (Join-Path $LogDir "resource-usage$suffix.jsonl"),
      '--summary', $state.SummaryFile,
      '--stop-file', $state.StopFile,
      '--pid-file', $state.PidFile,
      '--parent-pid', $PID,
      '--repo-root', "$RepoRoot".TrimEnd('\', '/'),
      '--label', $label
    ) | ForEach-Object { '"' + $_ + '"' }

    $state.Process = Start-Process -FilePath (Join-Path $dotnetRoot 'dotnet.exe') `
      -ArgumentList ($monitorArgs -join ' ') `
      -NoNewWindow -PassThru `
      -RedirectStandardOutput (Join-Path $LogDir "resource-usage$suffix.log") `
      -RedirectStandardError (Join-Path $LogDir "resource-usage$suffix.err.log")
    $script:resourceMonitorState = $state
  }
  catch {
    Write-Host "Failed to start the resource monitor: $_"
  }
}

function Stop-ResourceMonitor {
  $state = $script:resourceMonitorState
  if (-not $state) {
    return
  }

  $script:resourceMonitorState = $null
  try {
    New-Item -ItemType File -Force $state.StopFile | Out-Null

    # Wait for the monitor to write its summary. ExitWithExitCode might already have killed the 'dotnet run'
    # launcher, so also wait for the monitor process itself, which deletes its PID file when it's done.
    $monitorPid = $null
    for ($i = 0; $i -lt 100; $i++) {
      if (-not $monitorPid -and (Test-Path $state.PidFile)) {
        $monitorPid = (Get-Content -Raw -ErrorAction SilentlyContinue $state.PidFile) -as [int]
      }

      $monitorRunning = $monitorPid -and (Test-Path $state.PidFile) -and (Get-Process -Id $monitorPid -ErrorAction SilentlyContinue)
      if ($state.Process.HasExited -and -not $monitorRunning) {
        break
      }

      Start-Sleep -Milliseconds 200
    }

    if (Test-Path $state.SummaryFile) {
      Write-Host ''
      Get-Content $state.SummaryFile | Write-Host
    }

    Remove-Item -Force -ErrorAction SilentlyContinue $state.StopFile
  }
  catch {
    Write-Host "Failed to stop the resource monitor: $_"
  }
}

# ExitWithExitCode stops all 'dotnet' processes when -prepareMachine is set, which on Windows also kills the monitor
# (it's in the 'dotnet run' launcher's job object). Stop the monitor first so that it can write its summary.
${function:ExitWithExitCodeCore} = ${function:ExitWithExitCode}
function ExitWithExitCode([int] $exitCode) {
  Stop-ResourceMonitor
  ExitWithExitCodeCore $exitCode
}

function Build {
  Start-ResourceMonitor

  $toolsetBuildProj = InitializeToolset

  $bl = if ($binaryLog) { '/bl:' + (Join-Path $LogDir 'Build.binlog') } else { '' }
  $check = if ($buildCheck) { '/check' } else { '' }

  MSBuild $toolsetBuildProj `
    $bl `
    $check `
    "-tl:off" `
    @actions `
    @properties `
    @arguments
}

try {
  if ($clean) {
    if (Test-Path $ArtifactsDir) {
      Remove-Item -Recurse -Force $ArtifactsDir
      Write-Host 'Artifacts directory deleted.'
    }
    exit 0
  }

  if ($ci) {
    if (-not $excludeCIBinarylog) {
      $binaryLog = $true
    }
    # Node reuse isn't used on CI unless it was explicitly requested via -nodeReuse.
    if (-not $PSBoundParameters.ContainsKey('nodeReuse')) {
      $nodeReuse = $false
    }
  }

  Build
}
catch {
  Write-Host $_.ScriptStackTrace
  Write-PipelineTelemetryError -Category 'Build' -Message $_
  ExitWithExitCode 1
}
finally {
  Stop-ResourceMonitor
}

ExitWithExitCode 0
