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

        # Two projects that wait at the same time, so the wall-clock time has to be shorter than the total.
        Set-Content -Path (Join-Path $temp 'wait.proj') -Value @"
<Project>
  <Target Name="Build">
    <Exec Command="ping -n 6 127.0.0.1 > nul" Condition="'`$(OS)' == 'Windows_NT'" />
    <Exec Command="sleep 5" Condition="'`$(OS)' != 'Windows_NT'" />
    <Message Text="waited in `$(Id)" />
  </Target>
</Project>
"@
        Set-Content -Path (Join-Path $temp 'parallel.proj') -Value @"
<Project>
  <ItemGroup>
    <Wait Include="wait.proj" AdditionalProperties="Id=1" />
    <Wait Include="wait.proj" AdditionalProperties="Id=2" />
  </ItemGroup>
  <Target Name="Build"><MSBuild Projects="@(Wait)" BuildInParallel="true" /></Target>
</Project>
"@
        & dotnet msbuild parallel.proj -t:Build -m:2 -bl:parallel.binlog -nologo -nodeReuse:false
        if ($LASTEXITCODE -ne 0) { throw 'Failed to create the parallel binlog fixture.' }
        $output = & dotnet run --file binlog-timeline.cs -- parallel.binlog --task-totals exec,Csc --messages 'WAITED in \d'
        if ($LASTEXITCODE -ne 0) { throw 'Failed to read the parallel binlog fixture.' }
        $totals = $output | Where-Object { $_ -match '^\s*2\s+(\d+)\s+(\d+)\s+exec$' }
        if (-not $totals) { throw "Missing task totals: $($output -join "`n")" }
        $null = $totals -match '^\s*2\s+(\d+)\s+(\d+)\s+exec$'
        if ([int]$Matches[1] -lt 9 -or [int]$Matches[2] -ge [int]$Matches[1]) { throw "Unexpected task totals: $totals" }
        if (-not ($output -match '^\s*0\s+0\s+0\s+Csc$')) { throw 'A task that never ran should have zero runs.' }
        foreach ($id in 1, 2) {
            if (@($output -match "^\s*\d+\s+waited in $id$").Count -ne 1) { throw "Missing message of project ${id}: $($output -join "`n")" }
        }
        'Task total and message tests passed.'
    }
    finally { Pop-Location }
}
finally { Remove-Item -Recurse -Force $temp }
