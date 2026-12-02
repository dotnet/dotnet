<#
.SYNOPSIS
Writes a GitHub Actions job summary and error annotations from VSTest TRX files.

.PARAMETER Path
Directory to search recursively for *.trx files.

.PARAMETER MaxFailuresToShow
Maximum number of failed tests to include in the job summary.
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$Path,
    [int]$MaxFailuresToShow = 50
)

$ErrorActionPreference = 'Stop'

$Namespace = @{ t = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010' }

$trxFiles = @(Get-ChildItem -Path $Path -Filter *.trx -Recurse -ErrorAction Ignore)
if ($trxFiles.Count -eq 0) {
    Write-Host "No TRX files found under '$Path'"
    return
}

$InvariantCulture = [System.Globalization.CultureInfo]::InvariantCulture

function Format-Count([int]$Value) {
    $Value.ToString('N0', $InvariantCulture)
}

function Format-Duration([TimeSpan]$Value) {
    if ($Value.TotalHours -ge 1) {
        '{0}h {1}m' -f [int][Math]::Floor($Value.TotalHours), $Value.Minutes
    } elseif ($Value.TotalMinutes -ge 1) {
        '{0}m {1}s' -f $Value.Minutes, $Value.Seconds
    } else {
        [Math]::Floor($Value.TotalSeconds).ToString('0', $InvariantCulture) + 's'
    }
}

$results = @()
$runErrors = @()
$runStart = $null
$runFinish = $null
foreach ($trx in $trxFiles) {
    [xml]$xml = Get-Content -LiteralPath $trx.FullName -Raw

    $times = (Select-Xml -Xml $xml -XPath '//t:Times' -Namespace $Namespace | Select-Object -First 1).Node
    if ($times -and $times.start -and $times.finish) {
        $start = [DateTimeOffset]::Parse($times.start, $InvariantCulture)
        $finish = [DateTimeOffset]::Parse($times.finish, $InvariantCulture)
        if (-not $runStart -or $start -lt $runStart) { $runStart = $start }
        if (-not $runFinish -or $finish -gt $runFinish) { $runFinish = $finish }
    }

    # Run-level errors, such as a crashed or hung test host, are only recorded here and not as failed results.
    # xUnit's [FAIL] console lines are also recorded as errors, so only keep the abort messages.
    foreach ($runInfo in (Select-Xml -Xml $xml -XPath "//t:ResultSummary/t:RunInfos/t:RunInfo[@outcome='Error']" -Namespace $Namespace).Node) {
        if ([string]$runInfo.Text -match 'test run was aborted') {
            $runErrors += [string]$runInfo.Text
        }
    }

    $assemblyByTestId = @{}
    foreach ($test in (Select-Xml -Xml $xml -XPath '//t:TestDefinitions/t:UnitTest' -Namespace $Namespace).Node) {
        $assemblyByTestId[$test.id] = Split-Path -Leaf $test.TestMethod.codeBase
    }

    foreach ($result in (Select-Xml -Xml $xml -XPath '//t:Results/t:UnitTestResult' -Namespace $Namespace).Node) {
        $duration = [TimeSpan]::Zero
        if ($result.duration) {
            [void][TimeSpan]::TryParse($result.duration, $InvariantCulture, [ref]$duration)
        }

        $results += [pscustomobject]@{
            Assembly   = $assemblyByTestId[$result.testId]
            Name       = $result.testName
            Outcome    = $result.outcome
            Duration   = $duration
            Message    = $result.Output.ErrorInfo.Message
            StackTrace = $result.Output.ErrorInfo.StackTrace
        }
    }
}

$failures = @($results | Where-Object Outcome -eq 'Failed')

$summary = [System.Text.StringBuilder]::new()
$hasErrors = $failures.Count -gt 0 -or $runErrors.Count -gt 0
$icon = if ($hasErrors) { ':x:' } else { ':white_check_mark:' }
$elapsed = if ($runStart -and $runFinish) { Format-Duration ($runFinish - $runStart) } else { 'unavailable' }
$status = if ($failures.Count -gt 0) {
    "$(Format-Count $failures.Count) tests failed"
} elseif ($runErrors.Count -gt 0) {
    'Test run aborted'
} else {
    "$(Format-Count @($results | Where-Object Outcome -eq 'Passed').Count) tests passed"
}
[void]$summary.AppendLine("## $icon $status, duration $elapsed")
[void]$summary.AppendLine()

$rows = @()
foreach ($group in $results | Group-Object Assembly | Sort-Object Name) {
    $passed = @($group.Group | Where-Object Outcome -eq 'Passed').Count
    $failed = @($group.Group | Where-Object Outcome -eq 'Failed').Count
    $rows += [pscustomobject]@{
        Assembly = $group.Name
        Passed   = $passed
        Failed   = $failed
        Skipped  = $group.Count - $passed - $failed
        Total    = $group.Count
        Duration = [TimeSpan]::FromTicks(($group.Group | ForEach-Object { $_.Duration.Ticks } | Measure-Object -Sum).Sum)
    }
}
$totalCount = ($rows | Measure-Object Total -Sum).Sum
$totalSkipped = ($rows | Measure-Object Skipped -Sum).Sum
$totalDuration = [TimeSpan]::FromTicks(($rows | ForEach-Object { $_.Duration.Ticks } | Measure-Object -Sum).Sum)

foreach ($runError in $runErrors) {
    [void]$summary.AppendLine("> [!CAUTION]")
    [void]$summary.AppendLine("> $($runError -replace "`r?`n", ' ')")
    [void]$summary.AppendLine()
}

if ($hasErrors) {
    [void]$summary.AppendLine('| Assembly | Passed | Failed | Skipped | Total | Duration |')
    [void]$summary.AppendLine('|---|---:|---:|---:|---:|---:|')
    foreach ($row in $rows) {
        [void]$summary.AppendLine("| $($row.Assembly) | $(Format-Count $row.Passed) | $(Format-Count $row.Failed) | $(Format-Count $row.Skipped) | $(Format-Count $row.Total) | $(Format-Duration $row.Duration) |")
    }
    $totalPassed = ($rows | Measure-Object Passed -Sum).Sum
    [void]$summary.AppendLine("| **Total** | **$(Format-Count $totalPassed)** | **$(Format-Count $failures.Count)** | **$(Format-Count $totalSkipped)** | **$(Format-Count $totalCount)** | **$(Format-Duration $totalDuration)** |")
    [void]$summary.AppendLine()
}
foreach ($failure in $failures | Select-Object -First $MaxFailuresToShow) {
    [void]$summary.AppendLine("<details><summary>:x: $([System.Net.WebUtility]::HtmlEncode($failure.Name))</summary>")
    [void]$summary.AppendLine()
    [void]$summary.AppendLine('```text')
    [void]$summary.AppendLine($failure.Message)
    [void]$summary.AppendLine()
    [void]$summary.AppendLine($failure.StackTrace)
    [void]$summary.AppendLine('```')
    [void]$summary.AppendLine('</details>')
    [void]$summary.AppendLine()
}
if ($failures.Count -gt $MaxFailuresToShow) {
    [void]$summary.AppendLine("_...and $(Format-Count ($failures.Count - $MaxFailuresToShow)) more failures; see the test results artifact._")
}

if ($env:GITHUB_STEP_SUMMARY) {
    [System.IO.File]::AppendAllText($env:GITHUB_STEP_SUMMARY, $summary.ToString(), [System.Text.UTF8Encoding]::new($false))
} else {
    Write-Host $summary.ToString()
}

function Format-Data([string]$Value) {
    $Value -replace '%', '%25' -replace "`r", '%0D' -replace "`n", '%0A'
}

function Format-Property([string]$Value) {
    (Format-Data $Value) -replace ':', '%3A' -replace ',', '%2C'
}

foreach ($runError in $runErrors) {
    Write-Host "::error title=Test run error::$(Format-Data $runError)"
}

foreach ($failure in $failures) {
    $properties = @()

    # Attach the annotation to the first stack frame that is inside the repository, if any.
    foreach ($match in [regex]::Matches([string]$failure.StackTrace, ' in (?<file>.+?):line (?<line>\d+)')) {
        $file = $match.Groups['file'].Value
        if ($env:GITHUB_WORKSPACE -and $file.StartsWith($env:GITHUB_WORKSPACE, [System.StringComparison]::OrdinalIgnoreCase)) {
            $relativePath = [System.IO.Path]::GetRelativePath($env:GITHUB_WORKSPACE, $file) -replace '\\', '/'
            $properties += "file=$(Format-Property $relativePath)", "line=$($match.Groups['line'].Value)"
            break
        }
    }

    $properties += "title=$(Format-Property $failure.Name)"
    Write-Host "::error $($properties -join ',')::$(Format-Data $failure.Message)"
}
