# SkillStore.ps1：Skill 管理工具本地状态（设置、Agent、项目、部署记录）的读写与查询。
# 状态目录默认工具目录下的 data 子目录，可用环境变量 SM_STATE_DIR 覆盖（测试用）。
# 合同仿主工作台 TaskStore.ps1：JSON + 备份恢复 + 临时文件原子替换 + UTF-8 无 BOM 写入。

$script:SmToolRoot = $PSScriptRoot

function Get-SmStateDir {
    if ($env:SM_STATE_DIR) { return $env:SM_STATE_DIR }
    return (Join-Path $script:SmToolRoot 'data')
}

function Get-SmBuiltinAgents {
    return @(
        @{ id = 'trae-cn'; name = 'Trae CN'; builtin = $true; globalDir = '%USERPROFILE%\.trae-cn\skills'; projectSubdir = '.trae\skills'; enabled = $true },
        @{ id = 'claude-code'; name = 'Claude Code'; builtin = $true; globalDir = '%USERPROFILE%\.claude\skills'; projectSubdir = '.claude\skills'; enabled = $true },
        @{ id = 'codex'; name = 'Codex'; builtin = $true; globalDir = '%USERPROFILE%\.codex\skills'; projectSubdir = '.codex\skills'; enabled = $true },
        @{ id = 'cursor'; name = 'Cursor'; builtin = $true; globalDir = '%USERPROFILE%\.cursor\skills'; projectSubdir = '.cursor\skills'; enabled = $true }
    )
}

function New-SmState {
    return @{
        schemaVersion = 1
        settings      = @{ libraryDir = $null; syncMode = 'copy' }
        agents        = (Get-SmBuiltinAgents)
        projects      = @()
        deployments   = @()
        lastUpdated   = 0
    }
}

function ConvertTo-SmHashtable($Obj) {
    if ($null -eq $Obj) { return $null }
    if ($Obj -is [System.Array]) {
        $arr = @()
        foreach ($x in $Obj) { $arr += ,(ConvertTo-SmHashtable $x) }
        return ,$arr
    }
    if ($Obj -is [pscustomobject]) {
        $h = @{}
        foreach ($p in $Obj.PSObject.Properties) { $h[$p.Name] = ConvertTo-SmHashtable $p.Value }
        return $h
    }
    return $Obj
}

function Update-SmStateDefaults($State) {
    if ($null -eq $State -or $State -isnot [hashtable]) { throw '状态文件结构不正确' }
    $fresh = New-SmState
    foreach ($k in @($fresh.Keys)) { if (-not $State.ContainsKey($k)) { $State[$k] = $fresh[$k] } }
    if ($null -eq $State['settings'] -or $State['settings'] -isnot [hashtable]) { $State['settings'] = @{ libraryDir = $null; syncMode = 'copy' } }
    foreach ($k in @($fresh['settings'].Keys)) { if (-not $State['settings'].ContainsKey($k)) { $State['settings'][$k] = $fresh['settings'][$k] } }
    if ($State['settings']['syncMode'] -ne 'copy') { $State['settings']['syncMode'] = 'copy' }
    if ($State['agents'] -isnot [System.Array]) { $State['agents'] = @() }
    # 内置 Agent 缺失时补回（保留用户已有的路径覆盖与启用状态）。
    foreach ($b in (Get-SmBuiltinAgents)) {
        $found = $false
        foreach ($a in $State['agents']) { if ($a -is [hashtable] -and $a['id'] -eq $b['id']) { $found = $true; break } }
        if (-not $found) { $State['agents'] += ,$b }
    }
    foreach ($a in $State['agents']) {
        if ($a -isnot [hashtable] -or -not $a['id'] -or -not $a['name']) { throw 'Agent 记录缺少 id 或 name' }
        foreach ($f in 'builtin', 'globalDir', 'projectSubdir', 'enabled') { if (-not $a.ContainsKey($f)) { $a[$f] = $null } }
        if ($null -eq $a['builtin']) { $a['builtin'] = $false }
        if ($null -eq $a['globalDir']) { $a['globalDir'] = '' }
        if ($null -eq $a['projectSubdir']) { $a['projectSubdir'] = '' }
        if ($null -eq $a['enabled']) { $a['enabled'] = $true }
    }
    if ($State['projects'] -isnot [System.Array]) { $State['projects'] = @() }
    foreach ($p in $State['projects']) {
        if ($p -isnot [hashtable] -or -not $p['id'] -or -not $p['root'] -or -not $p['agentId']) { throw '项目记录缺少 id、root 或 agentId' }
        if (-not $p.ContainsKey('name') -or $null -eq $p['name']) { $p['name'] = Split-Path -Leaf $p['root'] }
    }
    if ($State['deployments'] -isnot [System.Array]) { $State['deployments'] = @() }
    foreach ($d in $State['deployments']) {
        if ($d -isnot [hashtable] -or -not $d['skill'] -or -not $d['scope'] -or -not $d['targetId'] -or -not $d['path']) { throw '部署记录缺少 skill、scope、targetId 或 path' }
        foreach ($f in 'hash', 'deployedAt') { if (-not $d.ContainsKey($f)) { $d[$f] = $null } }
    }
    return $State
}

function Load-SmState([string]$Dir) {
    $errors = @()
    foreach ($cand in @(@{ File = (Join-Path $Dir 'state.json'); Backup = $false }, @{ File = (Join-Path $Dir 'state.backup.json'); Backup = $true })) {
        $p = $cand.File
        if (-not [System.IO.File]::Exists($p)) { continue }
        try {
            $raw = [System.IO.File]::ReadAllText($p, [System.Text.Encoding]::UTF8)
            if ($raw.Trim() -eq '') { throw '文件为空' }
            $obj = $raw | ConvertFrom-Json
            $state = Update-SmStateDefaults (ConvertTo-SmHashtable $obj)
            return @{ State = $state; Recovered = $cand.Backup; Source = $p; Errors = $errors }
        } catch { $errors += "$p：$($_.Exception.Message)" }
    }
    return @{ State = (New-SmState); Recovered = $false; Source = $null; Errors = $errors }
}

function Save-SmState([string]$Dir, $State) {
    [void][System.IO.Directory]::CreateDirectory($Dir)
    $State['lastUpdated'] = [System.DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $main = Join-Path $Dir 'state.json'
    $tmp = Join-Path $Dir 'state.json.tmp'
    $bak = Join-Path $Dir 'state.backup.json'
    $json = ConvertTo-Json -InputObject $State -Depth 10
    [System.IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
    if ([System.IO.File]::Exists($main)) {
        try { [System.IO.File]::Replace($tmp, $main, $bak, $true) }
        catch {
            Copy-Item -LiteralPath $main -Destination $bak -Force
            [System.IO.File]::Delete($main)
        }
    }
    if ([System.IO.File]::Exists($tmp)) { [System.IO.File]::Move($tmp, $main) }
}

function Resolve-SmPath([string]$Path) {
    if (-not $Path) { return '' }
    return [Environment]::ExpandEnvironmentVariables($Path)
}

function Get-SmLibraryDir($State) {
    if ($State['settings']['libraryDir']) { return (Resolve-SmPath ([string]$State['settings']['libraryDir'])) }
    return (Join-Path $script:SmToolRoot 'library')
}

function Find-SmAgent($State, [string]$Id) {
    foreach ($a in @($State['agents'])) { if ($a['id'] -eq $Id) { return $a } }
    return $null
}

function Find-SmProject($State, [string]$Id) {
    foreach ($p in @($State['projects'])) { if ($p['id'] -eq $Id) { return $p } }
    return $null
}

function Get-SmAgentGlobalDir($Agent) {
    return (Resolve-SmPath ([string]$Agent['globalDir']))
}

function Get-SmDeployment($State, [string]$Skill, [string]$Scope, [string]$TargetId) {
    foreach ($d in @($State['deployments'])) {
        if ($d['skill'] -eq $Skill -and $d['scope'] -eq $Scope -and $d['targetId'] -eq $TargetId) { return $d }
    }
    return $null
}

function Set-SmDeployment($State, $Record) {
    $list = @()
    $replaced = $false
    foreach ($d in @($State['deployments'])) {
        if ($d['skill'] -eq $Record['skill'] -and $d['scope'] -eq $Record['scope'] -and $d['targetId'] -eq $Record['targetId']) {
            $list += ,$Record; $replaced = $true
        } else { $list += ,$d }
    }
    if (-not $replaced) { $list += ,$Record }
    $State['deployments'] = $list
}

function Remove-SmDeployment($State, [string]$Skill, [string]$Scope, [string]$TargetId) {
    $list = @()
    foreach ($d in @($State['deployments'])) {
        if (-not ($d['skill'] -eq $Skill -and $d['scope'] -eq $Scope -and $d['targetId'] -eq $TargetId)) { $list += ,$d }
    }
    $State['deployments'] = $list
}

function Get-SmSkillDeployments($State, [string]$Skill) {
    $list = @()
    foreach ($d in @($State['deployments'])) { if ($d['skill'] -eq $Skill) { $list += ,$d } }
    return ,$list
}
