# run-smoke.ps1：Skill 管理工具 WPF 冒烟测试。
# 每用例独立临时 SM_STATE_DIR + 假 Agent/项目目录，绝不触碰真实 Agent 目录。失败退出码 1。
param(
    [string]$ToolRoot = '',
    [string]$TempRoot = (Join-Path $env:TEMP 'sm-wpf-smoke'),
    [int]$AutoCloseSeconds = 2
)
$ErrorActionPreference = 'Stop'
if (-not $ToolRoot) { $ToolRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path) }
$app = Join-Path $ToolRoot 'SkillManagerWpf.ps1'
. (Join-Path $ToolRoot 'SkillStore.ps1')
$fixtures = Join-Path $ToolRoot 'tests\fixtures'
$run = Join-Path $TempRoot ('run-' + [datetime]::Now.ToString('yyyyMMdd-HHmmss'))
[void][IO.Directory]::CreateDirectory($run)
$cases = @('Library', 'Agent', 'Project', 'Settings', 'Import', 'Deploy', 'ProjectCfg', 'Recovery')
$rows = @()

function Get-ExpectedPage([string]$Case) {
    switch ($Case) {
        'Import' { return 'Library' }
        'Deploy' { return 'Agent' }
        'ProjectCfg' { return 'Project' }
        'Recovery' { return 'Settings' }
        default { return $Case }
    }
}

foreach ($case in $cases) {
    $dir = Join-Path $run $case
    $state = Join-Path $dir 'state'
    $library = Join-Path $dir 'library'
    $agentGlobal = Join-Path $dir 'agent-global'
    $proj = Join-Path $dir 'proj'
    foreach ($d in @($dir, $state, $library, $agentGlobal, $proj)) { [void][IO.Directory]::CreateDirectory($d) }

    # 种子状态：临时中央库 + 自定义 smoke-agent + 假项目 smoke-project。
    $s = New-SmState
    $s['settings']['libraryDir'] = $library
    $s['agents'] += ,@{ id = 'smoke-agent'; name = 'Smoke Agent'; builtin = $false; globalDir = $agentGlobal; projectSubdir = '.trae\skills'; enabled = $true }
    $s['projects'] += ,@{ id = 'smoke-project'; name = 'Smoke Project'; root = $proj; agentId = 'smoke-agent' }
    Save-SmState $state $s

    if ($case -eq 'Agent') {
        # 外部安装（非本工具部署）的假 Skill，用于验证目标扫描与状态徽标。
        $ext = Join-Path $agentGlobal 'external-skill'
        [void][IO.Directory]::CreateDirectory($ext)
        [IO.File]::WriteAllText((Join-Path $ext 'SKILL.md'), "---`r`nname: external-skill`r`ndescription: External skill not deployed by this tool.`r`n---`r`n# external`r`n", (New-Object Text.UTF8Encoding($false)))
    }
    if ($case -eq 'Recovery') {
        Copy-Item -LiteralPath (Join-Path $state 'state.json') -Destination (Join-Path $state 'state.backup.json') -Force
        [IO.File]::WriteAllText((Join-Path $state 'state.json'), '{broken', (New-Object Text.UTF8Encoding($false)))
    }

    $marker = Join-Path $dir 'marker.json'
    $diag = Join-Path $dir 'diag.log'
    $log = Join-Path $dir 'stdout.log'
    $env:SM_STATE_DIR = $state
    $env:SM_WPF_DIAG = $diag
    $env:SM_SMOKE = $case
    & powershell.exe -NoProfile -STA -File $app -AutoCloseSeconds $AutoCloseSeconds -MarkerPath $marker *> $log # encoding-lint: allow (evidence log, never parsed)
    $exit = $LASTEXITCODE

    $fail = New-Object System.Collections.Generic.List[string]
    if ($exit -ne 0) { $fail.Add("退出码 $exit") }
    $m = $null
    if (-not [IO.File]::Exists($marker)) { $fail.Add('缺少 marker.json') }
    else {
        try { $m = [IO.File]::ReadAllText($marker, [Text.Encoding]::UTF8) | ConvertFrom-Json } catch { $fail.Add('marker JSON 无法解析') }
    }
    if ($m) {
        if ([string]$m.SmokeError -cne '') { $fail.Add('SmokeError 非空：' + $m.SmokeError) }
        if ([string]$m.ErrorLog -cne '') { $fail.Add('ErrorLog 非空：' + $m.ErrorLog) }
        if ($m.Pages -ne 4) { $fail.Add("Pages=$($m.Pages)") }
        $wantPage = Get-ExpectedPage $case
        if ([string]$m.Page -ne $wantPage) { $fail.Add("目标页 $($m.Page) != $wantPage") }
        if ($m.AgentCount -ne 5) { $fail.Add("AgentCount=$($m.AgentCount) != 5") }
        if ($m.ProjectCount -ne 1) { $fail.Add("ProjectCount=$($m.ProjectCount) != 1") }
        if ($case -eq 'Agent') {
            if ($m.AgentRows -ne 1) { $fail.Add("AgentRows=$($m.AgentRows) != 1（外部 Skill 未列出）") }
        }
        if ($case -eq 'Import') {
            if ($m.LibraryRows -ne 1) { $fail.Add("LibraryRows=$($m.LibraryRows) != 1") }
            if (-not $m.SmokeInfo.ImportFile) { $fail.Add('ImportFile 不为 true') }
            if ($m.SmokeInfo.ImportRows -ne 1) { $fail.Add("ImportRows=$($m.SmokeInfo.ImportRows) != 1") }
        }
        if ($case -eq 'Deploy') {
            if (-not $m.SmokeInfo.DeployFile) { $fail.Add('DeployFile 不为 true') }
            if ($m.SmokeInfo.DeployCount -ne 1) { $fail.Add("DeployCount=$($m.SmokeInfo.DeployCount) != 1") }
            if ($m.SmokeInfo.DeployLibCount -ne 1) { $fail.Add("DeployLibCount=$($m.SmokeInfo.DeployLibCount) != 1") }
            if ($m.AgentRows -ne 1) { $fail.Add("AgentRows=$($m.AgentRows) != 1") }
            if ($m.LibraryRows -ne 1) { $fail.Add("LibraryRows=$($m.LibraryRows) != 1") }
        }
        if ($case -eq 'ProjectCfg') {
            if (-not $m.SmokeInfo.ProjectAdded) { $fail.Add('ProjectAdded 不为 true') }
            if ($m.SmokeInfo.ProjectRowsAfterAdd -ne 1) { $fail.Add("ProjectRowsAfterAdd=$($m.SmokeInfo.ProjectRowsAfterAdd) != 1") }
            if (-not $m.SmokeInfo.ProjectRemoved) { $fail.Add('ProjectRemoved 不为 true') }
            if ($m.ProjectRows -ne 0) { $fail.Add("移除后 ProjectRows=$($m.ProjectRows) != 0") }
            if ($m.DeployCount -ne 0) { $fail.Add("移除后 DeployCount=$($m.DeployCount) != 0") }
        }
        if ($case -eq 'Recovery') {
            if (-not $m.Recovered) { $fail.Add('未标记从备份恢复') }
            if ([string]$m.Strip -notmatch '备份') { $fail.Add('顶部未提示备份恢复：' + $m.Strip) }
        }
    }
    $rows += [pscustomobject]@{ Case = $case; ExitCode = $exit; Passed = ($fail.Count -eq 0); Failures = @($fail.ToArray()); Marker = $m; Directory = $dir }
}
$resultsPath = Join-Path $run 'results.json'
[IO.File]::WriteAllText($resultsPath, (ConvertTo-Json -InputObject $rows -Depth 8), (New-Object Text.UTF8Encoding($false)))
"Skill manager WPF smoke evidence: $run"
$rows | ForEach-Object { [pscustomobject]@{ Case = $_.Case; Exit = $_.ExitCode; Passed = $_.Passed; Failures = ($_.Failures -join '；'); Page = $_.Marker.Page; Form = $_.Marker.Form } } | Format-Table -AutoSize
$failed = @($rows | Where-Object { -not $_.Passed }).Count
"FAILED=$failed"
if ($failed -gt 0) { exit 1 }
