# SkillCore.ps1：Skill 管理工具纯逻辑（解析、导入、部署、移除、扫描、状态比对）。
# 不依赖任何 UI；可被测试脚本直接 dot-source 使用。
# Skill 身份以文件夹名为准（id），frontmatter 的 name 仅作显示名。

function Read-SkillMeta([string]$SkillDir) {
    $md = Join-Path $SkillDir 'SKILL.md'
    if (-not [System.IO.File]::Exists($md)) { return $null }
    $raw = [System.IO.File]::ReadAllText($md, [System.Text.Encoding]::UTF8)
    $name = Split-Path -Leaf $SkillDir
    $desc = ''
    $hasFront = $false
    $m = [regex]::Match($raw, '(?s)\A---\r?\n(.*?)\r?\n---')
    if ($m.Success) {
        $hasFront = $true
        foreach ($line in ($m.Groups[1].Value -split "\r?\n")) {
            $kv = [regex]::Match($line, '^\s*(name|description)\s*:\s*(.*?)\s*$')
            if (-not $kv.Success) { continue }
            $v = $kv.Groups[2].Value.Trim()
            if ($v.Length -ge 2 -and (($v.StartsWith('"') -and $v.EndsWith('"')) -or ($v.StartsWith("'") -and $v.EndsWith("'")))) {
                $v = $v.Substring(1, $v.Length - 2)
            }
            if ($kv.Groups[1].Value -eq 'name' -and $v) { $name = $v }
            if ($kv.Groups[1].Value -eq 'description') { $desc = $v }
        }
    }
    return @{ id = (Split-Path -Leaf $SkillDir); name = $name; description = $desc; dir = $SkillDir; hasFrontmatter = $hasFront }
}

function Get-SkillHash([string]$SkillDir) {
    if (-not [System.IO.Directory]::Exists($SkillDir)) { return '' }
    # 用 Get-Item 而非 Resolve-Path：后者在 8.3 短路径（如 %TEMP%）下会返回 WINDOW~1 形式，
    # 与 Get-ChildItem 返回的长路径前缀不一致，导致相对路径切片错位、同一目录哈希漂移。
    $root = (Get-Item -LiteralPath $SkillDir -Force).FullName.TrimEnd('\')
    $files = @(Get-ChildItem -LiteralPath $root -Recurse -File -Force | Where-Object { $_.FullName -notmatch '__pycache__' } | Sort-Object FullName)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $sb = New-Object System.Text.StringBuilder
        foreach ($f in $files) {
            $rel = $f.FullName.Substring($root.Length + 1).Replace('\', '/')
            $fh = [System.BitConverter]::ToString($sha.ComputeHash([System.IO.File]::ReadAllBytes($f.FullName))).Replace('-', '').ToLowerInvariant()
            [void]$sb.AppendLine($rel + ':' + $fh)
        }
        return ([System.BitConverter]::ToString($sha.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($sb.ToString())))).Replace('-', '').ToLowerInvariant()
    } finally { $sha.Dispose() }
}

function Copy-SmSkillDir([string]$Src, [string]$Dest) {
    [void][System.IO.Directory]::CreateDirectory($Dest)
    # 同上：统一用长路径做前缀，避免短路径下相对路径切片错位导致文件复制到错误位置。
    $root = (Get-Item -LiteralPath $Src -Force).FullName.TrimEnd('\')
    $files = @(Get-ChildItem -LiteralPath $root -Recurse -File -Force | Where-Object { $_.FullName -notmatch '__pycache__' })
    foreach ($f in $files) {
        $rel = $f.FullName.Substring($root.Length + 1)
        $target = Join-Path $Dest $rel
        $parent = Split-Path -Parent $target
        if ($parent) { [void][System.IO.Directory]::CreateDirectory($parent) }
        Copy-Item -LiteralPath $f.FullName -Destination $target -Force
    }
}

function Import-SmSkill([string]$SrcDir, [string]$LibraryDir) {
    if (-not [System.IO.Directory]::Exists($SrcDir)) { return @{ Ok = $false; Code = 'NOT_FOUND'; Message = '源目录不存在。' } }
    $meta = Read-SkillMeta $SrcDir
    if ($null -eq $meta) { return @{ Ok = $false; Code = 'NO_SKILL_MD'; Message = '源目录缺少 SKILL.md，不是有效的 Skill。' } }
    $id = Split-Path -Leaf $SrcDir
    $dest = Join-Path $LibraryDir $id
    if ([System.IO.Directory]::Exists($dest)) { return @{ Ok = $false; Code = 'CONFLICT'; Message = "中央库中已存在同名 Skill：$id" } }
    Copy-SmSkillDir $SrcDir $dest
    return @{ Ok = $true; Id = $id; Dir = $dest }
}

function Get-SmLibrarySkills([string]$LibraryDir) {
    $list = @()
    if (-not [System.IO.Directory]::Exists($LibraryDir)) { return ,$list }
    foreach ($d in @(Get-ChildItem -LiteralPath $LibraryDir -Directory -Force | Sort-Object Name)) {
        $meta = Read-SkillMeta $d.FullName
        if ($null -eq $meta) { continue }
        $list += ,$meta
    }
    return ,$list
}

function Get-SmTargetSkills([string]$TargetDir, $State, [string]$Scope, [string]$TargetId, [string]$LibraryDir) {
    $list = @()
    if (-not $TargetDir -or -not [System.IO.Directory]::Exists($TargetDir)) { return ,$list }
    foreach ($d in @(Get-ChildItem -LiteralPath $TargetDir -Directory -Force | Sort-Object Name)) {
        $meta = Read-SkillMeta $d.FullName
        if ($null -eq $meta) { continue }
        $dep = Get-SmDeployment $State $meta['id'] $Scope $TargetId
        $tracked = ($null -ne $dep)
        $inLibrary = [System.IO.File]::Exists((Join-Path (Join-Path $LibraryDir $meta['id']) 'SKILL.md'))
        # drift：已部署副本与当前库内容不一致（库更新或目标被改动），需要重新部署。
        $drift = $false
        if ($tracked -and $inLibrary) {
            $drift = ((Get-SkillHash $d.FullName) -ne (Get-SkillHash (Join-Path $LibraryDir $meta['id'])))
        }
        $list += ,@{
            id = $meta['id']; name = $meta['name']; description = $meta['description']; dir = $d.FullName
            tracked = $tracked; drift = $drift; inLibrary = $inLibrary
        }
    }
    return ,$list
}

function Deploy-SmSkill([string]$LibraryDir, [string]$SkillId, [string]$TargetDir, $State, [string]$Scope, [string]$TargetId, [switch]$Force) {
    $src = Join-Path $LibraryDir $SkillId
    if (-not [System.IO.File]::Exists((Join-Path $src 'SKILL.md'))) { return @{ Ok = $false; Code = 'NOT_IN_LIBRARY'; Message = "中央库中不存在 Skill：$SkillId" } }
    if (-not $TargetDir) { return @{ Ok = $false; Code = 'NO_TARGET'; Message = '目标目录未配置。' } }
    $dest = Join-Path $TargetDir $SkillId
    if ([System.IO.Directory]::Exists($dest)) {
        $dep = Get-SmDeployment $State $SkillId $Scope $TargetId
        if ($null -eq $dep -and -not $Force) {
            return @{ Ok = $false; Code = 'TARGET_CONFLICT'; Message = "目标已存在非本工具部署的 Skill：$dest"; Path = $dest }
        }
        Remove-Item -LiteralPath $dest -Recurse -Force
    }
    Copy-SmSkillDir $src $dest
    $hash = Get-SkillHash $dest
    Set-SmDeployment $State @{
        skill = $SkillId; scope = $Scope; targetId = $TargetId; path = $dest
        hash = $hash; deployedAt = [System.DateTimeOffset]::Now.ToString('o')
    }
    return @{ Ok = $true; Path = $dest; Hash = $hash }
}

function Remove-SmSkill([string]$TargetDir, [string]$SkillId, $State, [string]$Scope, [string]$TargetId) {
    $dest = Join-Path $TargetDir $SkillId
    $existed = [System.IO.Directory]::Exists($dest)
    if ($existed) { Remove-Item -LiteralPath $dest -Recurse -Force }
    Remove-SmDeployment $State $SkillId $Scope $TargetId
    return @{ Ok = $true; Removed = $existed }
}

function Resolve-SmProjectDir($Project, $Agent) {
    if ($null -eq $Project -or $null -eq $Agent) { return $null }
    if (-not $Agent['projectSubdir']) { return $null }
    return [System.IO.Path]::Combine([string]$Project['root'], [string]$Agent['projectSubdir'])
}
