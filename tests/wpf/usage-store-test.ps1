$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
. (Join-Path $repo 'app\UsageStore.ps1')
$fixturePricing = Join-Path $repo 'fixtures\usage-store\pricing.synthetic.json'
$temp = Join-Path ([IO.Path]::GetTempPath()) ('wb-usage-test-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($temp) | Out-Null
$db = Join-Path $temp 'synthetic.sqlite'
$fork = Join-Path $temp 'fork.sqlite'
$failures = New-Object 'System.Collections.Generic.List[string]'
function Assert-True([bool]$Value,[string]$Message) { if (-not $Value) { $failures.Add($Message) } }
function Assert-Equal($Actual,$Expected,[string]$Message) { if ($Actual -ne $Expected) { $failures.Add("$Message (actual=$Actual expected=$Expected)") } }
try {
    $now = [DateTimeOffset]::new(2026,12,13,12,0,0,[TimeSpan]::Zero)
    $rows = @(
        [pscustomobject]@{Id='a';SessionId='sess-a';TimestampUtc='2026-12-13T10:00:00Z';Model='fixture-model';InputTokens=100;OutputTokens=20;CacheWriteTokens=10;CacheReadTokens=30;CacheWrite1hTokens=5;StopReason=$null;CacheBreakdownKnown=$true;IsFinal=$false},
        [pscustomobject]@{Id='b';SessionId='sess-b';TimestampUtc='2026-12-12T10:00:00Z';Model='fixture-model';InputTokens=10;OutputTokens=2;CacheWriteTokens=0;CacheReadTokens=0;CacheWrite1hTokens=$null;StopReason='end_turn';CacheBreakdownKnown=$false;IsFinal=$true},
        [pscustomobject]@{Id='d';SessionId='sess-d';TimestampUtc='2026-12-11T10:00:00Z';Model='unknown-model';InputTokens=0;OutputTokens=0;CacheWriteTokens=0;CacheReadTokens=0;CacheWrite1hTokens=$null;StopReason='end_turn';CacheBreakdownKnown=$true;IsFinal=$true},
        [pscustomobject]@{Id='c';SessionId='sess-c';TimestampUtc='2026-12-01T10:00:00Z';Model='fixture-model';InputTokens=1;OutputTokens=1;CacheWriteTokens=0;CacheReadTokens=0;CacheWrite1hTokens=0;StopReason='old';CacheBreakdownKnown=$true;IsFinal=$true}
    )
    $cursors = @{([IO.Path]::GetFullPath((Join-Path $temp 'source'))) = @{offset=7;opaque='keep';nested=@{v=1}}}
    $empty = Get-WbUsageView -DbPath (Join-Path $temp 'empty.sqlite') -Range 7d -Now $now
    Assert-Equal $empty.Summary.RequestCount 0 'empty summary count is zero'
    Assert-Equal $empty.Summary.TotalTokens 0 'empty summary tokens are zero'
    Assert-Equal $empty.Summary.CostUsd ([decimal]0) 'empty priced range cost is zero'
    Assert-Equal $empty.Series[0].TotalTokens 0 'empty series tokens are zero'
    Save-WbUsageClaudeScan -DbPath $db -Rows $rows -Cursors $cursors
    Save-WbUsageClaudeScan -DbPath $db -Rows @([pscustomobject]@{Id='a';SessionId='sess-a';TimestampUtc='2026-12-13T10:00:00Z';Model='fixture-model';InputTokens=100;OutputTokens=20;CacheWriteTokens=10;CacheReadTokens=30;CacheWrite1hTokens=5;StopReason='tool_use';CacheBreakdownKnown=$true;IsFinal=$true}) -Cursors @{}
    Save-WbUsageClaudeScan -DbPath $db -Rows @([pscustomobject]@{Id='a';SessionId='sess-a';TimestampUtc='2026-12-13T09:00:00Z';Model='changed-model';InputTokens=1;OutputTokens=2;CacheWriteTokens=3;CacheReadTokens=4;CacheWrite1hTokens=0;StopReason=$null;CacheBreakdownKnown=$false;IsFinal=$false}) -Cursors @{}
    $cursorOnlyPath=Join-Path $temp 'cursor-only-source'
    Save-WbUsageClaudeScan -DbPath $db -Rows @() -Cursors @{ $cursorOnlyPath = @{offset=99;token='opaque'} }
    $view = Get-WbUsageView -DbPath $db -Range 7d -Now $now -PricingPath $fixturePricing -PageSize 1
    Assert-Equal $view.Summary.RequestCount 3 'date range excludes old row and keeps all in-range rows'
    Assert-Equal $view.Summary.UnpricedCount 2 'unknown pricing and incomplete cache detail are counted'
    Assert-Equal $view.Summary.CostUsd $null 'partial range cost stays unknown when a request is unpriced'
    Assert-Equal $view.Summary.TotalTokens 172 'four token classes aggregate without double-counting 1h subtype'
    Assert-Equal $view.Rows[0].StopReason 'tool_use' 'upsert keeps final stop reason'
    Assert-Equal $view.Rows[0].InputTokens 100 'later provisional row cannot overwrite finalized token counts'
    Assert-Equal $view.Rows[0].TimestampUtc '2026-12-13T10:00:00.0000000Z' 'later provisional row cannot move finalized timestamp'
    Assert-Equal $view.Rows[0].Model 'fixture-model' 'later provisional row cannot replace finalized model'
    Assert-Equal $view.Rows[0].CostUsd ([decimal]0.0004435) 'decimal cost includes 1h cache write premium'
    Assert-True ([Math]::Abs([double]$view.Rows[0].CacheHitRate - 21.428571) -lt 0.001) 'weighted cache hit rate'
    $missingCacheDetail=[pscustomobject]@{model='fixture-model';input_tokens=0;output_tokens=0;cache_write_tokens=100;cache_read_tokens=0;cache_write_1h_tokens=$null;cache_breakdown_known=1}
    Assert-Equal (Get-WbUsageCost $missingCacheDetail (Get-WbUsagePricing $fixturePricing)) $null 'missing 1h cache split is not silently priced at 5m rate'
    $equalTtlPricing=@{'fixture-model'=@{input='2';output='10';cacheWrite='2.5';cacheRead='0.2';cacheWrite1h='2.5'}}
    Assert-True ($null -ne (Get-WbUsageCost $missingCacheDetail $equalTtlPricing)) 'positive aggregate writes with missing TTL remain priced when both TTL rates are equal'
    $zeroWriteDetail=[pscustomobject]@{model='fixture-model';input_tokens=0;output_tokens=0;cache_write_tokens=0;cache_read_tokens=0;cache_write_1h_tokens=$null;cache_breakdown_known=1}
    Assert-Equal (Get-WbUsageCost $zeroWriteDetail (Get-WbUsagePricing $fixturePricing)) ([decimal]0) 'zero aggregate writes are unambiguous without TTL'
    Assert-Equal $view.TotalRows 3 'pagination total is not truncated'
    Assert-Equal $view.Rows.Count 1 'page size limits detail rows'
    $page2=Get-WbUsageView -DbPath $db -Range 7d -Now $now -PricingPath $fixturePricing -Page 2 -PageSize 1
    Assert-Equal $page2.Rows[0].Id 'b' 'SQL offset selects the next ordered detail row'
    $search = Get-WbUsageView -DbPath $db -Range 7d -Search 'sess-b' -Now $now -PricingPath $fixturePricing
    Assert-Equal $search.Summary.RequestCount 3 'search does not change summary count'
    Assert-Equal $search.TotalRows 1 'search affects detail count only'
    Assert-Equal $search.Rows[0].CostUsd $null 'unpriced request cost stays null'
    Assert-Equal $search.Rows[0].CacheHitRate $null 'unknown cache breakdown stays null'
    $idSearch=Get-WbUsageView -DbPath $db -Range 7d -Search 'b' -Now $now -PricingPath $fixturePricing
    Assert-Equal $idSearch.TotalRows 1 'search matches request ID in SQL'
    $filtered=Get-WbUsageView -DbPath $db -Range 7d -Model 'fixture-model' -Now $now -PricingPath $fixturePricing
    Assert-Equal $filtered.Summary.RequestCount 2 'model filter scopes aggregates'
    Assert-True ($filtered.ModelOptions -contains 'unknown-model') 'model options include other models in range'
    $today=Get-WbUsageView -DbPath $db -Range today -Now $now -PricingPath $fixturePricing
    Assert-Equal $today.Series.Count 24 'today series has 24 local hour buckets'
    Assert-Equal $today.Series[0].Label '00:00' 'today series starts at local midnight'
    Assert-Equal $today.Series[23].Label '23:00' 'today series ends at local 23rd hour'
    Assert-Equal (($today.Series | ForEach-Object { $_.RequestCount } | Measure-Object -Sum).Sum) 1 'today hour buckets include each current-day event once'
    Assert-Equal $today.Series[([DateTimeOffset]::Parse('2026-12-13T10:00:00Z').ToLocalTime().Hour)].RequestCount 1 'event is assigned to its local hour'
    $heatmap = Get-WbUsageView -DbPath $db -Range heatmap -Now $now -PricingPath $fixturePricing
    $localToday = $now.ToLocalTime().Date
    $firstDay = $localToday.AddDays(-364 - (([int]$localToday.DayOfWeek + 6) % 7))
    Assert-Equal $heatmap.Series[0].Label ($firstDay.ToString('yyyy-MM-dd')) 'heatmap starts on the first of 53 Mondays'
    Assert-Equal $heatmap.Series[-1].Label ($localToday.ToString('yyyy-MM-dd')) 'heatmap stops on the current local day'
    Assert-Equal (($heatmap.Series | ForEach-Object { $_.RequestCount } | Measure-Object -Sum).Sum) 4 'heatmap includes older requests without duplicating them'
    Assert-Equal (($heatmap.Series | ForEach-Object { $_.TotalTokens } | Measure-Object -Sum).Sum) $heatmap.Summary.TotalTokens 'heatmap and summary token totals match'

    $midnightDb = Join-Path $temp 'heatmap-midnight.sqlite'
    $midnightRows = @(
        @{ Id = 'outside'; LocalTime = $firstDay.AddTicks(-1); Model = 'fixture-model' },
        @{ Id = 'first-day'; LocalTime = $firstDay; Model = 'fixture-model' },
        @{ Id = 'before-midnight'; LocalTime = $localToday.AddTicks(-1); Model = 'fixture-model' },
        @{ Id = 'at-midnight'; LocalTime = $localToday; Model = 'unknown-model' },
        @{ Id = 'after-now'; LocalTime = $now.ToLocalTime().DateTime.AddMinutes(1); Model = 'fixture-model' }
    )
    $boundaryRows = foreach ($event in $midnightRows) {
        [pscustomobject]@{
            Id = $event.Id; SessionId = 'boundary'; Model = $event.Model
            TimestampUtc = ConvertTo-WbUsageLocalBoundary $event.LocalTime
            InputTokens = 10; OutputTokens = 1; CacheWriteTokens = 0; CacheReadTokens = 0
            CacheBreakdownKnown = $true; IsFinal = $true
        }
    }
    Save-WbUsageClaudeScan -DbPath $midnightDb -Rows @($boundaryRows) -Cursors @{}
    $previousDay = $localToday.AddDays(-1)
    $selected = Get-WbUsageView -DbPath $midnightDb -Range heatmap -Now $now -PricingPath $fixturePricing -SelectionStart $previousDay -SelectionEnd $previousDay
    Assert-Equal $selected.Rows[0].Id 'before-midnight' 'selected dates include the final tick and exclude the next local midnight'
    Assert-Equal $selected.TotalRows 1 'date filter precedes pagination'
    Assert-Equal $selected.Summary.TotalTokens 11 'selected day summary matches its request'
    Assert-Equal (($selected.Series | ForEach-Object { $_.RequestCount } | Measure-Object -Sum).Sum) 3 'date selection retains the full heatmap and excludes out-of-window rows'
    Assert-Equal $selected.Series[-1].RequestCount 1 'the midnight event belongs to the next day'
    Assert-Equal $selected.Series[-1].CostUsd $null 'unpriced day remains unknown'
    Assert-True ($selected.ModelOptions -contains 'unknown-model') 'model options cover the whole heatmap'
    $span = Get-WbUsageView -DbPath $midnightDb -Range heatmap -Now $now -PricingPath $fixturePricing -SelectionStart $previousDay -SelectionEnd $localToday -Model 'fixture-model'
    Assert-Equal $span.Summary.RequestCount 1 'the selected span and model intersect'
    Assert-Equal $span.Series[-1].RequestCount 0 'model selection also filters heatmap cells'
    $cursorRead = Get-WbUsageCursors -DbPath $db
    Assert-Equal $cursorRead.Count 2 'both sync cursors persisted'
    Assert-Equal $cursorRead[([IO.Path]::GetFullPath((Join-Path $temp 'source')))].offset 7 'opaque cursor round trips'
    Assert-Equal $cursorRead[[IO.Path]::GetFullPath($cursorOnlyPath)].offset 99 'empty Rows still commits cursor-only sync'
    Save-WbUsageTraeSnapshot -DbPath $db -Snapshot @{CapturedUtc=$now;Unit='synthetic-units';Total='100';Used='31';PeriodStart='opaque-start';PeriodEnd='opaque-end';ResetText='opaque reset';Source='official_import'}
    Save-WbUsageTraeSnapshot -DbPath $db -Snapshot @{CapturedUtc=$now.AddMinutes(1);Unit='credits';Total='9';Used='3'}
    $snap = Get-WbUsageTraeSnapshot -DbPath $db
    Assert-Equal $snap.Unit 'credits' 'latest Trae snapshot returned without interpreting units'
    Assert-Equal $snap.Source 'manual' 'snapshot source defaults to manual'
    [IO.File]::Copy($db,$fork,$true)
    Save-WbUsageClaudeScan -DbPath $fork -Rows @([pscustomobject]@{Id='fork-only';SessionId='s';TimestampUtc='2026-12-13T11:00:00Z';Model='unknown-model';InputTokens=0;OutputTokens=0;CacheWriteTokens=0;CacheReadTokens=0}) -Cursors @{}
    $baseCheck = Get-WbUsageView -DbPath $db -Range 7d -Now $now
    $forkCheck = Get-WbUsageView -DbPath $fork -Range 7d -Now $now
    Assert-Equal $baseCheck.Summary.RequestCount 3 'fork writes do not affect original database'
    Assert-Equal $forkCheck.Summary.RequestCount 4 'fork database accepts isolated synthetic write'
    $safe = [pscustomobject]@{Id="x'); DROP TABLE usage_events;--";SessionId='quoted';TimestampUtc='2026-12-13T09:00:00Z';Model='unknown-model';InputTokens=1;OutputTokens=0;CacheWriteTokens=0;CacheReadTokens=0}
    Save-WbUsageClaudeScan -DbPath $db -Rows @($safe) -Cursors @{}
    Assert-Equal (Get-WbUsageView -DbPath $db -Range today -Now $now).Summary.RequestCount 2 'bound SQL values remain data'

    $provisional=[pscustomobject]@{Id='canonical';SessionId='provisional';TimestampUtc='2026-12-13T08:00:00Z';Model='provisional-model';InputTokens=100;OutputTokens=100;CacheWriteTokens=0;CacheReadTokens=0;CacheWrite1hTokens=$null;StopReason=$null;CacheBreakdownKnown=$true;IsFinal=$false}
    $final=[pscustomobject]@{Id='canonical';SessionId='final';TimestampUtc='2026-12-13T09:00:00Z';Model='final-model';InputTokens=0;OutputTokens=2;CacheWriteTokens=0;CacheReadTokens=0;CacheWrite1hTokens=$null;StopReason='end_turn';CacheBreakdownKnown=$true;IsFinal=$true}
    foreach($order in @('provisional-first','final-first')){
        $canonicalDb=Join-Path $temp ($order+'.sqlite')
        if($order -eq 'provisional-first'){$sequence=@($provisional,$final)}else{$sequence=@($final,$provisional)}
        foreach($candidate in $sequence){Save-WbUsageClaudeScan -DbPath $canonicalDb -Rows @($candidate) -Cursors @{} }
        $canonicalView=Get-WbUsageView -DbPath $canonicalDb -Range 7d -Now $now
        Assert-Equal $canonicalView.Rows[0].Model 'final-model' "${order}: final always beats provisional"
        Assert-Equal $canonicalView.Rows[0].OutputTokens 2 "${order}: winner fields are stored together"
    }
    $sameClassA=[pscustomobject]@{Id='same';SessionId='large-input';TimestampUtc='2026-12-13T08:00:00Z';Model='a';InputTokens=100;OutputTokens=1;CacheWriteTokens=0;CacheReadTokens=0;CacheWrite1hTokens=$null;CacheBreakdownKnown=$true;IsFinal=$false}
    $sameClassB=[pscustomobject]@{Id='same';SessionId='large-output';TimestampUtc='2026-12-13T09:00:00Z';Model='b';InputTokens=0;OutputTokens=2;CacheWriteTokens=0;CacheReadTokens=0;CacheWrite1hTokens=$null;CacheBreakdownKnown=$false;IsFinal=$false}
    foreach($order in @('a-first','b-first')){
        $canonicalDb=Join-Path $temp ($order+'.sqlite'); $sequence=if($order -eq 'a-first'){@($sameClassA,$sameClassB)}else{@($sameClassB,$sameClassA)}
        foreach($candidate in $sequence){Save-WbUsageClaudeScan -DbPath $canonicalDb -Rows @($candidate) -Cursors @{} }
        $canonicalView=Get-WbUsageView -DbPath $canonicalDb -Range 7d -Now $now
        Assert-Equal $canonicalView.Rows[0].Model 'b' "${order}: same class winner uses strict greater OutputTokens, not token sum"
        Assert-Equal $canonicalView.Rows[0].CacheHitRate $null "${order}: knownness follows winning counters"
    }
    $enrichDb=Join-Path $temp 'cache-enrich.sqlite'
    $incomplete=[pscustomobject]@{Id='enrich';SessionId='original-session';TimestampUtc='2026-12-13T07:00:00Z';Model='fixture-model';InputTokens=11;OutputTokens=7;CacheWriteTokens=4;CacheReadTokens=6;CacheWrite1hTokens=$null;StopReason='end_turn';CacheBreakdownKnown=$false;IsFinal=$true}
    $complete=[pscustomobject]@{Id='enrich';SessionId='replacement-session';TimestampUtc='2026-12-13T09:00:00Z';Model='changed-model';InputTokens=99;OutputTokens=7;CacheWriteTokens=4;CacheReadTokens=6;CacheWrite1hTokens=2;StopReason=$null;CacheBreakdownKnown=$true;IsFinal=$true}
    Save-WbUsageClaudeScan -DbPath $enrichDb -Rows @($incomplete) -Cursors @{}
    Save-WbUsageClaudeScan -DbPath $enrichDb -Rows @($complete) -Cursors @{}
    $enriched=Get-WbUsageView -DbPath $enrichDb -Range today -Now $now -PricingPath $fixturePricing
    Assert-Equal $enriched.Rows[0].InputTokens 11 'cache enrichment does not replace winner input tokens'
    Assert-Equal $enriched.Rows[0].Model 'fixture-model' 'cache enrichment does not replace winner model'
    Assert-Equal $enriched.Rows[0].TimestampUtc '2026-12-13T07:00:00.0000000Z' 'cache enrichment does not replace winner timing'
    Assert-True ($null -ne $enriched.Rows[0].CacheHitRate) 'matching aggregate cache counters enrich knownness'
    $enrichedStored=@(Invoke-WbUsageQuery $enrichDb 'SELECT cache_breakdown_known,cache_write_tokens,cache_read_tokens,cache_write_1h_tokens FROM usage_events WHERE id=?' @('enrich'))[0]
    Assert-Equal $enrichedStored['cache_write_1h_tokens'] 2 'exact new TTL fact fills missing TTL'

    $knownDb=Join-Path $temp 'known-protect.sqlite'; $knownInitial=[pscustomobject]@{Id='known';SessionId='winner';TimestampUtc='2026-12-13T07:00:00Z';Model='fixture-model';InputTokens=5;OutputTokens=7;CacheWriteTokens=4;CacheReadTokens=6;CacheWrite1hTokens=1;StopReason='end_turn';CacheBreakdownKnown=$true;IsFinal=$true}
    $unknownConflict=[pscustomobject]@{Id='known';SessionId='loser';TimestampUtc='2026-12-13T09:00:00Z';Model='conflicting';InputTokens=50;OutputTokens=7;CacheWriteTokens=40;CacheReadTokens=60;CacheWrite1hTokens=$null;StopReason=$null;CacheBreakdownKnown=$false;IsFinal=$true}
    Save-WbUsageClaudeScan -DbPath $knownDb -Rows @($knownInitial) -Cursors @{}; Save-WbUsageClaudeScan -DbPath $knownDb -Rows @($unknownConflict) -Cursors @{}
    $knownStored=@(Invoke-WbUsageQuery $knownDb 'SELECT model,input_tokens,cache_write_tokens,cache_read_tokens,cache_write_1h_tokens,cache_breakdown_known FROM usage_events WHERE id=?' @('known'))[0]
    Assert-Equal $knownStored['model'] 'fixture-model' 'unknown/conflicting equal-rank cache row cannot replace known winner'
    Assert-Equal $knownStored['cache_write_tokens'] 4 'known cache counters survive conflict'
    Assert-Equal $knownStored['cache_write_1h_tokens'] 1 'known TTL survives unknown conflict'
    Assert-Equal $knownStored['cache_breakdown_known'] 1 'known flag is never downgraded'

    $conflictDb=Join-Path $temp 'cache-conflict.sqlite'; Save-WbUsageClaudeScan -DbPath $conflictDb -Rows @($incomplete) -Cursors @{}
    $mismatched=[pscustomobject]@{Id='enrich';SessionId='mismatch';TimestampUtc='2026-12-13T09:00:00Z';Model='other';InputTokens=11;OutputTokens=7;CacheWriteTokens=5;CacheReadTokens=6;CacheWrite1hTokens=2;StopReason=$null;CacheBreakdownKnown=$true;IsFinal=$true}
    Save-WbUsageClaudeScan -DbPath $conflictDb -Rows @($mismatched) -Cursors @{}
    $conflictStored=@(Invoke-WbUsageQuery $conflictDb 'SELECT cache_write_tokens,cache_read_tokens,cache_write_1h_tokens,cache_breakdown_known FROM usage_events WHERE id=?' @('enrich'))[0]
    Assert-Equal $conflictStored['cache_breakdown_known'] 0 'different cache counters do not enrich unknown facts'
    Assert-Equal $conflictStored['cache_write_tokens'] 4 'different cache counters do not replace row winner'
    $badNumeric=[pscustomobject]@{Id='bad';SessionId='s';TimestampUtc='2026-12-13T08:00:00Z';Model='m';InputTokens=1.5;OutputTokens=1;CacheWriteTokens=0;CacheReadTokens=0}
    $rejected=$false; try { Save-WbUsageClaudeScan -DbPath $db -Rows @($badNumeric) -Cursors @{} } catch { $rejected=$true }
    Assert-True $rejected 'store rejects fractional token counts with the same strict numeric contract'

    function Invoke-UsageStoreProbe([string]$StoreScriptPath, [string]$ProbeDbPath) {
        $probeScript = @"
`$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new(`$false)
`$sw = [Diagnostics.Stopwatch]::StartNew()
. '$($StoreScriptPath.Replace("'", "''"))'
`$t0 = `$sw.Elapsed.TotalMilliseconds
Initialize-WbUsageNative
`$t1 = `$sw.Elapsed.TotalMilliseconds
Initialize-WbUsageDb '$($ProbeDbPath.Replace("'", "''"))'
`$rows = @(Invoke-WbUsageQuery '$($ProbeDbPath.Replace("'", "''"))' "SELECT name FROM sqlite_master WHERE type='table' AND name=?" @('usage_schema_v1'))
`$t2 = `$sw.Elapsed.TotalMilliseconds
`$loc = [string]([WbUsageSqlite].Assembly.Location)
`$tbl = if (`$rows.Count -gt 0) { [string]`$rows[0]['name'] } else { '' }
Write-Output ('PROBE_JSON:' + (@{ Location = `$loc; Table = `$tbl; InitMs = [Math]::Round(`$t1 - `$t0, 2); FirstQueryMs = [Math]::Round(`$t2 - `$t1, 2) } | ConvertTo-Json -Compress))
"@
        $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($probeScript))
        $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $psExe
        $psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -EncodedCommand $encoded"
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.RedirectStandardInput = $true
        $utf8 = New-Object System.Text.UTF8Encoding($false)
        $psi.StandardOutputEncoding = $utf8
        $psi.StandardErrorEncoding = $utf8
        $proc = [System.Diagnostics.Process]::Start($psi)
        $proc.StandardInput.Close()
        $stdout = $proc.StandardOutput.ReadToEnd()
        $stderr = $proc.StandardError.ReadToEnd()
        $proc.WaitForExit()
        if ($proc.ExitCode -ne 0) { throw "probe subprocess failed (exit=$($proc.ExitCode)): $stderr $stdout" }
        $line = ($stdout -split "`r?`n" | Where-Object { $_ -like 'PROBE_JSON:*' } | Select-Object -Last 1)
        if (-not $line) { throw "probe subprocess missing PROBE_JSON output: $stdout $stderr" }
        return ($line.Substring(11) | ConvertFrom-Json)
    }

    $expectedDll = [IO.Path]::GetFullPath((Join-Path $repo 'app\lib\Workbench.UsageSqlite.dll'))
    $dllProbe = Invoke-UsageStoreProbe (Join-Path $repo 'app\UsageStore.ps1') (Join-Path $temp 'probe-dll.sqlite')
    Assert-True ([string]::Equals([IO.Path]::GetFullPath([string]$dllProbe.Location), $expectedDll, [StringComparison]::OrdinalIgnoreCase)) "isolated subprocess loads precompiled Workbench.UsageSqlite.dll (actual=$($dllProbe.Location) expected=$expectedDll)"
    Assert-Equal $dllProbe.Table 'usage_schema_v1' 'precompiled DLL subprocess initializes and queries usage_schema_v1'

    $fallbackAppDir = Join-Path $temp 'fallback-app'
    [IO.Directory]::CreateDirectory($fallbackAppDir) | Out-Null
    [IO.File]::Copy((Join-Path $repo 'app\UsageStore.ps1'), (Join-Path $fallbackAppDir 'UsageStore.ps1'), $true)
    [IO.File]::Copy((Join-Path $repo 'app\UsageSqlite.cs'), (Join-Path $fallbackAppDir 'UsageSqlite.cs'), $true)
    $fallbackProbe = Invoke-UsageStoreProbe (Join-Path $fallbackAppDir 'UsageStore.ps1') (Join-Path $temp 'probe-fallback.sqlite')
    Assert-Equal $fallbackProbe.Table 'usage_schema_v1' 'missing-DLL fallback subprocess compiles UsageSqlite.cs and queries usage_schema_v1'
    Assert-True (-not [string]::Equals([string]$fallbackProbe.Location, $expectedDll, [StringComparison]::OrdinalIgnoreCase)) "fallback subprocess does not point to repo precompiled DLL (actual=$($fallbackProbe.Location))"
    Write-Output ("UsageSqlite cold timing: precompiled DLL init={0}ms firstQuery={1}ms | fallback csc init={2}ms firstQuery={3}ms" -f $dllProbe.InitMs, $dllProbe.FirstQueryMs, $fallbackProbe.InitMs, $fallbackProbe.FirstQueryMs)
} catch { $failures.Add(($_.ScriptStackTrace + ' ' + $_.ToString())) }
finally { if ([IO.Directory]::Exists($temp)) { Remove-Item -LiteralPath $temp -Recurse -Force } }
if ($failures.Count -gt 0) { foreach ($failure in $failures) { Write-Error $failure }; exit 1 }
Write-Output 'usage-store synthetic tests passed'
