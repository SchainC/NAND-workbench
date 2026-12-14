$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $repo 'app\UsageClaude.ps1')

function Assert-That {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) { throw $Message }
}
function Write-Utf8 {
    param([string]$Path, [string]$Text, [bool]$Append = $false)
    $encoding = New-Object Text.UTF8Encoding($false)
    if ($Append) { [IO.File]::AppendAllText($Path, $Text, $encoding) }
    else { [IO.File]::WriteAllText($Path, $Text, $encoding) }
}
function New-AssistantLine {
    param([string]$Id, [int]$Output, [string]$Stop, [string]$Session = 'session-main', [string]$Model = 'claude-raw-test-model')
    $record = [ordered]@{
        type='assistant'; sessionId=$Session; timestamp='2026-06-01T12:00:00+02:00'
        message=[ordered]@{ id=$Id; model=$Model; stop_reason=$Stop; usage=[ordered]@{ input_tokens=11; output_tokens=$Output; cache_creation_input_tokens=5; cache_read_input_tokens=2 } }
    }
    return (ConvertTo-Json -InputObject $record -Compress -Depth 8)
}

$fixtures = Join-Path $repo 'fixtures\usage-claude'
$runtime = Join-Path $fixtures ([Guid]::NewGuid().ToString('N'))
$root = Join-Path $runtime 'projects'
$project = Join-Path $root 'project-ü'
$sessionDir = Join-Path $project 'session-subdir'
$agentDir = Join-Path $sessionDir 'subagents'
$workflowDir = Join-Path $agentDir 'workflows\wf-synthetic'
[void][IO.Directory]::CreateDirectory($project)
[void][IO.Directory]::CreateDirectory($workflowDir)
try {
    $main = Join-Path $project 'main.jsonl'
    $agent = Join-Path $agentDir 'agent.jsonl'
    $workflow = Join-Path $workflowDir 'workflow.jsonl'
    $utf8Fixture = Join-Path $fixtures 'utf8-record.jsonl'
    $utf8Line = [IO.File]::ReadAllText($utf8Fixture, [Text.Encoding]::UTF8).TrimEnd("`r", "`n")
    $initial = (New-AssistantLine 'covered-id' 2 '' '主会话') + "`n" + $utf8Line + "`n"
    Write-Utf8 $main $initial
    Write-Utf8 $agent ((New-AssistantLine 'covered-id' 3 '' 'sub-session') + "`n")
    $workflowFull = (New-AssistantLine 'workflow-id' 1 '' 'workflow-session')
    $workflowPartial = $workflowFull.Substring(0, [int]($workflowFull.Length / 2))
    Write-Utf8 $workflow $workflowPartial

    $missing = Invoke-WbUsageClaudeScan -Root (Join-Path $runtime 'missing') -Cursors @{}
    Assert-That (-not $missing.Available -and $missing.Files -eq 0) 'Missing path must be an unavailable empty scan.'

    $first = Invoke-WbUsageClaudeScan -Root $root -Cursors @{}
    Assert-That $first.Available 'Synthetic projects root should be available.'
    Assert-That ($first.Files -eq 3) 'Main, subagent, and workflow transcripts must be discovered.'
    Assert-That ($first.Rows.Count -eq 2) 'Same message IDs across files must merge during a scan.'
    $covered = $first.Rows | Where-Object Id -eq 'covered-id'
    Assert-That ($covered.OutputTokens -eq 3 -and $covered.SessionId -eq 'sub-session') 'Equal-rank duplicates must retain the higher output count.'
    Assert-That ($covered.Model -eq 'claude-raw-test-model') 'Model IDs must remain raw.'
    Assert-That ($covered.TimestampUtc -eq '2026-06-01T10:00:00.0000000+00:00') 'Timestamps must normalize to UTC.'
    Assert-That ($first.Rows[0].SessionIdKnown) 'Known session IDs must be marked.'
    $utf8Row = $first.Rows | Where-Object Id -eq 'utf8-id'
    Assert-That ($utf8Row.SessionId -eq '主会话') 'UTF-8 JSON fields must survive parsing.'
    Assert-That ($first.Cursors -is [hashtable]) 'Cursor collection must be a hashtable.'
    $roundTrip = ConvertFrom-Json (ConvertTo-Json -InputObject $first.Cursors -Depth 10)
    Assert-That (@($roundTrip.PSObject.Properties).Count -eq 3) 'Cursor objects must survive JSON round-trip.'

    Write-Utf8 $workflow ($workflowFull.Substring([int]($workflowFull.Length / 2)) + "`n" + (New-AssistantLine 'workflow-id' 8 'end_turn' 'workflow-session') + "`n") $true
    $second = Invoke-WbUsageClaudeScan -Root $root -Cursors $first.Cursors
    $workflowRow = $second.Rows | Where-Object Id -eq 'workflow-id'
    Assert-That ($workflowRow.OutputTokens -eq 8 -and $workflowRow.IsFinal) 'Appending a completed JSONL line must replace partial usage.'
    $repeat = Invoke-WbUsageClaudeScan -Root $root -Cursors $second.Cursors
    Assert-That ($repeat.Rows.Count -eq 0) 'An unchanged scan must not reread complete files.'

    $mainCursor = $second.Cursors[$main]
    $lock = New-Object IO.FileStream($main, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
    try {
        $blocked = Invoke-WbUsageClaudeScan -Root $root -Cursors $second.Cursors
        Assert-That ($blocked.Cursors[$main].Offset -eq $mainCursor.Offset) 'A failed file read must retain its previous cursor.'
        Assert-That (@($blocked.Warnings).Count -gt 0) 'A failed file read must return a redacted warning.'
    } finally { $lock.Dispose() }

    $rewritten = (New-AssistantLine 'rewrite-id' 6 '' '主会话') + "`n" + $utf8Line + "`n"
    Write-Utf8 $main $rewritten
    $third = Invoke-WbUsageClaudeScan -Root $root -Cursors $second.Cursors
    Assert-That (@($third.Rows | Where-Object Id -eq 'rewrite-id').Count -eq 1) 'Same-size or truncated rewrites must be detected and rescanned.'

    $zeroLine = [ordered]@{type='assistant';sessionId='s';timestamp='2026-06-01T00:00:00Z';message=[ordered]@{id='zero';model='m';usage=[ordered]@{input_tokens=0;output_tokens=0;cache_creation_input_tokens=0;cache_read_input_tokens=0}}}
    $zeroFile = Join-Path $project 'zero.jsonl'
    Write-Utf8 $zeroFile ((ConvertTo-Json $zeroLine -Compress -Depth 8) + "`n")
    $zeroScan = Invoke-WbUsageClaudeScan -Root $root -Cursors $third.Cursors
    Assert-That (@($zeroScan.Rows | Where-Object Id -eq 'zero').Count -eq 0) 'Zero-usage records must be omitted.'

    $cacheLine = [ordered]@{type='assistant';sessionId='';timestamp='2026-06-01T00:00:00Z';message=[ordered]@{id='cache-unknown';model='raw';usage=[ordered]@{input_tokens=0;output_tokens=0;cache_creation_input_tokens=3;cache_read_input_tokens=0}}}
    $cacheFile = Join-Path $project 'cache.jsonl'
    Write-Utf8 $cacheFile ((ConvertTo-Json $cacheLine -Compress -Depth 8) + "`n")
    $cacheScan = Invoke-WbUsageClaudeScan -Root $root -Cursors $zeroScan.Cursors
    $cacheRow = $cacheScan.Rows | Where-Object Id -eq 'cache-unknown'
    Assert-That ($null -eq $cacheRow.CacheWrite1hTokens -and $cacheRow.CacheBreakdownKnown) 'Aggregate cache read/write presence is known even when TTL is unavailable.'
    Assert-That (-not $cacheRow.SessionIdKnown -and $cacheRow.SessionId -eq '') 'Missing session ID must be empty and explicitly marked.'

    $fractionalLine=[ordered]@{type='assistant';sessionId='s';timestamp='2026-06-01T00:00:00Z';message=[ordered]@{id='fractional';model='raw';usage=[ordered]@{input_tokens=1;output_tokens=1.5;cache_creation_input_tokens=0;cache_read_input_tokens=0}}}
    Assert-That ($null -eq (ConvertFrom-WbClaudeUsageLine (ConvertTo-Json $fractionalLine -Compress -Depth 8))) 'Fractional token counts are rejected by strict numeric validation.'
    $stringCountLine=[ordered]@{type='assistant';sessionId='s';timestamp='2026-06-01T00:00:00Z';message=[ordered]@{id='string-count';model='raw';usage=[ordered]@{input_tokens='1';output_tokens=1;cache_creation_input_tokens=0;cache_read_input_tokens=0}}}
    Assert-That ($null -eq (ConvertFrom-WbClaudeUsageLine (ConvertTo-Json $stringCountLine -Compress -Depth 8))) 'String-valued token counts are rejected.'

    $zeroCacheLine = [ordered]@{type='assistant';sessionId='s';timestamp='2026-06-01T00:00:00Z';message=[ordered]@{id='cache-zero';model='raw';usage=[ordered]@{input_tokens=0;output_tokens=1;cache_creation_input_tokens=0;cache_read_input_tokens=0}}}
    $zeroCacheFile = Join-Path $project 'cache-zero.jsonl'
    Write-Utf8 $zeroCacheFile ((ConvertTo-Json $zeroCacheLine -Compress -Depth 8) + "`n")
    $zeroCacheScan = Invoke-WbUsageClaudeScan -Root $root -Cursors $cacheScan.Cursors
    $zeroCacheRow = $zeroCacheScan.Rows | Where-Object Id -eq 'cache-zero'
    Assert-That ($zeroCacheRow.CacheBreakdownKnown -and $zeroCacheRow.CacheWriteTokens -eq 0 -and $null -eq $zeroCacheRow.CacheWrite1hTokens) 'Zero aggregate writes are known while missing TTL remains null.'

    $canonicalA = (New-AssistantLine 'canonical-same-class' 2 '' 'low-input' 'm') -replace '"input_tokens":11', '"input_tokens":100'
    $canonicalB = (New-AssistantLine 'canonical-same-class' 3 '' 'high-output' 'm') -replace '"input_tokens":11', '"input_tokens":0'
    $finalCandidate = New-AssistantLine 'canonical-final-priority' 1 'end_turn' 'final-row' 'm'
    $provisionalCandidate = New-AssistantLine 'canonical-final-priority' 90 '' 'provisional-row' 'm'
    $canonicalFile = Join-Path $project 'canonical.jsonl'
    Write-Utf8 $canonicalFile ($canonicalA + "`n" + $canonicalB + "`n" + $provisionalCandidate + "`n" + $finalCandidate + "`n")
    $canonicalForward = Invoke-WbUsageClaudeScan -Root $root -Cursors $zeroCacheScan.Cursors
    $canonicalForwardRow = $canonicalForward.Rows | Where-Object Id -eq 'canonical-same-class'
    Write-Utf8 $canonicalFile ($finalCandidate + "`n" + $provisionalCandidate + "`n" + $canonicalB + "`n" + $canonicalA + "`n")
    $canonicalReverse = Invoke-WbUsageClaudeScan -Root $root -Cursors @{}
    $canonicalReverseRow = $canonicalReverse.Rows | Where-Object Id -eq 'canonical-same-class'
    Assert-That ($canonicalForwardRow.OutputTokens -eq 3 -and $canonicalReverseRow.OutputTokens -eq 3 -and $canonicalForwardRow.SessionId -eq 'high-output' -and $canonicalReverseRow.SessionId -eq 'high-output') 'Same-class canonical winner is greatest OutputTokens in either record order.'
    $finalForwardRow=$canonicalForward.Rows | Where-Object Id -eq 'canonical-final-priority'; $finalReverseRow=$canonicalReverse.Rows | Where-Object Id -eq 'canonical-final-priority'
    Assert-That ($finalForwardRow.IsFinal -and $finalReverseRow.IsFinal -and $finalForwardRow.OutputTokens -eq 1 -and $finalReverseRow.OutputTokens -eq 1) 'Final records beat higher-output provisional records in either order.'

    $legacyCursors = @{}
    foreach ($cursorPath in $zeroCacheScan.Cursors.Keys) { $legacy=$zeroCacheScan.Cursors[$cursorPath]; $legacyCursors[$cursorPath]=[pscustomobject]@{Offset=$legacy.Offset;Size=$legacy.Size;MtimeUtcTicks=$legacy.MtimeUtcTicks;Boundary=$legacy.Boundary} }
    $migrationScan=Invoke-WbUsageClaudeScan -Root $root -Cursors $legacyCursors
    Assert-That (@($migrationScan.Rows).Count -gt 0) 'Legacy cursor replay emits existing rows once after canonical rule migration.'
    Assert-That (@($migrationScan.Cursors.Values | Where-Object { $_.CanonicalVersion -ne 3 }).Count -eq 0) 'Replayed cursors are stamped with canonical contract version 3.'
    $v1Cursors=@{}
    foreach($cursorPath in $zeroCacheScan.Cursors.Keys){$cursor=$zeroCacheScan.Cursors[$cursorPath];$v1Cursors[$cursorPath]=[pscustomobject]@{CanonicalVersion=1;Offset=$cursor.Offset;Size=$cursor.Size;MtimeUtcTicks=$cursor.MtimeUtcTicks;Boundary=$cursor.Boundary}}
    $v1Upgrade=Invoke-WbUsageClaudeScan -Root $root -Cursors $v1Cursors
    Assert-That (@($v1Upgrade.Rows).Count -gt 0) 'Previously persisted v1 cursors replay on canonical upgrade.'
    Assert-That (@($v1Upgrade.Cursors.Values | Where-Object { $_.CanonicalVersion -ne 3 }).Count -eq 0) 'v1 cursor upgrade is committed as version 3.'
    $v2Cursors=@{}
    foreach($cursorPath in $migrationScan.Cursors.Keys){$cursor=$migrationScan.Cursors[$cursorPath];$v2Cursors[$cursorPath]=[pscustomobject]@{CanonicalVersion=2;Offset=$cursor.Offset;Size=$cursor.Size;MtimeUtcTicks=$cursor.MtimeUtcTicks;Boundary=$cursor.Boundary}}
    $v2Upgrade=Invoke-WbUsageClaudeScan -Root $root -Cursors $v2Cursors
    Assert-That (@($v2Upgrade.Rows).Count -gt 0) 'Previously persisted v2 cursors replay again so late equal-rank facts reach storage.'
    Assert-That (@($v2Upgrade.Cursors.Values | Where-Object { $_.CanonicalVersion -ne 3 }).Count -eq 0) 'v2 cursor upgrade is committed as version 3.'

    Write-Output 'usage-claude-test: PASS'
} finally {
    if (Test-Path -LiteralPath $runtime) { Remove-Item -LiteralPath $runtime -Recurse -Force }
}
