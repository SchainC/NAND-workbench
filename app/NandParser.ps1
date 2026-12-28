# NandParser.ps1：只读解析 NAND 测试 JSON（保持原文顺序）与 session 日志。
# 本文件中的函数不修改任何输入文件。

# System.Runtime.Serialization 只在真正解析 JSON 时才需要，延迟到 Import-WbJsonFile 内首次加载，
# 避免 dot-source 本文件时（启动关键路径）产生额外程序集加载耗时。
$script:WbSerializationLoaded = $false

# ---------- JSON ----------
function Read-WbJsonNode {
    param([System.Xml.XmlDictionaryReader]$Reader)
    # JSON 映射为 XML 后：节点名即属性名（最外层固定为 root），类型在 type 属性中；标量直接是文本，
    # 数组元素名为 item，与保留字同名的属性加 a: 前缀。
    # 约定：返回时读取器停在本节点的结束标记上（空节点除外，调用方统一再 Read 一次）。
    $kind = $Reader.GetAttribute('type')
    if ($Reader.IsEmptyElement) {
        if ($kind -eq 'object') { return [ordered]@{} }
        if ($kind -eq 'array') { return ,(New-Object System.Collections.ArrayList) }
        if ($kind -eq 'null') { return $null }
        return ''
    }
    if ($kind -eq 'object' -or $kind -eq 'array') {
        $isObject = ($kind -eq 'object')
        $dict = [ordered]@{}
        $list = New-Object System.Collections.ArrayList
        [void]$Reader.Read()
        while ($Reader.NodeType -ne [System.Xml.XmlNodeType]::EndElement) {
            $key = $Reader.Name
            # 含括号等特殊字符的属性名（如 delay(ms)）被编码为 item 节点，真实名称在 item 属性中
            $itemName = $Reader.GetAttribute('item')
            if ($itemName) { $key = $itemName }
            elseif ($key.StartsWith('a:')) { $key = $key.Substring(2) }
            $value = Read-WbJsonNode $Reader
            if ($isObject) { $dict[$key] = $value } else { [void]$list.Add($value) }
            [void]$Reader.Read()
        }
        if ($isObject) { return $dict }
        return ,$list
    }
    if ($kind -eq 'null') { [void]$Reader.ReadString(); return $null }
    return $Reader.ReadString()
}

function Import-WbJsonFile {
    param([Parameter(Mandatory)][string]$Path, [byte[]]$Bytes)
    if ($null -eq $Bytes) {
        if (-not [System.IO.File]::Exists($Path)) { throw "文件不存在：$Path" }
        $Bytes = [System.IO.File]::ReadAllBytes($Path)
    }
    if (-not $script:WbSerializationLoaded) {
        Add-Type -AssemblyName System.Runtime.Serialization
        $script:WbSerializationLoaded = $true
    }
    $offset = 0
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) { $offset = 3 }
    $reader = $null
    try {
        $reader = [System.Runtime.Serialization.Json.JsonReaderWriterFactory]::CreateJsonReader($bytes, $offset, ($bytes.Length - $offset), [System.Xml.XmlDictionaryReaderQuotas]::Max)
        if (-not $reader.Read()) { throw "内容为空" }
        $node = Read-WbJsonNode $reader
    } catch {
        throw "JSON 无法解析：$Path（$($_.Exception.Message)）"
    } finally {
        if ($reader) { $reader.Close() }
    }
    return $node
}

function ConvertTo-WbNumber($Value, $Default = $null) {
    if ($null -eq $Value) { return $Default }
    if ($Value -is [System.Collections.ArrayList] -or $Value -is [System.Collections.Specialized.OrderedDictionary]) { return $Default }
    $n = 0.0
    if ([double]::TryParse(([string]$Value).Trim(), [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$n)) { return $n }
    return $Default
}

function Get-WbKeyPrefix([string]$Key) {
    # program_20000b -> program；read_0001 -> read
    return ([regex]::Replace($Key, '_?\d+[a-zA-Z]?$', '')).ToLowerInvariant()
}

function Get-WbPlanSha([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function Get-WbBytesSha([byte[]]$Bytes) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { return [System.BitConverter]::ToString($sha.ComputeHash($Bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
}

function New-WbPlan {
    param([Parameter(Mandatory)][string]$Path, [byte[]]$Bytes, [string]$Sha256)
    $full = [System.IO.Path]::GetFullPath($Path)
    if ($null -eq $Bytes) { $Bytes = [System.IO.File]::ReadAllBytes($full) }
    if (-not $Sha256) { $Sha256 = Get-WbBytesSha $Bytes }
    $doc = Import-WbJsonFile -Path $full -Bytes $Bytes
    if (-not ($doc -is [System.Collections.Specialized.OrderedDictionary])) { throw "JSON 顶层不是对象：$full" }
    $root = $doc
    if ($doc.Contains('root') -and $doc['root'] -is [System.Collections.Specialized.OrderedDictionary]) { $root = $doc['root'] }
    $diag = New-Object System.Collections.ArrayList
    $steps = New-Object System.Collections.ArrayList
    $commands = New-Object System.Collections.ArrayList
    $commandStarts = @{}
    $i = 0
    foreach ($key in @($root.Keys)) {
        $v = $root[$key]
        if (-not ($v -is [System.Collections.Specialized.OrderedDictionary])) { continue }
        $prefix = Get-WbKeyPrefix ([string]$key)
        if ($prefix -eq 'loop') {
            $target = [string]$v['goto']
            $repeat = ConvertTo-WbNumber $v['duplication'] 1
            if (-not $commandStarts.ContainsKey($target) -or $repeat -lt 1 -or $repeat -ne [math]::Floor($repeat)) { throw "loop $key 的 goto 或 duplication 无效" }
            $body = @($commands.ToArray() | Select-Object -Skip $commandStarts[$target])
            if ($commands.Count + ($body.Count + 1) * $repeat -gt 100000) { throw "loop $key 展开后超过 100000 个步骤" }
            $marker = @{ Key = [string]$key; Value = $v; Prefix = 'loop' }
            [void]$commands.Add($marker)
            for ($round = 1; $round -lt $repeat; $round++) {
                foreach ($command in $body) { [void]$commands.Add($command) }
                [void]$commands.Add($marker)
            }
            continue
        }
        if (-not $v.Contains('folder') -and $prefix -notin @('pagerd', 'delay')) { continue }
        $commandStarts[[string]$key] = $commands.Count
        [void]$commands.Add(@{ Key = [string]$key; Value = $v; Prefix = $prefix })
    }
    $occurrences = @{}
    foreach ($command in $commands) {
        $key = $command.Key; $v = $command.Value; $prefix = $command.Prefix
        if (-not $occurrences.ContainsKey($key)) { $occurrences[$key] = 0 }
        $occurrences[$key]++
        $stepKey = [string]$key
        if ($occurrences[$key] -gt 1) { $stepKey += '@' + $occurrences[$key] }
        $i++
        $blocks = $null
        foreach ($bk in 'specifiedblock', 'block', 'blocks') {
            if ($v.Contains($bk) -and $v[$bk] -is [System.Collections.ArrayList]) { $blocks = $v[$bk]; break }
        }
        $groups = New-Object System.Collections.ArrayList
        $blockCount = 0
        if ($blocks) {
            foreach ($b in $blocks) {
                $m = [regex]::Match([string]$b, '^\s*(\d+)\s*(?:-\s*(\d+))?\s*$')
                if ($m.Success) {
                    $f = [int]$m.Groups[1].Value
                    if ($m.Groups[2].Success) { $l = [int]$m.Groups[2].Value } else { $l = $f }
                    [void]$groups.Add(@{ First = $f; Last = $l; Count = ($l - $f + 1) })
                    $blockCount += ($l - $f + 1)
                }
            }
        }
        $dup = ConvertTo-WbNumber ($v['duplication']) 1
        $delay = ConvertTo-WbNumber ($v['delay(ms)']) 0
        $kind = 'Once'
        if ($dup -gt 1) { $kind = 'Cycle' }
        if ($prefix -in @('pagerd', 'loop')) { $kind = 'Once' }
        $folder = [string]$v['folder']
        if (-not $folder) { $folder = [string]$key }
        $fixedSeconds = $null
        if ($prefix -eq 'delay') { $fixedSeconds = (ConvertTo-WbNumber $v['interval(s)'] 0) + (ConvertTo-WbNumber $v['interval(ms)'] 0) / 1000.0 }
        [void]$steps.Add(@{
                Index      = $i; Key = $stepKey; LogKey = [string]$key; Folder = $folder
                FixedSeconds = $fixedSeconds; DoneOnRecord = ($prefix -eq 'loop')
                Kind       = $kind; Duplication = $dup; DelayMs = $delay
                LogInterval = (ConvertTo-WbNumber ($v['Loginterval']) $null)
                Groups     = $groups; GroupCount = $(if ($groups.Count -gt 0) { $groups.Count } else { $null })
                BlockCount = $blockCount; Prefix = $prefix
                Cell       = $(if ($v.Contains('cell')) { [string]$v['cell'] } else { '' })
            })
        if ($kind -eq 'Cycle' -and $groups.Count -eq 0) { [void]$diag.Add("步骤 $key 有循环但未找到块列表，按日志观测到的 Block 数计算组数") }
    }
    if ($steps.Count -eq 0) { throw "JSON 中未找到任何带 folder 的测试步骤：$full" }
    $title = ''
    if ($doc.Contains('parameter_') -and $doc['parameter_'] -is [System.Collections.Specialized.OrderedDictionary] -and $doc['parameter_'].Contains('TaskID')) { $title = [string]$doc['parameter_']['TaskID'] }
    return @{
        Path = $full; Name = [System.IO.Path]::GetFileName($full); Title = $title
        Sha256 = $Sha256; Steps = $steps; StepCount = $steps.Count
        Diagnostics = $diag
    }
}

# ---------- session ----------
# 真实日志可达数十万行，因此不做逐行循环：整段读入后按步骤名做定向匹配；
# 时间戳按固定格式可直接比较字符串，只在需要展示的检查点处转成日期。

$script:WbTagRx = [regex]'(?i)<([^>]+)>[ \t]*([^<\s]+)'
$script:WbFirstRx = [regex]'(?m)^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+'
$script:WbLastRx = [regex]::new('(?m)^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+', ([System.Text.RegularExpressions.RegexOptions]::Multiline -bor [System.Text.RegularExpressions.RegexOptions]::RightToLeft))

function ConvertTo-WbLogTime([string]$Text) {
    return [datetime]::SpecifyKind([datetime]::ParseExact($Text, 'yyyyMMdd-HHmmss', [System.Globalization.CultureInfo]::InvariantCulture), [System.DateTimeKind]::Local)
}

function Read-WbSession {
    param([Parameter(Mandatory)][string]$Path)
    $full = [System.IO.Path]::GetFullPath($Path)
    if (-not [System.IO.File]::Exists($full)) { throw "session 文件不存在：$full" }
    # 以共享读写方式打开，不妨碍测试程序继续写日志
    $fs = [System.IO.FileStream]::new($full, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete))
    $sr = $null
    try {
        $length = $fs.Length
        $head = [byte[]]::new(65536)
        $n = Read-WbSessionPrefix $fs $head
        $metadata = ConvertFrom-WbSessionHeader $full $head $n ($n -lt $fs.Length)
        # 重放已读的头字节，StreamReader 继续从当前句柄读正文，保持原有 UTF-8/BOM 行为。
        $sr = [System.IO.StreamReader]::new([WbSessionPrefixStream]::new($fs, $head, $n), [System.Text.Encoding]::UTF8, $true)
        $text = $sr.ReadToEnd()
    } finally {
        try { if ($sr) { $sr.Dispose() } } finally { $fs.Dispose() }
    }
    $writeTime = [System.IO.File]::GetLastWriteTime($full)

    # 末尾未换行的记录：去掉所有完整字段后若还有残余内容，说明写到一半，不参与计算
    $scan = $text; $partial = 0
    $lastStart = $text.LastIndexOf("`n") + 1
    if ($lastStart -lt $text.Length) {
        $lastLine = $text.Substring($lastStart).TrimEnd("`r")
        $lm = [regex]::Match($lastLine, '^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+(.*)$')
        if ($lm.Success) {
            $payload = $lm.Groups[4].Value
            $rest = $script:WbTagRx.Replace($payload, '').Trim()
            $plainComplete = $payload -match '^(?:Total:\d+\s+Index:\d+|Progress:\d+(?:\.\d+)?\s+page:\d+-\d+)\s*$'
            if (-not $plainComplete -and ($rest -ne '' -or -not $script:WbTagRx.IsMatch($payload))) { $partial = 1; $scan = $text.Substring(0, $lastStart) }
        }
    }

    $first = $script:WbFirstRx.Match($scan)

    $firstTime = $null; $lastTime = $null
    if ($first.Success) {
        try { $firstTime = ConvertTo-WbLogTime ($first.Groups[1].Value + '-' + $first.Groups[2].Value) } catch { }
    }
    if ($scan.Length -gt 0) {
        $last = $script:WbLastRx.Match($scan)
        if ($last.Success) {
            try { $lastTime = ConvertTo-WbLogTime ($last.Groups[1].Value + '-' + $last.Groups[2].Value) } catch { }
        }
    }
    return @{
        Path = $full; Name = [System.IO.Path]::GetFileName($full); Dir = [System.IO.Path]::GetDirectoryName($full)
        Length = $length; LastWriteTime = $writeTime
        Header = $metadata.Header
        Script = $metadata.Script
        Die = $metadata.Die
        Text = $scan
        FirstEventTime = $firstTime; LastEventTime = $lastTime
        PartialLines = $partial
    }
}

# 只读文件头（最多 64KB 或首条日志记录之前），用于添加 session 后快速识别 Die/脚本；不读全文、不参与计算。
function Read-WbSessionHeader {
    param([Parameter(Mandatory)][string]$Path)
    $full = [System.IO.Path]::GetFullPath($Path)
    if (-not [System.IO.File]::Exists($full)) { throw "session 文件不存在：$full" }
    $fs = [System.IO.FileStream]::new($full, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete))
    try {
        $head = [byte[]]::new(65536)
        $n = Read-WbSessionPrefix $fs $head
        return (ConvertFrom-WbSessionHeader $full $head $n ($n -lt $fs.Length))
    } finally { $fs.Dispose() }
}

function Read-WbSessionPrefix([System.IO.Stream]$Stream, [byte[]]$Buffer) {
    $n = 0
    while ($n -lt $Buffer.Length) {
        $read = $Stream.Read($Buffer, $n, ($Buffer.Length - $n))
        if ($read -le 0) { break }
        $n += $read
    }
    return $n
}

function ConvertFrom-WbSessionHeader([string]$Path, [byte[]]$Buffer, [int]$Count, [bool]$Truncated) {
    $off = 0
    if ($Count -ge 3 -and $Buffer[0] -eq 0xEF -and $Buffer[1] -eq 0xBB -and $Buffer[2] -eq 0xBF) { $off = 3 }
    # 字节上先找到首事件边界；正文中的 ANSI 字节不能把有效 UTF-8 头误判成 ANSI。
    $asciiHead = [System.Text.Encoding]::ASCII.GetString($Buffer, $off, $Count - $off)
    $firstAscii = $script:WbFirstRx.Match($asciiHead)
    $headCount = $Count - $off
    if ($firstAscii.Success) { $headCount = $firstAscii.Index }
    elseif ($Truncated) { $headCount = $asciiHead.LastIndexOf("`n") + 1 }
    try { $headText = [System.Text.UTF8Encoding]::new($false, $true).GetString($Buffer, $off, $headCount) }
    catch { $headText = [System.Text.Encoding]::Default.GetString($Buffer, $off, $headCount) } # encoding-lint: allow (deliberate ANSI fallback for legacy session files)
    $firstTime = $null
    if ($firstAscii.Success) {
        # 未换行末条可能是不完整的时间记录，不能用它把候选永久筛除。
        if ($asciiHead.IndexOf("`n", $firstAscii.Index) -ge 0) {
            try { $firstTime = ConvertTo-WbLogTime ($firstAscii.Groups[1].Value + '-' + $firstAscii.Groups[2].Value) } catch { }
        }
    }
    $header = [ordered]@{}
    foreach ($h in [regex]::Matches($headText, '(?m)^[ \t]*<(\w+)[ \t]*>[ \t]*(.*?)[ \t]*\r?$')) { $header[$h.Groups[1].Value] = $h.Groups[2].Value }
    return @{
        Path = $Path; Name = [System.IO.Path]::GetFileName($Path); Dir = [System.IO.Path]::GetDirectoryName($Path)
        Header = $header; FirstEventTime = $firstTime
        Script = $(if ($header.Contains('Script')) { [string]$header['Script'] } else { $null })
        Die = $(if ($header.Contains('Die')) { ([string]$header['Die']).Trim() } else { $null })
    }
}

function New-WbSessionSummary($Session) {
    if ($null -eq $Session) { return $null }
    $properties = [ordered]@{}
    if ($Session -is [System.Collections.IDictionary]) {
        foreach ($key in $Session.Keys) {
            if ($key -ne 'Text') { $properties[$key] = $Session[$key] }
        }
    } else {
        foreach ($property in $Session.PSObject.Properties) {
            if ($property.Name -ne 'Text') { $properties[$property.Name] = $property.Value }
        }
    }
    $properties['Text'] = $null
    return [pscustomobject]$properties
}

function Find-WbSessionPlanPath($Session, [string]$SelectedPlanPath, [string]$PlanRoot = '') {
    if (-not $Session.Script) { return $null }
    if ([System.IO.File]::Exists($Session.Script)) { return $Session.Script }
    # 机台上的绝对路径在本机可能无效，只按日志记录的完整文件名匹配本地副本。
    $name = [System.IO.Path]::GetFileName($Session.Script)
    if (-not $name) { return $null }
    # 优先在设置中指定的 JSON 脚本目录查找（含子目录），其次是日志同目录及最多两层父目录，最后回退到所选全局 JSON 目录
    if ($PlanRoot -and [System.IO.Directory]::Exists($PlanRoot)) {
        try {
            foreach ($file in [System.IO.Directory]::EnumerateFiles($PlanRoot, $name, [System.IO.SearchOption]::AllDirectories)) { return $file }
        } catch { }
    }
    if ($Session.Dir) {
        $candidate = Join-Path ([string]$Session.Dir) $name
        if ([System.IO.File]::Exists($candidate)) { return $candidate }
        $parent = [string]$Session.Dir
        for ($depth = 0; $depth -lt 2 -and $parent; $depth++) {
            try { $parentObj = [System.IO.Directory]::GetParent($parent); $parent = $(if ($parentObj) { $parentObj.FullName } else { '' }) } catch { $parent = '' }
            if (-not $parent) { break }
            $candidate = Join-Path $parent $name
            if ([System.IO.File]::Exists($candidate)) { return $candidate }
        }
    }
    $selectedDir = ''
    if ($SelectedPlanPath) { try { $selectedDir = [System.IO.Path]::GetDirectoryName($SelectedPlanPath) } catch { } }
    if ($selectedDir) {
        $candidate = Join-Path $selectedDir $name
        if ([System.IO.File]::Exists($candidate)) { return $candidate }
    }
    return $null
}

function Get-WbStepPattern([string]$Name) {
    return ('(?im)^[ \t]*\[(\d{8})-(\d{6})\][ \t]*' + [regex]::Escape($Name) + '(?!\S)[ \t]*')
}

# 某一步骤在日志中的概况：记录数、首末时间，以及用于核对版本的 Block 抽样
function Find-WbStepEvents($Session, [string]$Name) {
    if ($null -eq $Session.Text -or $Session.Text.Length -eq 0) { return $null }
    $rx = [regex]::new((Get-WbStepPattern $Name) + '(?:<block>[ \t]*(\d+))?[^\r\n]*')
    $ms = $rx.Matches($Session.Text)
    if ($ms.Count -eq 0) { return $null }
    $blocks = @{}
    $sample = 200
    $head = [math]::Min($sample, $ms.Count)
    $tail = [math]::Max(0, $ms.Count - $sample)
    for ($i = 0; $i -lt $head; $i++) { if ($ms[$i].Groups[3].Success) { $blocks[[string][long]$ms[$i].Groups[3].Value] = $true } }
    for ($i = $tail; $i -lt $ms.Count; $i++) { if ($ms[$i].Groups[3].Success) { $blocks[[string][long]$ms[$i].Groups[3].Value] = $true } }
    return @{
        Count = $ms.Count
        First = (ConvertTo-WbLogTime ($ms[0].Groups[1].Value + '-' + $ms[0].Groups[2].Value))
        Last = (ConvertTo-WbLogTime ($ms[$ms.Count - 1].Groups[1].Value + '-' + $ms[$ms.Count - 1].Groups[2].Value))
        Blocks = @($blocks.Keys); Matches = $ms
    }
}

# 循环记录：标准顺序为 <block> 后 <cycle>；分组 1 日期、2 时间、3 Block、4 cycle。
# 顺序不同时退回到逐条解析，返回带 TimeText/Block/Cycle 的对象列表。
function Find-WbCycleEvents($Session, [string]$Name) {
    $rx = [regex]::new((Get-WbStepPattern $Name) + '<block>[ \t]*(\d+)(?=[ \t]+<cycle>)[ \t]+<cycle>[ \t]*(\d+)(?=[ \t<]|$)')
    $ms = $rx.Matches($Session.Text)
    if ($ms.Count -gt 0) { return ,$ms }
    $g = Find-WbStepEvents $Session $Name
    if ($null -eq $g) { return $null }
    $list = New-Object System.Collections.ArrayList
    foreach ($m in $g.Matches) {
        $b = $null; $c = $null
        foreach ($t in $script:WbTagRx.Matches($m.Value)) {
            $k = $t.Groups[1].Value.ToLowerInvariant()
            if ($k -eq 'block') { $b = $t.Groups[2].Value } elseif ($k -eq 'cycle') { $c = $t.Groups[2].Value }
        }
        if ($null -ne $b -and $null -ne $c) { [void]$list.Add(@{ TimeText = ($m.Groups[1].Value + '-' + $m.Groups[2].Value); Block = $b; Cycle = $c }) }
    }
    return ,$list
}

# 单次扫描整份 session，同时建立所有阶段的事件与 cycle 索引。
# 避免“阶段数 × session 数”次全文正则扫描；返回结构与原 Find-Wb* 函数一致。
$script:WbEventRx = [regex]::new('(?m)^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+([^\r\n]*)', [System.Text.RegularExpressions.RegexOptions]::Compiled)
$script:WbCycleFastRx = [regex]::new('(?i)<block>[ \t]*(\d+)(?=[ \t]+<cycle>)[ \t]+<cycle>[ \t]*(\d+)(?=[ \t<]|$)', [System.Text.RegularExpressions.RegexOptions]::Compiled)
# 大量事件在 PowerShell 中逐条写哈希表仍会造成长时间 UI 阻塞，核心聚合由内存编译的 C# 完成。
if (-not ('WbFastSessionParser' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Management.Automation;
using System.Threading;
using System.Text.RegularExpressions;

// Non-owning read-only view, replaying the header in front of the open file stream.
public sealed class WbSessionPrefixStream : Stream
{
    private readonly Stream stream;
    private readonly byte[] prefix;
    private readonly int length;
    private int offset;
    public WbSessionPrefixStream(Stream stream, byte[] prefix, int length)
    {
        this.stream = stream; this.prefix = prefix; this.length = length;
    }
    public override bool CanRead { get { return true; } }
    public override bool CanSeek { get { return false; } }
    public override bool CanWrite { get { return false; } }
    public override long Length { get { throw new NotSupportedException(); } }
    public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
    public override int Read(byte[] buffer, int index, int count)
    {
        int copied = Math.Min(count, length - offset);
        if (copied > 0)
        {
            Buffer.BlockCopy(prefix, offset, buffer, index, copied);
            offset += copied;
        }
        return copied == count ? copied : copied + stream.Read(buffer, index + copied, count - copied);
    }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
    public override void SetLength(long value) { throw new NotSupportedException(); }
    public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
}

public static class WbFastSessionParser
{
    public static void StopAndDispose(PowerShell worker)
    {
        ThreadPool.QueueUserWorkItem(delegate(object state)
        {
            PowerShell ps = (PowerShell)state;
            try { ps.Stop(); } catch { }
            try { ps.Dispose(); } catch { }
        }, worker);
    }

    private sealed class Step { public string Key, Folder, Kind; public int Position; }
    private sealed class Alias { public Step Step; public string How; }
    private sealed class Record
    {
        public int Count;
        public string FirstText, LastText, How, Name;
        public double FirstProgress, LastProgress;
        public readonly Dictionary<string, bool> Blocks = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> BlockFirstTimes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }
    private sealed class Block
    {
        public readonly HashSet<long> Seen = new HashSet<long>();
        public int Count;
        public long FirstC, PrevC, LastC, MinC, MaxC;
        public string FirstTime, PrevTime, LastTime;
    }
    private sealed class Cycle
    {
        public readonly List<string> Order = new List<string>();
        public readonly Dictionary<string, Block> Blocks = new Dictionary<string, Block>(StringComparer.OrdinalIgnoreCase);
        public long SegMin, SegMax;
        public bool OutOfOrder;
    }

    private static readonly Regex EventRx = new Regex(@"(?m)^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+([^\r\n]*)", RegexOptions.Compiled);
    private static readonly Regex CycleRx = new Regex(@"(?i)<block>[ \t]*(\d+)(?=[ \t]+<cycle>)[ \t]+<cycle>[ \t]*(\d+)(?=[ \t<]|$)", RegexOptions.Compiled);
    private static readonly Regex BlockTagRx = new Regex(@"(?i)<block>[ \t]*([^<\s]*)", RegexOptions.Compiled);
    private static readonly Regex TagRx = new Regex(@"(?i)<([^>]+)>[ \t]*([^<\s]+)", RegexOptions.Compiled);

    private static string Get(IDictionary item, string key)
    {
        return item.Contains(key) && item[key] != null ? Convert.ToString(item[key], CultureInfo.InvariantCulture) : "";
    }
    private static bool TryNumber(string text, out long value)
    {
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
    private static DateTime LogTime(string text)
    {
        return DateTime.SpecifyKind(DateTime.ParseExact(text, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture), DateTimeKind.Local);
    }
    private static bool TryLogTime(string text, out DateTime value)
    {
        if (!DateTime.TryParseExact(text, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out value)) return false;
        value = DateTime.SpecifyKind(value, DateTimeKind.Local);
        return true;
    }
    private static void AddDiagnostic(List<string> diagnostics, ref int invalidCount, int offset, string field, string reason)
    {
        invalidCount++;
        if (diagnostics.Count < 20) diagnostics.Add("偏移 " + offset.ToString(CultureInfo.InvariantCulture) + " 的 " + field + " 字段无效：" + reason);
    }
    private static string[] Keys(Dictionary<string, bool> values)
    {
        string[] result = new string[values.Count];
        values.Keys.CopyTo(result, 0);
        return result;
    }

    public static Hashtable Parse(string text, IEnumerable steps)
    {
        var aliases = new Dictionary<string, List<Alias>>(StringComparer.OrdinalIgnoreCase);
        var folderOwners = new Dictionary<string, List<Step>>(StringComparer.OrdinalIgnoreCase);
        int position = 0;
        foreach (object item in steps)
        {
            IDictionary dict = item as IDictionary;
            if (dict == null) continue;
            var step = new Step { Key = Get(dict, "Key"), Folder = Get(dict, "Folder"), Kind = Get(dict, "Kind"), Position = position++ };
            string logKey = Get(dict, "LogKey");
            if (logKey.Length == 0) logKey = step.Key;
            List<Alias> candidates;
            if (!aliases.TryGetValue(logKey, out candidates))
            {
                candidates = new List<Alias>();
                aliases[logKey] = candidates;
            }
            candidates.Add(new Alias { Step = step, How = "key" });
            List<Step> owners;
            if (!folderOwners.TryGetValue(step.Folder, out owners))
            {
                owners = new List<Step>();
                folderOwners[step.Folder] = owners;
            }
            owners.Add(step);
        }
        foreach (var pair in folderOwners)
            if (!aliases.ContainsKey(pair.Key))
            {
                var candidates = new List<Alias>();
                string ownerKey = pair.Value[0].Key.Split('@')[0];
                bool sameCommand = true;
                foreach (Step owner in pair.Value)
                    if (owner.Key.Split('@')[0] != ownerKey) sameCommand = false;
                if (sameCommand)
                {
                    foreach (Step owner in pair.Value) candidates.Add(new Alias { Step = owner, How = "folder" });
                    aliases[pair.Key] = candidates;
                }
            }

        var records = new Dictionary<string, Record>(StringComparer.OrdinalIgnoreCase);
        var cycles = new Dictionary<string, Cycle>(StringComparer.OrdinalIgnoreCase);
        var diagnostics = new List<string>();
        int invalidCount = 0;
        Match match = EventRx.Match(text ?? "");
        int cursor = 0;
        while (match.Success)
        {
            List<Alias> candidates;
            string name = match.Groups[3].Value;
            if (aliases.TryGetValue(name, out candidates))
            {
                Alias alias = candidates[candidates.Count - 1];
                foreach (Alias candidate in candidates)
                    if (candidate.Step.Position >= cursor) { alias = candidate; break; }
                Step step = alias.Step;
                string timeText = match.Groups[1].Value + "-" + match.Groups[2].Value;
                DateTime eventTime;
                bool valid = TryLogTime(timeText, out eventTime);
                if (!valid) AddDiagnostic(diagnostics, ref invalidCount, match.Index, "时间", "日期或时间超出有效范围");
                string payload = match.Groups[4].Value;
                Match percent = Regex.Match(payload, @"\bProgress:([^\s<]*)");
                double progressValue = 0;
                if (valid && percent.Success && (!double.TryParse(percent.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out progressValue) || double.IsNaN(progressValue) || double.IsInfinity(progressValue) || progressValue < 0 || progressValue > 100))
                {
                    valid = false;
                    AddDiagnostic(diagnostics, ref invalidCount, match.Index, "Progress", "必须是 0 到 100 之间的有限数值");
                }

                long blockNumber = 0, cycleNumber = 0;
                bool hasBlock = false, hasCycle = false;
                if (valid && step.Kind == "Cycle")
                {
                    Match cm = CycleRx.Match(payload);
                    string blockValue = null, cycleValue = null;
                    if (cm.Success) { blockValue = cm.Groups[1].Value; cycleValue = cm.Groups[2].Value; }
                    else foreach (Match tag in TagRx.Matches(payload))
                    {
                        if (tag.Groups[1].Value.Equals("block", StringComparison.OrdinalIgnoreCase)) blockValue = tag.Groups[2].Value;
                        else if (tag.Groups[1].Value.Equals("cycle", StringComparison.OrdinalIgnoreCase)) cycleValue = tag.Groups[2].Value;
                    }
                    hasBlock = blockValue != null && TryNumber(blockValue, out blockNumber);
                    hasCycle = cycleValue != null && TryNumber(cycleValue, out cycleNumber);
                    if (!hasBlock || !hasCycle)
                    {
                        valid = false;
                        AddDiagnostic(diagnostics, ref invalidCount, match.Index, "block/cycle", "缺少字段或数值超出 Int64 范围");
                    }
                }
                else if (valid)
                {
                    Match bm = BlockTagRx.Match(payload);
                    if (bm.Success)
                    {
                        hasBlock = TryNumber(bm.Groups[1].Value, out blockNumber);
                        if (!hasBlock) { valid = false; AddDiagnostic(diagnostics, ref invalidCount, match.Index, "block", "字段缺少完整有效的 Int64 数值"); }
                    }
                }

                if (valid)
                {
                    cursor = step.Position;
                    Record record;
                    if (!records.TryGetValue(step.Key, out record))
                    {
                        record = new Record { FirstText = timeText, How = alias.How, Name = name };
                        records[step.Key] = record;
                    }
                    record.Count++;
                    record.LastText = timeText;
                    if (percent.Success)
                    {
                        if (record.FirstProgress == 0) record.FirstProgress = progressValue;
                        record.LastProgress = progressValue;
                    }
                    if (step.Kind == "Cycle")
                    {
                        string blockName = blockNumber.ToString(CultureInfo.InvariantCulture);
                        record.Blocks[blockName] = true;
                        Cycle progress;
                        if (!cycles.TryGetValue(step.Key, out progress))
                        {
                            progress = new Cycle { SegMin = cycleNumber, SegMax = cycleNumber };
                            cycles[step.Key] = progress;
                        }
                        Block block;
                        if (!progress.Blocks.TryGetValue(blockName, out block))
                        {
                            block = new Block
                            {
                                FirstC = cycleNumber, PrevC = cycleNumber, LastC = cycleNumber,
                                MinC = cycleNumber, MaxC = cycleNumber,
                                FirstTime = timeText, PrevTime = timeText, LastTime = timeText
                            };
                            progress.Blocks[blockName] = block;
                            progress.Order.Add(blockName);
                        }
                        if (block.Seen.Add(cycleNumber))
                        {
                            if (block.Count > 0) { block.PrevC = block.LastC; block.PrevTime = block.LastTime; }
                            if (cycleNumber < block.LastC) progress.OutOfOrder = true;
                            block.LastC = cycleNumber;
                            block.LastTime = timeText;
                            block.Count++;
                        }
                        else
                        {
                            if (cycleNumber == block.FirstC && string.CompareOrdinal(timeText, block.FirstTime) > 0) block.FirstTime = timeText;
                            if (cycleNumber == block.PrevC && string.CompareOrdinal(timeText, block.PrevTime) > 0) block.PrevTime = timeText;
                            if (cycleNumber == block.LastC && string.CompareOrdinal(timeText, block.LastTime) > 0) block.LastTime = timeText;
                        }
                        if (cycleNumber < block.MinC) block.MinC = cycleNumber;
                        if (cycleNumber > block.MaxC) block.MaxC = cycleNumber;
                        if (cycleNumber < progress.SegMin) progress.SegMin = cycleNumber;
                        if (cycleNumber > progress.SegMax) progress.SegMax = cycleNumber;
                    }
                    else if (hasBlock)
                    {
                        string blockName = blockNumber.ToString(CultureInfo.InvariantCulture);
                        record.Blocks[blockName] = true;
                        if (!record.BlockFirstTimes.ContainsKey(blockName)) record.BlockFirstTimes[blockName] = timeText;
                    }
                }
            }
            match = match.NextMatch();
        }

        var recordOutput = new Hashtable(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in records)
        {
            Record value = pair.Value;
            var blockFirstTimes = new Hashtable(StringComparer.OrdinalIgnoreCase);
            foreach (var blockPair in value.BlockFirstTimes) blockFirstTimes[blockPair.Key] = blockPair.Value;
            recordOutput[pair.Key] = new Hashtable
            {
                { "Count", value.Count }, { "FirstText", value.FirstText }, { "LastText", value.LastText },
                { "First", LogTime(value.FirstText) }, { "Last", LogTime(value.LastText) },
                { "Blocks", Keys(value.Blocks) }, { "BlockFirstTimes", blockFirstTimes }, { "How", value.How }, { "Name", value.Name },
                { "FirstProgress", value.FirstProgress }, { "LastProgress", value.LastProgress }
            };
        }
        var cycleOutput = new Hashtable(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in cycles)
        {
            Cycle value = pair.Value;
            var blocks = new Hashtable(StringComparer.OrdinalIgnoreCase);
            foreach (var blockPair in value.Blocks)
            {
                Block block = blockPair.Value;
                blocks[blockPair.Key] = new Hashtable
                {
                    { "Count", block.Count }, { "FirstC", block.FirstC }, { "FirstTime", block.FirstTime },
                    { "PrevC", block.PrevC }, { "PrevTime", block.PrevTime },
                    { "LastC", block.LastC }, { "LastTime", block.LastTime },
                    { "MinC", block.MinC }, { "MaxC", block.MaxC }
                };
            }
            cycleOutput[pair.Key] = new Hashtable
            {
                { "Order", value.Order.ToArray() }, { "Blocks", blocks },
                { "SegMin", value.SegMin }, { "SegMax", value.SegMax }, { "OutOfOrder", value.OutOfOrder }
            };
        }
        if (invalidCount > diagnostics.Count) diagnostics.Add("另有 " + (invalidCount - diagnostics.Count).ToString(CultureInfo.InvariantCulture) + " 条无效记录未列出");
        return new Hashtable { { "Records", recordOutput }, { "Cycles", cycleOutput }, { "Trusted", invalidCount == 0 }, { "Diagnostics", diagnostics.ToArray() } };
    }
}
'@
}

function Get-WbSessionRecords($Session, $Plan) {
    return [WbFastSessionParser]::Parse($Session.Text, $Plan.Steps)
}

# 仅当各 Block 的唯一记录数相差超过 1 时，定向补取共同轮次；正常顺序日志用首末点即可。
function Get-WbCycleCheckpoint($Session, [string]$Name, $CycleProgress, [int]$Index) {
    $states = @{}; $found = @{}
    foreach ($block in $CycleProgress.Order) { $states[$block] = @{ Seen = (New-Object 'System.Collections.Generic.HashSet[long]'); Count = 0 } }
    $m = $script:WbEventRx.Match($Session.Text)
    while ($m.Success) {
        if ([string]::Equals($m.Groups[3].Value, $Name, [System.StringComparison]::OrdinalIgnoreCase)) {
            $payload = $m.Groups[4].Value
            $cm = $script:WbCycleFastRx.Match($payload)
            if ($cm.Success) { $blockValue = $cm.Groups[1].Value; $cycleValue = $cm.Groups[2].Value }
            else {
                $blockValue = $null; $cycleValue = $null
                foreach ($tag in $script:WbTagRx.Matches($payload)) {
                    $tagName = $tag.Groups[1].Value.ToLowerInvariant()
                    if ($tagName -eq 'block') { $blockValue = $tag.Groups[2].Value } elseif ($tagName -eq 'cycle') { $cycleValue = $tag.Groups[2].Value }
                }
            }
            if ($null -ne $blockValue -and $null -ne $cycleValue) {
                $blockNumber = 0L; $cycle = 0L
                $validNumbers = [long]::TryParse([string]$blockValue, [System.Globalization.NumberStyles]::None, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$blockNumber) -and
                    [long]::TryParse([string]$cycleValue, [System.Globalization.NumberStyles]::None, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$cycle)
                $timeText = $m.Groups[1].Value + '-' + $m.Groups[2].Value
                $validTime = $false
                try { $null = ConvertTo-WbLogTime $timeText; $validTime = $true } catch { }
                $block = [string]$blockNumber
                if ($validNumbers -and $validTime -and $states.ContainsKey($block)) {
                    $state = $states[$block]
                    if ($state.Seen.Add($cycle)) {
                        if ($state.Count -eq $Index) { $found[$block] = @{ Cycle = $cycle; TimeText = $timeText } }
                        $state.Count++
                    }
                }
            }
        }
        $m = $m.NextMatch()
    }
    if ($found.Count -ne $CycleProgress.Order.Count) { return $null }
    return $found
}
