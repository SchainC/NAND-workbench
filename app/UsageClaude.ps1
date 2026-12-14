# Upstream basis: cc-switch v4.0.53 src-tauri/src/services/session_usage.rs; MIT License.
# Read-only Claude Code JSONL usage adapter for Windows PowerShell 5.1.

function Get-WbUsageClaudeDefaultRoot {
    $config = [Environment]::GetEnvironmentVariable('CLAUDE_CONFIG_DIR')
    if (-not [string]::IsNullOrWhiteSpace($config)) {
        return [IO.Path]::Combine($config, 'projects')
    }
    $profile = [Environment]::GetEnvironmentVariable('USERPROFILE')
    if ([string]::IsNullOrWhiteSpace($profile)) { return '' }
    return [IO.Path]::Combine($profile, '.claude', 'projects')
}

function Get-WbClaudeProperty {
    param([object]$Object, [string]$Name)
    if ($null -eq $Object) { return $null }
    if ($Object -is [System.Collections.IDictionary]) {
        if ($Object.Contains($Name)) { return $Object[$Name] }
        return $null
    }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -ne $property) { return $property.Value }
    return $null
}

if (-not (Get-Command ConvertTo-WbUsageTokenCount -ErrorAction SilentlyContinue)) {
    function ConvertTo-WbUsageTokenCount {
        param([object]$Value, [switch]$AllowNull)
        if ($null -eq $Value) { if ($AllowNull) { return $null }; throw 'Token count is missing.' }
        if ($Value -is [bool] -or $Value -isnot [ValueType] -or $Value -isnot [byte] -and $Value -isnot [int16] -and $Value -isnot [int32] -and $Value -isnot [int64] -and $Value -isnot [single] -and $Value -isnot [double] -and $Value -isnot [decimal]) { throw 'Token count must be a JSON number.' }
        if (($Value -is [double] -and ([double]::IsNaN([double]$Value) -or [double]::IsInfinity([double]$Value))) -or ($Value -is [single] -and ([single]::IsNaN([single]$Value) -or [single]::IsInfinity([single]$Value)))) { throw 'Token count must be finite.' }
        try { $number = [decimal]$Value } catch { throw 'Token count is outside the supported range.' }
        if ($number -lt 0 -or [decimal]::Truncate($number) -ne $number -or $number -gt [decimal][long]::MaxValue) { throw 'Token count must be a non-negative integer.' }
        return [long]$number
    }
}

function Test-WbClaudeReparsePoint {
    param([string]$Path)
    try {
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        return (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)
    } catch { return $true }
}

function Get-WbClaudeJsonlFiles {
    param([string]$Root)
    $found = New-Object 'System.Collections.Generic.List[string]'
    if (Test-WbClaudeReparsePoint $Root) { return ,$found.ToArray() }
    try { $projects = @(Get-ChildItem -LiteralPath $Root -Force -ErrorAction Stop) } catch { return ,$found.ToArray() }
    foreach ($project in $projects) {
        if (-not $project.PSIsContainer -or (($project.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) { continue }
        try { $children = @(Get-ChildItem -LiteralPath $project.FullName -Force -ErrorAction Stop) } catch { continue }
        foreach ($child in $children) {
            if (($child.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
            if (-not $child.PSIsContainer) {
                if ([string]::Equals($child.Extension, '.jsonl', [StringComparison]::OrdinalIgnoreCase)) { [void]$found.Add($child.FullName) }
                continue
            }
            $subagents = [IO.Path]::Combine($child.FullName, 'subagents')
            if (-not (Test-Path -LiteralPath $subagents -PathType Container) -or (Test-WbClaudeReparsePoint $subagents)) { continue }
            try { $agents = @(Get-ChildItem -LiteralPath $subagents -Force -ErrorAction Stop) } catch { $agents = @() }
            foreach ($agent in $agents) {
                if (($agent.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
                if (-not $agent.PSIsContainer -and [string]::Equals($agent.Extension, '.jsonl', [StringComparison]::OrdinalIgnoreCase)) { [void]$found.Add($agent.FullName) }
            }
            $workflows = [IO.Path]::Combine($subagents, 'workflows')
            if (-not (Test-Path -LiteralPath $workflows -PathType Container) -or (Test-WbClaudeReparsePoint $workflows)) { continue }
            try { $workflowDirs = @(Get-ChildItem -LiteralPath $workflows -Force -ErrorAction Stop) } catch { $workflowDirs = @() }
            foreach ($workflow in $workflowDirs) {
                if (-not $workflow.PSIsContainer -or (($workflow.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)) { continue }
                try { $workflowFiles = @(Get-ChildItem -LiteralPath $workflow.FullName -Force -ErrorAction Stop) } catch { $workflowFiles = @() }
                foreach ($workflowFile in $workflowFiles) {
                    if (-not $workflowFile.PSIsContainer -and (($workflowFile.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) -and [string]::Equals($workflowFile.Extension, '.jsonl', [StringComparison]::OrdinalIgnoreCase)) { [void]$found.Add($workflowFile.FullName) }
                }
            }
        }
    }
    return ,($found.ToArray() | Sort-Object -Unique)
}

function Get-WbClaudeFingerprint {
    param([byte[]]$Bytes)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash($Bytes))).Replace('-', '') } finally { $sha.Dispose() }
}

function Get-WbClaudeBoundary {
    param([IO.FileStream]$Stream, [long]$Offset)
    $count = [int][Math]::Min(4096, [Math]::Max(0, $Offset))
    $bytes = New-Object byte[] $count
    if ($count -gt 0) {
        [void]$Stream.Seek(($Offset - $count), [IO.SeekOrigin]::Begin)
        $read = 0
        while ($read -lt $count) {
            $n = $Stream.Read($bytes, $read, ($count - $read))
            if ($n -le 0) { throw 'boundary read interrupted' }
            $read += $n
        }
    }
    return (Get-WbClaudeFingerprint $bytes)
}

function ConvertFrom-WbClaudeUsageLine {
    param([string]$Line)
    $record = ConvertFrom-Json -InputObject $Line -ErrorAction Stop
    if ((Get-WbClaudeProperty $record 'type') -cne 'assistant') { return $null }
    $message = Get-WbClaudeProperty $record 'message'
    $id = Get-WbClaudeProperty $message 'id'
    $timestamp = Get-WbClaudeProperty $record 'timestamp'
    $model = Get-WbClaudeProperty $message 'model'
    $usage = Get-WbClaudeProperty $message 'usage'
    if ($id -isnot [string] -or [string]::IsNullOrWhiteSpace($id) -or $timestamp -isnot [string] -or [string]::IsNullOrWhiteSpace($timestamp) -or $model -isnot [string] -or [string]::IsNullOrWhiteSpace($model) -or $null -eq $usage) { return $null }
    try { $date = [DateTimeOffset]::Parse($timestamp, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind).ToUniversalTime() } catch { return $null }
    $tokenFields = @('input_tokens', 'output_tokens', 'cache_creation_input_tokens', 'cache_read_input_tokens')
    $tokens = @{}
    foreach ($field in $tokenFields) {
        $raw = Get-WbClaudeProperty $usage $field
        try { $tokens[$field] = ConvertTo-WbUsageTokenCount $raw -AllowNull:($field -eq 'cache_creation_input_tokens' -or $field -eq 'cache_read_input_tokens') } catch { return $null }
    }
    $cacheWrite = Get-WbClaudeProperty $usage 'cache_creation_input_tokens'
    $cacheRead = Get-WbClaudeProperty $usage 'cache_read_input_tokens'
    $write1h = $null
    $knownBreakdown = ($null -ne $cacheWrite -and $null -ne $cacheRead)
    $creation = Get-WbClaudeProperty $usage 'cache_creation'
    if ($null -ne $creation) {
        $short = Get-WbClaudeProperty $creation 'ephemeral_5m_input_tokens'
        $long = Get-WbClaudeProperty $creation 'ephemeral_1h_input_tokens'
        if ($null -ne $short -or $null -ne $long) {
            try {
                if ($null -ne $short) { $short = ConvertTo-WbUsageTokenCount $short }
                if ($null -ne $long) { $long = ConvertTo-WbUsageTokenCount $long }
                if ($null -ne $short -and $null -ne $long -and $null -ne $cacheWrite -and ($short + $long) -eq [long]$cacheWrite) { $write1h = $long }
            } catch { return $null }
        }
    }
    $sum = [long]$tokens.input_tokens + [long]$tokens.output_tokens
    if ($null -ne $cacheWrite) { $sum += [long]$cacheWrite }
    if ($null -ne $cacheRead) { $sum += [long]$cacheRead }
    if ($sum -eq 0) { return $null }
    $sid = Get-WbClaudeProperty $record 'sessionId'
    $stop = Get-WbClaudeProperty $message 'stop_reason'
    return [pscustomobject]@{
        Id = $id; SessionId = $(if ($sid -is [string]) { $sid } else { '' }); SessionIdKnown = ($sid -is [string] -and -not [string]::IsNullOrWhiteSpace($sid))
        TimestampUtc = $date.ToString('o', [Globalization.CultureInfo]::InvariantCulture); Model = $model
        InputTokens = $tokens.input_tokens; OutputTokens = $tokens.output_tokens; CacheWriteTokens = $cacheWrite; CacheReadTokens = $cacheRead; CacheWrite1hTokens = $write1h
        StopReason = $(if ($stop -is [string]) { $stop } else { $null }); CacheBreakdownKnown = $knownBreakdown; IsFinal = ($stop -is [string] -and -not [string]::IsNullOrWhiteSpace($stop))
    }
}

function Invoke-WbUsageClaudeScan {
    [CmdletBinding()]
    param([Parameter(Mandatory=$true)][string]$Root, [Parameter(Mandatory=$true)][hashtable]$Cursors)
    $nextCursors = @{}
    foreach ($key in $Cursors.Keys) { $nextCursors[[string]$key] = $Cursors[$key] }
    $rowsById = @{}
    $warnings = New-Object 'System.Collections.Generic.List[string]'
    if (-not (Test-Path -LiteralPath $Root -PathType Container) -or (Test-WbClaudeReparsePoint $Root)) {
        return [pscustomobject]@{ Rows=@(); Cursors=$nextCursors; Files=0; Warnings=@('Claude projects directory is missing or unavailable.'); Available=$false }
    }
    $files = Get-WbClaudeJsonlFiles $Root
    foreach ($path in $files) {
        $stream = $null
        try {
            if (Test-WbClaudeReparsePoint $path) { throw 'reparse point' }
            $stream = New-Object IO.FileStream($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, ([IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete))
            $snapshotSize = $stream.Length
            $metadata = Get-Item -LiteralPath $path -Force -ErrorAction Stop
            if (($metadata.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'reparse point' }
            $mtime = $metadata.LastWriteTimeUtc.Ticks
            $old = Get-WbClaudeProperty $nextCursors[$path] 'Offset'
            $offset = 0L
            if ($null -ne $old) { try { $offset = [long]$old } catch { $offset = 0L } }
            $oldSize = Get-WbClaudeProperty $nextCursors[$path] 'Size'
            $oldMtime = Get-WbClaudeProperty $nextCursors[$path] 'MtimeUtcTicks'
            $oldFingerprint = Get-WbClaudeProperty $nextCursors[$path] 'Boundary'
            # Contract 3 replays v1/v2 cursors once: equal-rank cache fact enrichment must reach
            # the store even when prior v2 replay already advanced the byte offset.
            $canonicalVersion = Get-WbClaudeProperty $nextCursors[$path] 'CanonicalVersion'
            $rewritten = ($null -eq $canonicalVersion -or [int]$canonicalVersion -lt 3 -or $offset -lt 0 -or $offset -gt $snapshotSize)
            if (-not $rewritten -and $offset -gt 0 -and -not [string]::IsNullOrWhiteSpace([string]$oldFingerprint)) {
                $boundary = Get-WbClaudeBoundary $stream $offset
                if ($boundary -cne [string]$oldFingerprint) { $rewritten = $true }
            }
            if ($rewritten) { $offset = 0L }
            if (-not $rewritten -and $null -ne $oldSize -and $null -ne $oldMtime -and [long]$oldSize -eq $snapshotSize -and [long]$oldMtime -eq $mtime -and $offset -eq $snapshotSize) { continue }
            [void]$stream.Seek($offset, [IO.SeekOrigin]::Begin)
            $remaining = [int][Math]::Min([int]::MaxValue, ($snapshotSize - $offset))
            $buffer = New-Object byte[] $remaining
            $readTotal = 0
            while ($readTotal -lt $remaining) {
                $read = $stream.Read($buffer, $readTotal, ($remaining - $readTotal))
                if ($read -le 0) { break }
                $readTotal += $read
            }
            $complete = $readTotal
            while ($complete -gt 0 -and $buffer[$complete - 1] -ne 10) { $complete-- }
            if ($complete -gt 0) {
                $strictUtf8 = New-Object Text.UTF8Encoding($false, $true)
                $lineStart = 0
                for ($lineEnd = 0; $lineEnd -lt $complete; $lineEnd++) {
                    if ($buffer[$lineEnd] -ne 10) { continue }
                    $currentStart = $lineStart
                    $lineStart = $lineEnd + 1
                    $lineLength = $lineEnd - $currentStart
                    if ($lineLength -gt 0 -and $buffer[$lineEnd - 1] -eq 13) { $lineLength-- }
                    if ($lineLength -le 0) { continue }
                    try {
                        $lineBytes = New-Object byte[] $lineLength
                        [Array]::Copy($buffer, $currentStart, $lineBytes, 0, $lineLength)
                        $line = $strictUtf8.GetString($lineBytes)
                        $row = ConvertFrom-WbClaudeUsageLine $line
                        if ($null -eq $row) { continue }
                        $existing = $rowsById[$row.Id]
                        if ($null -eq $existing -or ($row.IsFinal -and -not $existing.IsFinal) -or ($row.IsFinal -eq $existing.IsFinal -and [long]$row.OutputTokens -gt [long]$existing.OutputTokens)) { $rowsById[$row.Id] = $row }
                    } catch { [void]$warnings.Add('A malformed Claude JSONL record was skipped.') }
                }
            }
            $committed = $offset + $complete
            $boundaryAfter = Get-WbClaudeBoundary $stream $committed
            $nextCursors[$path] = [pscustomobject]@{ CanonicalVersion=3; Offset=$committed; Size=$snapshotSize; MtimeUtcTicks=$mtime; Boundary=$boundaryAfter; UpdatedUtcTicks=[DateTime]::UtcNow.Ticks }
        } catch {
            [void]$warnings.Add('A Claude JSONL file could not be read; its previous cursor was retained.')
        } finally {
            if ($null -ne $stream) { $stream.Dispose() }
        }
    }
    $rows = @($rowsById.Values | Sort-Object TimestampUtc, Id)
    return [pscustomobject]@{ Rows=$rows; Cursors=$nextCursors; Files=$files.Count; Warnings=@($warnings.ToArray()); Available=$true }
}
