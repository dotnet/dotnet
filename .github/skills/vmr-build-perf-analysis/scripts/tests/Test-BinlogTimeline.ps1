$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$temp = Join-Path ([IO.Path]::GetTempPath()) ("binlog-timeline-test-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    Copy-Item (Join-Path $PSScriptRoot '../binlog-timeline.cs') $temp
    Set-Content -Path (Join-Path $temp 'fixture.proj') -Value '<Project><Target Name="Build"><Message Text="fixture" /></Target></Project>'
    Push-Location $temp
    try {
        & dotnet msbuild fixture.proj -t:Build -bl:fixture.binlog -nologo
        if ($LASTEXITCODE -ne 0) { throw 'Failed to create binlog fixture.' }
        $baseline = & dotnet run --file binlog-timeline.cs -- fixture.binlog
        if ($LASTEXITCODE -ne 0) { throw 'Failed to read binlog fixture.' }
        $startLine = $baseline | Where-Object { $_ -match 'UTC: (\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)' }
        if (-not $startLine) { throw 'Missing build start.' }
        $null = $startLine -match 'UTC: (\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)'
        $start = [DateTime]::ParseExact($Matches[1], 'yyyy-MM-dd HH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
        $samples = @(
            @{ type = 'start'; ts = $start.ToString('yyyy-MM-ddTHH:mm:ssZ') },
            @{ type = 'sample'; ts = $start.AddSeconds(10).ToString('yyyy-MM-ddTHH:mm:ssZ'); interval_s = 10; cpu_busy_pct = 20 },
            @{ type = 'sample'; ts = $start.AddSeconds(20).ToString('yyyy-MM-ddTHH:mm:ssZ'); interval_s = 10; cpu_busy_pct = 40; groups = @{ runtime = @{ cpu_cores = 4 } } },
            @{ type = 'sample'; ts = $start.AddSeconds(30).ToString('yyyy-MM-ddTHH:mm:ssZ'); interval_s = 10; cpu_busy_pct = 60; groups = @{} },
            @{ type = 'sample'; ts = $start.AddSeconds(40).ToString('yyyy-MM-ddTHH:mm:ssZ'); interval_s = 10; groups = @{ runtime = @{ cpu_cores = 2; job_cpu_cores = 6 } } },
            @{ type = 'sample'; ts = $start.AddSeconds(50).ToString('yyyy-MM-ddTHH:mm:ssZ'); interval_s = 10; cpu_busy_pct = 80; groups = @{ runtime = @{} } },
            @{ type = 'sample'; ts = $start.AddSeconds(60).ToString('yyyy-MM-ddTHH:mm:ssZ'); interval_s = 10 }
        )
        $samples | ForEach-Object { ConvertTo-Json -InputObject $_ -Depth 5 -Compress } | Set-Content monitor.jsonl

        foreach ($case in @(
            @{ from = 1; to = 9; expected = '20%\s+-' },
            @{ from = 11; to = 19; expected = '40%\s+4\.0c' },
            @{ from = 21; to = 29; expected = '60%\s+0\.0c' },
            @{ from = 31; to = 39; expected = '-\s+6\.0c' },
            @{ from = 41; to = 49; expected = '80%\s+-' },
            @{ from = 51; to = 59; expected = '-\s+-' },
            @{ from = 61; to = 69; expected = '-\s+-' },
            @{ from = 1; to = 19; expected = '(30|31)%\s+4\.0c' },
            @{ from = 11; to = 29; expected = '(50|51)%\s+(1\.[89]|2\.0)c' }
        )) {
            $output = & dotnet run --file binlog-timeline.cs -- fixture.binlog --monitor monitor.jsonl --group runtime --from $case.from --to $case.to --bucket 100
            if ($LASTEXITCODE -ne 0 -or -not ($output -match "^\s*$($case.from)\s+\S+\s+$($case.expected)(\s|$)")) {
                throw "Unexpected overlay for $($case.from)-$($case.to): $($output -join "`n")"
            }
        }
        'Timeline overlay tests passed.'
    }
    finally { Pop-Location }
}
finally { Remove-Item -Recurse -Force $temp }
