[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('Collect', 'Select')]
    [string]$Mode,

    [Parameter(Mandatory)]
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

function Write-FullRunWarning([string]$Message) {
    Write-Host "##vso[task.logissue type=warning]$Message Running the full AdapterUtilities unit tests."
}

$repository = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $repository

if ($Mode -eq 'Select') {
    if ([string]::IsNullOrWhiteSpace($env:CTS_ACCESSTOKEN)) {
        Write-FullRunWarning 'No build token is available to read affected-test maps.'
        exit 0
    }

    $shallow = git rev-parse --is-shallow-repository
    if ($LASTEXITCODE -ne 0) {
        Write-FullRunWarning 'Could not inspect Git history.'
        exit 0
    }

    $fetchArguments = @('--no-tags', '--no-recurse-submodules')
    if ($shallow -eq 'true') {
        $fetchArguments += '--unshallow'
    }

    git fetch @fetchArguments origin '+refs/heads/main:refs/remotes/origin/main'
    if ($LASTEXITCODE -ne 0) {
        Write-FullRunWarning 'Could not fetch the affected-test baseline.'
        exit 0
    }

    $baseline = git merge-base HEAD refs/remotes/origin/main
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($baseline)) {
        Write-FullRunWarning 'No common main baseline is available.'
        exit 0
    }
}

$env:DOTNET_ROOT = Join-Path $repository '.dotnet'
$dotnet = Join-Path $env:DOTNET_ROOT 'dotnet.exe'
$project = 'Microsoft.TestPlatform.AdapterUtilities.UnitTests'
$output = Join-Path $repository "artifacts\bin\$project\$Configuration"
$modules = @(
    if (Test-Path -LiteralPath $output) {
        Get-ChildItem -LiteralPath $output -Directory | ForEach-Object {
            $module = Join-Path $_.FullName "$project.exe"
            if ((Test-Path -LiteralPath $module) -and (Test-Path -LiteralPath (Join-Path $_.FullName "$project.runtimeconfig.json"))) {
                $module
            }
        }
    }
)

if ($modules.Count -ne 1 -or -not (Test-Path -LiteralPath $dotnet)) {
    $message = "Could not locate the bootstrapped SDK and exactly one modern .NET $project executable in '$output'."
    if ($Mode -eq 'Select') {
        Write-FullRunWarning $message
        exit 0
    }

    throw $message
}

$moduleDirectory = Split-Path -Parent $modules[0]
$arguments = @('test', '--root-directory', $moduleDirectory, '--test-modules', "$project.exe", '--no-build')

if ($Mode -eq 'Collect') {
    & $dotnet @arguments --collect-test-map
    exit $LASTEXITCODE
}

# Keep partial results outside Arcade's publish directory until we know whether to fall back.
$staging = Join-Path ([IO.Path]::GetTempPath()) "vstest-affected-$([guid]::NewGuid())"
New-Item -ItemType Directory -Path $staging | Out-Null
try {
    & $dotnet @arguments --affected-tests --report-trx --results-directory $staging
    $testExitCode = $LASTEXITCODE
    # A testhost crash (7) is a test failure, not a reason to retry the module.
    if ($testExitCode -notin 0, 2, 3, 7, 8, 13, 130) {
        Write-FullRunWarning "Affected-test selection failed (exit $testExitCode)."
        exit 0
    }

    $results = Join-Path $repository "artifacts\TestResults\$Configuration"
    New-Item -ItemType Directory -Path $results -Force | Out-Null
    Get-ChildItem -LiteralPath $staging -Filter '*.trx' -File -Recurse | Move-Item -Destination $results
    if ($testExitCode -ne 130) {
        Write-Host '##vso[task.setvariable variable=AffectedTestsHandled]true'
    }

    exit $testExitCode
}
finally {
    Remove-Item -LiteralPath $staging -Recurse
}
