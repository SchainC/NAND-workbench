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
            if ($v.Contains($bk)) { $blocks = $v[$bk]; break }
        }
        $blockRanges = [WbRanges]::new($blocks, 'Block')
        $pages = [WbRanges]::new($v['page'], 'Page')
        $groups = $blockRanges.Groups
        $issue = $blockRanges.Issue
        if (-not $issue) { $issue = $pages.Issue }
        $trackPages = $prefix -in @('vtdistribution','readmargin','vt')
        $physical = $trackPages -or $v['MP'] -eq 'false'
        $unit = ''; $factor = 1L; $total = 0L; $stride = 1
        $width = $blockRanges.Width
        if ($trackPages) {
            # 样本中 TLC 的连续三页仅在首地址写一次 iPageNum，按物理 Block 分开计数。
            $width = 1
            if ($pages.Total -and $blockRanges.Total) {
                $unit = '页'
                $total = $blockRanges.Total * $pages.Total
                if (($v['bMode'] -eq 'TLC' -or $v['cell'] -eq 'TLC') -and $pages.Triples) {
                    $unit = '页组'; $stride = 3; $total = [long]($total / 3)
                }
            }
        }
        elseif (($prefix -in @('program','erase') -or $prefix -like 'read*') -and $groups.Count) {
            $unit = '组'
            $total = [long]$groups.Count
            if ($physical) { $unit = '块'; $total = $blockRanges.Total; $width = 1 }
            if ($pages.Total) {
                $factor = $pages.Total; $total *= $factor
                $unit = $(if ($unit -eq '块') { '页' } else { '页（按组）' })
            }
        }
        # 排除位置、工作量和等待字段。保留 MP、读模式、VT 窗口和步长等实际操作参数。
        $config = [ordered]@{}
        foreach ($field in @($v.Keys | Sort-Object)) {
            if ($field -notin @('folder','prefix','specifiedblock','block','blocks','page','duplication','delay(ms)','Loginterval')) {
                $config[$field] = $v[$field]
            }
        }
        $signature = Get-WbBytesSha ([Text.Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $config -Depth 20 -Compress)))
        $dup = ConvertTo-WbNumber ($v['duplication']) 1
        $delay = ConvertTo-WbNumber ($v['delay(ms)']) 0
        $workKey = ''
        $pagerdKey = ''
        if ($unit -and $width -gt 0) { $workKey = "$prefix|$unit|$width|$signature" }
        if ($prefix -eq 'pagerd') {
            $unit = '%'
            $total = 100L
            # 每轮百分比覆盖整个压力读取任务。配置和工作量一致时才可借用每百分点耗时。
            $configuredRounds = ConvertTo-WbNumber $v['duplication']
            if ($groups.Count -gt 0 -and $pages.Total -gt 0 -and $configuredRounds -gt 0 -and -not $issue) {
                $groupWidths = ($groups | ForEach-Object { $_.Count } | Sort-Object) -join ','
                $pageScope = ($pages.Groups | ForEach-Object { "$($_.First)-$($_.Last)" }) -join ','
                $workKey = "pagerd|$configuredRounds|$delay|$groupWidths|$pageScope|$signature"
            }
            # 兼容折算键：要求分组宽度、delay 和读配置一致；允许读次数（duplication）与选页范围/页数不同，估算时按总读取量比例折算。
            if ($groups.Count -gt 0 -and -not $issue -and $dup -gt 0) {
                $groupWidths = ($groups | ForEach-Object { $_.Count } | Sort-Object) -join ','
                $hasPages = $(if ($pages.Total -gt 0) { 1 } else { 0 })
                $pagerdKey = "pagerd-iter|$delay|$groupWidths|$hasPages|$signature"
            }
        }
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
                BlockCount = $blockRanges.Total; Prefix = $prefix
                TrackPages = $trackPages; Physical = $physical; PageStride = $stride
                Layout = $blocks -join ','
                MapAnchor = ($v['MP'] -eq 'true' -and $kind -eq 'Once' -and $prefix -in @('program','erase','read') -and $blockRanges.Width -gt 0)
                BlockRanges = $blockRanges; Pages = $pages; PageCount = $pages.Total
                WorkIssue = $issue; WorkUnit = $unit; WorkTotal = $total; Factor = $factor
                WorkKey = $workKey; PagerdKey = $pagerdKey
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
# 主窗口已载入 Runtime。独立同步工具和测试直接 dot-source 时复用同一份预编译解析器。
if (-not ('WbFastSessionParser' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'lib\Workbench.Runtime.dll')
    if (-not ('WbFastSessionParser' -as [type])) { throw '运行库缺少 NAND 解析器，请重新编译 Workbench.Runtime.dll。' }
}

function Get-WbSessionRecords($Session, $Plan, [hashtable]$BlockMaps = @{}) {
    $index = [WbFastSessionParser]::Parse($Session.Text, $Plan.Steps)
    if (-not $index.Trusted -or -not $Session.Script -or [IO.Path]::GetFileName($Session.Script) -ne $Plan.Name) { return $index }
    if (-not $BlockMaps.Count) {
        $mismatch = $false
        foreach ($record in $index.Records.Values) { if ($record.Issue) { $mismatch = $true; break } }
        if (-not $mismatch) { return $index }
    }

    # 同名脚本可能只换了测试块。用两个独立且完整的 MP 步骤核对实际起始地址序列。
    # 映射限当前续跑链和相同的原块列表，不能污染其他 Die 共用的计划缓存。
    $candidates = @{}
    foreach ($step in $Plan.Steps) {
        if (-not $step.MapAnchor -or $step.WorkIssue) { continue }
        $r = $index.Records[$step.Key]
        if (-not $r -or $r.Blocks.Count -ne $step.GroupCount) { continue }
        $key = $step.Layout
        $starts = $r.Blocks -join ','
        if (-not $candidates.ContainsKey($key)) {
            $candidates[$key] = @{ Starts = $starts; First = $step.LogKey; Mismatch = $r.Issue; Step = $step }
        } elseif ($candidates[$key].Starts -ne $starts) {
            $candidates[$key].Conflict = $true
        } elseif ($step.LogKey -ne $candidates[$key].First) {
            $candidates[$key].Confirmed = $true
        }
    }
    foreach ($key in $candidates.Keys) {
        $c = $candidates[$key]
        if (-not $c.Confirmed -or $c.Conflict -or -not $c.Mismatch -or $BlockMaps.ContainsKey($key)) { continue }
        $width = $c.Step.BlockRanges.Width
        $ranges = @(foreach ($start in $c.Starts.Split(',')) { "$start-$([long]$start + $width - 1)" })
        $actual = [WbRanges]::new($ranges, 'Block')
        if (-not $actual.Issue -and $actual.Total -eq $c.Step.BlockCount) { $BlockMaps[$key] = $actual }
    }
    if (-not $BlockMaps.Count) { return $index }
    $effective = foreach ($step in $Plan.Steps) {
        if ($step.Layout -and $BlockMaps.ContainsKey($step.Layout)) {
            $step = $step.Clone()
            $step.BlockRanges = $BlockMaps[$step.Layout]
        }
        $step
    }
    $index = [WbFastSessionParser]::Parse($Session.Text, $effective)
    $index.Remapped = $true
    return $index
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
