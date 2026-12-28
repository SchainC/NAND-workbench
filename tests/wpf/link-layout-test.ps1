# Batch B3 (B4) LinkLayout.cs 独立布局核心与 Roslyn 编译隔离单元测试
param(
    [string]$Repo = '',
    [switch]$UseRepoDll
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..')) }
$Repo = [IO.Path]::GetFullPath($Repo)
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

function Invoke-ExternalCapture {
    param(
        [string]$FilePath,
        [string]$Arguments
    )
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = $Arguments
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = $utf8NoBom
    $psi.StandardErrorEncoding = $utf8NoBom

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    try {
        [void]$proc.Start()
        $proc.StandardInput.Close()
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        if (-not $proc.WaitForExit(30000)) {
            try { $proc.Kill() } catch { }
            throw "外部进程超时（30000ms）：$FilePath $Arguments"
        }
        $proc.WaitForExit()
        return [pscustomobject]@{
            ExitCode = $proc.ExitCode
            StdOut   = $outTask.GetAwaiter().GetResult()
            StdErr   = $errTask.GetAwaiter().GetResult()
        }
    } finally {
        $proc.Dispose()
    }
}

function Find-RoslynCsc {
    $candidates = New-Object System.Collections.Generic.List[string]
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if ([IO.File]::Exists($vswhere)) {
        $res = Invoke-ExternalCapture -FilePath $vswhere -Arguments '-all -products * -property installationPath'
        if ($res.ExitCode -eq 0 -and $res.StdOut) {
            foreach ($line in ($res.StdOut -split "`r?`n")) {
                $inst = $line.Trim()
                if ($inst) { [void]$candidates.Add((Join-Path $inst 'MSBuild\Current\Bin\Roslyn\csc.exe')) }
            }
        }
        $findRes = Invoke-ExternalCapture -FilePath $vswhere -Arguments '-all -products * -find MSBuild\Current\Bin\Roslyn\csc.exe'
        if ($findRes.ExitCode -eq 0 -and $findRes.StdOut) {
            foreach ($line in ($findRes.StdOut -split "`r?`n")) {
                $p = $line.Trim()
                if ($p) { [void]$candidates.Add($p) }
            }
        }
    }

    foreach ($root in @('C:\Program Files (x86)', 'C:\Program Files')) {
        [void]$candidates.Add((Join-Path $root 'Microsoft Visual Studio\18\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'))
        foreach ($year in @('2022', '2019')) {
            foreach ($edition in @('BuildTools', 'Community', 'Professional', 'Enterprise')) {
                [void]$candidates.Add((Join-Path $root ("Microsoft Visual Studio\{0}\{1}\MSBuild\Current\Bin\Roslyn\csc.exe" -f $year, $edition)))
            }
        }
    }

    foreach ($p in $candidates) {
        if ($p -and ($p -match '[\\/]Roslyn[\\/]csc\.exe$') -and [IO.File]::Exists($p)) {
            return [IO.Path]::GetFullPath($p)
        }
    }

    throw '未找到 Roslyn csc.exe 编译器，严禁回退旧 Framework 4.0 csc.exe。'
}

function Get-FileSha256Hex([string]$Path) {
    if (-not [IO.File]::Exists($Path)) { return '' }
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [IO.File]::ReadAllBytes($Path)
        $hash = $sha.ComputeHash($bytes)
        return ([BitConverter]::ToString($hash) -replace '-', '').ToLowerInvariant()
    } finally {
        $sha.Dispose()
    }
}

$failures = New-Object 'System.Collections.Generic.List[string]'
$passCount = 0
function Assert-True([bool]$Cond, [string]$Msg) {
    if ($Cond) { $script:passCount++ } else { $failures.Add("FAIL: $Msg") }
}
function Assert-Equal($Actual, $Expected, [string]$Msg) {
    if ($Actual -eq $Expected) { $script:passCount++ } else { $failures.Add("FAIL: $Msg (actual='$Actual', expected='$Expected')") }
}

function New-Link([string]$Id, [string]$Name, [string]$Url, [string]$Group = '', [string]$Note = '', [int]$SortOrder = 0) {
    $it = New-Object Workbench.Links.LinkItem
    $it.Id = $Id
    $it.Name = $Name
    $it.Url = $Url
    $it.Group = $Group
    $it.Note = $Note
    $it.SortOrder = $SortOrder
    return $it
}

function New-Section([string]$GroupName, [object[]]$Items) {
    $list = New-Object 'System.Collections.Generic.List[Workbench.Links.LinkItem]'
    foreach ($it in $Items) { [void]$list.Add($it) }
    return (New-Object Workbench.Links.LinkGroupSection($GroupName, $list))
}

function New-SectionList([object[]]$Sections) {
    $list = New-Object 'System.Collections.Generic.List[Workbench.Links.LinkGroupSection]'
    foreach ($s in $Sections) { [void]$list.Add($s) }
    return ,$list
}

$repoLinksDll = Join-Path $Repo 'app\lib\Workbench.Links.dll'
$repoDllHashBefore = Get-FileSha256Hex $repoLinksDll
$tempDir = $null
$loadedAsm = $null

try {
    if ($UseRepoDll) {
        if (-not [IO.File]::Exists($repoLinksDll)) {
            throw "指定了 -UseRepoDll，但找不到 $repoLinksDll"
        }
        $loadedAsm = [System.Reflection.Assembly]::Load([IO.File]::ReadAllBytes($repoLinksDll))
        Assert-True ($null -ne $loadedAsm) '已加载仓库 Workbench.Links.dll'
    } else {
        $csc = Find-RoslynCsc
        $fxDir = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
        if (-not [IO.File]::Exists((Join-Path $fxDir 'mscorlib.dll'))) {
            $fxDir = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319'
        }
        $refs = @(
            (Join-Path $fxDir 'mscorlib.dll'),
            (Join-Path $fxDir 'System.dll'),
            (Join-Path $fxDir 'System.Core.dll')
        )
        foreach ($r in $refs) {
            if (-not [IO.File]::Exists($r)) { throw "缺少 .NET Framework 引用程序集：$r" }
        }
        $srcDir = Join-Path $Repo 'src\Workbench.Links'
        $sources = @(Get-ChildItem -LiteralPath $srcDir -Filter '*.cs' -File | Sort-Object Name | ForEach-Object { $_.FullName })
        if ($sources.Count -eq 0) { throw "目录中没有 .cs 文件：$srcDir" }

        $tempDir = Join-Path ([IO.Path]::GetTempPath()) ('wb-linklayout-test-' + [guid]::NewGuid().ToString('N'))
        [void][IO.Directory]::CreateDirectory($tempDir)
        $tempDll = Join-Path $tempDir 'Workbench.Links.Test.dll'

        $argsList = New-Object System.Collections.Generic.List[string]
        foreach ($a in @('-nologo', '-target:library', '-optimize+', '-utf8output', '-codepage:65001', '-nostdlib+', '-langversion:7.3')) {
            [void]$argsList.Add($a)
        }
        [void]$argsList.Add("-out:$tempDll")
        foreach ($r in $refs) { [void]$argsList.Add("-reference:$r") }
        foreach ($s in $sources) { [void]$argsList.Add($s) }
        $quotedArgs = @($argsList | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } })

        $buildRes = Invoke-ExternalCapture -FilePath $csc -Arguments ($quotedArgs -join ' ')
        Assert-Equal $buildRes.ExitCode 0 "Roslyn 隔离编译全部 src/Workbench.Links/*.cs 成功（out=$($buildRes.StdOut) err=$($buildRes.StdErr)）"
        Assert-True ([string]::IsNullOrWhiteSpace($buildRes.StdOut)) "Roslyn 隔离编译零警告输出（out=$($buildRes.StdOut)）"
        Assert-True ([string]::IsNullOrWhiteSpace($buildRes.StdErr)) "Roslyn 隔离编译零错误输出（err=$($buildRes.StdErr)）"
        if ($buildRes.ExitCode -ne 0 -or -not [IO.File]::Exists($tempDll)) {
            throw "隔离编译未生成目标 DLL：$tempDll"
        }

        # 以内存字节加载，确保 finally 可彻底删除临时目录无锁残留。
        $loadedAsm = [System.Reflection.Assembly]::Load([IO.File]::ReadAllBytes($tempDll))
    }

    $refNames = @($loadedAsm.GetReferencedAssemblies() | ForEach-Object { $_.Name })
    foreach ($forbidden in @('PresentationFramework', 'PresentationCore', 'WindowsBase', 'System.Web.Extensions')) {
        Assert-True ($refNames -notcontains $forbidden) "程序集不依赖 $forbidden（实际引用：$($refNames -join ', ')）"
    }

    Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

    # ==================== 测试 1：CalculateAvailableColumns 宽度阈值 ====================
    Assert-Equal ([Workbench.Links.LinkLayoutPlanner]::CalculateAvailableColumns([double]::NaN)) 2 'NaN 宽度默认 2 列'
    Assert-Equal ([Workbench.Links.LinkLayoutPlanner]::CalculateAvailableColumns([double]::PositiveInfinity)) 2 'Infinity 宽度默认 2 列'
    Assert-Equal ([Workbench.Links.LinkLayoutPlanner]::CalculateAvailableColumns(-10)) 2 '负宽度默认 2 列'
    Assert-Equal ([Workbench.Links.LinkLayoutPlanner]::CalculateAvailableColumns(0)) 2 '0 宽度默认 2 列'
    Assert-Equal ([Workbench.Links.LinkLayoutPlanner]::CalculateAvailableColumns(300)) 1 '300px 为 1 列'
    Assert-Equal ([Workbench.Links.LinkLayoutPlanner]::CalculateAvailableColumns(579.9)) 1 '579.9px 为 1 列'
    Assert-Equal ([Workbench.Links.LinkLayoutPlanner]::CalculateAvailableColumns(580)) 2 '580px 为 2 列'
    Assert-Equal ([Workbench.Links.LinkLayoutPlanner]::CalculateAvailableColumns(1079.9)) 2 '1079.9px 为 2 列'
    Assert-Equal ([Workbench.Links.LinkLayoutPlanner]::CalculateAvailableColumns(1080)) 3 '1080px 为 3 列'
    Assert-Equal ([Workbench.Links.LinkLayoutPlanner]::CalculateAvailableColumns(1920)) 3 '1920px 为 3 列'

    # ==================== 测试 2：空/null/防御性输入 ====================
    $emptyNull = [Workbench.Links.LinkLayoutPlanner]::Build($null, 0, $false)
    Assert-Equal $emptyNull.AvailableColumns 1 'availableColumns=0 钳制为 1'
    Assert-Equal $emptyNull.ActualColumns 0 'null sections 时 ActualColumns=0'
    Assert-Equal $emptyNull.GroupCount 0 'null sections 时 GroupCount=0'
    Assert-Equal $emptyNull.ShownCount 0 'null sections 时 ShownCount=0'
    Assert-Equal $emptyNull.Columns.Count 0 'null sections 时 Columns 为空'
    Assert-True ($emptyNull.Signature.Length -eq 64) '空布局 Signature 为 64 位 SHA-256 十六进制'

    $emptyFiltered = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @()), 2, $true)
    Assert-True ($emptyNull.Signature -ne $emptyFiltered.Signature) '空结果在未过滤与过滤态下 Signature 不同'

    $defensiveSec = New-SectionList @(
        $null,
        (New-Section '空组' @()),
        (New-Section '全空项组' @($null, $null))
    )
    $defRes = [Workbench.Links.LinkLayoutPlanner]::Build($defensiveSec, 3, $false)
    Assert-Equal $defRes.ActualColumns 0 '跳过 null 与空条目分组后 ActualColumns=0'
    Assert-Equal $defRes.ShownCount 0 '跳过 null 与空条目分组后 ShownCount=0'

    # ==================== 测试 3：最矮列贪心分配与 IsLastColumn ====================
    $g0Items = @(for ($i = 0; $i -lt 6; $i++) { New-Link "g0-$i" "G0-$i" "https://g0.example/$i" 'G0' })
    $g1Items = @(New-Link 'g1-0' 'G1-0' 'https://g1.example/0' 'G1')
    $g2Items = @(for ($i = 0; $i -lt 2; $i++) { New-Link "g2-$i" "G2-$i" "https://g2.example/$i" 'G2' })
    $g3Items = @(for ($i = 0; $i -lt 3; $i++) { New-Link "g3-$i" "G3-$i" "https://g3.example/$i" 'G3' })
    $packSections = New-SectionList @(
        (New-Section 'G0' $g0Items),
        (New-Section 'G1' $g1Items),
        (New-Section 'G2' $g2Items),
        (New-Section 'G3' $g3Items)
    )
    $pack = [Workbench.Links.LinkLayoutPlanner]::Build($packSections, 3, $false)
    Assert-Equal $pack.AvailableColumns 3 '可用列数为 3'
    Assert-Equal $pack.ActualColumns 3 '实际列数为 3'
    Assert-Equal $pack.GroupCount 4 '分组数为 4'
    Assert-Equal $pack.ShownCount 12 '可见条目总数为 12'
    Assert-Equal (($pack.Columns[0].Cards | ForEach-Object { $_.GroupName }) -join ',') 'G0' '第 0 列包含 G0（权重 8）'
    Assert-Equal $pack.Columns[0].EstimatedWeight 8 '第 0 列估算权重为 8'
    Assert-Equal (($pack.Columns[1].Cards | ForEach-Object { $_.GroupName }) -join ',') 'G1,G3' '第 1 列包含 G1+G3（权重 3+5=8）'
    Assert-Equal $pack.Columns[1].EstimatedWeight 8 '第 1 列估算权重为 8'
    Assert-Equal (($pack.Columns[2].Cards | ForEach-Object { $_.GroupName }) -join ',') 'G2' '第 2 列包含 G2（权重 4）'
    Assert-Equal $pack.Columns[2].EstimatedWeight 4 '第 2 列估算权重为 4'
    Assert-Equal $pack.Columns[0].IsLastColumn $false '第 0 列 IsLastColumn=False'
    Assert-Equal $pack.Columns[1].IsLastColumn $false '第 1 列 IsLastColumn=False'
    Assert-Equal $pack.Columns[2].IsLastColumn $true '第 2 列 IsLastColumn=True'

    # 同权重从左到右打破平局
    $tieSections = New-SectionList @(
        (New-Section 'T0' @((New-Link 't0' 'T0' 'https://t0.example/' 'T0'))),
        (New-Section 'T1' @((New-Link 't1' 'T1' 'https://t1.example/' 'T1'))),
        (New-Section 'T2' @((New-Link 't2' 'T2' 'https://t2.example/' 'T2')))
    )
    $tieRes = [Workbench.Links.LinkLayoutPlanner]::Build($tieSections, 3, $false)
    Assert-Equal $tieRes.Columns[0].Cards[0].GroupName 'T0' '平局第 0 列放 T0'
    Assert-Equal $tieRes.Columns[1].Cards[0].GroupName 'T1' '平局第 1 列放 T1'
    Assert-Equal $tieRes.Columns[2].Cards[0].GroupName 'T2' '平局第 2 列放 T2'

    # 2 组在 availableColumns=3 时 ActualColumns=2
    $twoSections = New-SectionList @(
        (New-Section 'A' @((New-Link 'a1' 'A1' 'https://a.example/1' 'A'))),
        (New-Section 'B' @((New-Link 'b1' 'B1' 'https://b.example/1' 'B')))
    )
    $twoAt3 = [Workbench.Links.LinkLayoutPlanner]::Build($twoSections, 3, $false)
    Assert-Equal $twoAt3.AvailableColumns 3 '2 组 3 可用列时 AvailableColumns=3'
    Assert-Equal $twoAt3.ActualColumns 2 '2 组 3 可用列时 ActualColumns=2'
    Assert-Equal $twoAt3.Columns.Count 2 '实际生成 2 列'
    Assert-Equal $twoAt3.Columns[0].IsLastColumn $false '2 列时第 0 列 IsLastColumn=False'
    Assert-Equal $twoAt3.Columns[1].IsLastColumn $true '2 列时第 1 列 IsLastColumn=True'

    # ==================== 测试 4：分组卡片元数据 ====================
    $defaultName = [Workbench.Links.LinkItem]::DefaultGroup
    $metaSections = New-SectionList @(
        (New-Section $defaultName @((New-Link 'd1' 'D1' 'https://d.example/1' ''), (New-Link 'd2' 'D2' 'https://d.example/2' ''))),
        (New-Section '研发项目' @((New-Link 'r1' 'R1' 'https://r.example/1' '研发项目'), (New-Link 'r2' 'R2' 'https://r.example/2' '研发项目'), (New-Link 'r3' 'R3' 'https://r.example/3' '研发项目'))),
        (New-Section '   ' @((New-Link 'w1' 'W1' 'https://w.example/1' '')))
    )
    $metaRes = [Workbench.Links.LinkLayoutPlanner]::Build($metaSections, 3, $false)
    $defCard = $metaRes.Columns[0].Cards[0]
    $devCard = $metaRes.Columns[1].Cards[0]
    $blankCard = $metaRes.Columns[2].Cards[0]
    Assert-Equal $defCard.CanRename $false '默认分组不可改名'
    Assert-Equal $defCard.RenameAutomationName '' '默认分组无改名自动化名'
    Assert-Equal $defCard.CountText '2 项' '默认分组 CountText 正确'
    Assert-Equal $devCard.CanRename $true '命名分组可改名'
    Assert-Equal $devCard.RenameAutomationName '重命名分组：研发项目' '命名分组自动化名契约正确'
    Assert-Equal $devCard.CountText '3 项' '命名分组 CountText 正确'
    Assert-Equal $blankCard.GroupName $defaultName '空白组名归一为默认分组'
    Assert-Equal $blankCard.CanRename $false '空白归一分组不可改名'

    # ==================== 测试 5：行模型字段、奇偶行、ToolTip 与移动禁用 ====================
    $it0 = New-Link 'r0' 'GitHub' 'https://github.com/org/repo' '研发项目' '代码托管'
    $it1 = New-Link 'r1' 'Docs' 'https://docs.example.com/guide' '研发项目' '   '
    $it2 = New-Link 'r2' 'CI' 'https://ci.example.com/' '研发项目' ''
    $rowSections = New-SectionList @(
        (New-Section '研发项目' @($it0, $it1, $it2)),
        (New-Section '单条组' @((New-Link 's0' 'Solo' 'https://solo.example/' '单条组')))
    )
    $unfiltered = [Workbench.Links.LinkLayoutPlanner]::Build($rowSections, 2, $false)
    $rows3 = $unfiltered.Columns[0].Cards[0].Rows
    $rows1 = $unfiltered.Columns[1].Cards[0].Rows
    Assert-Equal $rows3[0].IsAlternateRow $false '第 0 行 IsAlternateRow=False'
    Assert-Equal $rows3[1].IsAlternateRow $true '第 1 行 IsAlternateRow=True'
    Assert-Equal $rows3[2].IsAlternateRow $false '第 2 行 IsAlternateRow=False'
    Assert-Equal $rows3[0].CanMoveUp $false '未过滤首行不可上移'
    Assert-Equal $rows3[0].CanMoveDown $true '未过滤首行可下移'
    Assert-Equal $rows3[1].CanMoveUp $true '未过滤中行可上移'
    Assert-Equal $rows3[1].CanMoveDown $true '未过滤中行可下移'
    Assert-Equal $rows3[2].CanMoveUp $true '未过滤末行可上移'
    Assert-Equal $rows3[2].CanMoveDown $false '未过滤末行不可下移'
    Assert-Equal $rows1[0].CanMoveUp $false '单条组不可上移'
    Assert-Equal $rows1[0].CanMoveDown $false '单条组不可下移'

    Assert-Equal $rows3[0].HasNote $true '有备注行 HasNote=True'
    Assert-Equal $rows3[0].ToolTipText "GitHub`r`nhttps://github.com/org/repo`r`n代码托管" '有备注行 ToolTip 包含三行'
    Assert-Equal $rows3[1].HasNote $false '空白备注行 HasNote=False'
    Assert-Equal $rows3[1].ToolTipText "Docs`r`nhttps://docs.example.com/guide" '无有效备注行 ToolTip 仅两行'
    Assert-Equal $rows3[0].DisplayHost $it0.DisplayHost 'DisplayHost 与 LinkItem 一致'
    Assert-Equal $rows3[0].DisplayGroup $it0.DisplayGroup 'DisplayGroup 与 LinkItem 一致'
    Assert-Equal $rows3[0].Monogram $it0.Monogram 'Monogram 与 LinkItem 一致'

    $filtered = [Workbench.Links.LinkLayoutPlanner]::Build($rowSections, 2, $true)
    $fRows3 = $filtered.Columns[0].Cards[0].Rows
    for ($i = 0; $i -lt 3; $i++) {
        Assert-Equal $fRows3[$i].CanMoveUp $false "搜索态第 $i 行禁用上移"
        Assert-Equal $fRows3[$i].CanMoveDown $false "搜索态第 $i 行禁用下移"
    }

    # ==================== 测试 6：Signature 稳定性与防碰撞 ====================
    $twoAt2 = [Workbench.Links.LinkLayoutPlanner]::Build($twoSections, 2, $false)
    Assert-Equal $twoAt2.Signature $twoAt3.Signature '2 组在 availableColumns=2 与 3 下 ActualColumns 相同，Signature 必须一致'

    $tieAt2 = [Workbench.Links.LinkLayoutPlanner]::Build($tieSections, 2, $false)
    Assert-True ($tieAt2.Signature -ne $tieRes.Signature) '3 组在 ActualColumns=2 与 3 下 Signature 必须不同'

    Assert-True ($unfiltered.Signature -ne $filtered.Signature) '全量命中时未过滤态与过滤态 Signature 必须不同'

    $singleUnf = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'Solo' @((New-Link 'x' 'X' 'https://x.example/' 'Solo'))))), 2, $false)
    $singleFlt = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'Solo' @((New-Link 'x' 'X' 'https://x.example/' 'Solo'))))), 2, $true)
    Assert-True ($singleUnf.Signature -ne $singleFlt.Signature) '单条组即便 CanMoveUp/Down 全 false，过滤态与未过滤态 Signature 仍不同'

    $sameBase = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'G' @((New-Link '1' 'N' 'https://u.example/' 'G' 'Note'))))), 2, $false)
    $sameCopy = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'G' @((New-Link '1' 'N' 'https://u.example/' 'G' 'Note'))))), 2, $false)
    $diffId = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'G' @((New-Link '2' 'N' 'https://u.example/' 'G' 'Note'))))), 2, $false)
    $diffName = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'G' @((New-Link '1' 'N2' 'https://u.example/' 'G' 'Note'))))), 2, $false)
    $diffUrl = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'G' @((New-Link '1' 'N' 'https://u2.example/' 'G' 'Note'))))), 2, $false)
    $diffNote = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'G' @((New-Link '1' 'N' 'https://u.example/' 'G' 'Note2'))))), 2, $false)
    $diffGroup = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'G2' @((New-Link '1' 'N' 'https://u.example/' 'G2' 'Note'))))), 2, $false)
    $ordA = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'G' @((New-Link '1' 'A' 'https://a.example/' 'G'), (New-Link '2' 'B' 'https://b.example/' 'G'))))), 2, $false)
    $ordB = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'G' @((New-Link '2' 'B' 'https://b.example/' 'G'), (New-Link '1' 'A' 'https://a.example/' 'G'))))), 2, $false)
    Assert-Equal $sameBase.Signature $sameCopy.Signature '相同输入 Signature 稳定相等'
    Assert-True ($sameBase.Signature -ne $diffId.Signature) '变更 Id 后 Signature 改变'
    Assert-True ($sameBase.Signature -ne $diffName.Signature) '变更 Name 后 Signature 改变'
    Assert-True ($sameBase.Signature -ne $diffUrl.Signature) '变更 Url 后 Signature 改变'
    Assert-True ($sameBase.Signature -ne $diffNote.Signature) '变更 Note 后 Signature 改变'
    Assert-True ($sameBase.Signature -ne $diffGroup.Signature) '变更 GroupName 后 Signature 改变'
    Assert-True ($ordA.Signature -ne $ordB.Signature) '变更行顺序后 Signature 改变'

    $delimA = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'G' @((New-Link '1' 'a|b' 'https://u.example/' 'G' 'c'))))), 2, $false)
    $delimB = [Workbench.Links.LinkLayoutPlanner]::Build((New-SectionList @((New-Section 'G' @((New-Link '1' 'a' 'https://u.example/' 'G' 'b|c'))))), 2, $false)
    Assert-True ($delimA.Signature -ne $delimB.Signature) '长度前缀分帧杜绝分隔符碰撞'

    # ==================== 测试 7：IsContextMenuActive INPC 与 WPF STA 绑定 ====================
    $rowView = $rows3[0]
    Assert-Equal $rowView.IsContextMenuActive $false 'IsContextMenuActive 默认为 False'
    $propEvents = New-Object 'System.Collections.Generic.List[string]'
    $rowView.add_PropertyChanged([System.ComponentModel.PropertyChangedEventHandler]{
        param($s, $e) $propEvents.Add([string]$e.PropertyName)
    })

    $cb = New-Object System.Windows.Controls.CheckBox
    $cb.DataContext = $rowView
    $bind = New-Object System.Windows.Data.Binding('IsContextMenuActive')
    $bind.Mode = [System.Windows.Data.BindingMode]::OneWay
    [void]$cb.SetBinding([System.Windows.Controls.Primitives.ToggleButton]::IsCheckedProperty, $bind)
    Assert-Equal $cb.IsChecked $false 'WPF CheckBox 初始同步为 False'

    $rowView.IsContextMenuActive = $true
    Assert-Equal $propEvents.Count 1 '首次置 True 精确触发 1 次 PropertyChanged'
    Assert-Equal $propEvents[0] 'IsContextMenuActive' '通知属性名为 IsContextMenuActive'
    Assert-Equal $cb.IsChecked $true 'WPF CheckBox 绑定自动更新为 True'

    $rowView.IsContextMenuActive = $true
    Assert-Equal $propEvents.Count 1 '重复置 True 不触发冗余通知'

    $rowView.IsContextMenuActive = $false
    Assert-Equal $propEvents.Count 2 '置 False 触发第 2 次 PropertyChanged'
    Assert-Equal $cb.IsChecked $false 'WPF CheckBox 绑定自动恢复为 False'

    # ==================== 测试 8：与 LinkStore.BuildGroups 端到端串联（30 条 4 组） ====================
    $storeTmp = Join-Path ([IO.Path]::GetTempPath()) ('wb-linklayout-store-' + [guid]::NewGuid().ToString('N'))
    try {
        $store = New-Object Workbench.Links.LinkStore($storeTmp)
        $seed = New-Object 'System.Collections.Generic.List[Workbench.Links.LinkItem]'
        $groups = @('研发', '监控', '文档', '工具')
        for ($i = 0; $i -lt 30; $i++) {
            $g = $groups[$i % 4]
            [void]$seed.Add((New-Link ("id-$i") ("测试书签 $i") ("https://s$i.example.com/path") $g ("备注 $i") $i))
        }
        $e2eSectionsAll = $store.BuildGroups($seed, '')
        $e2eAll = [Workbench.Links.LinkLayoutPlanner]::Build($e2eSectionsAll, 3, $false)
        Assert-Equal $e2eAll.GroupCount 4 '端到端 30 条 4 组分组数正确'
        Assert-Equal $e2eAll.ShownCount 30 '端到端 30 条总数正确'
        Assert-Equal $e2eAll.ActualColumns 3 '端到端 3 列布局'
        $maxW = ($e2eAll.Columns | ForEach-Object { $_.EstimatedWeight } | Measure-Object -Maximum).Maximum
        $minW = ($e2eAll.Columns | ForEach-Object { $_.EstimatedWeight } | Measure-Object -Minimum).Minimum
        Assert-True (($maxW - $minW) -le 10) "端到端列权重分布均衡（min=$minW max=$maxW）"

        $e2eSectionsFiltered = $store.BuildGroups($seed, '测试书签')
        $e2eFiltered = [Workbench.Links.LinkLayoutPlanner]::Build($e2eSectionsFiltered, 3, $true)
        Assert-Equal $e2eFiltered.ShownCount 30 '搜索命中全量 30 条'
        Assert-True ($e2eAll.Signature -ne $e2eFiltered.Signature) '全量命中搜索态与未搜索态 Signature 不同'
        $anyMoveEnabled = $false
        foreach ($col in $e2eFiltered.Columns) {
            foreach ($card in $col.Cards) {
                foreach ($r in $card.Rows) {
                    if ($r.CanMoveUp -or $r.CanMoveDown) { $anyMoveEnabled = $true }
                }
            }
        }
        Assert-True (-not $anyMoveEnabled) '端到端搜索态所有条目均禁用上下移'
    } finally {
        if ([IO.Directory]::Exists($storeTmp)) { Remove-Item -LiteralPath $storeTmp -Recurse -Force }
    }

    # 确认仓库 app/lib/Workbench.Links.dll 未被本测试改动
    $repoDllHashAfter = Get-FileSha256Hex $repoLinksDll
    Assert-Equal $repoDllHashAfter $repoDllHashBefore '测试全程未改动仓库 app/lib/Workbench.Links.dll'
} catch {
    $failures.Add("EXCEPTION: $($_.Exception.Message) | $($_.ScriptStackTrace)")
} finally {
    if ($tempDir -and [IO.Directory]::Exists($tempDir)) {
        try { Remove-Item -LiteralPath $tempDir -Recurse -Force } catch { }
    }
}

if ($failures.Count -gt 0) {
    foreach ($f in $failures) { Write-Error $f }
    exit 1
}
Write-Output ("link-layout tests passed ({0} assertions)" -f $passCount)
