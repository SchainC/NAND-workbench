# links-test.ps1：验证 C# Workbench.Links.dll 的校验、存储、分组、排序与备份恢复。
param(
    [string]$Repo = ''
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
$dllPath = Join-Path $Repo 'app\lib\Workbench.Links.dll'
if (-not [IO.File]::Exists($dllPath)) { throw "缺少 DLL：$dllPath" }
Add-Type -Path $dllPath

$run = Join-Path $env:TEMP ('wb-links-test-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$script:Pass = 0
$script:Fail = 0
function Assert-True([bool]$Condition, [string]$Name, [string]$Detail = '') {
    if ($Condition) { $script:Pass++; Write-Host "PASS $Name" }
    else { $script:Fail++; Write-Host ("FAIL $Name" + $(if ($Detail) { " :: $Detail" } else { '' })) }
}

function Write-Utf8NoBom([string]$Path, [string]$Content) {
    $parent = Split-Path -Parent $Path
    if (-not [IO.Directory]::Exists($parent)) { [void][IO.Directory]::CreateDirectory($parent) }
    [IO.File]::WriteAllText($Path, $Content, (New-Object Text.UTF8Encoding($false)))
}

function Read-Utf8Text([string]$Path) {
    return [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8)
}

function Get-FileBase64OrNull([string]$Path) {
    if ([IO.File]::Exists($Path)) { return [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path)) }
    return $null
}

$script:StoreTempPatterns = @(
    'links.json.*.tmp',
    'links.replaced.*.tmp',
    'links.bakold.*.tmp',
    'links.evicted.*.tmp',
    'links.oldprimary.*.tmp',
    'links.restore.*.tmp'
)

function Get-StoreOwnTempFiles([string]$Dir, [switch]$Recurse) {
    if (-not [IO.Directory]::Exists($Dir)) { return @() }
    $opts = [IO.SearchOption]::TopDirectoryOnly
    if ($Recurse) { $opts = [IO.SearchOption]::AllDirectories }
    $seen = @{}
    foreach ($pat in $script:StoreTempPatterns) {
        foreach ($f in [IO.Directory]::GetFiles($Dir, $pat, $opts)) {
            $seen[$f] = $true
        }
    }
    return @($seen.Keys)
}

function New-TestLink([string]$Name, [string]$Url, [string]$Group = '') {
    $item = New-Object Workbench.Links.LinkItem
    $item.Name = $Name
    $item.Url = $Url
    $item.Group = $Group
    return $item
}

function Invoke-WriteEntry([string]$Kind, $Store, $Item) {
    switch ($Kind) {
        'Upsert' { [void]$Store.Upsert($Item); break }
        'Delete' { [void]$Store.Delete('probe-id'); break }
        'MoveInGroup' { [void]$Store.MoveInGroup('probe-id', 1); break }
        'RenameGroup' { [void]$Store.RenameGroup('测试源组', '测试目标组'); break }
        'Save' { [void]$Store.Save([Workbench.Links.LinkItem[]]@($Item)); break }
        default { throw "未知写入口：$Kind" }
    }
}

function Test-FiveWritesBlocked($Stores, [string]$Dir, [bool]$ExpectReadOnlyProtection = $true) {
    $mainPath = Join-Path $Dir 'links.json'
    $bakPath = Join-Path $Dir 'links.backup.json'
    $mainBefore = Get-FileBase64OrNull $mainPath
    $bakBefore = Get-FileBase64OrNull $bakPath
    $kinds = @('Upsert', 'Delete', 'MoveInGroup', 'RenameGroup', 'Save')
    $problems = New-Object System.Collections.Generic.List[string]
    for ($i = 0; $i -lt $kinds.Count; $i++) {
        $kind = $kinds[$i]
        $store = $Stores[$i]
        $item = New-TestLink '写入探测' 'https://probe.example.com' '测试源组'
        $item.Id = 'probe-id'
        $threw = $false
        $isInvalidOp = $false
        try { Invoke-WriteEntry $kind $store $item }
        catch {
            $threw = $true
            $ex = $_.Exception.GetBaseException()
            $isInvalidOp = ($ex -is [InvalidOperationException])
            if (-not $isInvalidOp) { $problems.Add("$kind 抛出非 InvalidOperationException：$($ex.GetType().Name)") }
        }
        if (-not $threw) { $problems.Add("$kind 未抛异常（发生写入！）") }
        $mNow = Get-FileBase64OrNull $mainPath
        $bNow = Get-FileBase64OrNull $bakPath
        if (-not ($mainBefore -ceq $mNow -and $bakBefore -ceq $bNow)) {
            $problems.Add("$kind 后立即可见主备文件字节变化！")
        }
        if ($ExpectReadOnlyProtection) {
            if (-not $store.RecoveryRequired) { $problems.Add("$kind 拒写后 RecoveryRequired 不是 true") }
            if ([string]::IsNullOrEmpty($store.LastLoadError)) { $problems.Add("$kind 拒写后 LastLoadError 为空") }
        }
    }
    $mainAfter = Get-FileBase64OrNull $mainPath
    $bakAfter = Get-FileBase64OrNull $bakPath
    $bytesSame = ($mainBefore -ceq $mainAfter -and $bakBefore -ceq $bakAfter)
    return [pscustomobject]@{
        Ok = ($problems.Count -eq 0 -and $bytesSame)
        Detail = (($problems -join '；') + $(if (-not $bytesSame) { '；主备文件字节发生变化！' } else { '' }))
    }
}

function Test-SingleWriteRefused([string]$Kind, $Store, [string]$Dir, [bool]$ExpectRecoveryRequired = $true) {
    $mainPath = Join-Path $Dir 'links.json'
    $bakPath = Join-Path $Dir 'links.backup.json'
    $mainBefore = Get-FileBase64OrNull $mainPath
    $bakBefore = Get-FileBase64OrNull $bakPath
    $recBefore = @(Get-ChildItem -LiteralPath $Dir -Filter 'links.recovery-*.json' -ErrorAction SilentlyContinue).Count
    $threwInvalidOp = $false
    $exDetail = ''
    try {
        $item = New-TestLink '写入探测' 'https://probe.example.com' '测试源组'
        $item.Id = 'probe-id'
        Invoke-WriteEntry $Kind $Store $item
    } catch {
        $ex = $_.Exception.GetBaseException()
        $exDetail = "$($ex.GetType().Name): $($ex.Message)"
        $threwInvalidOp = ($ex -is [InvalidOperationException])
    }
    $mainAfter = Get-FileBase64OrNull $mainPath
    $bakAfter = Get-FileBase64OrNull $bakPath
    $recAfter = @(Get-ChildItem -LiteralPath $Dir -Filter 'links.recovery-*.json' -ErrorAction SilentlyContinue).Count
    $bytesOk = ($mainBefore -ceq $mainAfter -and $bakBefore -ceq $bakAfter -and $recBefore -eq $recAfter)
    $stateOk = $true
    if ($ExpectRecoveryRequired) {
        $stateOk = ([bool]$Store.RecoveryRequired -and -not [string]::IsNullOrEmpty($Store.LastLoadError))
    }
    return [pscustomobject]@{
        Ok = ($threwInvalidOp -and $bytesOk -and $stateOk)
        ThrewInvalidOp = $threwInvalidOp
        BytesOk = $bytesOk
        StateOk = $stateOk
        Detail = $exDetail
        RecoveryRequired = [bool]$Store.RecoveryRequired
        LastLoadError = [string]$Store.LastLoadError
        MainB64 = $mainAfter
        BakB64 = $bakAfter
    }
}

function Test-ContainsAllNeedles([string]$Text, [string[]]$Needles) {
    $missing = @($Needles | Where-Object { -not $Text.Contains($_) })
    return ($missing.Count -eq 0)
}

function Get-MissingNeedles([string]$Text, [string[]]$Needles) {
    return (@($Needles | Where-Object { -not $Text.Contains($_) }) -join ' | ')
}

function Get-ItemBlockRaw([string]$Json, [string]$Id) {
    $needle = '"id": "' + $Id + '"'
    $idx = $Json.IndexOf($needle, [StringComparison]::Ordinal)
    if ($idx -lt 0) { return '' }
    $nextItem = $Json.IndexOf("`n    {", $idx + $needle.Length, [StringComparison]::Ordinal)
    $endArr = $Json.IndexOf("`n  ]", $idx + $needle.Length, [StringComparison]::Ordinal)
    $end = $Json.Length
    if ($nextItem -ge 0 -and $nextItem -lt $end) { $end = $nextItem }
    if ($endArr -ge 0 -and $endArr -lt $end) { $end = $endArr }
    return $Json.Substring($idx, $end - $idx)
}

try {
    # 1. 空目录不预填、不主动创建文件
    $emptyDir = Join-Path $run 'empty'
    $store = New-Object Workbench.Links.LinkStore($emptyDir)
    $initial = $store.Load()
    Assert-True ($initial.Count -eq 0 -and -not [IO.File]::Exists($store.FilePath)) '初始状态为空且不创建 links.json'

    # 2. URL 标准化与安全白名单校验
    $norm = ''; $err = ''
    $ok1 = [Workbench.Links.LinkValidation]::TryNormalizeUrl('wiki.corp.local/docs', [ref]$norm, [ref]$err)
    Assert-True ($ok1 -and $norm -eq 'https://wiki.corp.local/docs') '缺省协议域名自动补全 https://' $norm
    $ok2 = [Workbench.Links.LinkValidation]::TryNormalizeUrl('http://10.0.0.10:8080/lab', [ref]$norm, [ref]$err)
    Assert-True ($ok2 -and $norm -eq 'http://10.0.0.10:8080/lab') '保留显式 http 和端口' $norm
    foreach ($bad in @('', '   ', 'https://bad host.com', 'file:///C:/Windows/win.ini', 'javascript:alert(1)', '\\server\share', 'C:\temp\a.html')) {
        $badOk = [Workbench.Links.LinkValidation]::TryNormalizeUrl($bad, [ref]$norm, [ref]$err)
        Assert-True (-not $badOk) "拒绝不安全或非法链接 [$bad]"
    }

    # 3. Upsert、Monogram、DisplayHost、BuildGroups 与搜索
    $a = New-Object Workbench.Links.LinkItem
    $a.Name = '门户首页'; $a.Url = 'portal.corp.local'; $a.Group = '日常办公'; $a.Note = '内部入口'
    $savedA = $store.Upsert($a)

    $b = New-Object Workbench.Links.LinkItem
    $b.Name = 'OA 审批'; $b.Url = 'https://oa.corp.local/flow'; $b.Group = '日常办公'
    $savedB = $store.Upsert($b)

    $c = New-Object Workbench.Links.LinkItem
    $c.Name = 'Lab 看板'; $c.Url = 'http://10.0.0.10:8080/lab/status'; $c.Group = '工程测试'
    $savedC = $store.Upsert($c)

    $d = New-Object Workbench.Links.LinkItem
    $d.Name = '未分组站点'; $d.Url = 'misc.corp.local'; $d.Group = ''
    $savedD = $store.Upsert($d)

    Assert-True ($savedA.Monogram -eq '门' -and $savedB.Monogram -eq 'OA' -and $savedD.DisplayGroup -eq '常用网址') 'Monogram 与默认分组正确' "$($savedA.Monogram)/$($savedB.Monogram)/$($savedD.DisplayGroup)"
    Assert-True ($savedC.DisplayHost -eq '10.0.0.10:8080/lab/status') 'DisplayHost 保留端口与短路径' $savedC.DisplayHost

    $loaded = $store.Load()
    Assert-True ($loaded.Count -eq 4) '写入并重新读取 4 条记录'
    $groups = $store.BuildGroups($loaded, '')
    Assert-True ($groups.Count -eq 3 -and $groups[0].GroupName -eq '日常办公' -and $groups[0].Count -eq 2 -and $groups[1].GroupName -eq '工程测试' -and $groups[2].GroupName -eq '常用网址') '分组聚合并保持顺序'

    $filtered = $store.BuildGroups($loaded, '10.0.0.10')
    Assert-True ($filtered.Count -eq 1 -and $filtered[0].Items[0].Id -eq $savedC.Id) '支持按 IP/URL 过滤'
    $filteredNote = $store.BuildGroups($loaded, '内部入口')
    Assert-True ($filteredNote.Count -eq 1 -and $filteredNote[0].Items[0].Id -eq $savedA.Id) '支持按备注过滤'

    # 4. 更新保留 CreatedAt 且不生成重复项
    $savedA.Name = '门户首页-新版'
    $updatedA = $store.Upsert($savedA)
    Assert-True ($updatedA.Id -eq $savedA.Id -and $updatedA.CreatedAt -eq $savedA.CreatedAt -and $store.Load().Count -eq 4) '编辑保留原 ID 与 CreatedAt'

    # 5. 同组排序不影响其他分组顺序
    $moved = $store.MoveInGroup($savedB.Id, -1)
    $afterMove = $store.BuildGroups($store.Load(), '')
    Assert-True ($moved -and $afterMove[0].Items[0].Id -eq $savedB.Id -and $afterMove[0].Items[1].Id -eq $savedA.Id -and $afterMove[1].GroupName -eq '工程测试') '同组上移不破坏组间顺序'

    # 6. JSON 文件无 BOM 且保留可读中文
    $bytes = [IO.File]::ReadAllBytes($store.FilePath)
    $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    $rawJson = [IO.File]::ReadAllText($store.FilePath, [Text.Encoding]::UTF8)
    Assert-True ((-not $hasBom) -and $rawJson.Contains('门户首页-新版')) 'links.json 为无 BOM UTF-8 且中文可读'

    $renameDir = Join-Path $run 'rename'
    $renameStore = New-Object Workbench.Links.LinkStore($renameDir)
    foreach ($group in @('TooLs', 'tools', '学习')) {
        $link = New-Object Workbench.Links.LinkItem
        $link.Name = "示例 $group"
        $link.Url = 'https://example.com'
        $link.Group = $group
        $link.Note = '保存原备注'
        [void]$renameStore.Upsert($link)
    }
    $before = $renameStore.Load()
    $changed = $renameStore.RenameGroup('tools', '  TOOLS  ')
    $after = (New-Object Workbench.Links.LinkStore($renameDir)).Load()
    Assert-True ($changed -eq 2 -and $after[0].Group -ceq 'TOOLS' -and $after[1].Group -ceq 'TOOLS') '同时更新组内多个网址，支持大小写修正和去掉首尾空格'
    $metadataPreserved = $after.Count -eq $before.Count
    for ($i = 0; $i -lt $before.Count; $i++) {
        foreach ($property in @('Id', 'Name', 'Url', 'Note', 'SortOrder', 'CreatedAt')) {
            $metadataPreserved = $metadataPreserved -and $before[$i].$property -ceq $after[$i].$property
        }
    }
    Assert-True ($metadataPreserved -and $after[2].Group -ceq '学习' -and $after[2].UpdatedAt -ceq $before[2].UpdatedAt) '保留网址内容、顺序和其他分组'

    $originalJson = [IO.File]::ReadAllText($renameStore.FilePath, [Text.Encoding]::UTF8)
    $originalBackup = [IO.File]::ReadAllText($renameStore.BackupPath, [Text.Encoding]::UTF8)
    foreach ($case in @(
        @{ From = 'TOOLS'; To = '  '; Detail = '空名称' },
        @{ From = 'TOOLS'; To = ('甲' * 41); Detail = '超过 40 字符' },
        @{ From = '学习'; To = 'tools'; Detail = '已有分组重名' },
        @{ From = 'TOOLS'; To = '常用网址'; Detail = '默认分组作为目标' },
        @{ From = '常用网址'; To = '默认'; Detail = '默认分组改名' }
    )) {
        $rejected = $false
        try { [void]$renameStore.RenameGroup($case.From, $case.To) }
        catch { $rejected = $_.Exception.GetBaseException() -is [ArgumentException] }
        Assert-True $rejected ("拒绝重命名：" + $case.Detail)
    }
    Assert-True ($renameStore.RenameGroup('TOOLS', 'TOOLS') -eq 0 -and $renameStore.RenameGroup('不存在的组', '归档') -eq 0) '同名或找不到源分组时没有变更'
    Assert-True ($originalJson -ceq [IO.File]::ReadAllText($renameStore.FilePath, [Text.Encoding]::UTF8) -and
                 $originalBackup -ceq [IO.File]::ReadAllText($renameStore.BackupPath, [Text.Encoding]::UTF8)) '无效操作保留主文件和备份'
    $longName = ('甲' * 40)
    $changed = $renameStore.RenameGroup('TOOLS', $longName)
    $renamed = $renameStore.BuildGroups($renameStore.Load(), $longName)
    Assert-True ($changed -eq 2 -and $renamed.Count -eq 1 -and $renamed[0].Count -eq 2) '40 字符的新分组名称可保存和搜索'
    [IO.File]::WriteAllText($renameStore.FilePath, '{broken', (New-Object Text.UTF8Encoding($false)))
    $restored = $renameStore.Load()
    Assert-True ($renameStore.RecoveredFromBackup -and $restored[0].Group -ceq 'TOOLS' -and $restored[1].Group -ceq 'TOOLS') '重命名后可从备份恢复整个旧分组'

    # 7. 删除并验证备份恢复保护
    $deleted = $store.Delete($savedD.Id)
    Assert-True ($deleted -and $store.Load().Count -eq 3 -and [IO.File]::Exists($store.BackupPath)) '删除生效并生成备份文件'

    [IO.File]::WriteAllText($store.FilePath, '{corrupt json', (New-Object Text.UTF8Encoding($false)))
    $recovered = $store.Load()
    Assert-True ($store.RecoveredFromBackup -and -not $store.RecoveryRequired -and $recovered.Count -eq 4) '主文件损坏时自动从备份恢复'
    $e = New-Object Workbench.Links.LinkItem
    $e.Name = '恢复后新增'; $e.Url = 'after.corp.local'
    [void]$store.Upsert($e)
    $recoveryFiles = @(Get-ChildItem -LiteralPath $emptyDir -Filter 'links.recovery-*.json')
    Assert-True ($recoveryFiles.Count -eq 1 -and [IO.File]::Exists($store.BackupPath) -and -not $store.RecoveredFromBackup) '恢复后首次保存保留原备份文件'

    [IO.File]::WriteAllText($store.FilePath, '{bad1', (New-Object Text.UTF8Encoding($false)))
    [IO.File]::WriteAllText($store.BackupPath, '{bad2', (New-Object Text.UTF8Encoding($false)))
    $bothBad = $store.Load()
    Assert-True ($bothBad.Count -eq 0 -and $store.RecoveryRequired) '主备双坏进入恢复保护模式'
    $blockedSave = $false
    try { $store.Save(@()) } catch { $blockedSave = $true }
    Assert-True ($blockedSave -and ([IO.File]::ReadAllText($store.FilePath, [Text.Encoding]::UTF8) -eq '{bad1')) '恢复保护阻止覆盖损坏的主文件'

    # 8. 合法空数组 items:[] 正常加载且可写
    $emptyArrDir = Join-Path $run 'empty-array'
    $emptyArrMain = Join-Path $emptyArrDir 'links.json'
    Write-Utf8NoBom $emptyArrMain '{"version":1,"items":[]}'
    $es0 = New-Object Workbench.Links.LinkStore($emptyArrDir)
    $el0 = $es0.Load()
    Assert-True ($el0.Count -eq 0 -and -not $es0.RecoveryRequired -and -not $es0.RecoveredFromBackup) '合法空数组 items:[] 正常加载'
    $es0.Save([Workbench.Links.LinkItem[]]@())
    [void]$es0.Upsert((New-TestLink '空态新增' 'https://empty.example.com' ''))
    Assert-True ($es0.Load().Count -eq 1 -and -not $es0.RecoveryRequired -and (Read-Utf8Text $emptyArrMain).Contains('空态新增')) '合法空数组 items:[] 可直接 Save 空表并 Upsert 写入'

    # 9. 历史合法字段宽容：空 group/note、null 或缺省 sortOrder/createdAt/updatedAt
    $histDir = Join-Path $run 'history-fields'
    $histMain = Join-Path $histDir 'links.json'
    $histJson = @'
{"version":1,"items":[{"id":"h1","name":"甲","url":"https://a.example","group":"","note":""},{"id":"h2","name":"乙","url":"https://b.example","group":null,"note":null,"sortOrder":null,"createdAt":null,"updatedAt":null},{"id":"h3","name":"丙","url":"https://c.example","sortOrder":7,"createdAt":"2024-01-02T03:04:05Z"}]}
'@
    Write-Utf8NoBom $histMain $histJson
    $hs = New-Object Workbench.Links.LinkStore($histDir)
    $hl = $hs.Load()
    Assert-True ($hl.Count -eq 3 -and -not $hs.RecoveryRequired -and
        $hl[0].Group -ceq '' -and $hl[0].Note -ceq '' -and $hl[0].SortOrder -eq 0 -and $hl[0].CreatedAt -ceq '' -and
        $hl[1].Group -ceq '' -and $hl[1].Note -ceq '' -and $hl[1].SortOrder -eq 1 -and $hl[1].UpdatedAt -ceq '' -and
        $hl[2].Group -ceq '' -and $hl[2].SortOrder -eq 7 -and $hl[2].CreatedAt -ceq '2024-01-02T03:04:05Z') '历史合法空 group/note 与缺省/null 时间排序字段正常加载'

    # 10. 未来版本主文件（version > 1 或大整数正溢出）严禁回退备份，硬只读
    $v2Dir = Join-Path $run 'v2-main-v1-backup'
    $v2Main = Join-Path $v2Dir 'links.json'
    $v2Bak = Join-Path $v2Dir 'links.backup.json'
    Write-Utf8NoBom $v2Main '{"version":2,"items":[{"id":"v2-1","name":"新版","url":"https://v2.example"}],"v2Extra":true}'
    Write-Utf8NoBom $v2Bak '{"version":1,"items":[{"id":"bak-1","name":"旧备份","url":"https://bak.example"}]}'
    $vs = New-Object Workbench.Links.LinkStore($v2Dir)
    $vl = $vs.Load()
    Assert-True ($vl.Count -eq 0 -and $vs.RecoveryRequired -and -not $vs.RecoveredFromBackup -and
        $vs.LastLoadError -ceq 'links.json：不支持的数据版本 2（当前仅支持版本 1），已进入只读保护模式。') 'v2 主文件 Load 返回空并进入只读（绝不回退 v1 备份）' $vs.LastLoadError
    $freshV2Stores = @(1..5 | ForEach-Object { New-Object Workbench.Links.LinkStore($v2Dir) })
    $chkV2Fresh = Test-FiveWritesBlocked $freshV2Stores $v2Dir
    Assert-True $chkV2Fresh.Ok 'v2 主+v1 备：新实例直调全部 5 个写入口抛 InvalidOperationException 且主备字节不变' $chkV2Fresh.Detail
    $sameV2Stores = @($vs, $vs, $vs, $vs, $vs)
    $chkV2Same = Test-FiveWritesBlocked $sameV2Stores $v2Dir
    Assert-True $chkV2Same.Ok 'v2 主+v1 备：Load 后同一实例全部 5 个写入口均拒写且主备字节不变' $chkV2Same.Detail

    $vOverflowDir = Join-Path $run 'version-overflow'
    $vOverflowMain = Join-Path $vOverflowDir 'links.json'
    Write-Utf8NoBom $vOverflowMain '{"version":99999999999999999999,"items":[]}'
    Copy-Item -LiteralPath $v2Bak -Destination (Join-Path $vOverflowDir 'links.backup.json') -Force
    $vos = New-Object Workbench.Links.LinkStore($vOverflowDir)
    $vol = $vos.Load()
    Assert-True ($vol.Count -eq 0 -and $vos.RecoveryRequired -and -not $vos.RecoveredFromBackup -and $vos.LastLoadError.Contains('99999999999999999999') -and $vos.LastLoadError.Contains('不支持的数据版本')) 'version 大整数正值溢出按未来版本硬只读处理'

    $vLowDir = Join-Path $run 'version-low'
    $vLowMain = Join-Path $vLowDir 'links.json'
    Write-Utf8NoBom $vLowMain '{"version":0,"items":[{"id":"low","name":"旧版","url":"https://low.example"}]}'
    Copy-Item -LiteralPath $v2Bak -Destination (Join-Path $vLowDir 'links.backup.json') -Force
    $vls = New-Object Workbench.Links.LinkStore($vLowDir)
    $vll = $vls.Load()
    Assert-True ($vls.RecoveredFromBackup -and -not $vls.RecoveryRequired -and $vll.Count -eq 1 -and $vll[0].Id -ceq 'bak-1' -and $vls.LastLoadError.Contains('version')) 'version < 1 不属于未来版本，按损坏处理可从合法备份恢复'

    # 11. 新实例未 Load 直接 Save 已有文件被拒；全新空目录允许直调 Save 建首文件
    $noLoadDir = Join-Path $run 'no-load-save'
    $noLoadMain = Join-Path $noLoadDir 'links.json'
    $noLoadBak = Join-Path $noLoadDir 'links.backup.json'
    Write-Utf8NoBom $noLoadMain '{"version":1,"items":[{"id":"n1","name":"原条目","url":"https://n1.example","extKeep":"yes"}]}'
    Write-Utf8NoBom $noLoadBak '{"version":1,"items":[{"id":"n1","name":"原备份","url":"https://n1.example"}]}'
    $ns = New-Object Workbench.Links.LinkStore($noLoadDir)
    $nlMainBefore = Get-FileBase64OrNull $noLoadMain
    $nlBakBefore = Get-FileBase64OrNull $noLoadBak
    $noLoadRejected = $false
    $nlItem = New-TestLink '直写条目' 'https://direct.example' ''
    $nlItem.Id = 'nl-1'
    try { $ns.Save([Workbench.Links.LinkItem[]]@($nlItem)) }
    catch { $noLoadRejected = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
    Assert-True ($noLoadRejected -and $nlMainBefore -ceq (Get-FileBase64OrNull $noLoadMain) -and $nlBakBefore -ceq (Get-FileBase64OrNull $noLoadBak) -and -not [string]::IsNullOrEmpty($ns.LastLoadError)) '新实例未 Load 直接 Save 已有文件被拒绝且主备字节不变' $ns.LastLoadError

    $brandNewDir = Join-Path $run 'brand-new-direct-save'
    $bsNew = New-Object Workbench.Links.LinkStore($brandNewDir)
    $bnItem = New-TestLink '基准首写' 'https://bench.example.com' '基准组'
    $bnItem.Id = 'bench-1'
    $bsNew.Save([Workbench.Links.LinkItem[]]@($bnItem))
    Assert-True ([IO.File]::Exists($bsNew.FilePath) -and $bsNew.Load().Count -eq 1) '全新空目录（主备均不存在）允许新实例直接 Save 创建首个 links.json'

    # 12. Load 成功后外部修改/篡改主文件，Save 拒绝覆盖
    $tamperDir = Join-Path $run 'tamper-after-load'
    $ts = New-Object Workbench.Links.LinkStore($tamperDir)
    [void]$ts.Upsert((New-TestLink '原始A' 'https://a.tamper.example' '组甲'))
    [void]$ts.Upsert((New-TestLink '原始B' 'https://b.tamper.example' '组乙'))
    $tLoaded = $ts.Load()
    Write-Utf8NoBom $ts.FilePath ((Read-Utf8Text $ts.FilePath) + "`n")
    $tamperedMainAfterExternal = Get-FileBase64OrNull $ts.FilePath
    $tamperBakBefore = Get-FileBase64OrNull $ts.BackupPath
    $tamperRejected = $false
    try { $ts.Save($tLoaded) } catch { $tamperRejected = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
    Assert-True ($tamperRejected -and $tamperedMainAfterExternal -ceq (Get-FileBase64OrNull $ts.FilePath) -and $tamperBakBefore -ceq (Get-FileBase64OrNull $ts.BackupPath)) 'Load 后外部修改主文件（哈希变化），Save 拒绝覆盖且主备字节不变'

    [void]$ts.Load()
    $tLoaded2 = $ts.Load()
    Write-Utf8NoBom $ts.FilePath '{"version":2,"items":[]}'
    $v2ExternalBytes = Get-FileBase64OrNull $ts.FilePath
    $v2TamperRejected = $false
    try { $ts.Save($tLoaded2) } catch { $v2TamperRejected = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
    Assert-True ($v2TamperRejected -and $ts.RecoveryRequired -and $v2ExternalBytes -ceq (Get-FileBase64OrNull $ts.FilePath)) 'Load 后外部改为 v2 主文件，Save 拒绝覆盖并升级为只读保护'

    $appearDir = Join-Path $run 'external-create-after-load'
    $as = New-Object Workbench.Links.LinkStore($appearDir)
    [void]$as.Load()
    Write-Utf8NoBom $as.FilePath '{"version":1,"items":[{"id":"ext-new","name":"外部新建","url":"https://extnew.example"}]}'
    $appearBytes = Get-FileBase64OrNull $as.FilePath
    $appearRejected = $false
    try { $as.Save([Workbench.Links.LinkItem[]]@()) } catch { $appearRejected = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
    Assert-True ($appearRejected -and $appearBytes -ceq (Get-FileBase64OrNull $as.FilePath)) '快照记录主文件不存在但写前外部新建文件时拒绝覆盖'

    # 13. 双损下全部 5 个写入口抛 InvalidOperationException 且主备字节不变
    $bothBadDir = Join-Path $run 'both-struct-corrupt'
    Write-Utf8NoBom (Join-Path $bothBadDir 'links.json') '{"version":1,"items":"corrupt-main"}'
    Write-Utf8NoBom (Join-Path $bothBadDir 'links.backup.json') '{"version":1,"items":[null]}'
    $bbs = New-Object Workbench.Links.LinkStore($bothBadDir)
    $bbl = $bbs.Load()
    Assert-True ($bbl.Count -eq 0 -and $bbs.RecoveryRequired -and -not $bbs.RecoveredFromBackup -and $bbs.LastLoadError.Contains('links.json') -and $bbs.LastLoadError.Contains('links.backup.json')) '主备结构双损进入只读保护并在 LastLoadError 合并定位错误' $bbs.LastLoadError
    $sameBbStores = @($bbs, $bbs, $bbs, $bbs, $bbs)
    $chkBbSame = Test-FiveWritesBlocked $sameBbStores $bothBadDir
    Assert-True $chkBbSame.Ok '双损下全部 5 个写入口抛 InvalidOperationException 且主备字节不变' $chkBbSame.Detail
    $freshBbStores = @(1..5 | ForEach-Object { New-Object Workbench.Links.LinkStore($bothBadDir) })
    $chkBbFresh = Test-FiveWritesBlocked $freshBbStores $bothBadDir
    Assert-True $chkBbFresh.Ok '双损下新实例直调 5 个写入口同样拒写且主备字节不变' $chkBbFresh.Detail

    # 14. IO 占用读取异常不得当成文件不存在（空目录合法态）
    $ioNoBakDir = Join-Path $run 'io-lock-no-backup'
    $ioStore1 = New-Object Workbench.Links.LinkStore($ioNoBakDir)
    [void]$ioStore1.Upsert((New-TestLink '锁定条目' 'https://locked.example' ''))
    $fsLock1 = New-Object System.IO.FileStream($ioStore1.FilePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
    try {
        $ioProbe1 = New-Object Workbench.Links.LinkStore($ioNoBakDir)
        $ioItems1 = $ioProbe1.Load()
        Assert-True ($ioProbe1.RecoveryRequired -and -not $ioProbe1.RecoveredFromBackup -and $ioItems1.Count -eq 0 -and $ioProbe1.LastLoadError.Contains('读取失败')) '主文件被占用 IO 读取失败且无备份时进入恢复保护而非空态' $ioProbe1.LastLoadError
    } finally { $fsLock1.Dispose() }

    $ioBakDir = Join-Path $run 'io-lock-with-backup'
    $ioStore2 = New-Object Workbench.Links.LinkStore($ioBakDir)
    [void]$ioStore2.Upsert((New-TestLink '备份前条目' 'https://io1.example' ''))
    [void]$ioStore2.Upsert((New-TestLink '备份后条目' 'https://io2.example' ''))
    $fsLock2 = New-Object System.IO.FileStream($ioStore2.FilePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
    try {
        $ioProbe2 = New-Object Workbench.Links.LinkStore($ioBakDir)
        $ioItems2 = $ioProbe2.Load()
        Assert-True ($ioProbe2.RecoveredFromBackup -and -not $ioProbe2.RecoveryRequired -and $ioItems2.Count -ge 1 -and $ioProbe2.LastLoadError.Contains('读取失败')) '主文件被占用 IO 读取失败但有备份时按备份恢复并保留 IO 错误' $ioProbe2.LastLoadError
    } finally { $fsLock2.Dispose() }

    # 15. 异常结构逐项验证：无备份进只读+拒写+字节不变；有合法备份进恢复并保留定位
    $validBackupJson = '{"version":1,"items":[{"id":"bak-item","name":"备份项","url":"https://bak.example"}]}'
    $badCases = @(
        @{ Name = 'items 为字符串'; Json = '{"version":1,"items":"bad"}'; Locator = 'items' },
        @{ Name = 'items 为对象'; Json = '{"version":1,"items":{}}'; Locator = 'items' },
        @{ Name = 'items 为 null'; Json = '{"version":1,"items":null}'; Locator = 'items' },
        @{ Name = 'items 含 null 元素'; Json = '{"version":1,"items":[null]}'; Locator = 'items[0]：条目必须为对象' },
        @{ Name = '缺失 name'; Json = '{"version":1,"items":[{"id":"a","url":"https://a.example"}]}'; Locator = 'items[0].name：缺少非空字符串' },
        @{ Name = '空 url'; Json = '{"version":1,"items":[{"id":"a","name":"A","url":"  "}]}'; Locator = 'items[0].url：缺少非空字符串' },
        @{ Name = '非整数 sortOrder 小数'; Json = '{"version":1,"items":[{"id":"a","name":"A","url":"https://a.example","sortOrder":1.5}]}'; Locator = 'items[0].sortOrder' },
        @{ Name = '非整数 sortOrder 字符串'; Json = '{"version":1,"items":[{"id":"a","name":"A","url":"https://a.example","sortOrder":"1"}]}'; Locator = 'items[0].sortOrder' },
        @{ Name = 'version 为字符串 1'; Json = '{"version":"1","items":[]}'; Locator = 'version' },
        @{ Name = 'version 为 1.0'; Json = '{"version":1.0,"items":[]}'; Locator = 'version' },
        @{ Name = '缺少 version'; Json = '{"items":[]}'; Locator = 'version' },
        @{ Name = '顶层重复键'; Json = '{"version":1,"version":1,"items":[]}'; Locator = '重复键' },
        @{ Name = '条目重复键'; Json = '{"version":1,"items":[{"id":"a","id":"b","name":"A","url":"https://a.example"}]}'; Locator = '重复键' },
        @{ Name = '扩展嵌套对象重复键'; Json = '{"version":1,"items":[{"id":"a","name":"A","url":"https://a.example"}],"ext":{"nest":{"k":1,"k":2}}}'; Locator = '"k"' },
        @{ Name = '标准键大小写变体重复 name/Name'; Json = '{"version":1,"items":[{"id":"a","name":"A","Name":"B","url":"https://a.example"}]}'; Locator = 'items[0]' },
        @{ Name = '非标准 NaN'; Json = '{"version":1,"items":[],"ext":NaN}'; Locator = 'NaN' },
        @{ Name = '非标准 Infinity'; Json = '{"version":1,"items":[],"ext":Infinity}'; Locator = 'Infinity' },
        @{ Name = '空 id 纯空白'; Json = '{"version":1,"items":[{"id":"   ","name":"A","url":"https://a.example"}]}'; Locator = 'items[0].id' },
        @{ Name = '大小写重复 id'; Json = '{"version":1,"items":[{"id":"AbC","name":"A","url":"https://a.example"},{"id":"aBc","name":"B","url":"https://b.example"}]}'; Locator = 'items[1].id：存在重复 id' },
        @{ Name = '尾随逗号'; Json = '{"version":1,"items":[],}'; Locator = '尾随逗号' },
        @{ Name = '根节点为数组'; Json = '[1,2]'; Locator = '顶层必须为 JSON 对象' }
    )
    $structIdx = 0
    foreach ($case in $badCases) {
        $structIdx++
        $caseDir = Join-Path $run ("struct-case-{0:D2}" -f $structIdx)
        $caseMain = Join-Path $caseDir 'links.json'
        Write-Utf8NoBom $caseMain $case.Json
        $cs = New-Object Workbench.Links.LinkStore($caseDir)
        $cl = $cs.Load()
        Assert-True ($cl.Count -eq 0 -and $cs.RecoveryRequired -and -not $cs.RecoveredFromBackup -and
            $cs.LastLoadError.Contains('links.json') -and $cs.LastLoadError.Contains($case.Locator)) ("异常结构无备份进入只读且 LastLoadError 带定位：" + $case.Name) $cs.LastLoadError
        $freshCaseStores = @(1..5 | ForEach-Object { New-Object Workbench.Links.LinkStore($caseDir) })
        $chkCase = Test-FiveWritesBlocked $freshCaseStores $caseDir
        Assert-True $chkCase.Ok ("异常结构无备份 5 写入口拒写且主备字节不变：" + $case.Name) $chkCase.Detail

        Write-Utf8NoBom (Join-Path $caseDir 'links.backup.json') $validBackupJson
        $csBak = New-Object Workbench.Links.LinkStore($caseDir)
        $clBak = $csBak.Load()
        Assert-True ($csBak.RecoveredFromBackup -and -not $csBak.RecoveryRequired -and $clBak.Count -eq 1 -and $clBak[0].Id -ceq 'bak-item' -and
            $csBak.LastLoadError.Contains('links.json') -and $csBak.LastLoadError.Contains($case.Locator)) ("异常结构有合法 v1 备份时从备份恢复且保留主错误：" + $case.Name) $csBak.LastLoadError
    }

    # 16. 改名分组后再编辑其中一条：保留改名后组名、ID 与扩展字段
    $renameEditDir = Join-Path $run 'rename-then-edit'
    $reMain = Join-Path $renameEditDir 'links.json'
    $reJson = @'
{"version":1,"topMeta":{"owner":"links-core"},"items":[{"id":"re-1","name":"研发一","url":"https://re1.example","group":"研发","extNote":"原始扩展","extNum":900719925474099312345},{"id":"re-2","name":"研发二","url":"https://re2.example","group":"研发"},{"id":"re-3","name":"其他一","url":"https://re3.example","group":"其他"}]}
'@
    Write-Utf8NoBom $reMain $reJson
    $rs = New-Object Workbench.Links.LinkStore($renameEditDir)
    [void]$rs.Load()
    $reChanged = $rs.RenameGroup('研发', '研发改名')
    $reAfterRename = $rs.Load()
    $reTarget = @($reAfterRename | Where-Object { $_.Id -ceq 're-1' })[0]
    $reClone = $reTarget.Clone()
    $reClone.Name = '研发一-改名后再编辑'
    [void]$rs.Upsert($reClone)
    $reSaved = $rs.Load()
    $reRaw = Read-Utf8Text $rs.FilePath
    $reItem1 = @($reSaved | Where-Object { $_.Id -ceq 're-1' })[0]
    $reItem2 = @($reSaved | Where-Object { $_.Id -ceq 're-2' })[0]
    $reItem3 = @($reSaved | Where-Object { $_.Id -ceq 're-3' })[0]
    Assert-True ($reChanged -eq 2 -and $reItem1.Group -ceq '研发改名' -and $reItem1.Name -ceq '研发一-改名后再编辑' -and
        $reItem1.Id -ceq 're-1' -and $reItem2.Group -ceq '研发改名' -and $reItem3.Group -ceq '其他' -and
        $reRaw.Contains('"extNote": "原始扩展"') -and $reRaw.Contains('"extNum": 900719925474099312345') -and $reRaw.Contains('"topMeta": {"owner":"links-core"}')) '改名分组后再编辑条目保留新组名、ID 与条目/顶层扩展字段'

    # 17. 原始未知扩展字段字节级无损往返 + BuildGroups 搜索不破坏扩展
    $extDir = Join-Path $run 'raw-extensions'
    $extMain = Join-Path $extDir 'links.json'
    $extFixture = @'
{
  "version": 1,
  "extBig": 900719925474099312345,
  "extLongDec": 0.1234567890123456789012345,
  "extFloat": 1.0,
  "extExp": 1e0,
  "extDate": "\/Date(0)\/",
  "extTyped": {"__type":"Demo.Payload, DemoAsm","nested":{"arr":[1,1.0,true,null,"\/Date(123)\/"]}},
  "extBoolTrue": true,
  "extBoolFalse": false,
  "extNull": null,
  "extArr": [3, 2.0, [1e-5, false, {"deep":"值"}]],
  "items": [
    {"id":"x-i1","name":"Alpha 第一条","url":"https://x1.example","group":"Alpha组","sortOrder":0,"i1Big":900719925474099312345,"i1Dec":1.0,"i1Date":"\/Date(0)\/","i1Type":{"__type":"T1","tag":"i1-only-raw"},"i1Obj":{"b":true,"z":null,"arr":[1e0,0.0000000000000000001]}},
    {"id":"x-i2","name":"Beta 第二条","url":"https://x2.example","group":"Alpha组","sortOrder":1,"i2Big":888888888888888888888,"i2Dec":2.0,"i2Type":{"__type":"T2","tag":"i2-only-raw"}},
    {"id":"x-i3","name":"Gamma 第三条","url":"https://x3.example","group":"Beta组","sortOrder":2,"i3Dec":3.0,"i3Tag":"i3-raw"}
  ]
}
'@
    Write-Utf8NoBom $extMain $extFixture
    $topNeedles = @(
        '"extBig": 900719925474099312345',
        '"extLongDec": 0.1234567890123456789012345',
        '"extFloat": 1.0',
        '"extExp": 1e0',
        '"extDate": "\/Date(0)\/"',
        '"extTyped": {"__type":"Demo.Payload, DemoAsm","nested":{"arr":[1,1.0,true,null,"\/Date(123)\/"]}}',
        '"extBoolTrue": true',
        '"extBoolFalse": false',
        '"extNull": null',
        '"extArr": [3, 2.0, [1e-5, false, {"deep":"值"}]]'
    )
    $allItemNeedles = @(
        '"i1Big": 900719925474099312345',
        '"i1Dec": 1.0',
        '"i1Date": "\/Date(0)\/"',
        '"i1Type": {"__type":"T1","tag":"i1-only-raw"}',
        '"i1Obj": {"b":true,"z":null,"arr":[1e0,0.0000000000000000001]}',
        '"i2Big": 888888888888888888888',
        '"i2Dec": 2.0',
        '"i2Type": {"__type":"T2","tag":"i2-only-raw"}',
        '"i3Dec": 3.0',
        '"i3Tag": "i3-raw"'
    )

    $xs = New-Object Workbench.Links.LinkStore($extDir)
    $xl = $xs.Load()
    $searchG = $xs.BuildGroups($xl, 'Alpha 第一')
    $otherSearchG = $xs.BuildGroups($xl, 'Beta 第二')
    Assert-True ($xl.Count -eq 3 -and $searchG.Count -eq 1 -and $searchG[0].GroupName -ceq 'Alpha组' -and $searchG[0].Items[0].Id -ceq 'x-i1' -and
        $otherSearchG.Count -eq 1 -and $otherSearchG[0].Items[0].Id -ceq 'x-i2' -and
        $xs.BuildGroups($xl, 'i3-raw').Count -eq 0 -and $xs.BuildGroups($xl, '').Count -eq 2) 'BuildGroups 搜索返回正确分组与条目（未知扩展无需混入搜索字段）'

    $editOne = $searchG[0].Items[0].Clone()
    $editOne.Name = 'Alpha 第一条-已编辑'
    [void]$xs.Upsert($editOne)
    $raw1 = Read-Utf8Text $extMain
    $missing1 = Get-MissingNeedles $raw1 ($topNeedles + $allItemNeedles)
    Assert-True ([string]::IsNullOrEmpty($missing1)) '扩展往返：Load 后通过 BuildGroups 克隆编辑 Upsert 全部原始片段无损' $missing1

    $reExtCount = $xs.RenameGroup('Alpha组', 'Alpha改名')
    $raw2 = Read-Utf8Text $extMain
    $missing2 = Get-MissingNeedles $raw2 ($topNeedles + $allItemNeedles)
    Assert-True ($reExtCount -eq 2 -and [string]::IsNullOrEmpty($missing2)) '扩展往返：RenameGroup 后顶层与条目原始片段无损' $missing2

    $movedOk = $xs.MoveInGroup('x-i2', -1)
    $raw3 = Read-Utf8Text $extMain
    $missing3 = Get-MissingNeedles $raw3 ($topNeedles + $allItemNeedles)
    $blk1 = Get-ItemBlockRaw $raw3 'x-i1'
    $blk2 = Get-ItemBlockRaw $raw3 'x-i2'
    $groupAfterMove = @($xs.BuildGroups($xs.Load(), '') | Where-Object { $_.GroupName -ceq 'Alpha改名' })[0]
    $ownerOk = ($blk1.Contains('"i1Type": {"__type":"T1","tag":"i1-only-raw"}') -and -not $blk1.Contains('i2-only-raw') -and
                $blk2.Contains('"i2Type": {"__type":"T2","tag":"i2-only-raw"}') -and -not $blk2.Contains('i1-only-raw'))
    Assert-True ($movedOk -and $groupAfterMove.Items[0].Id -ceq 'x-i2' -and [string]::IsNullOrEmpty($missing3) -and $ownerOk) '扩展往返：MoveInGroup 交换顺序后扩展仍按 Id 归属原条目且原文无损' ($missing3 + ' ownerOk=' + $ownerOk)

    $searchAfter = $xs.BuildGroups($xs.Load(), 'x2.example')
    $reEdit2 = $searchAfter[0].Items[0].Clone()
    $reEdit2.Note = '搜索结果编辑备注'
    [void]$xs.Upsert($reEdit2)
    $rawAfterSearch = Read-Utf8Text $extMain
    Assert-True ($reEdit2.Id -ceq 'x-i2' -and (Test-ContainsAllNeedles $rawAfterSearch ($topNeedles + $allItemNeedles))) 'BuildGroups 搜索结果再次 Clone+Upsert 不破坏原扩展'

    $del1 = $xs.Delete('x-i1')
    $del2 = $xs.Delete('x-i2')
    $del3 = $xs.Delete('x-i3')
    $rawEmpty = Read-Utf8Text $extMain
    $missingTopAtEmpty = Get-MissingNeedles $rawEmpty $topNeedles
    Assert-True ($del1 -and $del2 -and $del3 -and $xs.Load().Count -eq 0 -and
        ($rawEmpty -match '"items"\s*:\s*\[\s*\]') -and [string]::IsNullOrEmpty($missingTopAtEmpty)) '扩展往返：Delete 删到空数组后 items 为空且全部顶层扩展无损保留' $missingTopAtEmpty

    # 18. 混合未来版本守卫：先锁 version > 1，不被后续大小写/重复键/溢出等错误绕过
    $mixV2Fixtures = @(
        '{"version":2,"Items":[]}',
        '{"version":2,"items":[],"ext":{"a":1,"a":2}}',
        '{"version":999999999999999999999,"Items":[],"ext":{"a":1,"a":2}}'
    )
    $mixIdx = 0
    foreach ($mixJson in $mixV2Fixtures) {
        $mixIdx++
        $mixDir = Join-Path $run ("mix-future-{0}" -f $mixIdx)
        $mixMain = Join-Path $mixDir 'links.json'
        $mixBak = Join-Path $mixDir 'links.backup.json'
        Write-Utf8NoBom $mixMain $mixJson
        Write-Utf8NoBom $mixBak $validBackupJson
        $mixMainB64 = Get-FileBase64OrNull $mixMain
        $mixBakB64 = Get-FileBase64OrNull $mixBak

        $ms = New-Object Workbench.Links.LinkStore($mixDir)
        $ml = $ms.Load()
        Assert-True ($ml.Count -eq 0 -and $ms.RecoveryRequired -and -not $ms.RecoveredFromBackup -and
            $ms.LastLoadError.Contains('links.json') -and $ms.LastLoadError.Contains('不支持的数据版本') -and
            ($mixMainB64 -ceq (Get-FileBase64OrNull $mixMain)) -and ($mixBakB64 -ceq (Get-FileBase64OrNull $mixBak))) "混合未来版本 Load 硬只读不回退 v1 备份且主备字节不变 #$mixIdx" $ms.LastLoadError

        $sameSaveThrew = $false
        try { $ms.Save($ms.Load()) } catch { $sameSaveThrew = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
        Assert-True ($sameSaveThrew -and $ms.RecoveryRequired -and -not [string]::IsNullOrEmpty($ms.LastLoadError) -and
            $mixMainB64 -ceq (Get-FileBase64OrNull $mixMain) -and $mixBakB64 -ceq (Get-FileBase64OrNull $mixBak)) "混合未来版本 Save(Load()) 同实例拒写且 RecoveryRequired 保持、主备字节不变 #$mixIdx"

        $freshMix = New-Object Workbench.Links.LinkStore($mixDir)
        $freshSaveThrew = $false
        try { $freshMix.Save($freshMix.Load()) } catch { $freshSaveThrew = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
        Assert-True ($freshSaveThrew -and $freshMix.RecoveryRequired -and -not [string]::IsNullOrEmpty($freshMix.LastLoadError) -and
            $mixMainB64 -ceq (Get-FileBase64OrNull $mixMain) -and $mixBakB64 -ceq (Get-FileBase64OrNull $mixBak)) "混合未来版本 Save(Load()) 新实例拒写且主备字节不变 #$mixIdx"

        $freshMixStores = @(1..5 | ForEach-Object { New-Object Workbench.Links.LinkStore($mixDir) })
        $chkMixFresh = Test-FiveWritesBlocked $freshMixStores $mixDir
        Assert-True $chkMixFresh.Ok "混合未来版本：5 写入口新实例直调全部拒写且主备字节不变 #$mixIdx" $chkMixFresh.Detail
        $sameMixStores = @($ms, $ms, $ms, $ms, $ms)
        $chkMixSame = Test-FiveWritesBlocked $sameMixStores $mixDir
        Assert-True $chkMixSame.Ok "混合未来版本：Load 后同一实例 5 写入口全部拒写且主备字节不变 #$mixIdx" $chkMixSame.Detail

        # 无备份混合未来版本同样硬只读
        $mixNoBakDir = Join-Path $run ("mix-future-nobak-{0}" -f $mixIdx)
        $mixNoBakMain = Join-Path $mixNoBakDir 'links.json'
        Write-Utf8NoBom $mixNoBakMain $mixJson
        $mixNoBakB64 = Get-FileBase64OrNull $mixNoBakMain
        $mns = New-Object Workbench.Links.LinkStore($mixNoBakDir)
        $mnl = $mns.Load()
        $mnSave = $false
        try { $mns.Save($mnl) } catch { $mnSave = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
        Assert-True ($mnl.Count -eq 0 -and $mns.RecoveryRequired -and $mnSave -and -not [string]::IsNullOrEmpty($mns.LastLoadError) -and
            $mixNoBakB64 -ceq (Get-FileBase64OrNull $mixNoBakMain) -and -not (Test-Path -LiteralPath (Join-Path $mixNoBakDir 'links.backup.json'))) "混合未来版本无备份同样硬只读且拒写 #$mixIdx" $mns.LastLoadError
    }

    # 19. 独立 v2 备份保护：合法 v1 主文件 + version 2 备份，5 写入口一律拒写且绝不覆写 v2 备份
    $v2BakFixtures = @(
        '{"version":2,"items":[]}',
        '{"version":2,"Items":[]}',
        '{"version":2,"items":[],"ext":{"a":1,"a":2}}'
    )
    $v1PrimaryFixture = '{"version":1,"items":[{"id":"probe-id","name":"主条目一","url":"https://p1.example","group":"测试源组","sortOrder":0},{"id":"probe-2","name":"主条目二","url":"https://p2.example","group":"测试源组","sortOrder":1}]}'
    $bakIdx = 0
    foreach ($v2BakJson in $v2BakFixtures) {
        $bakIdx++
        $bDir = Join-Path $run ("v2-bak-only-{0}" -f $bakIdx)
        Write-Utf8NoBom (Join-Path $bDir 'links.json') $v1PrimaryFixture
        Write-Utf8NoBom (Join-Path $bDir 'links.backup.json') $v2BakJson
        $bMainB64 = Get-FileBase64OrNull (Join-Path $bDir 'links.json')
        $bBakB64 = Get-FileBase64OrNull (Join-Path $bDir 'links.backup.json')

        $freshBStores = @(1..5 | ForEach-Object { New-Object Workbench.Links.LinkStore($bDir) })
        $chkBFresh = Test-FiveWritesBlocked $freshBStores $bDir
        Assert-True ($chkBFresh.Ok -and $bMainB64 -ceq (Get-FileBase64OrNull (Join-Path $bDir 'links.json')) -and $bBakB64 -ceq (Get-FileBase64OrNull (Join-Path $bDir 'links.backup.json'))) "合法 v1 主+v2 备（#$bakIdx）：未 Load 新实例 5 写入口全拒且 v2 备份字节不变" $chkBFresh.Detail

        $loadedBStores = @()
        $allLoadProtected = $true
        foreach ($k in 1..5) {
            $bs = New-Object Workbench.Links.LinkStore($bDir)
            [void]$bs.Load()
            if (-not $bs.RecoveryRequired) { $allLoadProtected = $false }
            $loadedBStores += $bs
        }
        $chkBLoaded = Test-FiveWritesBlocked $loadedBStores $bDir
        Assert-True ($allLoadProtected -and $chkBLoaded.Ok -and $bMainB64 -ceq (Get-FileBase64OrNull (Join-Path $bDir 'links.json')) -and $bBakB64 -ceq (Get-FileBase64OrNull (Join-Path $bDir 'links.backup.json'))) "合法 v1 主+v2 备（#$bakIdx）：Load 后 5 写入口全拒、RecoveryRequired 与 LastLoadError 保持且主备字节不变" $chkBLoaded.Detail
    }

    # 20. 5 写入口各自独立的写前主/备篡改测试（每个入口单独验证，不刷新快照、不误清 RecoveryRequired）
    $fiveKinds = @('Upsert', 'Delete', 'MoveInGroup', 'RenameGroup', 'Save')
    $validBakFixture2 = '{"version":1,"items":[{"id":"bak-ok","name":"有效备份","url":"https://bak-ok.example"}]}'

    foreach ($kind in $fiveKinds) {
        # (a) Load 后外部向主文件追加一个空格（语法仍合法但哈希变化）
        $tDirA = Join-Path $run ("tamper-main-space-" + $kind)
        Write-Utf8NoBom (Join-Path $tDirA 'links.json') $v1PrimaryFixture
        Write-Utf8NoBom (Join-Path $tDirA 'links.backup.json') $validBakFixture2
        $tsA = New-Object Workbench.Links.LinkStore($tDirA)
        [void]$tsA.Load()
        Write-Utf8NoBom $tsA.FilePath ((Read-Utf8Text $tsA.FilePath) + ' ')
        $tamperedMainB64 = Get-FileBase64OrNull $tsA.FilePath
        $bakKeepB64 = Get-FileBase64OrNull $tsA.BackupPath
        $rA = Test-SingleWriteRefused $kind $tsA $tDirA $true
        Assert-True ($rA.Ok -and $rA.MainB64 -ceq $tamperedMainB64 -and $rA.BakB64 -ceq $bakKeepB64) ("写前篡改追加空格拒写（{0}）：抛 InvalidOperationException、RecoveryRequired=true、LastLoadError 非空、主备字节不变" -f $kind) ($rA.Detail + ' ' + $rA.LastLoadError)
        $rA2 = Test-SingleWriteRefused 'Save' $tsA $tDirA $true
        Assert-True ($rA2.Ok -and $rA2.MainB64 -ceq $tamperedMainB64 -and $rA2.BakB64 -ceq $bakKeepB64) ("{0} 拒写后 RecoveryRequired 不被后续 Save 误清" -f $kind)

        # (b) Load 后外部将主文件改成损坏内容而备份仍合法（原 L1041 会把 RecoveryRequired 置回 false 的绕过路径）
        $tDirB = Join-Path $run ("tamper-corrupt-main-valid-bak-" + $kind)
        Write-Utf8NoBom (Join-Path $tDirB 'links.json') $v1PrimaryFixture
        Write-Utf8NoBom (Join-Path $tDirB 'links.backup.json') $validBakFixture2
        $tsB = New-Object Workbench.Links.LinkStore($tDirB)
        [void]$tsB.Load()
        Write-Utf8NoBom $tsB.FilePath '{"version":1,"items":[broken-external'
        $corruptMainB64 = Get-FileBase64OrNull $tsB.FilePath
        $bakB64B = Get-FileBase64OrNull $tsB.BackupPath
        $rB = Test-SingleWriteRefused $kind $tsB $tDirB $true
        Assert-True ($rB.Ok -and $rB.RecoveryRequired -and $rB.MainB64 -ceq $corruptMainB64 -and $rB.BakB64 -ceq $bakB64B) ("写前主文件被外部损坏+合法备份拒写（{0}）：RecoveryRequired 不被置 false 且主备字节不变" -f $kind) ($rB.Detail + ' ' + $rB.LastLoadError)

        # (c) Load 后外部单独把 links.backup.json 改为 version 2
        $tDirC = Join-Path $run ("tamper-backup-v2-" + $kind)
        Write-Utf8NoBom (Join-Path $tDirC 'links.json') $v1PrimaryFixture
        Write-Utf8NoBom (Join-Path $tDirC 'links.backup.json') $validBakFixture2
        $tsC = New-Object Workbench.Links.LinkStore($tDirC)
        [void]$tsC.Load()
        $v2BakText = '{"version":2,"items":[],"futureBak":true}'
        Write-Utf8NoBom $tsC.BackupPath $v2BakText
        $mainKeepB64C = Get-FileBase64OrNull $tsC.FilePath
        $v2BakB64C = Get-FileBase64OrNull $tsC.BackupPath
        $rC = Test-SingleWriteRefused $kind $tsC $tDirC $true
        Assert-True ($rC.Ok -and $rC.RecoveryRequired -and $rC.MainB64 -ceq $mainKeepB64C -and $rC.BakB64 -ceq $v2BakB64C) ("写前备份被外部改为 v2 拒写（{0}）：绝不覆写 v2 备份且主备字节不变" -f $kind) ($rC.Detail + ' ' + $rC.LastLoadError)

        # (d) Load 后外部单独向备份追加空白（非未来版本但哈希变化）
        $tDirD = Join-Path $run ("tamper-backup-space-" + $kind)
        Write-Utf8NoBom (Join-Path $tDirD 'links.json') $v1PrimaryFixture
        Write-Utf8NoBom (Join-Path $tDirD 'links.backup.json') $validBakFixture2
        $tsD = New-Object Workbench.Links.LinkStore($tDirD)
        [void]$tsD.Load()
        Write-Utf8NoBom $tsD.BackupPath ((Read-Utf8Text $tsD.BackupPath) + "`n")
        $mainKeepB64D = Get-FileBase64OrNull $tsD.FilePath
        $bakTamperB64D = Get-FileBase64OrNull $tsD.BackupPath
        $rD = Test-SingleWriteRefused $kind $tsD $tDirD $true
        Assert-True ($rD.Ok -and $rD.RecoveryRequired -and $rD.MainB64 -ceq $mainKeepB64D -and $rD.BakB64 -ceq $bakTamperB64D) ("写前备份被外部篡改哈希变化拒写（{0}）：主备字节不变" -f $kind) ($rD.Detail + ' ' + $rD.LastLoadError)
    }

    # 21. 延迟枚举器中写篡改 TOCTOU：先物化再校验磁盘快照，绝不覆写枚举期间写入的未来版本主文件
    $toctouDir = Join-Path $run 'toctou-lazy-enumerator'
    $toctouStore = New-Object Workbench.Links.LinkStore($toctouDir)
    [void]$toctouStore.Upsert((New-TestLink 'TOCTOU甲' 'https://toctou-a.example' '组A'))
    [void]$toctouStore.Upsert((New-TestLink 'TOCTOU乙' 'https://toctou-b.example' '组A'))
    $toctouList = $toctouStore.Load()
    $script:ToctouTargetPath = $toctouStore.FilePath
    $script:ToctouPayload = '{"version":2,"items":[]}'
    $script:ToctouUtf8 = New-Object Text.UTF8Encoding($false)
    $script:ToctouMainB64 = $null
    $script:ToctouEvalCount = 0
    $toctouPred = [Func[Workbench.Links.LinkItem, bool]] {
        param($x)
        [IO.File]::WriteAllText($script:ToctouTargetPath, $script:ToctouPayload, $script:ToctouUtf8)
        $script:ToctouMainB64 = [Convert]::ToBase64String([IO.File]::ReadAllBytes($script:ToctouTargetPath))
        $script:ToctouEvalCount++
        return $true
    }
    $whereDef = @([System.Linq.Enumerable].GetMethods() | Where-Object {
        $_.Name -eq 'Where' -and $_.GetParameters().Count -eq 2 -and $_.GetParameters()[1].ParameterType.GetGenericArguments().Count -eq 2
    })[0]
    $invokeArgs = New-Object 'object[]' 2
    $invokeArgs[0] = $toctouList
    $invokeArgs[1] = $toctouPred
    $lazyItems = $whereDef.MakeGenericMethod([Workbench.Links.LinkItem]).Invoke($null, $invokeArgs)
    $toctouBakB64 = Get-FileBase64OrNull $toctouStore.BackupPath
    Assert-True ($lazyItems -is [System.Collections.Generic.IEnumerable[Workbench.Links.LinkItem]] -and $null -eq $script:ToctouMainB64 -and $script:ToctouEvalCount -eq 0) 'TOCTOU 延迟枚举器构建时尚未执行写篡改（确认为真延迟求值）'

    $toctouThrew = $false
    try { $toctouStore.Save($lazyItems) } catch { $toctouThrew = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
    $tmpLeftovers = @(Get-StoreOwnTempFiles $toctouDir)
    Assert-True ($toctouThrew -and $script:ToctouEvalCount -gt 0 -and $toctouStore.RecoveryRequired -and -not [string]::IsNullOrEmpty($toctouStore.LastLoadError) -and
        -not [string]::IsNullOrEmpty($script:ToctouMainB64) -and $script:ToctouMainB64 -ceq (Get-FileBase64OrNull $toctouStore.FilePath) -and
        $toctouBakB64 -ceq (Get-FileBase64OrNull $toctouStore.BackupPath) -and $tmpLeftovers.Count -eq 0) 'Save 物化枚举期间篡改主文件为 v2：被写前复验拦截、主备字节不变且无残留临时文件' $toctouStore.LastLoadError

    # 22. ID 首尾空白反例：持久化与 Save 均拒绝，杜绝误删误改
    foreach ($badIdPair in @(@('a', ' a '), @('a', 'a '))) {
        $idSpaceDir = Join-Path $run ('id-space-load-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        $idSpaceJson = '{"version":1,"items":[{"id":"' + $badIdPair[0] + '","name":"第一条","url":"https://i1.example"},{"id":"' + $badIdPair[1] + '","name":"第二条","url":"https://i2.example"}]}'
        Write-Utf8NoBom (Join-Path $idSpaceDir 'links.json') $idSpaceJson
        $idMainB64 = Get-FileBase64OrNull (Join-Path $idSpaceDir 'links.json')
        $ids = New-Object Workbench.Links.LinkStore($idSpaceDir)
        $idl = $ids.Load()
        Assert-True ($idl.Count -eq 0 -and $ids.RecoveryRequired -and $ids.LastLoadError.Contains('items[1].id') -and $idMainB64 -ceq (Get-FileBase64OrNull (Join-Path $idSpaceDir 'links.json'))) ("Load 拒绝首尾空白 id [{0}] 并定位 items[1].id" -f $badIdPair[1]) $ids.LastLoadError

        # 即使显式 Delete('a') 或 Delete(第二项Id) 也不得误删磁盘第一条
        $delExplicitThrew = $false
        try { [void]$ids.Delete('a') } catch { $delExplicitThrew = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
        $sameIdSpaceStores = @($ids, $ids, $ids, $ids, $ids)
        $chkIdSpace = Test-FiveWritesBlocked $sameIdSpaceStores $idSpaceDir
        Assert-True ($delExplicitThrew -and $chkIdSpace.Ok -and $idMainB64 -ceq (Get-FileBase64OrNull (Join-Path $idSpaceDir 'links.json'))) ("ID 首尾空白加载拒绝后 Delete/Upsert/Save 绝不误删误改原文件 [{0}]" -f $badIdPair[1]) $chkIdSpace.Detail
    }

    $idSaveDir = Join-Path $run 'id-space-save'
    $idSaveMain = Join-Path $idSaveDir 'links.json'
    $idSaveBak = Join-Path $idSaveDir 'links.backup.json'
    Write-Utf8NoBom $idSaveMain '{"version":1,"items":[{"id":"a","name":"原条目","url":"https://a.example"}]}'
    Write-Utf8NoBom $idSaveBak '{"version":1,"items":[{"id":"a","name":"原备份","url":"https://a.example"}]}'
    $idSaveStore = New-Object Workbench.Links.LinkStore($idSaveDir)
    $idSaveLoaded = $idSaveStore.Load()
    $badSaveItem = New-TestLink '带空格ID' 'https://space.example' ''
    $badSaveItem.Id = ' a '
    $badIdMainB64 = Get-FileBase64OrNull $idSaveMain
    $badIdBakB64 = Get-FileBase64OrNull $idSaveBak
    $saveBadIdThrewArg = $false
    try { $idSaveStore.Save([Workbench.Links.LinkItem[]]@($badSaveItem)) } catch { $saveBadIdThrewArg = ($_.Exception.GetBaseException() -is [ArgumentException]) }
    $freshIdSave = New-Object Workbench.Links.LinkStore($idSaveDir)
    $freshBadIdThrewArg = $false
    try { $freshIdSave.Save([Workbench.Links.LinkItem[]]@($badSaveItem)) } catch { $freshBadIdThrewArg = ($_.Exception.GetBaseException() -is [ArgumentException]) }
    Assert-True ($saveBadIdThrewArg -and $freshBadIdThrewArg -and $badIdMainB64 -ceq (Get-FileBase64OrNull $idSaveMain) -and $badIdBakB64 -ceq (Get-FileBase64OrNull $idSaveBak)) 'Save 拒绝首尾空白 Id（Load 后与未 Load 新实例均抛 ArgumentException）且主备字节不变'

    # 23. 权限拒绝读取反例：目录与 links.json 拒绝当前用户 ReadData + ReadAttributes（icacls 精确加/撤 Deny ACE，finally 恢复）
    $aclDir = Join-Path $run 'acl-deny-read'
    [void][IO.Directory]::CreateDirectory($aclDir)
    $aclMain = Join-Path $aclDir 'links.json'
    Write-Utf8NoBom $aclMain '{"version":1,"items":[{"id":"acl-1","name":"ACL条目","url":"https://acl.example"}]}'
    $aclMainBeforeB64 = Get-FileBase64OrNull $aclMain
    $aclUser = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name
    $aclLoadOk = $false; $aclLoadDetail = ''
    $aclSaveBlocked = $false; $aclUpsertBlocked = $false
    $aclFreshSaveBlocked = $false
    try {
        & icacls.exe $aclDir /deny "${aclUser}:(RD,RA)" /c | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "icacls 设置目录拒绝 ACL 失败（退出码 $LASTEXITCODE）" }
        & icacls.exe $aclMain /deny "${aclUser}:(RD,RA)" /c | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "icacls 设置文件拒绝 ACL 失败（退出码 $LASTEXITCODE）" }

        $aclStore = New-Object Workbench.Links.LinkStore($aclDir)
        $aclItems = $aclStore.Load()
        $aclLoadOk = ($aclItems.Count -eq 0 -and $aclStore.RecoveryRequired -and -not $aclStore.RecoveredFromBackup -and
            -not [string]::IsNullOrEmpty($aclStore.LastLoadError) -and $aclStore.LastLoadError.Contains('读取失败'))
        $aclLoadDetail = $aclStore.LastLoadError
        try { $aclStore.Save([Workbench.Links.LinkItem[]]@()) } catch { $aclSaveBlocked = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
        $aclAfterSaveProtected = $aclStore.RecoveryRequired -and -not [string]::IsNullOrEmpty($aclStore.LastLoadError)
        try { [void]$aclStore.Upsert((New-TestLink 'ACL尝试写入' 'https://aclwrite.example' '')) } catch { $aclUpsertBlocked = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
        $aclUpsertStillProtected = $aclStore.RecoveryRequired -and -not [string]::IsNullOrEmpty($aclStore.LastLoadError)

        $aclFresh = New-Object Workbench.Links.LinkStore($aclDir)
        try { $aclFresh.Save([Workbench.Links.LinkItem[]]@()) } catch { $aclFreshSaveBlocked = ($_.Exception.GetBaseException() -is [InvalidOperationException] -and $aclFresh.RecoveryRequired) }
    } finally {
        & icacls.exe $aclDir /remove:d $aclUser /c | Out-Null
        & icacls.exe $aclMain /remove:d $aclUser /c | Out-Null
    }
    Assert-True ($aclLoadOk -and -not [string]::IsNullOrEmpty($aclLoadDetail)) 'ACL 拒绝目录与主文件读取时 Load 进入 RecoveryRequired=true 而非可写空表，LastLoadError 含 IO 读取失败' $aclLoadDetail
    Assert-True ($aclSaveBlocked -and $aclUpsertBlocked -and $aclFreshSaveBlocked -and $aclAfterSaveProtected -and $aclUpsertStillProtected) 'ACL 拒绝读取状态下 Load 实例与未 Load 新实例的写入口均拒写且 RecoveryRequired 保持 true'
    Assert-True ($aclMainBeforeB64 -ceq (Get-FileBase64OrNull $aclMain)) 'ACL 恢复后 links.json 原始字节完全未变（测试期间零写入）'

    # 24. 转义孤立代理项拒绝 + items[1] 内重复键/非法数字错误携带精确 JSON 路径
    $surrogateBadCases = @(
        @{ Name = '转义孤立高代理项 \uD800'; Json = '{"version":1,"items":[{"id":"s1","name":"\uD800","url":"https://s1.example"}]}' },
        @{ Name = '转义孤立低代理项 \uDC00'; Json = '{"version":1,"items":[{"id":"s1","name":"\uDC00","url":"https://s1.example"}]}' },
        @{ Name = '高代理项后未跟低代理项 \uD800\u0041'; Json = '{"version":1,"items":[{"id":"s1","name":"\uD800\u0041","url":"https://s1.example"}]}' }
    )
    foreach ($sc in $surrogateBadCases) {
        $sDir = Join-Path $run ('surrogate-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        $sMain = Join-Path $sDir 'links.json'
        Write-Utf8NoBom $sMain $sc.Json
        $sMainB64 = Get-FileBase64OrNull $sMain
        $ss = New-Object Workbench.Links.LinkStore($sDir)
        $sl = $ss.Load()
        Assert-True ($sl.Count -eq 0 -and $ss.RecoveryRequired -and -not $ss.RecoveredFromBackup -and
            $ss.LastLoadError.Contains('代理') -and $ss.LastLoadError.Contains('items[0].name') -and
            $sMainB64 -ceq (Get-FileBase64OrNull $sMain)) ($sc.Name + ' 被严格拒绝并定位字段路径') $ss.LastLoadError
        $ssSave = $false
        try { $ss.Save($sl) } catch { $ssSave = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
        Assert-True ($ssSave -and $ss.RecoveryRequired -and $sMainB64 -ceq (Get-FileBase64OrNull $sMain)) ($sc.Name + ' 拒写后 RecoveryRequired 保持且主备字节不变')
    }
    $sGoodDir = Join-Path $run 'surrogate-valid-pair'
    Write-Utf8NoBom (Join-Path $sGoodDir 'links.json') '{"version":1,"items":[{"id":"sg1","name":"表情\uD83D\uDE00测试","url":"https://sg.example"}]}'
    $sgs = New-Object Workbench.Links.LinkStore($sGoodDir)
    $sgl = $sgs.Load()
    $sgs.Save($sgl)
    Assert-True ($sgl.Count -eq 1 -and -not $sgs.RecoveryRequired -and $sgs.Load().Count -eq 1) '合法 \u 代理对（emoji \uD83D\uDE00）正常加载与往返保存'

    $pathErrCases = @(
        @{ Name = 'items[1] 重复 id 键'; Json = '{"version":1,"items":[{"id":"a","name":"A","url":"https://a.example"},{"id":"b","id":"c","name":"B","url":"https://b.example"}]}'; Must1 = 'items[1].id'; Must2 = '重复键' },
        @{ Name = 'items[1] 重复扩展 k 键'; Json = '{"version":1,"items":[{"id":"a","name":"A","url":"https://a.example"},{"id":"b","name":"B","url":"https://b.example","k":1,"k":2}]}'; Must1 = 'items[1].k'; Must2 = '重复键' },
        @{ Name = 'items[1] 非法数字 "k":01'; Json = '{"version":1,"items":[{"id":"a","name":"A","url":"https://a.example"},{"id":"b","name":"B","url":"https://b.example","k":01}]}'; Must1 = 'items[1].k'; Must2 = '前导零' }
    )
    foreach ($pe in $pathErrCases) {
        $pDir = Join-Path $run ('json-path-err-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        $pMain = Join-Path $pDir 'links.json'
        Write-Utf8NoBom $pMain $pe.Json
        $pMainB64 = Get-FileBase64OrNull $pMain
        $ps = New-Object Workbench.Links.LinkStore($pDir)
        $pl = $ps.Load()
        Assert-True ($pl.Count -eq 0 -and $ps.RecoveryRequired -and
            $ps.LastLoadError.Contains('items[1]') -and $ps.LastLoadError.Contains($pe.Must1) -and $ps.LastLoadError.Contains($pe.Must2) -and
            $pMainB64 -ceq (Get-FileBase64OrNull $pMain)) ($pe.Name + ' LastLoadError 同时包含 items[1] 精确字段路径与原因') $ps.LastLoadError
        $pSave = $false
        try { $ps.Save($pl) } catch { $pSave = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
        Assert-True ($pSave -and $ps.RecoveryRequired -and $pMainB64 -ceq (Get-FileBase64OrNull $pMain)) ($pe.Name + ' 拒写且主备字节不变')
    }

    # 25. 恢复后首次保存：links.recovery-*.json 字节与损坏前原主文件逐字节完全一致，且不覆盖有效备份
    $recByteDir = Join-Path $run 'recovery-file-byte-exact'
    $recByteMain = Join-Path $recByteDir 'links.json'
    $recByteBak = Join-Path $recByteDir 'links.backup.json'
    Write-Utf8NoBom $recByteMain '{"version":1,"items":[{"id":"orig-1","name":"原有效条目","url":"https://orig.example","sortOrder":0}]}'
    Write-Utf8NoBom $recByteBak '{"version":1,"items":[{"id":"bak-prev","name":"先前有效备份","url":"https://bak-prev.example","sortOrder":0}]}'
    $recOrigBakB64 = Get-FileBase64OrNull $recByteBak
    $corruptBytes = [byte[]]@(0x7B, 0x62, 0x72, 0x6F, 0x6B, 0x65, 0x6E, 0x00, 0xFF, 0xFE, 0xC0, 0xAF, 0xE4, 0xB8, 0xAD, 0x22)
    [IO.File]::WriteAllBytes($recByteMain, $corruptBytes)
    $corruptB64 = [Convert]::ToBase64String($corruptBytes)

    $recByteStore = New-Object Workbench.Links.LinkStore($recByteDir)
    $recByteLoaded = $recByteStore.Load()
    $recAdded = New-TestLink '恢复后新增条目' 'https://rec-added.example' ''
    [void]$recByteStore.Upsert($recAdded)
    $recFiles = @(Get-ChildItem -LiteralPath $recByteDir -Filter 'links.recovery-*.json')
    $recFileB64 = $(if ($recFiles.Count -eq 1) { [Convert]::ToBase64String([IO.File]::ReadAllBytes($recFiles[0].FullName)) } else { '' })
    $recReload = (New-Object Workbench.Links.LinkStore($recByteDir)).Load()
    Assert-True ($recByteLoaded.Count -eq 1 -and $recFiles.Count -eq 1 -and $recFileB64 -ceq $corruptB64 -and
        $recOrigBakB64 -ceq (Get-FileBase64OrNull $recByteBak) -and $recReload.Count -eq 2 -and -not $recByteStore.RecoveredFromBackup) '恢复后首次保存生成 links.recovery-*.json 且字节与原损坏主文件完全一致、原备份字节不变'

    # 26. 未知扩展原始转义键文本（如 "x"）原样保留，不改写为解码后键名
    $rawKeyDir = Join-Path $run 'raw-escaped-key'
    $rawKeyMain = Join-Path $rawKeyDir 'links.json'
    $rawKeyJson = '{"version":1,"\u0074op":"top-raw","items":[{"id":"esc-1","name":"原始键名","url":"https://esc.example","\u0078":"item-x-raw","keep":1.00}]}'
    Write-Utf8NoBom $rawKeyMain $rawKeyJson
    $rks = New-Object Workbench.Links.LinkStore($rawKeyDir)
    $rkl = $rks.Load()
    $rkl[0].Name = '原始键名-改'
    $rks.Save($rkl)
    $rkRaw1 = Read-Utf8Text $rawKeyMain
    [void]$rks.Upsert($rkl[0])
    $rkRaw2 = Read-Utf8Text $rawKeyMain
    Assert-True ($rkRaw1.Contains('"\u0078": "item-x-raw"') -and $rkRaw1.Contains('"\u0074op": "top-raw"') -and
        $rkRaw1.Contains('"keep": 1.00') -and -not $rkRaw1.Contains('"x": "item-x-raw"') -and
        $rkRaw2.Contains('"\u0078": "item-x-raw"') -and $rkRaw2.Contains('"\u0074op": "top-raw"')) '未知扩展原始转义键片段（RawKey）往返写回逐字保留、不改写成解码键' $rkRaw1

    # 27. Upsert 防 sortOrder = int.MaxValue（2147483647）+ 1 整数溢出回绕
    $maxOrderDir = Join-Path $run 'sortorder-max-int'
    Write-Utf8NoBom (Join-Path $maxOrderDir 'links.json') '{"version":1,"items":[{"id":"max-a","name":"最大排序","url":"https://max-a.example","sortOrder":2147483647},{"id":"max-b","name":"较小排序","url":"https://max-b.example","sortOrder":5}]}'
    $mos = New-Object Workbench.Links.LinkStore($maxOrderDir)
    [void]$mos.Load()
    $maxAdded = $mos.Upsert((New-TestLink '防溢出新增' 'https://max-new.example' ''))
    $maxAfter = $mos.Load()
    $maxOrdersCsv = ($maxAfter | Sort-Object SortOrder | ForEach-Object { $_.SortOrder.ToString([Globalization.CultureInfo]::InvariantCulture) }) -join ''
    $maxIdsCsv = ($maxAfter | Sort-Object SortOrder | ForEach-Object { $_.Id }) -join ','
    Assert-True ($maxAfter.Count -eq 3 -and $maxAdded.SortOrder -eq 2 -and $maxOrdersCsv -eq '012' -and
        $maxIdsCsv -eq ('max-b,max-a,' + $maxAdded.Id)) '现有最大 SortOrder=2147483647 时先规范化为 0..Count-1 再追加，不溢出回绕' ($maxOrdersCsv + ' | ' + $maxIdsCsv)

    $maxSingleDir = Join-Path $run 'sortorder-max-single'
    Write-Utf8NoBom (Join-Path $maxSingleDir 'links.json') '{"version":1,"items":[{"id":"only-max","name":"唯一最大","url":"https://only-max.example","sortOrder":2147483647}]}'
    $mss = New-Object Workbench.Links.LinkStore($maxSingleDir)
    [void]$mss.Load()
    $singleAdded = $mss.Upsert((New-TestLink '单项防溢出' 'https://single-max-new.example' ''))
    $singleAfter = $mss.Load()
    Assert-True ($singleAfter.Count -eq 2 -and $singleAdded.SortOrder -eq 1 -and $singleAfter[0].SortOrder -eq 0 -and $singleAfter[1].SortOrder -eq 1) '单条 SortOrder=2147483647 时规范化后与新增项依次为 0、1 不溢出'

    # 28. Save 拒绝集合中的 $null 元素（抛 ArgumentException，不再静默吞掉误清空），且拒绝其他非法字段
    $nullSaveDir = Join-Path $run 'save-null-item'
    $nullSaveMain = Join-Path $nullSaveDir 'links.json'
    $nullSaveBak = Join-Path $nullSaveDir 'links.backup.json'
    Write-Utf8NoBom $nullSaveMain $v1PrimaryFixture
    Write-Utf8NoBom $nullSaveBak $validBakFixture2
    $nsMainB64 = Get-FileBase64OrNull $nullSaveMain
    $nsBakB64 = Get-FileBase64OrNull $nullSaveBak
    $nsStore = New-Object Workbench.Links.LinkStore($nullSaveDir)
    $nsLoaded = $nsStore.Load()

    $nullArrMid = New-Object 'Workbench.Links.LinkItem[]' 2
    $nullArrMid[0] = $nsLoaded[0]
    $nullArrHead = New-Object 'Workbench.Links.LinkItem[]' 1
    $nullArrTail = New-Object 'Workbench.Links.LinkItem[]' 2
    $nullArrTail[1] = $nsLoaded[0]

    $allNullArgEx = $true
    $nullDetails = New-Object System.Collections.Generic.List[string]
    foreach ($arr in @($nullArrMid, $nullArrHead, $nullArrTail)) {
        $nullPassed = $false
        $argThrew = $false
        try { $nsStore.Save($arr); $nullPassed = $true } catch { $argThrew = ($_.Exception.GetBaseException() -is [ArgumentException]) }
        if (-not $argThrew -or $nullPassed) {
            $allNullArgEx = $false
            $nullDetails.Add('Save 含 null 未抛 ArgumentException')
        }
    }
    $nsFresh = New-Object Workbench.Links.LinkStore($nullSaveDir)
    try { $nsFresh.Save($nullArrHead); $allNullArgEx = $false } catch { if (-not ($_.Exception.GetBaseException() -is [ArgumentException])) { $allNullArgEx = $false } }
    Assert-True ($allNullArgEx -and $nsMainB64 -ceq (Get-FileBase64OrNull $nullSaveMain) -and $nsBakB64 -ceq (Get-FileBase64OrNull $nullSaveBak)) 'Save 含 $null 元素（中间/首/尾及未 Load 新实例）均抛 ArgumentException 且主备字节不变' ($nullDetails -join '；')

    # 验证参数校验类拒写不会把既有 RecoveryRequired=true 清为 false
    $v2RecCheckDir = Join-Path $run 'v2-null-arg-keeps-protection'
    Write-Utf8NoBom (Join-Path $v2RecCheckDir 'links.json') '{"version":2,"items":[]}'
    $v2RcMainB64 = Get-FileBase64OrNull (Join-Path $v2RecCheckDir 'links.json')
    $v2RcStore = New-Object Workbench.Links.LinkStore($v2RecCheckDir)
    [void]$v2RcStore.Load()
    try { $v2RcStore.Save($nullArrHead) } catch { }
    Assert-True ($v2RcStore.RecoveryRequired -and -not [string]::IsNullOrEmpty($v2RcStore.LastLoadError) -and $v2RcMainB64 -ceq (Get-FileBase64OrNull (Join-Path $v2RecCheckDir 'links.json'))) 'v2 保护态下 Save 遇 $null 参数异常仍保持 RecoveryRequired=true 与 LastLoadError'

    # 29. 同一 LinkStore 实例双线程并发 Upsert / Delete / Load 串行临界区测试（绝不丢更新、Load 同步安全）
    function Invoke-ParallelStoreOps([string]$WorkerScript, [System.Collections.Generic.List[object[]]]$ArgRows) {
        $maxThreads = [Math]::Max(4, $ArgRows.Count)
        $pool = [runspacefactory]::CreateRunspacePool(1, $maxThreads)
        $pool.Open()
        $jobs = New-Object System.Collections.Generic.List[object]
        try {
            foreach ($row in $ArgRows) {
                $ps = [powershell]::Create()
                $ps.RunspacePool = $pool
                [void]$ps.AddScript($WorkerScript)
                foreach ($a in $row) { [void]$ps.AddArgument($a) }
                $handle = $ps.BeginInvoke()
                $jobs.Add([pscustomobject]@{ PS = $ps; Handle = $handle })
            }
            $results = New-Object System.Collections.Generic.List[object]
            foreach ($j in $jobs) {
                try {
                    $out = $j.PS.EndInvoke($j.Handle)
                    $errs = @($j.PS.Streams.Error | ForEach-Object { $_.ToString() })
                    $results.Add([pscustomobject]@{ Ok = ($errs.Count -eq 0); Output = $out; Error = ($errs -join ' | ') })
                } catch {
                    $results.Add([pscustomobject]@{ Ok = $false; Output = @(); Error = $_.Exception.GetBaseException().Message })
                }
            }
            return $results.ToArray()
        } finally {
            foreach ($j in $jobs) { try { $j.PS.Dispose() } catch { } }
            try { $pool.Close() } catch { }
            try { $pool.Dispose() } catch { }
        }
    }

    # 先创建实例并预热 Load/Upsert，再构造两两同时并发执行的 Op 组
    $concurrentScript = @'
param($dllPath, $store, $mode, $arg1, $arg2, $gate)
Add-Type -Path $dllPath
if ($null -ne $gate) { [void]$gate.Wait() }
switch ($mode) {
    'Upsert' {
        $it = New-Object Workbench.Links.LinkItem
        $it.Name = $arg1
        $it.Url = $arg2
        $s = $store.Upsert($it)
        return "OK:" + $s.Id
    }
    'Delete' {
        $r = $store.Delete($arg1)
        return "OK:" + $r.ToString()
    }
    'LoadLoop' {
        $n = [int]$arg1
        for ($i = 0; $i -lt $n; $i++) { [void]$store.Load() }
        return "OK:load"
    }
}
'@

    $concDir = Join-Path $run 'concurrent-same-instance'
    $csStore = New-Object Workbench.Links.LinkStore($concDir)
    [void]$csStore.Load()
    $csPassAll = $true
    $csDetail = ''
    $rounds = 12
    # 逐轮双线程并发，通过共享 ManualResetEventSlim 起跑门同时释放两个工作线程
    for ($r = 1; $r -le $rounds; $r++) {
        $gate = New-Object System.Threading.ManualResetEventSlim($false)
        $pairRows = New-Object 'System.Collections.Generic.List[object[]]'
        $pairRows.Add([object[]]@($dllPath, $csStore, 'Upsert', "并发条目A-$r", "https://conc-a$r.example", $gate))
        $pairRows.Add([object[]]@($dllPath, $csStore, 'Upsert', "并发条目B-$r", "https://conc-b$r.example", $gate))
        # 包装 gate 释放：先把两任务提交后由主线程 Set
        $pool = [runspacefactory]::CreateRunspacePool(1, 4)
        $pool.Open()
        $ps1 = [powershell]::Create(); $ps1.RunspacePool = $pool
        $ps2 = [powershell]::Create(); $ps2.RunspacePool = $pool
        foreach ($pair in @(@($ps1, $pairRows[0]), @($ps2, $pairRows[1]))) {
            [void]$pair[0].AddScript($concurrentScript)
            foreach ($a in $pair[1]) { [void]$pair[0].AddArgument($a) }
        }
        $h1 = $ps1.BeginInvoke()
        $h2 = $ps2.BeginInvoke()
        [void]$gate.Set()
        try {
            $o1 = $ps1.EndInvoke($h1)
            $o2 = $ps2.EndInvoke($h2)
            if ($ps1.Streams.Error.Count -gt 0 -or $ps2.Streams.Error.Count -gt 0) {
                $csPassAll = $false
                $csDetail = "第 $r 轮 Upsert 出现错误流：$($ps1.Streams.Error) | $($ps2.Streams.Error)"
            }
        } catch {
            $csPassAll = $false
            $csDetail = "第 $r 轮 Upsert 异常：" + $_.Exception.GetBaseException().Message
        } finally {
            $ps1.Dispose(); $ps2.Dispose()
            $pool.Close(); $pool.Dispose()
            $gate.Dispose()
        }
        if (-not $csPassAll) { break }
    }
    $concAfterUpsert = (New-Object Workbench.Links.LinkStore($concDir)).Load()
    $missingNames = New-Object System.Collections.Generic.List[string]
    foreach ($r in 1..$rounds) {
        foreach ($nm in @("并发条目A-$r", "并发条目B-$r")) {
            if (-not @($concAfterUpsert | Where-Object { $_.Name -eq $nm }).Count) { $missingNames.Add($nm) }
        }
    }
    Assert-True ($csPassAll -and $concAfterUpsert.Count -eq ($rounds * 2) -and $missingNames.Count -eq 0) ("同一实例双线程并发 Upsert 重复 {0} 轮：两条均保留、0 丢失（实际 {1} 条）" -f $rounds, $concAfterUpsert.Count) ($csDetail + ' 缺失：' + ($missingNames -join ','))

    # 同实例双线程并发 Delete(a) 与 Delete(b)：两两删除直至 0 条
    $delPassAll = $true
    $delDetail = ''
    $seedList = @($concAfterUpsert | Sort-Object Id)
    for ($i = 0; $i -lt $seedList.Count; $i += 2) {
        $idA = $seedList[$i].Id
        $idB = $seedList[$i + 1].Id
        $gateD = New-Object System.Threading.ManualResetEventSlim($false)
        $poolD = [runspacefactory]::CreateRunspacePool(1, 4)
        $poolD.Open()
        $pd1 = [powershell]::Create(); $pd1.RunspacePool = $poolD
        $pd2 = [powershell]::Create(); $pd2.RunspacePool = $poolD
        foreach ($pair in @(@($pd1, $idA), @($pd2, $idB))) {
            [void]$pair[0].AddScript($concurrentScript)
            foreach ($a in @($dllPath, $csStore, 'Delete', $pair[1], '', $gateD)) { [void]$pair[0].AddArgument($a) }
        }
        $hd1 = $pd1.BeginInvoke()
        $hd2 = $pd2.BeginInvoke()
        [void]$gateD.Set()
        try {
            $od1 = @($pd1.EndInvoke($hd1))
            $od2 = @($pd2.EndInvoke($hd2))
            $rOk = ($pd1.Streams.Error.Count -eq 0 -and $pd2.Streams.Error.Count -eq 0 -and
                ($od1 -join ',') -eq 'OK:True' -and ($od2 -join ',') -eq 'OK:True')
            if (-not $rOk -and $delPassAll) {
                $delPassAll = $false
                $delDetail = "删除对 $idA/$idB 返回异常：$($od1 -join ',') / $($od2 -join ',') 错误 $($pd1.Streams.Error) $($pd2.Streams.Error)"
            }
        } catch {
            if ($delPassAll) { $delPassAll = $false; $delDetail = $_.Exception.GetBaseException().Message }
        } finally {
            $pd1.Dispose(); $pd2.Dispose()
            $poolD.Close(); $poolD.Dispose()
            $gateD.Dispose()
        }
    }
    $concAfterDelete = (New-Object Workbench.Links.LinkStore($concDir)).Load()
    Assert-True ($delPassAll -and $concAfterDelete.Count -eq 0 -and -not $csStore.RecoveryRequired) '同一实例双线程并发 Delete(a) 与 Delete(b) 全部成对并发：两条均被删除、最终剩余 0 条' $delDetail

    # Load() 与 Upsert() 同实例并发交错：共享状态字段读写全部在锁内同步，无竞态异常且最终落盘一致
    $mixGate = New-Object System.Threading.ManualResetEventSlim($false)
    $mixPool = [runspacefactory]::CreateRunspacePool(1, 4)
    $mixPool.Open()
    $mp1 = [powershell]::Create(); $mp1.RunspacePool = $mixPool
    $mp2 = [powershell]::Create(); $mp2.RunspacePool = $mixPool
    [void]$mp1.AddScript($concurrentScript)
    foreach ($a in @($dllPath, $csStore, 'LoadLoop', '30', '', $mixGate)) { [void]$mp1.AddArgument($a) }
    $upLoopScript = @'
param($dllPath, $store, $gate)
Add-Type -Path $dllPath
[void]$gate.Wait()
for ($i = 0; $i -lt 10; $i++) {
    $it = New-Object Workbench.Links.LinkItem
    $it.Name = "混合并发-$i"
    $it.Url = "https://mix-$i.example"
    [void]$store.Upsert($it)
}
return "OK:mix"
'@
    [void]$mp2.AddScript($upLoopScript)
    foreach ($a in @($dllPath, $csStore, $mixGate)) { [void]$mp2.AddArgument($a) }
    $mh1 = $mp1.BeginInvoke()
    $mh2 = $mp2.BeginInvoke()
    [void]$mixGate.Set()
    $mixOk = $true; $mixDetail = ''
    try {
        [void]$mp1.EndInvoke($mh1)
        [void]$mp2.EndInvoke($mh2)
        if ($mp1.Streams.Error.Count -gt 0 -or $mp2.Streams.Error.Count -gt 0) {
            $mixOk = $false; $mixDetail = "$($mp1.Streams.Error) | $($mp2.Streams.Error)"
        }
    } catch {
        $mixOk = $false; $mixDetail = $_.Exception.GetBaseException().Message
    } finally {
        $mp1.Dispose(); $mp2.Dispose()
        $mixPool.Close(); $mixPool.Dispose()
        $mixGate.Dispose()
    }
    $mixFinal = (New-Object Workbench.Links.LinkStore($concDir)).Load()
    Assert-True ($mixOk -and $mixFinal.Count -eq 10 -and -not $csStore.RecoveryRequired) '同一实例并发 Load 与 Upsert 交错：Load 状态读写已同步、无竞态异常且 10 条写入全部落盘' $mixDetail

    # 显式 Load 后两个实例并发 Save 同一旧快照：SaveCore 用局部 expectedSnapshot 比对哈希，后写者必抛冲突拒写不覆盖
    $saveRaceDir = Join-Path $run 'concurrent-save-snapshot-conflict'
    $srSeed = New-Object Workbench.Links.LinkStore($saveRaceDir)
    [void]$srSeed.Upsert((New-TestLink '基线条目' 'https://base.example' ''))
    $sr1 = New-Object Workbench.Links.LinkStore($saveRaceDir)
    $sr2 = New-Object Workbench.Links.LinkStore($saveRaceDir)
    $srl1 = $sr1.Load()
    $srl2 = $sr2.Load()
    $srListA = New-Object 'System.Collections.Generic.List[Workbench.Links.LinkItem]'
    $srListA.Add($srl1[0].Clone()); $srListA[0].Name = '实例1修改'
    $itA = New-TestLink '实例1独有' 'https://only-a.example' ''; $itA.Id = 'only-a-id'; $srListA.Add($itA)
    $srListB = New-Object 'System.Collections.Generic.List[Workbench.Links.LinkItem]'
    $srListB.Add($srl2[0].Clone()); $srListB[0].Name = '实例2修改'
    $itB = New-TestLink '实例2独有' 'https://only-b.example' ''; $itB.Id = 'only-b-id'; $srListB.Add($itB)
    $saveRaceScript = @'
param($dllPath, $store, $list)
Add-Type -Path $dllPath
try {
    $store.Save($list)
    return 'SAVED'
} catch {
    $ex = $_.Exception.GetBaseException()
    if ($ex -is [InvalidOperationException]) { return 'EX:InvalidOperationException' }
    return ('EX:' + $ex.GetType().Name)
}
'@
    $srRows = New-Object 'System.Collections.Generic.List[object[]]'
    $srRows.Add([object[]]@($dllPath, $sr1, $srListA))
    $srRows.Add([object[]]@($dllPath, $sr2, $srListB))
    $srResults = @(Invoke-ParallelStoreOps $saveRaceScript $srRows)
    $srStatuses = @($srResults | ForEach-Object { ($_.Output -join ',') } | Sort-Object)
    $srFinal = (New-Object Workbench.Links.LinkStore($saveRaceDir)).Load()
    $srHasA = [bool]@($srFinal | Where-Object { $_.Name -eq '实例1独有' }).Count
    $srHasB = [bool]@($srFinal | Where-Object { $_.Name -eq '实例2独有' }).Count
    Assert-True ($srStatuses.Count -eq 2 -and ($srStatuses -contains 'SAVED') -and @($srStatuses | Where-Object { $_ -eq 'EX:InvalidOperationException' }).Count -eq 1 -and
        $srFinal.Count -eq 2 -and ($srHasA -xor $srHasB) -and ($sr1.RecoveryRequired -xor $sr2.RecoveryRequired)) '两个实例各自 Load 拿旧快照后并发 Save：第二线程 expectedSnapshot 哈希不匹配抛冲突异常且绝不覆盖先提交者' ($srStatuses -join ' | ')

    # 30. 顶层大小写变体 "Version": 2（含全大写/混合大小写/正溢出）配 v1 备份：识别未来版本硬只读，绝不回退备份，5 写入口拒写且主备字节不变
    $caseVerCases = @(
        @{ Tag = '首字母大写 Version:2'; Primary = '{"Version": 2, "items": []}' },
        @{ Tag = '全大写 VERSION:2'; Primary = '{"VERSION":2,"items":[]}' },
        @{ Tag = '混合大小写 vErSiOn:3 配大小写冲突'; Primary = '{"vErSiOn":3,"items":[],"Items":[]}' },
        @{ Tag = '大写 Version 正整数溢出'; Primary = '{"Version":99999999999999999999999,"items":[]}' }
    )
    foreach ($cv in $caseVerCases) {
        $cvDir = Join-Path $run ('case-version-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        $cvMain = Join-Path $cvDir 'links.json'
        $cvBak = Join-Path $cvDir 'links.backup.json'
        Write-Utf8NoBom $cvMain $cv.Primary
        Write-Utf8NoBom $cvBak $validBakFixture2
        $cvMainB64 = Get-FileBase64OrNull $cvMain
        $cvBakB64 = Get-FileBase64OrNull $cvBak

        $cvStore = New-Object Workbench.Links.LinkStore($cvDir)
        $cvLoaded = $cvStore.Load()
        $cvLoadOk = ($cvLoaded.Count -eq 0 -and $cvStore.RecoveryRequired -and -not $cvStore.RecoveredFromBackup -and
            -not [string]::IsNullOrEmpty($cvStore.LastLoadError) -and $cvStore.LastLoadError.Contains('不支持的数据版本'))
        # 再次 Load 依然不回退 v1 备份
        $cvLoaded2 = $cvStore.Load()
        $cvReloadOk = ($cvLoaded2.Count -eq 0 -and $cvStore.RecoveryRequired -and -not $cvStore.RecoveredFromBackup)

        $cvStores = @($cvStore)
        for ($k = 0; $k -lt 4; $k++) {
            $sTmp = New-Object Workbench.Links.LinkStore($cvDir)
            if ($k % 2 -eq 0) { [void]$sTmp.Load() }
            $cvStores += $sTmp
        }
        $cvChk = Test-FiveWritesBlocked $cvStores $cvDir $true
        $cvReloadStore = New-Object Workbench.Links.LinkStore($cvDir)
        [void]$cvReloadStore.Load()
        $cvStillOk = $false
        try { [void]$cvReloadStore.Save($cvLoaded) } catch { $cvStillOk = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
        Assert-True ($cvLoadOk -and $cvReloadOk -and $cvChk.Ok -and $cvStillOk -and
            $cvMainB64 -ceq (Get-FileBase64OrNull $cvMain) -and $cvBakB64 -ceq (Get-FileBase64OrNull $cvBak)) ($cv.Tag + ' 配 v1 备份：RecoveryRequired=true、不回退、5 写入口拒写且主备字节不变') $cvChk.Detail

        # 反向边界：大小写变体 Version 配合法 v1 备份（v1 主 + "Version":2 备份）也绝不覆盖备份
        $cvBakDir = Join-Path $run ('case-version-bak-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        Write-Utf8NoBom (Join-Path $cvBakDir 'links.json') $v1PrimaryFixture
        Write-Utf8NoBom (Join-Path $cvBakDir 'links.backup.json') $cv.Primary
        $cvBakMainB64 = Get-FileBase64OrNull (Join-Path $cvBakDir 'links.json')
        $cvBakBakB64 = Get-FileBase64OrNull (Join-Path $cvBakDir 'links.backup.json')
        $cvBs = New-Object Workbench.Links.LinkStore($cvBakDir)
        [void]$cvBs.Load()
        $cvBStores = @($cvBs, (New-Object Workbench.Links.LinkStore($cvBakDir)), $cvBs, (New-Object Workbench.Links.LinkStore($cvBakDir)), $cvBs)
        $cvBakChk = Test-FiveWritesBlocked $cvBStores $cvBakDir $true
        Assert-True ($cvBs.RecoveryRequired -and $cvBakChk.Ok -and
            $cvBakMainB64 -ceq (Get-FileBase64OrNull (Join-Path $cvBakDir 'links.json')) -and
            $cvBakBakB64 -ceq (Get-FileBase64OrNull (Join-Path $cvBakDir 'links.backup.json'))) ('备份为 ' + $cv.Tag + ' 时同样硬只读保护且绝不覆盖 v2 备份') $cvBakChk.Detail
    }

    # 31. 提交阶段 stagingOld / stagingBak / File.Move 碰撞原子核验与回滚路径单测
    # 使用原生 C# 测试线程按「长 P_old 平台 + 短 v2 脉冲 / 备份交替不存在与新建」对目标路径做纯路径级原子 File.Replace 写入，
    # 使每次 Save 都有机会在「写前预检通过 → File.Replace/File.Move 执行」窗口内撞上外部无锁写入，命中替换后 staging 哈希复核回滚分支。
    # 零生产测试钩子；命中后停止并 Join 外部写线程，再对磁盘最终字节、RecoveryRequired、LastLoadError 与 .tmp 残留做精确断言。
    $racerCs = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Workbench.Links;

namespace LinksTestHarness
{
    public sealed class RaceOutcome
    {
        public bool Hit;
        public string Detail;
        public int Attempts;
    }

    public sealed class CommitWindowRacer
    {
        private volatile bool _stop;
        private readonly string _mode;
        private readonly string _dir;
        private readonly string _mainPath;
        private readonly string _bakPath;
        private readonly byte[] _oldPrimary;
        private readonly byte[] _oldBackup;
        private readonly byte[] _v2Bytes;
        private readonly string _v2Base64;
        private readonly string _oldPrimaryBase64;
        private readonly string _oldBackupBase64;
        private readonly string _marker;
        private readonly List<LinkItem> _toSave;

        public CommitWindowRacer(string mode, string dir, string mainText, string bakText, string v2Text, string marker, List<LinkItem> toSave)
        {
            _mode = mode;
            _dir = dir;
            Directory.CreateDirectory(dir);
            _mainPath = Path.Combine(dir, "links.json");
            _bakPath = Path.Combine(dir, "links.backup.json");
            var utf8 = new UTF8Encoding(false);
            _oldPrimary = utf8.GetBytes(mainText);
            _oldPrimaryBase64 = Convert.ToBase64String(_oldPrimary);
            if (bakText != null)
            {
                _oldBackup = utf8.GetBytes(bakText);
                _oldBackupBase64 = Convert.ToBase64String(_oldBackup);
            }
            _v2Bytes = utf8.GetBytes(v2Text);
            _v2Base64 = Convert.ToBase64String(_v2Bytes);
            _marker = marker;
            _toSave = toSave;
        }

        private static void AtomicWrite(string path, byte[] content, string tag)
        {
            string tmp = path + "." + tag + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(content, 0, content.Length);
                    fs.Flush(false);
                }
                if (File.Exists(path)) { File.Replace(tmp, path, null, true); }
                else { File.Move(tmp, path); }
            }
            catch (FileNotFoundException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        private static void SpinMs(double ms)
        {
            long target = (long)(ms * Stopwatch.Frequency / 1000.0);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedTicks < target) { Thread.SpinWait(30); }
        }

        private static int CountOwnTempFiles(string dir)
        {
            string[] patterns = new string[] {
                "links.json.*.tmp", "links.replaced.*.tmp", "links.bakold.*.tmp",
                "links.evicted.*.tmp", "links.oldprimary.*.tmp", "links.restore.*.tmp"
            };
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in patterns)
            {
                foreach (string f in Directory.GetFiles(dir, p, SearchOption.TopDirectoryOnly)) { set.Add(f); }
            }
            return set.Count;
        }

        private void WriterLoop()
        {
            try
            {
                if (_mode == "PrimaryTamper")
                {
                    while (!_stop)
                    {
                        AtomicWrite(_mainPath, _oldPrimary, "wpo");
                        if (_stop) break;
                        SpinMs(1.4);
                        if (_stop) break;
                        AtomicWrite(_mainPath, _v2Bytes, "wpv");
                        SpinMs(0.5);
                    }
                }
                else if (_mode == "BackupTamper")
                {
                    while (!_stop)
                    {
                        AtomicWrite(_bakPath, _oldBackup, "wbo");
                        if (_stop) break;
                        SpinMs(1.4);
                        if (_stop) break;
                        AtomicWrite(_bakPath, _v2Bytes, "wbv");
                        SpinMs(0.6);
                    }
                }
                else if (_mode == "BakCreatedCollision")
                {
                    while (!_stop)
                    {
                        try { if (File.Exists(_bakPath)) File.Delete(_bakPath); } catch { }
                        if (_stop) break;
                        SpinMs(0.8);
                        if (_stop) break;
                        AtomicWrite(_bakPath, _v2Bytes, "wbc");
                        SpinMs(0.8);
                    }
                }
            }
            finally
            {
                if (_mode == "BakCreatedCollision")
                {
                    try { if (!File.Exists(_bakPath)) AtomicWrite(_bakPath, _v2Bytes, "wbs"); } catch { }
                }
            }
        }

        public RaceOutcome Run(int budgetMs)
        {
            var res = new RaceOutcome { Hit = false, Detail = "", Attempts = 0 };
            var swTotal = Stopwatch.StartNew();
            string lastInfo = "";

            while (swTotal.ElapsedMilliseconds < budgetMs)
            {
                AtomicWrite(_mainPath, _oldPrimary, "resetp");
                if (_oldBackup != null) { AtomicWrite(_bakPath, _oldBackup, "resetb"); }
                else { try { if (File.Exists(_bakPath)) File.Delete(_bakPath); } catch { } }

                _stop = false;
                var th = new Thread(WriterLoop);
                th.IsBackground = true;
                th.Start();
                Thread.Sleep(15);

                int inner = 0;
                while (swTotal.ElapsedMilliseconds < budgetMs && inner < 500)
                {
                    inner++;
                    res.Attempts++;
                    var st = new LinkStore(_dir);
                    st.Load();
                    if (st.RecoveryRequired || st.RecoveredFromBackup) { continue; }

                    bool saveOk = false;
                    try { st.Save(_toSave); saveOk = true; }
                    catch (Exception ex) { lastInfo = ex.GetType().Name + ": " + ex.Message; }

                    if (!saveOk)
                    {
                        string lr = st.LastLoadError ?? "";
                        if (lr.Contains(_marker))
                        {
                            _stop = true;
                            th.Join(5000);
                            byte[] mNow = File.Exists(_mainPath) ? File.ReadAllBytes(_mainPath) : null;
                            byte[] bNow = File.Exists(_bakPath) ? File.ReadAllBytes(_bakPath) : null;
                            string mB64 = mNow != null ? Convert.ToBase64String(mNow) : null;
                            string bB64 = bNow != null ? Convert.ToBase64String(bNow) : null;
                            int tmpLeft = CountOwnTempFiles(_dir);

                            bool bytesMatch;
                            if (_mode == "PrimaryTamper") { bytesMatch = (mB64 == _v2Base64 && bB64 == _oldBackupBase64); }
                            else { bytesMatch = (mB64 == _oldPrimaryBase64 && bB64 == _v2Base64); }

                            bool evictedPathUsed = (_mode != "BackupTamper") || lr.Contains("evictedOldPrimary");
                            res.Detail = "bytesMatch=" + bytesMatch + " tmpLeft=" + tmpLeft + " recovery=" + st.RecoveryRequired +
                                " evictedPathUsed=" + evictedPathUsed + " isInvalidOpExpected=true err=" + lr;
                            if (bytesMatch && st.RecoveryRequired && tmpLeft == 0 && evictedPathUsed)
                            {
                                res.Hit = true;
                                return res;
                            }
                            break;
                        }
                    }
                }

                _stop = true;
                th.Join(5000);
                int tmpAfterCycle = CountOwnTempFiles(_dir);
                res.Detail = "cycle ended without target hit; tmpAfterCycle=" + tmpAfterCycle + " lastInfo=" + lastInfo;
                if (tmpAfterCycle != 0)
                {
                    res.Detail = "TMP LEFTOVER DETECTED: " + res.Detail;
                    return res;
                }
            }
            _stop = true;
            return res;
        }
    }
    public sealed class BackupFinalizeLockProbe
    {
        private readonly string _dir;
        private readonly string _mode;
        private readonly long _initialPrimaryLength;
        private readonly long _initialBackupLength;
        private readonly ManualResetEventSlim _stopEvt = new ManualResetEventSlim(false);
        private readonly ManualResetEventSlim _lockedEvt = new ManualResetEventSlim(false);
        private Thread _worker;
        private Exception _error;

        public bool WasLocked { get { return _lockedEvt.IsSet; } }

        public BackupFinalizeLockProbe(string dir, string mode)
        {
            _dir = dir;
            _mode = mode;
            string p = Path.Combine(dir, "links.json");
            string b = Path.Combine(dir, "links.backup.json");
            _initialPrimaryLength = File.Exists(p) ? new FileInfo(p).Length : -1L;
            _initialBackupLength = File.Exists(b) ? new FileInfo(b).Length : -1L;
        }

        public void Start()
        {
            _worker = new Thread(Work);
            _worker.IsBackground = true;
            _worker.Priority = ThreadPriority.AboveNormal;
            _worker.Start();
        }

        private void Work()
        {
            string mainPath = Path.Combine(_dir, "links.json");
            string bakPath = Path.Combine(_dir, "links.backup.json");
            var sw = Stopwatch.StartNew();
            FileStream fs = null;
            try
            {
                string warmPath = Path.Combine(_dir, "probe-warm.bin");
                using (var wf = new FileStream(warmPath, FileMode.Create, FileAccess.Write, FileShare.None)) { wf.WriteByte(1); }
                using (var rf = new FileStream(warmPath, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                try { File.Delete(warmPath); } catch { }

                while (!_stopEvt.IsSet && sw.ElapsedMilliseconds < 5000)
                {
                    bool trigger = false;
                    try
                    {
                        if (_mode == "BackupPromoted")
                        {
                            trigger = File.Exists(bakPath) && new FileInfo(bakPath).Length != _initialBackupLength;
                        }
                        else
                        {
                            trigger = File.Exists(mainPath) && new FileInfo(mainPath).Length != _initialPrimaryLength;
                        }
                    }
                    catch { trigger = false; }

                    if (trigger)
                    {
                        try
                        {
                            fs = new FileStream(bakPath, FileMode.Open, FileAccess.Read, FileShare.None);
                            _lockedEvt.Set();
                            _stopEvt.Wait(5000);
                            return;
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                    }
                    Thread.SpinWait(30);
                }
            }
            catch (Exception ex)
            {
                _error = ex;
            }
            finally
            {
                if (fs != null) { try { fs.Dispose(); } catch { } }
            }
        }

        public string StopAndJoin()
        {
            _stopEvt.Set();
            if (_worker != null) { _worker.Join(6000); }
            string status = _lockedEvt.IsSet ? "LOCKED" : "NOT_LOCKED";
            if (_error != null) { status += " ERR=" + _error.GetType().Name + ": " + _error.Message; }
            _stopEvt.Dispose();
            _lockedEvt.Dispose();
            return status;
        }
    }

    public sealed class EvictedOldPrimaryProbeResult
    {
        public bool Hit;
        public string Stage = "";
        public string EvictedPath = "";
        public bool EvictedExistedAtUnlock;
        public bool EvictedExistedAfterUnlock;
        public string Detail = "";
    }

    // 零生产测试钩子、纯文件系统信号驱动的故障注入器：
    // 以 stagingOld / stagingBak / evictedOldPrimary / restoreTmp 的出现作为 SaveCore 内部精确执行阶段的确定性屏障信号，
    // 用大体积 P_old 读写与 SHA-256 窗口 + 句柄共享模式 / 目录 CreateFiles 权限精确制造故障，并在 finally 之前主动释放独占锁。
    public sealed class EvictedOldPrimaryFaultProbe
    {
        private readonly string _dir;
        private readonly string _mode;
        private readonly byte[] _extBakBytes;
        private readonly byte[] _expectedEvictedBytes;
        private readonly ManualResetEventSlim _doneEvt = new ManualResetEventSlim(false);
        private Thread _worker;
        private FileStream _evHold;
        private FileStream _mainLock;
        private System.Security.AccessControl.DirectorySecurity _origAcl;
        private bool _aclChanged;
        private EvictedOldPrimaryProbeResult _result = new EvictedOldPrimaryProbeResult();

        public EvictedOldPrimaryFaultProbe(string dir, string mode, byte[] extBakBytes, byte[] expectedEvictedBytes)
        {
            _dir = dir;
            _mode = mode;
            _extBakBytes = extBakBytes;
            _expectedEvictedBytes = expectedEvictedBytes;
        }

        public void Start()
        {
            _worker = new Thread(Work);
            _worker.IsBackground = true;
            _worker.Start();
        }

        private static bool BytesEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) { return false; }
            for (int i = 0; i < a.Length; i++) { if (a[i] != b[i]) { return false; } }
            return true;
        }

        private static bool WaitFileExists(string path, int timeoutMs, ManualResetEventSlim cancelEvt)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs && !cancelEvt.IsSet)
            {
                if (File.Exists(path)) { return true; }
                Thread.SpinWait(20);
            }
            return File.Exists(path);
        }

        private static string WaitFirstPattern(string dir, string pattern, int timeoutMs, ManualResetEventSlim cancelEvt)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs && !cancelEvt.IsSet)
            {
                string[] files = Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly);
                if (files.Length > 0) { return files[0]; }
                Thread.SpinWait(50);
            }
            return null;
        }

        private static void AtomicWrite(string path, byte[] content)
        {
            string seed = Path.Combine(Path.GetDirectoryName(path), "extseed-" + Guid.NewGuid().ToString("N") + ".dat");
            using (var fs = new FileStream(seed, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(content, 0, content.Length);
                fs.Flush(true);
            }
            try
            {
                if (File.Exists(path)) { File.Replace(seed, path, null, true); }
                else { File.Move(seed, path); }
            }
            finally
            {
                try { if (File.Exists(seed)) { File.Delete(seed); } } catch { }
            }
        }

        private static FileStream OpenWithRetry(string path, FileAccess access, FileShare share, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    return new FileStream(path, FileMode.Open, access, share);
                }
                catch (IOException)
                {
                    if (sw.ElapsedMilliseconds > timeoutMs) { throw; }
                    Thread.Sleep(1);
                }
                catch (UnauthorizedAccessException)
                {
                    if (sw.ElapsedMilliseconds > timeoutMs) { throw; }
                    Thread.Sleep(1);
                }
            }
        }

        private void ApplyCreateFilesDeny()
        {
            var di = new DirectoryInfo(_dir);
            var sec = di.GetAccessControl();
            var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            var rule = new System.Security.AccessControl.FileSystemAccessRule(
                sid,
                System.Security.AccessControl.FileSystemRights.CreateFiles,
                System.Security.AccessControl.InheritanceFlags.None,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Deny);
            sec.AddAccessRule(rule);
            di.SetAccessControl(sec);
            _aclChanged = true;
        }

        private void ReleaseAllLocksAndAcl()
        {
            try { if (_evHold != null) { _evHold.Dispose(); _evHold = null; } } catch { }
            try { if (_mainLock != null) { _mainLock.Dispose(); _mainLock = null; } } catch { }
            try
            {
                if (_aclChanged && _origAcl != null)
                {
                    new DirectoryInfo(_dir).SetAccessControl(_origAcl);
                    _aclChanged = false;
                }
            }
            catch { }
        }

        public EvictedOldPrimaryProbeResult StopAndCleanup()
        {
            _doneEvt.Set();
            if (_worker != null) { _worker.Join(15000); }
            ReleaseAllLocksAndAcl();
            _result.Detail = "threadAlive=" + (_worker != null && _worker.IsAlive) + " aclStillApplied=" + _aclChanged;
            _doneEvt.Dispose();
            return _result;
        }

        private void Work()
        {
            try
            {
                string bakPath = Path.Combine(_dir, "links.backup.json");
                string mainPath = Path.Combine(_dir, "links.json");
                bool isV2Mode = (_mode == "V2BothMoveFail");

                // 1) stagingOld 与 evictedOldPrimary 共享同一个 32 位 hex suffix（SaveCore 内 L280-287）：
                //    一旦 stagingOld 出现（L441 完成），即可直接推出 evictedOldPrimary 精确路径，用 File.Exists 微秒级自旋检测。
                string stagingOldPath = WaitFirstPattern(_dir, "links.replaced.*.tmp", 15000, _doneEvt);
                if (stagingOldPath == null) { _result.Stage = "timeout-stagingOld"; return; }
                string stagingOldName = Path.GetFileName(stagingOldPath);
                string suffix = stagingOldName.Substring("links.replaced.".Length, 32);
                string evictedPath = Path.Combine(_dir, "links.oldprimary." + suffix + ".tmp");
                _result.EvictedPath = evictedPath;

                // 2) 在 L456/L458 读取并哈希 32MB P_old 的约百毫秒窗口内（远早于 L572 晋升备份）：
                //    原子改写 links.backup.json 为非快照 B_old 的 extBak，使 L572 晋升后 stagingBak 哈希不符进入备份冲突回滚；
                //    随后立即独占锁定 links.json（FileShare.None），使所有回滚 TryReplaceFilePathIfWrittenSha 重试约 1.7s 后失败。
                AtomicWrite(bakPath, _extBakBytes);
                _mainLock = new FileStream(mainPath, FileMode.Open, FileAccess.Read, FileShare.None);
                _result.Stage = "extBak-written+main-locked";

                // 3) evictedOldPrimary 由还原备份的 File.Replace(stagingBak->BackupPath, evictedOldPrimary) 原子创建（内容为 P_old）。
                if (!WaitFileExists(evictedPath, 15000, _doneEvt)) { _result.Stage += "|timeout-evictedOldPrimary"; return; }

                if (isV2Mode)
                {
                    // 场景 1：一旦 evictedOldPrimary 出现立刻持有单一句柄（ReadWrite 访问 + FileShare.Read 共享）：
                    // 用该句柄原地改写为外部新 v2（无关闭重开间隙），此后 TryReadFileBytes 能读到 v2，而 File.Move（需 Delete 共享）
                    // 在 TryRestoreStagingBakToBackupPath 与主流程两轮 TryMoveToRecoveryJson 中均失败。
                    _evHold = OpenWithRetry(evictedPath, FileAccess.ReadWrite, FileShare.Read, 5000);
                    _evHold.SetLength(0);
                    _evHold.Write(_expectedEvictedBytes, 0, _expectedEvictedBytes.Length);
                    _evHold.Flush(true);

                    bool readOkUnderHold = false;
                    try
                    {
                        byte[] b;
                        using (var rs = new FileStream(evictedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (var ms = new MemoryStream())
                        {
                            rs.CopyTo(ms);
                            b = ms.ToArray();
                        }
                        readOkUnderHold = BytesEqual(b, _expectedEvictedBytes);
                    }
                    catch { readOkUnderHold = false; }
                    bool moveBlockedUnderHold = false;
                    string mvProbe = Path.Combine(_dir, "links.recovery-probe-" + Guid.NewGuid().ToString("N") + ".json");
                    try { File.Move(evictedPath, mvProbe); }
                    catch (IOException) { moveBlockedUnderHold = true; }
                    catch (UnauthorizedAccessException) { moveBlockedUnderHold = true; }
                    if (File.Exists(mvProbe)) { try { File.Move(mvProbe, evictedPath); } catch { } }
                    _result.EvictedExistedAtUnlock = readOkUnderHold && moveBlockedUnderHold && File.Exists(evictedPath);
                    _result.Stage = "v2-in-evicted-move-blocked";
                }
                else
                {
                    // 场景 2：evictedOldPrimary（内含自然换出的 P_old）在核验阶段以 FileShare.None 持有：
                    // 核验读取（TryReadFileBytes）与 File.Move 均不可行，使 L644 核验失败、L652 移存失败、进入 primarySourcePath==null 分支。
                    _evHold = OpenWithRetry(evictedPath, FileAccess.Read, FileShare.None, 5000);
                    bool readBlocked = false;
                    try
                    {
                        using (new FileStream(evictedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { }
                    }
                    catch (IOException) { readBlocked = true; }
                    catch (UnauthorizedAccessException) { readBlocked = true; }
                    bool moveBlocked = false;
                    string probeMoveDst = Path.Combine(_dir, "links.recovery-probe-" + Guid.NewGuid().ToString("N") + ".json");
                    try { File.Move(evictedPath, probeMoveDst); }
                    catch (IOException) { moveBlocked = true; }
                    catch (UnauthorizedAccessException) { moveBlocked = true; }
                    if (File.Exists(probeMoveDst)) { try { File.Move(probeMoveDst, evictedPath); } catch { } }
                    _result.EvictedExistedAtUnlock = readBlocked && moveBlocked && File.Exists(evictedPath);
                    _result.Stage = "evicted-unreadable-unmovable-in-verify";
                }

                // 4) links.restore.*.tmp 只在 TryRollbackPrimaryBytesToFilePath 中创建，证明 L660 与 primarySourcePath==null 分支判断均已执行。
                //    此时 LinkStore 仍处约 1.7s 的 FilePath 独占重试睡眠中，远早于 SaveCore finally；立即释放 EvictedOldPrimary 锁。
                //    场景 2 同时施加目录 CreateFiles Deny，使解锁后 L702 另存恢复文件 TryWriteRecoveryJsonNewFile 必定失败。
                string restoreTmp = WaitFirstPattern(_dir, "links.restore.*.tmp", 20000, _doneEvt);
                if (restoreTmp == null) { _result.Stage += "|timeout-restoreTmp"; return; }

                try { if (_evHold != null) { _evHold.Dispose(); _evHold = null; } } catch { }
                if (!isV2Mode)
                {
                    _origAcl = new DirectoryInfo(_dir).GetAccessControl();
                    ApplyCreateFilesDeny();
                }

                byte[] afterUnlockBytes = null;
                try
                {
                    using (var rs2 = new FileStream(evictedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var ms2 = new MemoryStream())
                    {
                        rs2.CopyTo(ms2);
                        afterUnlockBytes = ms2.ToArray();
                    }
                }
                catch { afterUnlockBytes = null; }

                bool stillThere = File.Exists(evictedPath);
                _result.EvictedExistedAfterUnlock = stillThere && BytesEqual(afterUnlockBytes, _expectedEvictedBytes);
                _result.Hit = _result.EvictedExistedAtUnlock && _result.EvictedExistedAfterUnlock;
                _result.Stage += "|unlocked-before-finally:intact=" + _result.EvictedExistedAfterUnlock;
            }
            catch (Exception ex)
            {
                _result.Stage += "|probe-error:" + ex.GetType().Name + ":" + ex.Message;
            }
        }
    }
}
'@
    $fxDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    if (-not [IO.Directory]::Exists($fxDir)) { $fxDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
    Add-Type -TypeDefinition $racerCs -Language CSharp -ReferencedAssemblies @(
        (Join-Path $fxDir 'mscorlib.dll'),
        (Join-Path $fxDir 'System.dll'),
        (Join-Path $fxDir 'System.Core.dll'),
        $dllPath
    )

    function Invoke-WindowRaceCheck([string]$Mode, [string]$Dir, [string]$MainText, [string]$BakTextOrNull, [string]$V2Text, [string]$Needle) {
        $baseItem = New-TestLink '种子主条目' 'https://seed.example' '测试源组'
        $baseItem.Id = 'seed-main-1'
        $toSave = New-Object 'System.Collections.Generic.List[Workbench.Links.LinkItem]'
        $s1 = $baseItem.Clone(); $s1.Name = '本进程尝试保存的新名称'; $toSave.Add($s1)
        $s2 = New-TestLink '新增条目X' 'https://x-add.example' ''; $s2.Id = 'add-x-1'; $toSave.Add($s2)
        $racer = New-Object LinksTestHarness.CommitWindowRacer($Mode, $Dir, $MainText, $BakTextOrNull, $V2Text, $Needle, $toSave)
        $out = $racer.Run(8000)
        $tmpFinal = @(Get-StoreOwnTempFiles $Dir).Count
        return [pscustomobject]@{
            Ok = ($out.Hit -and $tmpFinal -eq 0)
            Detail = "Hit=$($out.Hit) Attempts=$($out.Attempts) tmpFinal=$tmpFinal :: $($out.Detail)"
        }
    }

    # (a) 主文件替换窗口被外部改为 v2：stagingOld 哈希核验不符 -> 外部 v2 完整回滚归位主文件、原备份字节不动、抛 InvalidOperationException
    $winA = Join-Path $run 'commit-window-primary-tamper'
    $resWinA = Invoke-WindowRaceCheck 'PrimaryTamper' $winA $v1PrimaryFixture $validBakFixture2 '{"version":2,"items":[],"fromExtWindow":"primary-v2"}' 'stagingOld 哈希与快照不符'
    Assert-True $resWinA.Ok '提交窗口主文件被外部改为 v2：替换后 stagingOld SHA-256 复核拦截，外部 v2 原字节回滚归位主文件、备份字节不变、RecoveryRequired=true 且无残留 .tmp' $resWinA.Detail
    # 回滚归位后的外部 v2 主文件经重新 Load 确认为未来版本硬只读（绝不回退 v1 备份）
    $winAVerify = New-Object Workbench.Links.LinkStore($winA)
    $winAVItems = $winAVerify.Load()
    Assert-True ($winAVItems.Count -eq 0 -and $winAVerify.RecoveryRequired -and -not $winAVerify.RecoveredFromBackup -and $winAVerify.LastLoadError.Contains('不支持的数据版本')) '主文件窗口回滚后磁盘确为外部 v2 原文件（重新 Load 进入 v2 只读保护而非 v1 回退）' $winAVerify.LastLoadError

    # (b) 备份晋升窗口被外部改为 v2：stagingBak 哈希核验不符 -> 外部 v2 备份原样还原 BackupPath、原旧主文件还原回 FilePath、抛 InvalidOperationException
    $winB = Join-Path $run 'commit-window-backup-tamper'
    $resWinB = Invoke-WindowRaceCheck 'BackupTamper' $winB $v1PrimaryFixture $validBakFixture2 '{"version":2,"items":[],"fromExtWindow":"backup-v2"}' 'stagingBak 哈希与快照不符'
    Assert-True $resWinB.Ok '提交窗口备份被外部改为 v2：替换后 stagingBak SHA-256 复核拦截，绝不覆盖外部 v2 备份、原主文件字节完整回滚、RecoveryRequired=true 且无残留 .tmp' $resWinB.Detail

    # (c) 快照记录备份不存在时外部在窗口内新建 v2 备份：File.Move(stagingOld, BackupPath) 抛 IOException -> stagingOld 回滚 FilePath、绝不覆盖外部新建备份
    $winC = Join-Path $run 'commit-window-backup-create-collision'
    $resWinC = Invoke-WindowRaceCheck 'BakCreatedCollision' $winC $v1PrimaryFixture $null '{"version":2,"items":[],"fromExtWindow":"created-bak-v2"}' '外部新建 links.backup.json'
    Assert-True $resWinC.Ok '提交窗口外部新建 v2 备份（快照 BackupExisted=false）：File.Move 拒绝覆盖抛 IOException，stagingOld 回滚归位主文件、外部备份字节原样保留且无残留 .tmp' $resWinC.Detail

    # (d) 确认正常保存路径晋升备份内容精确：新主文件为本次提交、备份精确等于旧主文件 P_old 原始字节、无 .tmp 残留
    $normDir = Join-Path $run 'normal-promote-backup-exact'
    Write-Utf8NoBom (Join-Path $normDir 'links.json') $v1PrimaryFixture
    Write-Utf8NoBom (Join-Path $normDir 'links.backup.json') $validBakFixture2
    $v1PrimaryB64Exact = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($v1PrimaryFixture))
    $nsPromote = New-Object Workbench.Links.LinkStore($normDir)
    $npList = $nsPromote.Load()
    $npList[0].Name = '晋升备份后的新主内容'
    $nsPromote.Save($npList)
    $npReload = (New-Object Workbench.Links.LinkStore($normDir)).Load()
    $npBakB64 = Get-FileBase64OrNull (Join-Path $normDir 'links.backup.json')
    $npTmpLeft = @(Get-StoreOwnTempFiles $normDir)
    Assert-True ($npList.Count -eq 2 -and $npReload.Count -eq 2 -and $npReload[0].Name -eq '晋升备份后的新主内容' -and
        $npBakB64 -ceq $v1PrimaryB64Exact -and -not $nsPromote.RecoveryRequired -and $npTmpLeft.Count -eq 0) '普通保存 stagingOld 晋升备份精确等于旧主文件字节、新主文件落盘正确且无 .tmp 残留'

    # 32. 孤立 UTF-16 代理项写入口拒写（Upsert / RenameGroup / Save）：主备字节不变且原文件仍可正常 Load；合法 emoji 代理对正常往返
    $surDir = Join-Path $run 'surrogate-write-guard'
    $surStore = New-Object Workbench.Links.LinkStore($surDir)
    [void]$surStore.Upsert((New-TestLink '代理项基线甲' 'https://sur-a.example' '测试源组'))
    [void]$surStore.Upsert((New-TestLink '代理项基线乙' 'https://sur-b.example' '测试源组'))
    $surBaseList = $surStore.Load()
    $surMainB64 = Get-FileBase64OrNull $surStore.FilePath
    $surBakB64 = Get-FileBase64OrNull $surStore.BackupPath
    $hiSur = [string][char]0xD800
    $loSur = [string][char]0xDC00
    $surProblems = New-Object System.Collections.Generic.List[string]

    foreach ($surBad in @($hiSur, $loSur)) {
        foreach ($field in @('Name', 'Group', 'Note')) {
            $uBad = New-TestLink '代理探测名称' 'https://sur-probe.example' '测试源组'
            $uBad.PSObject.Properties[$field].Value = '坏值' + $surBad
            try { [void]$surStore.Upsert($uBad); $surProblems.Add("Upsert.$field 含孤立代理项未抛异常") }
            catch { if ($_.Exception.GetBaseException() -isnot [ArgumentException]) { $surProblems.Add("Upsert.$field 异常类型非 ArgumentException：$($_.Exception.GetBaseException().GetType().Name)") } }
            if ((Get-FileBase64OrNull $surStore.FilePath) -cne $surMainB64 -or (Get-FileBase64OrNull $surStore.BackupPath) -cne $surBakB64) {
                $surProblems.Add("Upsert.$field 拒写后主备字节发生变化")
            }

            $saveBadList = New-Object 'System.Collections.Generic.List[Workbench.Links.LinkItem]'
            foreach ($bi in $surBaseList) { $saveBadList.Add($bi.Clone()) }
            $saveBadList[0].PSObject.Properties[$field].Value = '坏值' + $surBad
            try { [void]$surStore.Save($saveBadList); $surProblems.Add("Save.$field 含孤立代理项未抛异常") }
            catch { if ($_.Exception.GetBaseException() -isnot [ArgumentException]) { $surProblems.Add("Save.$field 异常类型非 ArgumentException：$($_.Exception.GetBaseException().GetType().Name)") } }
            if ((Get-FileBase64OrNull $surStore.FilePath) -cne $surMainB64 -or (Get-FileBase64OrNull $surStore.BackupPath) -cne $surBakB64) {
                $surProblems.Add("Save.$field 拒写后主备字节发生变化")
            }
        }

        $renamePairs = @(
            @('测试源组', ('目标组' + $surBad)),
            @(('测试源组' + $surBad), '目标组')
        )
        foreach ($rp in $renamePairs) {
            try { [void]$surStore.RenameGroup($rp[0], $rp[1]); $surProblems.Add('RenameGroup 含孤立代理项未抛异常') }
            catch { if ($_.Exception.GetBaseException() -isnot [ArgumentException]) { $surProblems.Add("RenameGroup 异常类型非 ArgumentException：$($_.Exception.GetBaseException().GetType().Name)") } }
            if ((Get-FileBase64OrNull $surStore.FilePath) -cne $surMainB64 -or (Get-FileBase64OrNull $surStore.BackupPath) -cne $surBakB64) {
                $surProblems.Add('RenameGroup 拒写后主备字节发生变化')
            }
        }
    }
    Assert-True ($surProblems.Count -eq 0 -and -not $surStore.RecoveryRequired) 'Upsert/RenameGroup/Save 传入含孤立高/低代理项（0xD800/0xDC00）的 Name/Group/Note 均抛 ArgumentException 且主备字节不变' ($surProblems -join ' | ')

    $surFresh = New-Object Workbench.Links.LinkStore($surDir)
    $surReloaded = $surFresh.Load()
    Assert-True ($surReloaded.Count -eq 2 -and -not $surFresh.RecoveryRequired -and
        @($surReloaded | Where-Object { $_.Name -eq '代理项基线甲' }).Count -eq 1 -and
        @($surReloaded | Where-Object { $_.Name -eq '代理项基线乙' }).Count -eq 1) '孤立代理项拒写后原主文件保持可正常 Load 且内容不变' $surFresh.LastLoadError

    $emojiText = [char]::ConvertFromUtf32(0x1F600)
    $uEmoji = New-TestLink ('合法表情' + $emojiText) 'https://emoji.example' ('表情组' + $emojiText)
    $uEmoji.Note = '备注' + $emojiText
    [void]$surStore.Upsert($uEmoji)
    $surEmojiReload = (New-Object Workbench.Links.LinkStore($surDir)).Load()
    $emHit = @($surEmojiReload | Where-Object { $_.Name -eq ('合法表情' + $emojiText) -and $_.Group -eq ('表情组' + $emojiText) -and $_.Note -eq ('备注' + $emojiText) })
    Assert-True ($surEmojiReload.Count -eq 3 -and $emHit.Count -eq 1) '合法 UTF-16 代理对（emoji U+1F600）经 Upsert 写入与 Load 重载完整往返'

    # 33. Save(lazyEnumerable) 枚举前捕获 callerSnapshot：枚举阻塞期间同实例另一线程 Upsert 成功后，Save 冲突拒写且不丢新项
    $lazySaveDir = Join-Path $run 'save-lazy-concurrent-upsert'
    $lazyStore = New-Object Workbench.Links.LinkStore($lazySaveDir)
    [void]$lazyStore.Upsert((New-TestLink '原种子A' 'https://lazy-a.example' '并发组'))
    [void]$lazyStore.Upsert((New-TestLink '原种子B' 'https://lazy-b.example' '并发组'))
    $lazySeedList = $lazyStore.Load()
    $enteredEvt = New-Object System.Threading.ManualResetEventSlim($false)
    $releaseEvt = New-Object System.Threading.ManualResetEventSlim($false)
    $script:LazySaveEnteredEvt = $enteredEvt
    $script:LazySaveReleaseEvt = $releaseEvt
    $lazyPred = [Func[Workbench.Links.LinkItem, bool]] {
        param($x)
        if (-not $script:LazySaveEnteredEvt.IsSet) {
            [void]$script:LazySaveEnteredEvt.Set()
            [void]$script:LazySaveReleaseEvt.Wait(10000)
        }
        return $true
    }
    $lazyInvokeArgs = New-Object 'object[]' 2
    $lazyInvokeArgs[0] = $lazySeedList
    $lazyInvokeArgs[1] = $lazyPred
    $lazySaveItems = $whereDef.MakeGenericMethod([Workbench.Links.LinkItem]).Invoke($null, $lazyInvokeArgs)
    Assert-True ($null -ne $lazySaveItems -and -not $enteredEvt.IsSet) '公开 Save 延迟枚举器构建时尚未开始枚举（确认为真延迟求值）'

    $lazyUpsertScript = @'
param($dllPath, $store, $entered, $release)
Add-Type -Path $dllPath
if (-not $entered.Wait(8000)) { $release.Set(); return 'TIMEOUT_WAIT_ENTERED' }
$it = New-Object Workbench.Links.LinkItem
$it.Name = '枚举期间并发新增项'
$it.Url = 'https://lazy-upsert.example'
$it.Group = '并发组'
try {
    [void]$store.Upsert($it)
} catch {
    $release.Set()
    return ('UPSERT_EX:' + $_.Exception.GetBaseException().Message)
}
$release.Set()
return 'UPSERT_OK'
'@
    $lazyRs = [runspacefactory]::CreateRunspace()
    $lazyRs.Open()
    $lazyPs = [powershell]::Create()
    $lazyPs.Runspace = $lazyRs
    [void]$lazyPs.AddScript($lazyUpsertScript)
    [void]$lazyPs.AddArgument($dllPath)
    [void]$lazyPs.AddArgument($lazyStore)
    [void]$lazyPs.AddArgument($enteredEvt)
    [void]$lazyPs.AddArgument($releaseEvt)
    $lazyHandle = $lazyPs.BeginInvoke()
    $lazySaveThrew = $false
    $lazySaveIsConflict = $false
    $lazySaveErr = ''
    try {
        try { $lazyStore.Save($lazySaveItems) }
        catch {
            $lazySaveThrew = $true
            $lazySaveIsConflict = ($_.Exception.GetBaseException() -is [InvalidOperationException])
            $lazySaveErr = $_.Exception.GetBaseException().Message
        }
    } finally {
        [void]$releaseEvt.Set()
        $lazyUpOut = @($lazyPs.EndInvoke($lazyHandle))
        $lazyUpErrs = @($lazyPs.Streams.Error | ForEach-Object { $_.ToString() })
        $lazyPs.Dispose()
        $lazyRs.Close()
        $lazyRs.Dispose()
        $enteredEvt.Dispose()
        $releaseEvt.Dispose()
        $script:LazySaveEnteredEvt = $null
        $script:LazySaveReleaseEvt = $null
    }
    $lazyFinalStore = New-Object Workbench.Links.LinkStore($lazySaveDir)
    $lazyFinalList = $lazyFinalStore.Load()
    $lazyHasNew = @($lazyFinalList | Where-Object { $_.Name -eq '枚举期间并发新增项' }).Count -eq 1
    $lazyHasA = @($lazyFinalList | Where-Object { $_.Name -eq '原种子A' }).Count -eq 1
    $lazyHasB = @($lazyFinalList | Where-Object { $_.Name -eq '原种子B' }).Count -eq 1
    Assert-True ($lazySaveThrew -and $lazySaveIsConflict -and $lazyUpOut.Count -eq 1 -and ($lazyUpOut[0] -eq 'UPSERT_OK') -and $lazyUpErrs.Count -eq 0) 'Save 延迟枚举期间同实例另一线程 Upsert 成功落盘后，Save 因快照冲突抛 InvalidOperationException' ($lazySaveErr + ' | upsertOut=' + ($lazyUpOut -join ',') + ' ' + ($lazyUpErrs -join ';'))
    Assert-True ($lazyHasNew -and $lazyHasA -and $lazyHasB -and $lazyFinalList.Count -eq 3 -and -not $lazyFinalStore.RecoveryRequired) '并发冲突拒写未丢失 Upsert 已写入的新项，全新实例 Load 保留全部 3 条且 RecoveryRequired=false' $lazyFinalStore.LastLoadError

    # 34. 主文件替换后原备份被 FileShare.Read 句柄占用导致晋升失败：原主文件安全回滚或完整保留、RecoveryRequired 保持且备份字节不变
    $lockBakDir = Join-Path $run 'save-backup-share-read-lock'
    $lbMain = Join-Path $lockBakDir 'links.json'
    $lbBak = Join-Path $lockBakDir 'links.backup.json'
    Write-Utf8NoBom $lbMain $v1PrimaryFixture
    Write-Utf8NoBom $lbBak $validBakFixture2
    $lbPOldB64 = Get-FileBase64OrNull $lbMain
    $lbBakB64 = Get-FileBase64OrNull $lbBak
    $lbStore = New-Object Workbench.Links.LinkStore($lockBakDir)
    $lbList = $lbStore.Load()
    $lbList[0].Name = '备份锁占用下的新主名称'
    $lbFs = New-Object System.IO.FileStream($lbBak, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $lbThrew = $false
    $lbIsInvalidOp = $false
    $lbErrMsg = ''
    try {
        try { $lbStore.Save($lbList) }
        catch {
            $lbThrew = $true
            $lbIsInvalidOp = ($_.Exception.GetBaseException() -is [InvalidOperationException])
            $lbErrMsg = $_.Exception.GetBaseException().Message
        }
        $lbRecReq = $lbStore.RecoveryRequired
        $lbLastLoadErr = $lbStore.LastLoadError
    } finally {
        $lbFs.Dispose()
    }
    $lbBakAfterB64 = Get-FileBase64OrNull $lbBak
    $lbMainAfterB64 = Get-FileBase64OrNull $lbMain
    $lbRecoveryFiles = @(Get-ChildItem -LiteralPath $lockBakDir -Filter 'links.recovery-*.json' -Force -ErrorAction SilentlyContinue)
    $lbPOldPreserved = ($lbMainAfterB64 -ceq $lbPOldB64)
    foreach ($rf in $lbRecoveryFiles) {
        if ((Get-FileBase64OrNull $rf.FullName) -ceq $lbPOldB64) { $lbPOldPreserved = $true }
    }
    $lbTmpLeft = @(Get-StoreOwnTempFiles $lockBakDir).Count
    $lbFresh = New-Object Workbench.Links.LinkStore($lockBakDir)
    $lbFreshItems = $lbFresh.Load()
    Assert-True ($lbThrew -and $lbIsInvalidOp -and $lbRecReq -and -not [string]::IsNullOrEmpty($lbLastLoadErr) -and
        $lbBakAfterB64 -ceq $lbBakB64 -and $lbTmpLeft -eq 0) '备份被 FileShare.Read 占用阻止晋升时：Save 抛 InvalidOperationException、RecoveryRequired=true 与 LastLoadError 非空（无静默清保护）、备份字节不变且无 .tmp 残留' $lbErrMsg
    Assert-True ($lbPOldPreserved -and $lbFreshItems.Count -eq 2 -and -not $lbFresh.RecoveryRequired -and
        @($lbFreshItems | Where-Object { $_.Id -eq 'probe-id' }).Count -eq 1) '备份晋升失败后原主文件 P_old 字节完整保留（已回滚或移存恢复文件）且重新 Load 不丢原数据' $lbLastLoadErr

    # 35. 备份冲突回滚窗口内外部又把 FilePath 改写为 v2：回滚绝不覆盖外部 v2 主文件，RecoveryRequired=true 且 P_old 原件有恢复文件保底
    $winC4Dir = Join-Path $run 'save-rollback-window-external-v2'
    $c4Main = Join-Path $winC4Dir 'links.json'
    $c4Bak = Join-Path $winC4Dir 'links.backup.json'
    Write-Utf8NoBom $c4Main $v1PrimaryFixture
    Write-Utf8NoBom $c4Bak $validBakFixture2
    $c4POldB64 = Get-FileBase64OrNull $c4Main
    $c4BakB64 = Get-FileBase64OrNull $c4Bak
    $c4Store = New-Object Workbench.Links.LinkStore($winC4Dir)
    $c4List = $c4Store.Load()
    $c4Marker = '外部v2覆盖窗口新标记XYZ'
    $c4List[0].Name = $c4Marker
    $c4V2Text = '{"version":2,"items":[],"fromExtWindow":"rollback-window-v2"}'
    $c4V2B64 = [Convert]::ToBase64String((New-Object Text.UTF8Encoding($false)).GetBytes($c4V2Text))
    $c4DoneEvt = New-Object System.Threading.ManualResetEventSlim($false)
    $c4Fs = New-Object System.IO.FileStream($c4Bak, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $c4ExtScript = @'
param($mainPath, $marker, $v2Text, $doneEvt)
$utf8 = New-Object Text.UTF8Encoding($false)
$sw = [Diagnostics.Stopwatch]::StartNew()
while ($sw.ElapsedMilliseconds -lt 8000) {
    $txt = $null
    try { $txt = [IO.File]::ReadAllText($mainPath, [Text.Encoding]::UTF8) } catch { }
    if ($null -ne $txt -and $txt.Contains($marker)) {
        $tmpPath = $mainPath + '.extv2.' + [Guid]::NewGuid().ToString('N') + '.tmp'
        $wroteOk = $false
        try {
            [IO.File]::WriteAllText($tmpPath, $v2Text, $utf8)
            if ([IO.File]::Exists($mainPath)) { [IO.File]::Replace($tmpPath, $mainPath, [System.Management.Automation.Language.NullString]::Value, $true) }
            else { [IO.File]::Move($tmpPath, $mainPath) }
            $wroteOk = $true
        } catch { } finally {
            try { if ([IO.File]::Exists($tmpPath)) { [IO.File]::Delete($tmpPath) } } catch { }
        }
        if ($wroteOk) {
            [void]$doneEvt.Set()
            return 'V2_WRITTEN'
        }
    }
    Start-Sleep -Milliseconds 2
}
[void]$doneEvt.Set()
return 'TIMEOUT_NO_MARKER'
'@
    $c4Rs = [runspacefactory]::CreateRunspace()
    $c4Rs.Open()
    $c4Ps = [powershell]::Create()
    $c4Ps.Runspace = $c4Rs
    [void]$c4Ps.AddScript($c4ExtScript)
    [void]$c4Ps.AddArgument($c4Main)
    [void]$c4Ps.AddArgument($c4Marker)
    [void]$c4Ps.AddArgument($c4V2Text)
    [void]$c4Ps.AddArgument($c4DoneEvt)
    $c4Handle = $c4Ps.BeginInvoke()
    $c4Threw = $false
    $c4IsInvalidOp = $false
    $c4ErrMsg = ''
    try {
        try { $c4Store.Save($c4List) }
        catch {
            $c4Threw = $true
            $c4IsInvalidOp = ($_.Exception.GetBaseException() -is [InvalidOperationException])
            $c4ErrMsg = $_.Exception.GetBaseException().Message
        }
        $c4RecReq = $c4Store.RecoveryRequired
        $c4LastLoadErr = $c4Store.LastLoadError
        [void]$c4DoneEvt.Wait(8000)
    } finally {
        [void]$c4DoneEvt.Set()
        $c4ExtOut = @($c4Ps.EndInvoke($c4Handle))
        $c4ExtErrs = @($c4Ps.Streams.Error | ForEach-Object { $_.ToString() })
        $c4Ps.Dispose()
        $c4Rs.Close()
        $c4Rs.Dispose()
        $c4Fs.Dispose()
        $c4DoneEvt.Dispose()
    }
    $c4MainAfterB64 = Get-FileBase64OrNull $c4Main
    $c4BakAfterB64 = Get-FileBase64OrNull $c4Bak
    $c4TmpLeft = @(Get-StoreOwnTempFiles $winC4Dir).Count
    $c4POldB64OnDisk = $false
    foreach ($f in @(Get-ChildItem -LiteralPath $winC4Dir -Filter '*.json' -Force -ErrorAction SilentlyContinue)) {
        if ($f.FullName -eq $c4Main) { continue }
        if ((Get-FileBase64OrNull $f.FullName) -ceq $c4POldB64) { $c4POldB64OnDisk = $true }
    }
    $c4Fresh = New-Object Workbench.Links.LinkStore($winC4Dir)
    [void]$c4Fresh.Load()
    Assert-True ($c4Threw -and $c4IsInvalidOp -and $c4RecReq -and -not [string]::IsNullOrEmpty($c4LastLoadErr) -and
        ($c4ExtOut -contains 'V2_WRITTEN') -and $c4ExtErrs.Count -eq 0 -and $c4MainAfterB64 -ceq $c4V2B64 -and
        $c4BakAfterB64 -ceq $c4BakB64 -and $c4TmpLeft -eq 0 -and $c4Fresh.RecoveryRequired -and -not $c4Fresh.RecoveredFromBackup) '备份冲突回滚前外部改写 FilePath 为 v2：回滚拒绝覆盖外部 v2、RecoveryRequired=true 且备份/外部主文件字节保持、无 .tmp 残留' ($c4ErrMsg + ' | extOut=' + ($c4ExtOut -join ',') + ' ' + ($c4ExtErrs -join ';'))
    Assert-True $c4POldB64OnDisk '备份冲突回滚未完成时原主文件 P_old 原始字节仍完整保留在恢复文件中（绝不丢失原主文件）'

    # 36. 目录内既存 ~RF*.TMP 文件绝不触碰：正常多轮读写及回滚路径全程保持原字节，且不产生本库临时文件残留
    $rfDir = Join-Path $run 'rf-tmp-preservation'
    Write-Utf8NoBom (Join-Path $rfDir 'links.json') $v1PrimaryFixture
    Write-Utf8NoBom (Join-Path $rfDir 'links.backup.json') $validBakFixture2
    $rfFileA = Join-Path $rfDir 'links.json~RFnotes.TMP'
    $rfFileB = Join-Path $rfDir 'links.backup.json~RFkeep.TMP'
    [IO.File]::WriteAllBytes($rfFileA, [byte[]](0, 1, 2, 254, 255, 123, 125, 0, 65, 66, 67, 222))
    [IO.File]::WriteAllBytes($rfFileB, [byte[]](255, 0, 254, 10, 13, 34, 118, 101, 114, 0, 137, 88))
    $rfB64A = Get-FileBase64OrNull $rfFileA
    $rfB64B = Get-FileBase64OrNull $rfFileB
    $rfLoopKeepOk = $true
    for ($rfRound = 1; $rfRound -le 12; $rfRound++) {
        $rfStore = New-Object Workbench.Links.LinkStore($rfDir)
        $rfItems = $rfStore.Load()
        $rfNew = New-TestLink ("RF 往返新增 {0}" -f $rfRound) ("https://rf-{0}.example" -f $rfRound) 'RF组'
        $rfNew.Id = "rf-item-$rfRound"
        [void]$rfStore.Upsert($rfNew)
        $rfItems = $rfStore.Load()
        $rfItems[0].Note = "RF 轮次 $rfRound"
        $rfStore.Save($rfItems)
        if ((Get-FileBase64OrNull $rfFileA) -cne $rfB64A -or (Get-FileBase64OrNull $rfFileB) -cne $rfB64B) { $rfLoopKeepOk = $false }
    }

    # 在含 ~RF 文件的同一目录触发备份占用导致的回滚路径（与 #34 相同的 FileShare.Read 占用模型）
    Write-Utf8NoBom (Join-Path $rfDir 'links.json') $v1PrimaryFixture
    Write-Utf8NoBom (Join-Path $rfDir 'links.backup.json') $validBakFixture2
    $rfRbStore = New-Object Workbench.Links.LinkStore($rfDir)
    $rfRbList = $rfRbStore.Load()
    $rfRbList[0].Name = 'RF 回滚路径新名称'
    $rfRbThrew = $false
    $rfRbFs = New-Object System.IO.FileStream((Join-Path $rfDir 'links.backup.json'), [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    try {
        try { $rfRbStore.Save($rfRbList) } catch { $rfRbThrew = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
    } finally {
        $rfRbFs.Dispose()
    }
    Assert-True ($rfLoopKeepOk -and (Get-FileBase64OrNull $rfFileA) -ceq $rfB64A -and (Get-FileBase64OrNull $rfFileB) -ceq $rfB64B -and
        [IO.File]::Exists($rfFileA) -and [IO.File]::Exists($rfFileB)) '目录中既存 links.json~RFnotes.TMP / links.backup.json~RFkeep.TMP 在 12 轮读写与冲突回滚后均字节不变、未被清理或改写'
    Assert-True ($rfRbThrew -and $rfRbStore.RecoveryRequired -and @(Get-StoreOwnTempFiles $rfDir).Count -eq 0 -and
        (Get-FileBase64OrNull $rfFileA) -ceq $rfB64A -and (Get-FileBase64OrNull $rfFileB) -ceq $rfB64B) '回滚路径后 ~RF*.TMP 保持原字节且本库自有 .tmp 模式零残留（不按 *.tmp 通配误删）'

    # 37. 收尾复核 BackupPath 被外部独占锁定（FileShare.None）：主文件已写入但备份不可读时 fail-closed 保持 RecoveryRequired 并拒绝后续写
    # 两条互补路径：恢复态替换主文件后（PrimaryReplaced）、正常保存晋升旧主文件为备份后的 stagingBak 哈希核验窗口（BackupPromoted）。
    # BackupPromoted 用大体积合法备份 pad 扩展字段拉长 stagingBak 读取+SHA-256 核验窗口，使探针无需碰运气即可稳定命中收尾读取时刻。
    function Invoke-FinalizeLockScenario([string]$Tag, [string]$ProbeMode, [bool]$CorruptPrimary) {
        $isPromote = ($ProbeMode -eq 'BackupPromoted')
        $bigBakFixture = ''
        if ($isPromote) {
            $bigBakFixture = '{"version":1,"items":[{"id":"bak-ok","name":"有效备份","url":"https://bak-ok.example"}],"pad":"' + (New-Object System.String('A', (2 * 1024 * 1024))) + '}'
        }
        $res = [pscustomobject]@{
            Hit = $false; AttemptsUsed = 0; LastLockStatus = ''; LastSaveInfo = ''; LoadInitOk = $false
            RecRequired = $false; RecFromBak = $true; LastErr = ''; BakUnchanged = $false
            PostWritesBlocked = $false; PostMainUnchanged = $false; FreshOk = $false; TmpClean = $false
        }
        for ($att = 1; $att -le 25; $att++) {
            $dir = Join-Path $run ('finalize-lock-' + $Tag + '-' + $att)
            $mainP = Join-Path $dir 'links.json'
            $bakP = Join-Path $dir 'links.backup.json'
            $expectedPostBakB64 = ''
            $expectedFreshCount = 0
            $expectedIds = @()
            if ($isPromote) {
                Write-Utf8NoBom $mainP $v1PrimaryFixture
                Write-Utf8NoBom $bakP $bigBakFixture
                $expectedPostBakB64 = Get-FileBase64OrNull $mainP
                $expectedFreshCount = 3
                $expectedIds = @('probe-id', 'probe-2', 'fin-lock-add-1')
            } else {
                if ($CorruptPrimary) {
                    Write-Utf8NoBom $mainP '{"version":1,"items":[broken-fin-lock'
                }
                Write-Utf8NoBom $bakP $validBakFixture2
                $expectedPostBakB64 = Get-FileBase64OrNull $bakP
                $expectedFreshCount = 2
                $expectedIds = @('bak-ok', 'fin-lock-add-1')
            }

            $store = New-Object Workbench.Links.LinkStore($dir)
            $list = $store.Load()
            if ($isPromote) {
                $res.LoadInitOk = (-not $store.RecoveredFromBackup -and -not $store.RecoveryRequired -and $list.Count -eq 2)
                $list[0].Name = '收尾锁定新名称'
            } else {
                $res.LoadInitOk = ($store.RecoveredFromBackup -and -not $store.RecoveryRequired -and $list.Count -eq 1 -and $list[0].Id -eq 'bak-ok')
                $list[0].Note = "收尾复核锁定测试 $Tag 第 $att 次"
            }
            if (-not $res.LoadInitOk) { continue }

            $extra = New-TestLink '收尾锁定新增项' 'https://finalize-lock-added.example' '收尾组'
            $extra.Id = 'fin-lock-add-1'
            $list.Add($extra)

            $probe = New-Object LinksTestHarness.BackupFinalizeLockProbe($dir, $ProbeMode)
            $saveThrew = $false
            $saveInfo = ''
            $recReq = $false
            $recBak = $false
            $lerr = ''
            $lockStatus = ''
            try {
                $probe.Start()
                try { $store.Save($list) }
                catch {
                    $saveThrew = $true
                    $saveInfo = $_.Exception.GetBaseException().GetType().Name + ': ' + $_.Exception.GetBaseException().Message
                }
                $recReq = $store.RecoveryRequired
                $recBak = $store.RecoveredFromBackup
                $lerr = $store.LastLoadError
            } finally {
                $lockStatus = $probe.StopAndJoin()
            }

            $res.AttemptsUsed = $att
            $res.LastLockStatus = $lockStatus
            $res.LastSaveInfo = $saveInfo
            $res.RecRequired = $recReq
            $res.RecFromBak = $recBak
            $res.LastErr = $lerr

            $hitFinalize = (-not $saveThrew) -and $recReq -and ($lerr.Contains('收尾复核无法读取')) -and ($lockStatus -like 'LOCKED*')
            if (-not $hitFinalize) { continue }

            $res.Hit = $true
            $res.BakUnchanged = ((Get-FileBase64OrNull $bakP) -ceq $expectedPostBakB64)
            $mainAfterSaveB64 = Get-FileBase64OrNull $mainP

            $upsertThrew = $false
            $upBlock = New-TestLink '保护态下拒绝写入' 'https://blocked-upsert.example' ''
            $upBlock.Id = 'blocked-upsert-id'
            try { [void]$store.Upsert($upBlock) } catch { $upsertThrew = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
            $saveAgainThrew = $false
            try { $store.Save($list) } catch { $saveAgainThrew = ($_.Exception.GetBaseException() -is [InvalidOperationException]) }
            $res.PostWritesBlocked = ($upsertThrew -and $saveAgainThrew)
            $res.PostMainUnchanged = ((Get-FileBase64OrNull $mainP) -ceq $mainAfterSaveB64 -and (Get-FileBase64OrNull $bakP) -ceq $expectedPostBakB64)

            $fresh = New-Object Workbench.Links.LinkStore($dir)
            $freshItems = $fresh.Load()
            $idsAllPresent = $true
            foreach ($expId in $expectedIds) {
                if (@($freshItems | Where-Object { $_.Id -eq $expId }).Count -ne 1) { $idsAllPresent = $false }
            }
            $res.FreshOk = ($freshItems.Count -eq $expectedFreshCount -and -not $fresh.RecoveryRequired -and -not $fresh.RecoveredFromBackup -and
                $idsAllPresent -and ((Get-FileBase64OrNull $bakP) -ceq $expectedPostBakB64))
            $res.TmpClean = (@(Get-StoreOwnTempFiles $dir).Count -eq 0)
            break
        }
        return $res
    }

    $finA = Invoke-FinalizeLockScenario 'corrupt-main-replace' 'PrimaryReplaced' $true
    Assert-True ($finA.Hit -and $finA.LoadInitOk -and $finA.RecRequired -and -not $finA.RecFromBak -and -not [string]::IsNullOrEmpty($finA.LastErr) -and
        $finA.BakUnchanged -and $finA.PostWritesBlocked -and $finA.PostMainUnchanged -and $finA.FreshOk -and $finA.TmpClean) '收尾复核备份被 FileShare.None 独占锁定（损坏主文件恢复后替换路径）：Save 不抛异常但保持 RecoveryRequired=true 与明确 LastLoadError、清空快照拒后续 Upsert/Save、备份原字节不变且解锁后新实例正常读主文件' ("Attempts=$($finA.AttemptsUsed) Lock=$($finA.LastLockStatus) SaveInfo=$($finA.LastSaveInfo) Err=$($finA.LastErr) FreshOk=$($finA.FreshOk)")

    $finB = Invoke-FinalizeLockScenario 'normal-backup-promote' 'BackupPromoted' $false
    Assert-True ($finB.Hit -and $finB.LoadInitOk -and $finB.RecRequired -and -not $finB.RecFromBak -and -not [string]::IsNullOrEmpty($finB.LastErr) -and
        $finB.BakUnchanged -and $finB.PostWritesBlocked -and $finB.PostMainUnchanged -and $finB.FreshOk -and $finB.TmpClean) '收尾复核备份被 FileShare.None 独占锁定（正常保存晋升旧主文件为备份后路径）：保持 RecoveryRequired=true 与明确 LastLoadError、清空快照不采纳过期哈希拒后续 Upsert/Save、已晋升备份 P_old 字节不变且解锁后新实例正常读取' ("Attempts=$($finB.AttemptsUsed) Lock=$($finB.LastLockStatus) SaveInfo=$($finB.LastSaveInfo) Err=$($finB.LastErr) FreshOk=$($finB.FreshOk)")

    # 38. evictedOldPrimary 接回原主文件并用于回滚：$winB 冲突回滚后 FilePath 精确为 P_old、外部 v2 备份保留、5 类自有临时文件零残留
    $winBAllTmp = @(Get-StoreOwnTempFiles $winB)
    $winB5Patterns = @('links.json.*.tmp', 'links.replaced.*.tmp', 'links.bakold.*.tmp', 'links.evicted.*.tmp', 'links.oldprimary.*.tmp')
    $winB5Count = 0
    foreach ($p5 in $winB5Patterns) {
        $winB5Count += @([IO.Directory]::GetFiles($winB, $p5, [IO.SearchOption]::TopDirectoryOnly)).Count
    }
    $winBV2Text = '{"version":2,"items":[],"fromExtWindow":"backup-v2"}'
    $winBV2B64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($winBV2Text))
    $winBFresh = New-Object Workbench.Links.LinkStore($winB)
    $winBFreshItems = $winBFresh.Load()
    $winBMainExact = ((Get-FileBase64OrNull (Join-Path $winB 'links.json')) -ceq $v1PrimaryB64Exact)
    $winBBakExactV2 = ((Get-FileBase64OrNull (Join-Path $winB 'links.backup.json')) -ceq $winBV2B64)
    Assert-True ($winBAllTmp.Count -eq 0 -and $winB5Count -eq 0) '备份篡改回滚后 links.json.*.tmp / links.replaced.*.tmp / links.bakold.*.tmp / links.evicted.*.tmp / links.oldprimary.*.tmp 五类临时文件均为 0' ("allTmp=" + ($winBAllTmp -join ',') + " fiveCount=$winB5Count")
    Assert-True ($winBMainExact -and $winBBakExactV2 -and $winBFreshItems.Count -eq 2 -and $winBFresh.RecoveryRequired -and -not $winBFresh.RecoveredFromBackup -and
        @($winBFreshItems | Where-Object { $_.Id -eq 'probe-id' -and $_.Name -eq '主条目一' }).Count -eq 1 -and
        @($winBFreshItems | Where-Object { $_.Id -eq 'probe-2' -and $_.Name -eq '主条目二' }).Count -eq 1) 'evictedOldPrimary 原子接出旧主文件并回滚归位：FilePath 精确恢复 P_old（probe-id/probe-2 两条原数据完整）、外部 v2 备份原字节保留且重新 Load 进入备份 v2 保护' $winBFresh.LastLoadError

    # 39. 跨进程锁统一使用命名 Mutex（Local\Workbench.Links.Store.<sha256>）：持有同名 Mutex 期间 Load 阻塞等待，且目录中不生成任何 .lock 文件
    $mxDir = Join-Path $run 'mutex-unified-lock-check'
    Write-Utf8NoBom (Join-Path $mxDir 'links.json') $v1PrimaryFixture
    Write-Utf8NoBom (Join-Path $mxDir 'links.backup.json') $validBakFixture2
    $mxStore = New-Object Workbench.Links.LinkStore($mxDir)
    [void]$mxStore.Load()

    $mxNormKey = [IO.Path]::GetFullPath($mxDir).TrimEnd('\', '/')
    $mxSha = [Security.Cryptography.SHA256]::Create()
    try {
        $mxHashBytes = $mxSha.ComputeHash([Text.Encoding]::UTF8.GetBytes($mxNormKey.ToUpperInvariant()))
    } finally {
        $mxSha.Dispose()
    }
    $mxHex = ($mxHashBytes | ForEach-Object { $_.ToString('x2') }) -join ''
    $mxName = 'Local\Workbench.Links.Store.' + $mxHex

    $mxHeldEvt = New-Object System.Threading.ManualResetEventSlim($false)
    $mxScript = @'
param($mutexName, $heldEvt)
$m = New-Object System.Threading.Mutex($false, $mutexName)
$owned = $false
try {
    try { $owned = $m.WaitOne(5000) } catch [System.Threading.AbandonedMutexException] { $owned = $true }
    if (-not $owned) { return 'MUTEX_ACQUIRE_TIMEOUT' }
    [void]$heldEvt.Set()
    Start-Sleep -Milliseconds 400
    return 'HELD_AND_RELEASED'
} finally {
    if ($owned) { try { $m.ReleaseMutex() } catch { } }
    $m.Dispose()
}
'@
    $mxRs = [runspacefactory]::CreateRunspace()
    $mxRs.Open()
    $mxPs = [powershell]::Create()
    $mxPs.Runspace = $mxRs
    [void]$mxPs.AddScript($mxScript)
    [void]$mxPs.AddArgument($mxName)
    [void]$mxPs.AddArgument($mxHeldEvt)
    $mxAsync = $mxPs.BeginInvoke()
    $mxHeldOk = $mxHeldEvt.Wait(5000)
    $mxLoaded = @()
    $mxElapsed = 0
    $mxEndOut = @()
    $mxErrs = @()
    try {
        $swMx = [Diagnostics.Stopwatch]::StartNew()
        $mxLoaded = @($mxStore.Load())
        $swMx.Stop()
        $mxElapsed = [int]$swMx.ElapsedMilliseconds
        $mxEndOut = @($mxPs.EndInvoke($mxAsync))
        $mxErrs = @($mxPs.Streams.Error | ForEach-Object { $_.ToString() })
    } finally {
        $mxPs.Dispose()
        $mxRs.Close()
        $mxRs.Dispose()
        $mxHeldEvt.Dispose()
    }
    $mxLockFiles = @(Get-ChildItem -LiteralPath $mxDir -Filter '*.lock' -Force -ErrorAction SilentlyContinue)
    Assert-True ($mxHeldOk -and $mxElapsed -ge 250 -and $mxElapsed -lt 10000 -and $mxLoaded.Count -eq 2 -and -not $mxStore.RecoveryRequired -and
        ($mxEndOut -contains 'HELD_AND_RELEASED') -and $mxErrs.Count -eq 0) '后台线程持有同名命名 Mutex 期间 LinkStore.Load 阻塞等待锁释放后才返回（无双锁绕行）' ("Held=$mxHeldOk ElapsedMs=$mxElapsed Count=$($mxLoaded.Count) Out=" + ($mxEndOut -join ',') + ' Err=' + ($mxErrs -join ';'))
    Assert-True ($mxLockFiles.Count -eq 0 -and -not (Test-Path -LiteralPath (Join-Path $mxDir 'links.lock'))) '统一命名 Mutex 锁模式下数据目录不创建 links.lock 或任何 *.lock 锁文件' (($mxLockFiles | ForEach-Object { $_.Name }) -join ', ')

    # 40. 备份回滚换出外部新 v2 且两轮移存恢复文件均失败：Save 的 finally 退出后 EvictedOldPrimary 原件仍完整留在盘上（字节与 v2 一致）且 RecoveryRequired=true
    $utf8NoBomEv = New-Object Text.UTF8Encoding($false)
    $padTextEv = New-Object System.String('A', (32 * 1024 * 1024))
    $evPOldText = '{"version":1,"items":[{"id":"ev-old-1","name":"旧主文件条目","url":"https://ev-old.example"}],"pad":"' + $padTextEv + '"}'
    $evPOldB64Exact = [Convert]::ToBase64String($utf8NoBomEv.GetBytes($evPOldText))
    $evBakSeedText = '{"version":1,"items":[{"id":"ev-bak-old","name":"原备份条目","url":"https://ev-bak.example"}]}'
    $evExtBakText = '{"version":2,"items":[],"externalBak":"evicted-test-v2-bak"}'
    $evV2Text = '{"version":2,"items":[],"externalEvictedV2":"ONLY-COPY-V2-DO-NOT-DELETE-7f3a9c"}'
    $evV2B64Exact = [Convert]::ToBase64String($utf8NoBomEv.GetBytes($evV2Text))
    $evExtBakBytes = $utf8NoBomEv.GetBytes($evExtBakText)
    $evV2Bytes = $utf8NoBomEv.GetBytes($evV2Text)

    $evV2Dir = Join-Path $run 'evicted-oldprimary-v2-both-moves-fail'
    Write-Utf8NoBom (Join-Path $evV2Dir 'links.json') $evPOldText
    Write-Utf8NoBom (Join-Path $evV2Dir 'links.backup.json') $evBakSeedText
    $evV2Store = New-Object Workbench.Links.LinkStore($evV2Dir)
    $evV2List = $evV2Store.Load()
    $evV2LoadOk = (-not $evV2Store.RecoveryRequired -and -not $evV2Store.RecoveredFromBackup -and $evV2List.Count -eq 1 -and $evV2List[0].Id -eq 'ev-old-1')
    $evV2List[0].Name = '本进程尝试提交的新主名称'
    $evV2Probe = New-Object LinksTestHarness.EvictedOldPrimaryFaultProbe($evV2Store.StateDir, 'V2BothMoveFail', $evExtBakBytes, $evV2Bytes)
    $evV2Threw = $false
    $evV2IsInvalidOp = $false
    $evV2Err = ''
    $evV2Res = $null
    try {
        $evV2Probe.Start()
        try { $evV2Store.Save($evV2List) }
        catch {
            $evV2Threw = $true
            $evV2IsInvalidOp = ($_.Exception.GetBaseException() -is [InvalidOperationException])
            $evV2Err = $_.Exception.GetBaseException().Message
        }
    } finally {
        $evV2Res = $evV2Probe.StopAndCleanup()
    }
    $evV2EvPath = if ($evV2Res -and $evV2Res.EvictedPath) { [string]$evV2Res.EvictedPath } else { '' }
    $evV2StillExists = ($evV2EvPath -ne '' -and [IO.File]::Exists($evV2EvPath))
    $evV2StillB64 = if ($evV2StillExists) { Get-FileBase64OrNull $evV2EvPath } else { $null }
    $evV2OtherTmp = @(Get-StoreOwnTempFiles $evV2Store.StateDir | Where-Object { $_ -ne $evV2EvPath })
    $evV2RecoveryJsons = @(Get-ChildItem -LiteralPath $evV2Dir -Filter 'links.recovery-*.json' -File -ErrorAction SilentlyContinue)
    $evV2CopyInRecovery = $false
    foreach ($rf in $evV2RecoveryJsons) { if ((Get-FileBase64OrNull $rf.FullName) -ceq $evV2B64Exact) { $evV2CopyInRecovery = $true } }
    Assert-True ($evV2LoadOk -and $evV2Threw -and $evV2IsInvalidOp -and $null -ne $evV2Res -and $evV2Res.Hit -and
        $evV2StillExists -and ($evV2StillB64 -ceq $evV2B64Exact) -and -not $evV2CopyInRecovery -and
        $evV2Store.RecoveryRequired -and -not [string]::IsNullOrEmpty($evV2Store.LastLoadError) -and
        $evV2Store.LastLoadError.Contains('换出的非预期中转文件已原地完整保留于') -and
        $evV2EvPath -ne '' -and $evV2Store.LastLoadError.Contains($evV2EvPath) -and $evV2OtherTmp.Count -eq 0) '备份回滚换出外部 v2 且两轮移存恢复文件均失败：finally 退出后 evictedOldPrimary 原件仍完整留在磁盘（字节与 v2 一致）且 RecoveryRequired=true' ("LoadOk=$evV2LoadOk Threw=$evV2Threw InvalidOp=$evV2IsInvalidOp Hit=$($evV2Res.Hit) Stage=$($evV2Res.Stage) StillExists=$evV2StillExists BytesMatch=$($evV2StillB64 -ceq $evV2B64Exact) CopyInRecovery=$evV2CopyInRecovery RecReq=$($evV2Store.RecoveryRequired) OtherTmp=$($evV2OtherTmp.Count) Err=$evV2Err StoreErr=$($evV2Store.LastLoadError) Probe=$($evV2Res.Detail)")
    if ($evV2StillExists) { Remove-Item -LiteralPath $evV2EvPath -Force -ErrorAction SilentlyContinue }

    # 41. 中转旧主文件 EvictedOldPrimary 核验时暂时不可读且不可移动、内存重建回滚与另存恢复文件均失败、清理阶段解锁后不被 finally 误删
    $evUqDir = Join-Path $run 'evicted-oldprimary-unreadable-cleanup-unlock'
    Write-Utf8NoBom (Join-Path $evUqDir 'links.json') $evPOldText
    Write-Utf8NoBom (Join-Path $evUqDir 'links.backup.json') $evBakSeedText
    $evUqStore = New-Object Workbench.Links.LinkStore($evUqDir)
    $evUqList = $evUqStore.Load()
    $evUqLoadOk = (-not $evUqStore.RecoveryRequired -and -not $evUqStore.RecoveredFromBackup -and $evUqList.Count -eq 1 -and $evUqList[0].Id -eq 'ev-old-1')
    $evUqList[0].Name = '本进程尝试提交的新主名称UQ'
    $evUqProbe = New-Object LinksTestHarness.EvictedOldPrimaryFaultProbe($evUqStore.StateDir, 'UnreadableCleanupUnlock', $evExtBakBytes, $utf8NoBomEv.GetBytes($evPOldText))
    $evUqThrew = $false
    $evUqIsInvalidOp = $false
    $evUqErr = ''
    $evUqRes = $null
    try {
        $evUqProbe.Start()
        try { $evUqStore.Save($evUqList) }
        catch {
            $evUqThrew = $true
            $evUqIsInvalidOp = ($_.Exception.GetBaseException() -is [InvalidOperationException])
            $evUqErr = $_.Exception.GetBaseException().Message
        }
    } finally {
        $evUqRes = $evUqProbe.StopAndCleanup()
    }
    $evUqEvPath = if ($evUqRes -and $evUqRes.EvictedPath) { [string]$evUqRes.EvictedPath } else { '' }
    $evUqStillExists = ($evUqEvPath -ne '' -and [IO.File]::Exists($evUqEvPath))
    $evUqStillB64 = if ($evUqStillExists) { Get-FileBase64OrNull $evUqEvPath } else { $null }
    $evUqOtherTmp = @(Get-StoreOwnTempFiles $evUqStore.StateDir | Where-Object { $_ -ne $evUqEvPath })
    $evUqRecoveryJsons = @(Get-ChildItem -LiteralPath $evUqDir -Filter 'links.recovery-*.json' -File -ErrorAction SilentlyContinue)
    Assert-True ($evUqLoadOk -and $evUqThrew -and $evUqIsInvalidOp -and $null -ne $evUqRes -and $evUqRes.Hit -and
        $evUqStillExists -and ($evUqStillB64 -ceq $evPOldB64Exact) -and $evUqRecoveryJsons.Count -eq 0 -and
        $evUqStore.RecoveryRequired -and -not [string]::IsNullOrEmpty($evUqStore.LastLoadError) -and
        $evUqStore.LastLoadError.Contains('原主文件回滚未完成') -and
        $evUqStore.LastLoadError.Contains('磁盘旧主文件中转副本仍完整保留于') -and
        $evUqEvPath -ne '' -and $evUqStore.LastLoadError.Contains($evUqEvPath) -and $evUqOtherTmp.Count -eq 0) '中转旧主文件核验时暂时不可读不可移动、内存重建回滚与另存均失败、清理阶段解锁后：EvictedOldPrimary 原件仍保留不被 finally 误删（唯一幸存副本完整保留 P_old 字节）' ("LoadOk=$evUqLoadOk Threw=$evUqThrew InvalidOp=$evUqIsInvalidOp Hit=$($evUqRes.Hit) Stage=$($evUqRes.Stage) StillExists=$evUqStillExists BytesMatch=$($evUqStillB64 -ceq $evPOldB64Exact) RecoveryJsons=$($evUqRecoveryJsons.Count) RecReq=$($evUqStore.RecoveryRequired) OtherTmp=$($evUqOtherTmp.Count) Err=$evUqErr StoreErr=$($evUqStore.LastLoadError) Probe=$($evUqRes.Detail)")
    if ($evUqStillExists) { Remove-Item -LiteralPath $evUqEvPath -Force -ErrorAction SilentlyContinue }

    # A3 用纯 C# 启动桩模拟阻塞、失败与空进程句柄。
    Add-Type -AssemblyName PresentationFramework
    Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.Threading;
public sealed class LinkStartStub {
    public readonly ManualResetEventSlim Entered = new ManualResetEventSlim();
    public readonly ManualResetEventSlim Gate = new ManualResetEventSlim();
    public volatile bool Sta, Background;
    public volatile ProcessStartInfo Last;
    public int Calls;
    public Func<ProcessStartInfo,Process> Create() { return Start; }
    Process Start(ProcessStartInfo psi) {
        Sta = Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;
        Background = Thread.CurrentThread.IsBackground;
        Last = psi;
        Interlocked.Increment(ref Calls);
        Entered.Set();
        Gate.Wait(10000);
        if (psi.FileName.Contains("fail.example")) throw new Exception(psi.FileName);
        return null;
    }
}
'@
    . (Join-Path $Repo 'app\wpf\LinksSupport.ps1')
    function Get-Brush($Key) { $Key }
    function Write-AppLog($Message) { $script:launchLogs += $Message }
    function Wait-LinkResults {
        $deadline = [datetime]::UtcNow.AddSeconds(3)
        do {
            Receive-WbLinkLaunchResults
            if (!$script:Links.Launcher.HasPendingWork) { return }
            Start-Sleep -Milliseconds 5
        } while ([datetime]::UtcNow -lt $deadline)
        throw '启动器未排空'
    }
    $script:launchLogs = @()
    $script:Window = [Windows.Window]::new()
    $script:Ui = @{ StatusText=[Windows.Controls.TextBlock]::new() }
    $script:StateDir = Join-Path $run 'launch-folder'
    $secret = 'https://user:password@fail.example:8443/private-token?query-secret#fragment-secret'
    $redacted = [Workbench.Links.LinkLauncher]::SanitizeUrlForLog($secret)
    Assert-True ([Workbench.Links.LinkLauncher]::SanitizeUrlForLog('ok.example') -eq 'https://ok.example/') '裸域名拒排日志包含规范化目标'
    Assert-True ($redacted -like 'https://fail.example:8443/*' -and $redacted -notmatch 'user|password|token|secret') 'URL 日志去除凭据、查询、锚点与路径令牌'
    $stub = [LinkStartStub]::new()
    $launcher = [Workbench.Links.LinkLauncher]::new(1,$stub.Create())
    $script:Links = @{
        Launcher=$launcher; LaunchTimer=[Windows.Threading.DispatcherTimer]::new()
        LastLaunchSeq=0L; LastFailureSeq=0L; Store=@{ FilePath=(Join-Path $script:StateDir 'links.json') }
        Items=@(@{ Id='1'; Name='旧'; Url=$secret },@{ Id='2'; Name='新'; Url='ok.example' },@{ Id='3'; Name='非法'; Url='file:///test' })
        Ui=@{ NoticeText=@{}; NoticeDot=@{}; NoticeBar=@{ Visibility='Collapsed' } }
    }
    try {
        $seq = 0L
        $reason = ''
        $invalid = $false
        try { [void]$launcher.EnqueueOpenUrl('file:///test','bad',[ref]$seq,[ref]$reason) }
        catch { $invalid = $_.Exception.GetBaseException() -is [ArgumentException] }
        Assert-True ($invalid -and $stub.Calls -eq 0) '非法 URL 同步抛 ArgumentException'
        Open-WbLinkById '1'
        Assert-True ($stub.Entered.Wait(1000) -and $stub.Sta -and $stub.Background -and $stub.Last.UseShellExecute) '在专用后台 STA 上打开'
        Assert-True ($script:Ui.StatusText.Text -eq '正在打开：旧…' -and $script:Links.LaunchTimer.IsEnabled) '入队仅提示正在打开并启表'
        Open-WbLinkById '2'
        $latest = $script:Links.LastLaunchSeq
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $accepted = $launcher.EnqueueOpenUrl('third.example','third',[ref]$seq,[ref]$reason)
        Assert-True (!$accepted -and $seq -gt $latest -and $reason -like '*繁忙*' -and $sw.ElapsedMilliseconds -lt 250) '有界队列满时即时拒绝并递增序号'
        $stub.Gate.Set()
        Wait-LinkResults
        Assert-True ($script:Ui.StatusText.Text -eq '已在默认浏览器打开：新' -and $script:Links.LastFailureSeq -eq 0 -and !$script:Links.LaunchTimer.IsEnabled -and $stub.Last.FileName -eq 'https://ok.example/') '旧失败不覆盖新成功，规范 URL、空进程句柄与停表'
        Open-WbLinkById '1'
        Wait-LinkResults
        Assert-True ($script:Links.LastFailureSeq -eq $script:Links.LastLaunchSeq -and $script:Links.Ui.NoticeText.Text -like '*无法打开*' -and $script:launchLogs.Count -eq 1 -and $script:launchLogs[0].Contains($redacted) -and $script:launchLogs[0] -notmatch 'password|secret|token') '最新异常只记录脱敏目标'
        Open-WbLinkById '2'
        Open-WbLinkById '3'
        Wait-LinkResults
        Assert-True ($script:Ui.StatusText.Text -like '*格式*' -and $script:Links.LastFailureSeq -eq $script:Links.LastLaunchSeq) '同步校验失败不被旧成功覆盖'
        Assert-True ($script:Links.LaunchFailureNoticeActive) '同步启动失败标记当前横幅'
        Show-WbLinksNotice 'RecoveryRequired 数据保护警告' 'Error'
        Open-WbLinkById '2'
        Wait-LinkResults
        Assert-True (!$script:Links.LaunchFailureNoticeActive -and $script:Links.Ui.NoticeBar.Visibility -eq 'Visible' -and $script:Links.Ui.NoticeText.Text -eq 'RecoveryRequired 数据保护警告') '新启动不清除数据保护警告'
        Open-WbLinkById '3'
        Open-WbLinkById '2'
        Wait-LinkResults
        Assert-True (!$script:Links.LaunchFailureNoticeActive -and $script:Links.Ui.NoticeBar.Visibility -eq 'Collapsed') '成功入队清除先前启动失败横幅'
        $calls = $stub.Calls
        Open-WbLinksDataFolder
        Wait-LinkResults
        Assert-True ($stub.Calls -eq $calls -and $script:Links.Ui.NoticeText.Text -like '尚未生成数据目录*') '不可访问或缺失目录不拉起 explorer'
        # 选择本机未挂载的盘符，避免测试依赖真实 SMB 或触发网络连接。
        $mounted = [IO.Directory]::GetLogicalDrives()
        $offline = 90..68 | ForEach-Object { [string][char]$_ + ':\' } | Where-Object { $_ -notin $mounted } | Select-Object -First 1
        if (!$offline) { $offline = [IO.Path]::Combine($run,'missing-volume') }
        $savedDir = $script:StateDir
        $savedFile = $script:Links.Store.FilePath
        $script:StateDir = [IO.Path]::Combine($offline,'wb-unavailable')
        $script:Links.Store.FilePath = [IO.Path]::Combine($script:StateDir,'links.json')
        $script:Links.Ui.NoticeText.Text = ''
        Open-WbLinksDataFolder
        Wait-LinkResults
        Assert-True ($stub.Calls -eq $calls -and $script:Links.Ui.NoticeText.Text -like '尚未生成数据目录*' -and !$script:Links.LaunchTimer.IsEnabled) '离线盘符返回目录缺失提示并停表'
        $script:StateDir = $savedDir
        $script:Links.Store.FilePath = $savedFile
        [void][IO.Directory]::CreateDirectory($script:StateDir)
        Open-WbLinksDataFolder
        Wait-LinkResults
        Assert-True ($script:Links.Ui.NoticeText.Text -like '尚未创建 links.json*' -and $stub.Last.Arguments -eq ('"' + $script:StateDir + '"')) '缺失文件打开所在目录并提示'
        Write-Utf8NoBom $script:Links.Store.FilePath '[]'
        Open-WbLinksDataFolder
        Wait-LinkResults
        Assert-True ($stub.Last.FileName -eq 'explorer.exe' -and $stub.Last.Arguments -eq ('/select,"' + $script:Links.Store.FilePath + '"')) '已有文件使用 explorer 选中'
        $stub.Gate.Reset()
        $stub.Entered.Reset()
        Open-WbLinkById '2'
        Assert-True ($stub.Entered.Wait(1000)) '关闭前启动线程已阻塞'
        Open-WbLinksDataFolder
        Open-WbLinkById '1'
        Assert-True ($script:Links.Ui.NoticeText.Text -like '*繁忙*' -and $script:Links.LastFailureSeq -eq $script:Links.LastLaunchSeq) '队列拒绝立即显示警告'
        $sw.Restart()
        Stop-WbLinksSupport
        Assert-True ($sw.ElapsedMilliseconds -lt 250 -and !$script:Links.LaunchTimer.IsEnabled) 'Dispose 不等待阻塞中的启动'
    } finally { $stub.Gate.Set(); Stop-WbLinksSupport }
    $deadline = [datetime]::UtcNow.AddSeconds(2)
    while ($launcher.IsWorkerAlive -and [datetime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 5 }
    Assert-True (!$launcher.IsWorkerAlive -and !$launcher.HasPendingWork) '解除阻塞后后台线程退出'

    # 41b. Batch B3 (B4) PageLinks.xaml DataTemplate + 共享 ContextMenu + 防抖 + 列数防抖动实测（STA）
    if ([Threading.Thread]::CurrentThread.ApartmentState -eq [Threading.ApartmentState]::STA) {
        Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase
        $wpfDirB3 = Join-Path $Repo 'app\wpf'
        . (Join-Path $wpfDirB3 'WpfResources.ps1')
        Initialize-WbAppResources -WpfDir $wpfDirB3 -Theme 'Light'

        $b3StateDir = Join-Path $run 'b3-ui-state'
        [void][IO.Directory]::CreateDirectory($b3StateDir)
        $savedStateDirB3 = $script:StateDir
        $savedWpfDirB3 = $script:WpfDir
        $savedUiB3 = $script:Ui
        $savedWindowB3 = $script:Window
        $savedLinksB3 = $script:Links
        $savedAutoB3 = $script:IsAutomatedRun
        $savedClosedB3 = $script:Closed

        $script:StateDir = $b3StateDir
        $script:WpfDir = $wpfDirB3
        $script:Ui = @{}
        $script:IsAutomatedRun = $true
        $script:Closed = $false

        function Get-B3Descendants($RootEl) {
            $out = New-Object System.Collections.Generic.List[object]
            $q = New-Object System.Collections.Generic.Queue[object]
            $q.Enqueue($RootEl)
            while ($q.Count -gt 0) {
                $cur = $q.Dequeue()
                if ($cur -isnot [System.Windows.Media.Visual] -and $cur -isnot [System.Windows.Media.Media3D.Visual3D]) { continue }
                $cnt = [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($cur)
                for ($ci = 0; $ci -lt $cnt; $ci++) {
                    $ch = [System.Windows.Media.VisualTreeHelper]::GetChild($cur, $ci)
                    $out.Add($ch)
                    $q.Enqueue($ch)
                }
            }
            return $out.ToArray()
        }

        function Pump-B3Ui([int]$Ms = 0) {
            $swP = [Diagnostics.Stopwatch]::StartNew()
            do {
                $frameP = New-Object System.Windows.Threading.DispatcherFrame
                [void][System.Windows.Threading.Dispatcher]::CurrentDispatcher.BeginInvoke(
                    [System.Windows.Threading.DispatcherPriority]::Background,
                    [Action]{ $frameP.Continue = $false }
                )
                [System.Windows.Threading.Dispatcher]::PushFrame($frameP)
                if ($Ms -gt 0 -and $swP.ElapsedMilliseconds -lt $Ms) { Start-Sleep -Milliseconds 10 }
            } while ($Ms -gt 0 -and $swP.ElapsedMilliseconds -lt $Ms)
        }

        $b3Win = $null
        try {
            $pcB3 = New-Object System.Windows.Markup.ParserContext
            $pcB3.BaseUri = [Uri]::new(([IO.Path]::GetFullPath($wpfDirB3).TrimEnd('\') + '\'), [UriKind]::Absolute)
            $fsB3 = [IO.File]::OpenRead((Join-Path $wpfDirB3 'PageLinks.xaml'))
            try { $b3Root = [System.Windows.Markup.XamlReader]::Load($fsB3, $pcB3) } finally { $fsB3.Dispose() }

            $b3Win = New-Object System.Windows.Window
            $b3Win.Width = 1320; $b3Win.Height = 860; $b3Win.Left = -3200; $b3Win.Top = -3200
            $b3Win.ShowActivated = $false; $b3Win.ShowInTaskbar = $false
            $b3Win.Content = $b3Root
            $script:Window = $b3Win

            Initialize-WbLinksSupport -Root $b3Root
            $b3Store = $script:Links.Store
            [void]$b3Store.Upsert((New-TestLink '研发甲' 'https://dev-a.example.local' '研发项目' '主站'))
            [void]$b3Store.Upsert((New-TestLink '研发乙' 'https://dev-b.example.local' '研发项目' ''))
            [void]$b3Store.Upsert((New-TestLink '研发丙' 'https://dev-c.example.local' '研发项目' '看板'))
            [void]$b3Store.Upsert((New-TestLink '常用一' 'https://home-1.example.local' '' ''))
            [void]$b3Store.Upsert((New-TestLink '常用二' 'https://home-2.example.local' '' ''))
            Reload-WbLinksFromStore

            $b3Win.Show()
            $b3Win.UpdateLayout()
            Pump-B3Ui

            Assert-True ($script:Ui.LinksColumnsHost -is [System.Windows.Controls.ItemsControl]) 'B3 LinksColumnsHost 为 ItemsControl'
            Assert-True ([string]$script:Ui.LinksCountText.Text -eq '5 项') 'B3 未过滤计数显示 5 项'

            $descB3 = @(Get-B3Descendants $script:Ui.LinksColumnsHost)
            $rowCards = @($descB3 | Where-Object { $_ -is [System.Windows.Controls.Border] -and $_.Name -eq 'LinkRowCard' -and $_.DataContext -is [Workbench.Links.LinkRowView] })
            Assert-True ($rowCards.Count -eq 5) "B3 渲染出全部 5 条 LinkRowCard（实际 $($rowCards.Count)）"

            $all3BtnsOk = $true
            foreach ($rc in $rowCards) {
                $btns = @(Get-B3Descendants $rc | Where-Object { $_ -is [System.Windows.Controls.Button] })
                $tags = @($btns | ForEach-Object { [string]$_.Tag }) -join ','
                if ($tags -ne 'Copy,Edit,Delete') { $all3BtnsOk = $false }
            }
            Assert-True $all3BtnsOk 'B3 每行保留复制/编辑/删除 3 个快捷按钮且使用固定动作 Tag'

            $renameBtns = @($descB3 | Where-Object { $_ -is [System.Windows.Controls.Button] -and [string]$_.Tag -eq 'RenameGroup' })
            $devRename = @($renameBtns | Where-Object { [System.Windows.Automation.AutomationProperties]::GetName($_) -eq '重命名分组：研发项目' })
            $defRename = @($renameBtns | Where-Object { $_.DataContext -and $_.DataContext.GroupName -eq [Workbench.Links.LinkItem]::DefaultGroup })
            Assert-True ($devRename.Count -eq 1 -and $devRename[0].Visibility -eq 'Visible' -and $defRename.Count -eq 1 -and $defRename[0].Visibility -eq 'Collapsed') 'B3 改名按钮自动化名与默认组隐藏正确'

            # 共享 ContextMenu：命中行高亮+显示 OpsPanel、Up/Down 状态准确、空白处取消
            $sharedCm = $script:Ui.LinksColumnsHost.ContextMenu
            Assert-True ($null -ne $sharedCm -and $sharedCm.Items.Count -eq 6) 'B3 LinksColumnsHost 挂载单一 6 项共享 ContextMenu'
            $devFirstCard = @($rowCards | Where-Object { $_.DataContext.Name -eq '研发甲' })[0]
            $devMidCard = @($rowCards | Where-Object { $_.DataContext.Name -eq '研发乙' })[0]
            $cmCtor = [System.Windows.Controls.ContextMenuEventArgs].GetConstructor(
                [Reflection.BindingFlags]'Instance,NonPublic',
                $null,
                [type[]]@([object], [bool], [double], [double]),
                $null
            )
            $cmArgsBlank = $cmCtor.Invoke([object[]]@($script:Ui.LinksColumnsHost, $true, 0.0, 0.0))
            $cmArgsBlank.RoutedEvent = [System.Windows.Controls.ContextMenuService]::ContextMenuOpeningEvent
            $cmArgsBlank.Source = $script:Ui.LinksColumnsHost
            $script:Ui.LinksColumnsHost.RaiseEvent($cmArgsBlank)
            Assert-True ($cmArgsBlank.Handled -eq $true) 'B3 右键空白处取消共享 ContextMenu 弹出'

            $openRowCm = {
                param($TargetEl)
                $ev = $cmCtor.Invoke([object[]]@($TargetEl, $true, 10.0, 10.0))
                $ev.RoutedEvent = [System.Windows.Controls.ContextMenuService]::ContextMenuOpeningEvent
                $ev.Source = $TargetEl
                $TargetEl.RaiseEvent($ev)
                return $ev
            }
            $ev0 = & $openRowCm $devFirstCard
            $b3Win.UpdateLayout(); Pump-B3Ui
            $ops0 = @(Get-B3Descendants $devFirstCard | Where-Object { $_ -is [System.Windows.Controls.StackPanel] -and $_.Name -eq 'OpsPanel' })[0]
            $pill0 = @(Get-B3Descendants $devFirstCard | Where-Object { $_ -is [System.Windows.Controls.Border] -and $_.Name -eq 'HostPill' })[0]
            Assert-True (-not $ev0.Handled -and $devFirstCard.DataContext.IsContextMenuActive -and $ops0.Visibility -eq 'Visible' -and $pill0.Visibility -eq 'Collapsed' -and -not $script:Links.ContextMenuUpItem.IsEnabled -and $script:Links.ContextMenuDownItem.IsEnabled) 'B3 右键首行置 IsContextMenuActive=true、保持 OpsPanel 可见且禁用上移/启用下移'

            Clear-WbLinksContextMenuRow
            $b3Win.UpdateLayout(); Pump-B3Ui
            Assert-True (-not $devFirstCard.DataContext.IsContextMenuActive -and $ops0.Visibility -eq 'Collapsed' -and $pill0.Visibility -eq 'Visible') 'B3 关闭右键菜单后清除 IsContextMenuActive 并恢复 HostPill'

            # 过期目标 ID 安全：目标被删后点击菜单项不抛异常
            $savedItemsCopy = $script:Links.Items
            $script:Links.ContextMenuTargetId = 'deleted-nonexistent-id'
            $staleOk = $true
            try { $sharedCm.Items[1].RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.MenuItem]::ClickEvent)) } catch { $staleOk = $false }
            Assert-True $staleOk 'B3 共享菜单目标 ID 过期时安全无操作不抛错'
            $script:Links.Items = $savedItemsCopy

            # Signature 短路 + 全量命中过滤态更新 CountText 且禁用上下移
            $srcBeforeNoop = $script:Ui.LinksColumnsHost.ItemsSource
            Update-WbLinksView
            Assert-True ([object]::ReferenceEquals($script:Ui.LinksColumnsHost.ItemsSource, $srcBeforeNoop)) 'B3 相同布局 Signature 短路保留 ItemsSource 引用'

            Set-WbLinksSearchImmediate 'http'
            $b3Win.UpdateLayout(); Pump-B3Ui
            $srcFiltered = $script:Ui.LinksColumnsHost.ItemsSource
            Assert-True ([string]$script:Ui.LinksCountText.Text -eq '5 / 5 项' -and -not [object]::ReferenceEquals($srcFiltered, $srcBeforeNoop)) 'B3 全量命中搜索更新计数为 5 / 5 项且不误命中未过滤 Signature'
            $descFlt = @(Get-B3Descendants $script:Ui.LinksColumnsHost)
            $fltMid = @($descFlt | Where-Object { $_ -is [System.Windows.Controls.Border] -and $_.Name -eq 'LinkRowCard' -and $_.DataContext.Name -eq '研发乙' })[0]
            $null = & $openRowCm $fltMid
            Assert-True (-not $script:Links.ContextMenuUpItem.IsEnabled -and -not $script:Links.ContextMenuDownItem.IsEnabled) 'B3 搜索态中行禁用同组上移与下移'
            Clear-WbLinksContextMenuRow
            Set-WbLinksSearchImmediate ''
            $b3Win.UpdateLayout(); Pump-B3Ui

            # SizeChanged：2 组微调窗口宽度 1320 -> 1324 不重建
            $srcBeforeResize = $script:Ui.LinksColumnsHost.ItemsSource
            $b3Win.Width = 1324
            $b3Win.UpdateLayout(); Pump-B3Ui
            Assert-True ([object]::ReferenceEquals($script:Ui.LinksColumnsHost.ItemsSource, $srcBeforeResize)) 'B3 SizeChanged 少数组微调宽度零重建'

            # 真实 120ms 防抖测试：3 次连敲合并为 1 次、Flush 立即生效、清空绕过防抖、Stop 停表不重绘
            $script:Links.SearchDebounceEnabled = $true
            $origUpdateViewB3 = ${function:Update-WbLinksView}
            $script:b3ViewCalls = 0
            function script:Update-WbLinksView { $script:b3ViewCalls++; & $origUpdateViewB3 @args }
            try {
                $script:Ui.Search.Text = 'r'
                $script:Ui.Search.Text = 're'
                $script:Ui.Search.Text = '研发'
                Assert-True ($script:b3ViewCalls -eq 0 -and $script:Links.SearchDebouncePending) 'B3 连敲 3 次未立即重绘且挂起防抖'
                Pump-B3Ui 220
                Assert-True ($script:b3ViewCalls -eq 1 -and -not $script:Links.SearchDebouncePending -and [string]$script:Ui.LinksCountText.Text -eq '3 / 5 项') "B3 120ms 防抖合并 3 次输入为 1 次重建（calls=$($script:b3ViewCalls) count=$($script:Ui.LinksCountText.Text)）"

                $script:b3ViewCalls = 0
                $script:Ui.Search.Text = '常用'
                Assert-True ($script:b3ViewCalls -eq 0 -and $script:Links.SearchDebouncePending) 'B3 Flush 前尚在防抖等待'
                Flush-WbLinksSearch
                Assert-True ($script:b3ViewCalls -eq 1 -and -not $script:Links.SearchDebouncePending -and [string]$script:Ui.LinksCountText.Text -eq '2 / 5 项') 'B3 Flush-WbLinksSearch 立即同步冲刷'

                $script:b3ViewCalls = 0
                $script:Ui.Search.Text = ''
                Assert-True ($script:b3ViewCalls -eq 1 -and -not $script:Links.SearchDebouncePending -and [string]$script:Ui.LinksCountText.Text -eq '5 项') 'B3 清空搜索绕过防抖立即生效'

                $script:b3ViewCalls = 0
                $script:Ui.Search.Text = '看板'
                Stop-WbLinksSupport
                Pump-B3Ui 220
                Assert-True ($script:b3ViewCalls -eq 0 -and -not $script:Links.SearchDebouncePending -and -not $script:Links.SearchDebounceTimer.IsEnabled) 'B3 Stop-WbLinksSupport 停表不触发多余重绘'
            } finally {
                Set-Item Function:\script:Update-WbLinksView $origUpdateViewB3
            }

            # P1-2：防抖待处理时右键被筛掉项自动冲刷并取消弹出；已开菜单遇过滤失效且点击执行 0 命令；仍可见项正常弹出
            $script:Links.SearchDebounceEnabled = $true
            Set-WbLinksSearchImmediate ''
            $b3Win.UpdateLayout(); Pump-B3Ui
            $descP12 = @(Get-B3Descendants $script:Ui.LinksColumnsHost)
            $cardA = @($descP12 | Where-Object { $_ -is [System.Windows.Controls.Border] -and $_.Name -eq 'LinkRowCard' -and $_.DataContext.Name -eq '研发甲' })[0]
            $origCopyFn = ${function:Copy-WbLinkById}
            $script:p12CopyCalls = 0
            function script:Copy-WbLinkById { $script:p12CopyCalls++; & $origCopyFn @args }
            try {
                # 用例 1：输入 '常用' 挂起防抖后立即右键 '研发甲' -> Opening 冲刷并取消弹出
                $script:Ui.Search.Text = '常用'
                Assert-True ($script:Links.SearchDebouncePending) 'P1-2 用例1前防抖处于挂起状态'
                $evHidden = & $openRowCm $cardA
                Assert-True ($evHidden.Handled -and -not $script:Links.SearchDebouncePending -and [string]$script:Links.ContextMenuTargetId -eq '' -and [string]$script:Ui.LinksCountText.Text -eq '2 / 5 项') 'P1-2 防抖挂起时右键将被筛掉条目先冲刷并取消弹出'

                # 用例 2：先在全量态打开 '研发甲' 菜单，再挂起 '常用' 防抖并等待生效 -> 菜单关闭/失效，点击复制执行 0 命令
                Set-WbLinksSearchImmediate ''
                $b3Win.UpdateLayout(); Pump-B3Ui
                $descP12b = @(Get-B3Descendants $script:Ui.LinksColumnsHost)
                $cardAb = @($descP12b | Where-Object { $_ -is [System.Windows.Controls.Border] -and $_.Name -eq 'LinkRowCard' -and $_.DataContext.Name -eq '研发甲' })[0]
                $evOpen = & $openRowCm $cardAb
                $sharedCm.IsOpen = $true
                $b3Win.UpdateLayout(); Pump-B3Ui
                $genBefore = [long]$script:Links.LayoutGeneration
                $script:Ui.Search.Text = '常用'
                Pump-B3Ui 220
                $b3Win.UpdateLayout(); Pump-B3Ui
                Assert-True (-not $evOpen.Handled -and -not $sharedCm.IsOpen -and -not $cardAb.DataContext.IsContextMenuActive -and [string]$script:Links.ContextMenuTargetId -eq '' -and $null -eq $sharedCm.Tag -and [long]$script:Links.LayoutGeneration -gt $genBefore) 'P1-2 过滤生效后共享菜单已关闭、清空目标/Tag/高亮并推进 LayoutGeneration'
                $sharedCm.Items[1].RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.MenuItem]::ClickEvent))
                Assert-True ($script:p12CopyCalls -eq 0) "P1-2 菜单因过滤失效后点击复制执行 0 次命令（实际 $($script:p12CopyCalls)）"

                # 用例 3：无待处理防抖且条目仍属当前布局 -> 正常打开菜单
                Set-WbLinksSearchImmediate '研发'
                $b3Win.UpdateLayout(); Pump-B3Ui
                $descP12c = @(Get-B3Descendants $script:Ui.LinksColumnsHost)
                $cardAc = @($descP12c | Where-Object { $_ -is [System.Windows.Controls.Border] -and $_.Name -eq 'LinkRowCard' -and $_.DataContext.Name -eq '研发甲' })[0]
                $evStill = & $openRowCm $cardAc
                Assert-True (-not $evStill.Handled -and $cardAc.DataContext.IsContextMenuActive -and $sharedCm.Tag -is [hashtable] -and [string]$sharedCm.Tag.Id -eq $cardAc.DataContext.Id) 'P1-2 仍属当前布局的条目可正常打开共享菜单并记录 Tag 快照'
                Invalidate-WbLinksContextMenu
            } finally {
                Set-Item Function:\script:Copy-WbLinkById $origCopyFn
            }

            # P2-2：键盘 Tab 入口（Focusable / IsTabStop）、聚焦展开 OpsPanel、Escape 折叠
            Set-WbLinksSearchImmediate ''
            $b3Win.UpdateLayout(); Pump-B3Ui
            $descP22 = @(Get-B3Descendants $script:Ui.LinksColumnsHost)
            $cardKb = @($descP22 | Where-Object { $_ -is [System.Windows.Controls.Border] -and $_.Name -eq 'LinkRowCard' -and $_.DataContext.Name -eq '研发甲' })[0]
            $opsKb = @(Get-B3Descendants $cardKb | Where-Object { $_ -is [System.Windows.Controls.StackPanel] -and $_.Name -eq 'OpsPanel' })[0]
            $pillKb = @(Get-B3Descendants $cardKb | Where-Object { $_ -is [System.Windows.Controls.Border] -and $_.Name -eq 'HostPill' })[0]
            Assert-True ($cardKb.Focusable -and [System.Windows.Input.KeyboardNavigation]::GetIsTabStop($cardKb)) 'P2-2 LinkRowCard 支持 Focusable 与 KeyboardNavigation.IsTabStop'
            [void]$cardKb.Focus()
            $b3Win.UpdateLayout(); Pump-B3Ui
            Assert-True ($cardKb.IsKeyboardFocusWithin -and $opsKb.Visibility -eq 'Visible' -and $pillKb.Visibility -eq 'Collapsed') 'P2-2 聚焦 LinkRowCard 展开操作按钮区并隐藏域名胶囊'
            $escSource = [System.Windows.PresentationSource]::FromVisual($cardKb)
            $escArgs = New-Object System.Windows.Input.KeyEventArgs([System.Windows.Input.Keyboard]::PrimaryDevice, $escSource, 0, [System.Windows.Input.Key]::Escape)
            $escArgs.RoutedEvent = [System.Windows.Input.Keyboard]::PreviewKeyDownEvent
            $escArgs.Source = $cardKb
            $cardKb.RaiseEvent($escArgs)
            $b3Win.UpdateLayout(); Pump-B3Ui
            Assert-True ($escArgs.Handled -and -not $cardKb.IsKeyboardFocusWithin -and $opsKb.Visibility -eq 'Collapsed' -and $pillKb.Visibility -eq 'Visible') 'P2-2 Escape 清除焦点并折叠操作按钮区'
        } finally {
            try { Stop-WbLinksSupport } catch { }
            try { if ($b3Win) { $b3Win.Close() } } catch { }
            $script:StateDir = $savedStateDirB3
            $script:WpfDir = $savedWpfDirB3
            $script:Ui = $savedUiB3
            $script:Window = $savedWindowB3
            $script:Links = $savedLinksB3
            $script:IsAutomatedRun = $savedAutoB3
            $script:Closed = $savedClosedB3
        }
    }

    # 42. 正常路径写操作及全部测试结束后的本库临时文件与锁文件残留总检查
    $normTmpDir = Join-Path $run 'normal-paths-no-tmp-check'
    $ntStore = New-Object Workbench.Links.LinkStore($normTmpDir)
    [void]$ntStore.Upsert((New-TestLink '正常路径甲' 'https://normal-a.example' '正常组'))
    [void]$ntStore.Upsert((New-TestLink '正常路径乙' 'https://normal-b.example' '正常组'))
    $ntList = $ntStore.Load()
    $ntList[0].Note = '正常 Save 备注'
    [void]$ntStore.Save($ntList)
    [void]$ntStore.RenameGroup('正常组', '正常新组')
    [void]$ntStore.MoveInGroup($ntList[1].Id, 1)
    [void]$ntStore.Delete($ntList[0].Id)
    $ntTmpLeft = @(Get-StoreOwnTempFiles $normTmpDir -Recurse)
    Assert-True ($ntTmpLeft.Count -eq 0 -and -not $ntStore.RecoveryRequired) '正常路径 Upsert/Save/RenameGroup/MoveInGroup/Delete 完成后无任何本库 .tmp 临时文件残留'

    $allRunTmpLeft = @(Get-StoreOwnTempFiles $run -Recurse)
    $allRunLockLeft = @(Get-ChildItem -LiteralPath $run -Filter '*.lock' -Recurse -Force -ErrorAction SilentlyContinue)
    $rfEndKeepOk = ((Get-FileBase64OrNull $rfFileA) -ceq $rfB64A -and (Get-FileBase64OrNull $rfFileB) -ceq $rfB64B)
    Assert-True ($allRunTmpLeft.Count -eq 0 -and $allRunLockLeft.Count -eq 0 -and $rfEndKeepOk) '全部测试（含并发、冲突回滚、收尾锁定拒写与正常保存路径）结束后整个测试目录无本库 .tmp 与 .lock 残留，且 ~RF 文件完整保留' (($allRunTmpLeft + $allRunLockLeft | Select-Object -First 5 | ForEach-Object { $_.FullName }) -join ', ')
} finally {
    if ([IO.Directory]::Exists($run)) { Remove-Item -LiteralPath $run -Recurse -Force -ErrorAction SilentlyContinue }
}

"Passed: $script:Pass Failed: $script:Fail"
if ($script:Fail -gt 0) { exit 1 } else { exit 0 }
