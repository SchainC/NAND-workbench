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
} finally {
    if ([IO.Directory]::Exists($run)) { Remove-Item -LiteralPath $run -Recurse -Force -ErrorAction SilentlyContinue }
}

"Passed: $script:Pass Failed: $script:Fail"
if ($script:Fail -gt 0) { exit 1 } else { exit 0 }
