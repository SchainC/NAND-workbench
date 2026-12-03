# NandParser.ps1：只读解析 NAND 测试 JSON（保持原文顺序）与 session 日志。
# 本文件中的函数不修改任何输入文件。

Add-Type -AssemblyName System.Runtime.Serialization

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
    param([Parameter(Mandatory)][string]$Path)
    if (-not [System.IO.File]::Exists($Path)) { throw "文件不存在：$Path" }
    $bytes = [System.IO.File]::ReadAllBytes($Path)
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF) { $bytes = $bytes[3..($bytes.Length - 1)] }
    $reader = [System.Runtime.Serialization.Json.JsonReaderWriterFactory]::CreateJsonReader($bytes, [System.Xml.XmlDictionaryReaderQuotas]::Max)
    try {
        if (-not $reader.Read()) { throw "内容为空" }
        $node = Read-WbJsonNode $reader
    } catch {
        throw "JSON 无法解析：$Path（$($_.Exception.Message)）"
    } finally {
        $reader.Close()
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

function New-WbPlan {
    param([Parameter(Mandatory)][string]$Path)
    $full = [System.IO.Path]::GetFullPath($Path)
    $doc = Import-WbJsonFile $full
    if (-not ($doc -is [System.Collections.Specialized.OrderedDictionary])) { throw "JSON 顶层不是对象：$full" }
    $root = $doc
    if ($doc.Contains('root') -and $doc['root'] -is [System.Collections.Specialized.OrderedDictionary]) { $root = $doc['root'] }
    $diag = New-Object System.Collections.ArrayList
    $steps = New-Object System.Collections.ArrayList
    $i = 0
    foreach ($key in @($root.Keys)) {
        $v = $root[$key]
        if (-not ($v -is [System.Collections.Specialized.OrderedDictionary]) -or -not $v.Contains('folder')) { continue }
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
        [void]$steps.Add(@{
                Index      = $i; Key = [string]$key; Folder = [string]$v['folder']
                Kind       = $kind; Duplication = $dup; DelayMs = $delay
                LogInterval = (ConvertTo-WbNumber ($v['Loginterval']) $null)
                Groups     = $groups; GroupCount = $(if ($groups.Count -gt 0) { $groups.Count } else { $null })
                BlockCount = $blockCount; Prefix = (Get-WbKeyPrefix ([string]$key))
                Cell       = $(if ($v.Contains('cell')) { [string]$v['cell'] } else { '' })
            })
        if ($dup -gt 1 -and $groups.Count -eq 0) { [void]$diag.Add("步骤 $key 有循环但未找到块列表，按日志观测到的 Block 数计算组数") }
    }
    if ($steps.Count -eq 0) { throw "JSON 中未找到任何带 folder 的测试步骤：$full" }
    $title = ''
    if ($doc.Contains('parameter_') -and $doc['parameter_'] -is [System.Collections.Specialized.OrderedDictionary] -and $doc['parameter_'].Contains('TaskID')) { $title = [string]$doc['parameter_']['TaskID'] }
    return @{
        Path = $full; Name = [System.IO.Path]::GetFileName($full); Title = $title
        Sha256 = (Get-WbPlanSha $full); Steps = $steps; StepCount = $steps.Count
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
    $fs = [System.IO.FileStream]::new($full, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    $length = $fs.Length
    $sr = [System.IO.StreamReader]::new($fs, [System.Text.Encoding]::UTF8, $true)
    try { $text = $sr.ReadToEnd() } finally { $sr.Dispose() }
    $writeTime = [System.IO.File]::GetLastWriteTime($full)

    # 末尾未换行的记录：去掉所有完整字段后若还有残余内容，说明写到一半，不参与计算
    $scan = $text; $partial = 0
    $lastStart = $text.LastIndexOf("`n") + 1
    if ($lastStart -lt $text.Length) {
        $lastLine = $text.Substring($lastStart).TrimEnd("`r")
        $lm = [regex]::Match($lastLine, '^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+(.*)$')
        if ($lm.Success) {
            $rest = $script:WbTagRx.Replace($lm.Groups[3].Value, '').Trim()
            if ($rest -ne '' -or -not $script:WbTagRx.IsMatch($lm.Groups[3].Value)) { $partial = 1; $scan = $text.Substring(0, $lastStart) }
        }
    }

    $header = [ordered]@{}
    $first = $script:WbFirstRx.Match($scan)
    $headText = $scan
    if ($first.Success) { $headText = $scan.Substring(0, $first.Index) }
    foreach ($h in [regex]::Matches($headText, '(?m)^[ \t]*<(\w+)[ \t]*>[ \t]*(.*?)[ \t]*\r?$')) { $header[$h.Groups[1].Value] = $h.Groups[2].Value }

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
        Header = $header
        Script = $(if ($header.Contains('Script')) { [string]$header['Script'] } else { $null })
        Die = $(if ($header.Contains('Die')) { ([string]$header['Die']).Trim() } else { $null })
        Text = $scan
        FirstEventTime = $firstTime; LastEventTime = $lastTime
        PartialLines = $partial
    }
}

function Find-WbSessionPlanPath($Session, [string]$SelectedPlanPath) {
    if (-not $Session.Script) { return $null }
    if ([System.IO.File]::Exists($Session.Script)) { return $Session.Script }
    # 机台上的绝对路径在本机可能无效，只按日志记录的完整文件名匹配本地副本。
    $name = [System.IO.Path]::GetFileName($Session.Script)
    if (-not $name) { return $null }
    foreach ($dir in @([System.IO.Path]::GetDirectoryName($SelectedPlanPath), $Session.Dir)) {
        if (-not $dir) { continue }
        $candidate = Join-Path $dir $name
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
    $rx = [regex]::new((Get-WbStepPattern $Name) + '<block>[ \t]*(\d+)[ \t]+<cycle>[ \t]*(\d+)')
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
$script:WbCycleFastRx = [regex]::new('(?i)<block>[ \t]*(\d+)[ \t]+<cycle>[ \t]*(\d+)', [System.Text.RegularExpressions.RegexOptions]::Compiled)
$script:WbBlockFastRx = [regex]::new('(?i)<block>[ \t]*(\d+)', [System.Text.RegularExpressions.RegexOptions]::Compiled)
# 大量事件在 PowerShell 中逐条写哈希表仍会造成长时间 UI 阻塞，核心聚合由内存编译的 C# 完成。
if (-not ('WbFastSessionParser' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

public static class WbFastSessionParser
{
    private sealed class Step { public string Key, Folder, Kind; }
    private sealed class Alias { public Step Step; public string How; }
    private sealed class Record
    {
        public int Count;
        public string FirstText, LastText, How, Name;
        public readonly Dictionary<string, bool> Blocks = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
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
    private static readonly Regex CycleRx = new Regex(@"(?i)<block>[ \t]*(\d+)[ \t]+<cycle>[ \t]*(\d+)", RegexOptions.Compiled);
    private static readonly Regex BlockRx = new Regex(@"(?i)<block>[ \t]*(\d+)", RegexOptions.Compiled);
    private static readonly Regex TagRx = new Regex(@"(?i)<([^>]+)>[ \t]*([^<\s]+)", RegexOptions.Compiled);

    private static string Get(IDictionary item, string key)
    {
        return item.Contains(key) && item[key] != null ? Convert.ToString(item[key], CultureInfo.InvariantCulture) : "";
    }
    private static long Number(string text)
    {
        return long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }
    private static DateTime LogTime(string text)
    {
        return DateTime.SpecifyKind(DateTime.ParseExact(text, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture), DateTimeKind.Local);
    }
    private static string[] Keys(Dictionary<string, bool> values)
    {
        string[] result = new string[values.Count];
        values.Keys.CopyTo(result, 0);
        return result;
    }

    public static Hashtable Parse(string text, IEnumerable steps)
    {
        var aliases = new Dictionary<string, Alias>(StringComparer.OrdinalIgnoreCase);
        var folderOwners = new Dictionary<string, List<Step>>(StringComparer.OrdinalIgnoreCase);
        foreach (object item in steps)
        {
            IDictionary dict = item as IDictionary;
            if (dict == null) continue;
            var step = new Step { Key = Get(dict, "Key"), Folder = Get(dict, "Folder"), Kind = Get(dict, "Kind") };
            aliases[step.Key] = new Alias { Step = step, How = "key" };
            List<Step> owners;
            if (!folderOwners.TryGetValue(step.Folder, out owners))
            {
                owners = new List<Step>();
                folderOwners[step.Folder] = owners;
            }
            owners.Add(step);
        }
        foreach (var pair in folderOwners)
            if (pair.Value.Count == 1) aliases[pair.Key] = new Alias { Step = pair.Value[0], How = "folder" };

        var records = new Dictionary<string, Record>(StringComparer.OrdinalIgnoreCase);
        var cycles = new Dictionary<string, Cycle>(StringComparer.OrdinalIgnoreCase);
        Match match = EventRx.Match(text ?? "");
        while (match.Success)
        {
            Alias alias;
            string name = match.Groups[3].Value;
            if (aliases.TryGetValue(name, out alias))
            {
                Step step = alias.Step;
                string timeText = match.Groups[1].Value + "-" + match.Groups[2].Value;
                Record record;
                if (!records.TryGetValue(step.Key, out record))
                {
                    record = new Record { FirstText = timeText, How = alias.How, Name = name };
                    records[step.Key] = record;
                }
                record.Count++;
                record.LastText = timeText;
                string payload = match.Groups[4].Value;
                if (step.Kind == "Cycle")
                {
                    Match cm = CycleRx.Match(payload);
                    string blockValue = null, cycleValue = null;
                    if (cm.Success)
                    {
                        blockValue = cm.Groups[1].Value;
                        cycleValue = cm.Groups[2].Value;
                    }
                    else
                    {
                        foreach (Match tag in TagRx.Matches(payload))
                        {
                            string tagName = tag.Groups[1].Value;
                            if (tagName.Equals("block", StringComparison.OrdinalIgnoreCase)) blockValue = tag.Groups[2].Value;
                            else if (tagName.Equals("cycle", StringComparison.OrdinalIgnoreCase)) cycleValue = tag.Groups[2].Value;
                        }
                    }
                    if (blockValue != null && cycleValue != null)
                    {
                        string blockName = Number(blockValue).ToString(CultureInfo.InvariantCulture);
                        long cycleNumber = Number(cycleValue);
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
                }
                else
                {
                    Match bm = BlockRx.Match(payload);
                    if (bm.Success) record.Blocks[Number(bm.Groups[1].Value).ToString(CultureInfo.InvariantCulture)] = true;
                }
            }
            match = match.NextMatch();
        }

        var recordOutput = new Hashtable(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in records)
        {
            Record value = pair.Value;
            recordOutput[pair.Key] = new Hashtable
            {
                { "Count", value.Count }, { "FirstText", value.FirstText }, { "LastText", value.LastText },
                { "First", LogTime(value.FirstText) }, { "Last", LogTime(value.LastText) },
                { "Blocks", Keys(value.Blocks) }, { "How", value.How }, { "Name", value.Name }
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
        return new Hashtable { { "Records", recordOutput }, { "Cycles", cycleOutput } };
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
                $block = [string][long]$blockValue
                if ($states.ContainsKey($block)) {
                    $state = $states[$block]; $cycle = [long]$cycleValue
                    if ($state.Seen.Add($cycle)) {
                        if ($state.Count -eq $Index) { $found[$block] = @{ Cycle = $cycle; TimeText = ($m.Groups[1].Value + '-' + $m.Groups[2].Value) } }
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
