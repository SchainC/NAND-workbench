# run-logic-tests.ps1：Skill 管理工具纯逻辑测试（无 UI）。
# 全部在临时目录内进行，绝不触碰真实 Agent 目录。失败退出码 1。
param(
    [string]$TempRoot = (Join-Path $env:TEMP 'sm-logic')
)
$ErrorActionPreference = 'Stop'
$ToolRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
. (Join-Path $ToolRoot 'SkillStore.ps1')
. (Join-Path $ToolRoot 'SkillCore.ps1')
$run = Join-Path $TempRoot ('run-' + [datetime]::Now.ToString('yyyyMMdd-HHmmss'))
[void][IO.Directory]::CreateDirectory($run)
$fixtures = Join-Path $ToolRoot 'tests\fixtures'
$script:Rows = @()

function Assert([bool]$Cond, [string]$Msg) { if (-not $Cond) { throw $Msg } }
function Run-Case([string]$Name, [scriptblock]$Body) {
    $fail = @()
    try { & $Body } catch { $fail += $_.Exception.Message }
    $script:Rows += [pscustomobject]@{ Case = $Name; Passed = ($fail.Count -eq 0); Failures = @($fail) }
}
function New-TestDir([string]$Name) {
    $p = Join-Path $run $Name
    [void][IO.Directory]::CreateDirectory($p)
    return $p
}

# 1. frontmatter 解析
Run-Case 'frontmatter' {
    $m = Read-SkillMeta (Join-Path $fixtures 'hello-skill')
    Assert ($null -ne $m) 'hello-skill 元数据为空'
    Assert ($m['name'] -eq 'hello-skill') "name 解析错误：$($m['name'])"
    Assert ($m['description'] -match 'tiny test skill') 'description 解析错误'
    Assert ($m['hasFrontmatter']) 'hasFrontmatter 应为 true'
    $m2 = Read-SkillMeta (Join-Path $fixtures 'second-skill')
    Assert ($m2['name'] -eq 'second-skill') '带引号 name 解析错误'
    Assert ($m2['description'] -eq 'Second fake skill used to test multi-select import and deploy.') '带引号 description 解析错误'
    $noFront = New-TestDir 'case1-nofront'
    [IO.File]::WriteAllText((Join-Path $noFront 'SKILL.md'), "# 无 frontmatter`r`n正文", (New-Object Text.UTF8Encoding($false)))
    $m3 = Read-SkillMeta $noFront
    Assert ($m3['name'] -eq 'case1-nofront') '无 frontmatter 时 name 应回退为文件夹名'
    Assert ($m3['description'] -eq '') '无 frontmatter 时 description 应为空'
    Assert (-not $m3['hasFrontmatter']) 'hasFrontmatter 应为 false'
    $empty = New-TestDir 'case1-empty'
    Assert ($null -eq (Read-SkillMeta $empty)) '无 SKILL.md 应返回 null'
}

# 2. 导入入库
Run-Case 'import' {
    $lib = New-TestDir 'case2-lib'
    $r = Import-SmSkill (Join-Path $fixtures 'hello-skill') $lib
    Assert ($r['Ok']) "导入失败：$($r['Message'])"
    Assert ([IO.File]::Exists((Join-Path $lib 'hello-skill\SKILL.md'))) '导入后 SKILL.md 缺失'
    $srcPyc = New-TestDir 'case2-pyc-skill'
    Copy-Item (Join-Path $fixtures 'hello-skill\SKILL.md') (Join-Path $srcPyc 'SKILL.md')
    [void][IO.Directory]::CreateDirectory((Join-Path $srcPyc 'scripts\__pycache__'))
    [IO.File]::WriteAllText((Join-Path $srcPyc 'scripts\plot.py'), 'print(1)')
    [IO.File]::WriteAllText((Join-Path $srcPyc 'scripts\__pycache__\plot.pyc'), 'junk')
    $r2 = Import-SmSkill $srcPyc $lib
    Assert ($r2['Ok']) 'pyc-skill 导入失败'
    Assert ([IO.File]::Exists((Join-Path $lib 'case2-pyc-skill\scripts\plot.py'))) '附属脚本未复制'
    Assert (-not [IO.Directory]::Exists((Join-Path $lib 'case2-pyc-skill\scripts\__pycache__'))) '__pycache__ 未被排除'
    $r3 = Import-SmSkill (Join-Path $fixtures 'hello-skill') $lib
    Assert (-not $r3['Ok'] -and $r3['Code'] -eq 'CONFLICT') '同名导入应返回 CONFLICT'
    $r4 = Import-SmSkill (New-TestDir 'case2-noskill') $lib
    Assert (-not $r4['Ok'] -and $r4['Code'] -eq 'NO_SKILL_MD') '无 SKILL.md 应拒收'
    $skills = Get-SmLibrarySkills $lib
    Assert (@($skills).Count -eq 2) "库扫描数量错误：$(@($skills).Count)"
}

# 3. 部署到假目标
Run-Case 'deploy' {
    $lib = New-TestDir 'case3-lib'
    [void](Import-SmSkill (Join-Path $fixtures 'hello-skill') $lib)
    $agentDir = New-TestDir 'case3-agent'
    $state = New-SmState
    $r = Deploy-SmSkill $lib 'hello-skill' $agentDir $state 'agent' 'test-agent'
    Assert ($r['Ok']) "部署失败：$($r['Message'])"
    Assert ([IO.File]::Exists((Join-Path $agentDir 'hello-skill\SKILL.md'))) '目标 SKILL.md 缺失'
    Assert ($r['Hash'] -eq (Get-SkillHash (Join-Path $agentDir 'hello-skill'))) '部署哈希与目标内容不一致'
    $dep = Get-SmDeployment $state 'hello-skill' 'agent' 'test-agent'
    Assert ($null -ne $dep) 'deployment 记录缺失'
    Assert ($dep['path'] -eq (Join-Path $agentDir 'hello-skill')) 'deployment path 错误'
    $stateDir = New-TestDir 'case3-state'
    Save-SmState $stateDir $state
    $load = Load-SmState $stateDir
    Assert ($null -ne (Get-SmDeployment $load['State'] 'hello-skill' 'agent' 'test-agent')) '状态保存后 deployment 丢失'
}

# 4. 内容漂移与更新
Run-Case 'drift-update' {
    $lib = New-TestDir 'case4-lib'
    [void](Import-SmSkill (Join-Path $fixtures 'hello-skill') $lib)
    $agentDir = New-TestDir 'case4-agent'
    $state = New-SmState
    [void](Deploy-SmSkill $lib 'hello-skill' $agentDir $state 'agent' 'test-agent')
    [IO.File]::AppendAllText((Join-Path $lib 'hello-skill\SKILL.md'), "`r`nupdated line")
    $scan = Get-SmTargetSkills $agentDir $state 'agent' 'test-agent' $lib
    Assert (@($scan).Count -eq 1) '漂移扫描数量错误'
    Assert ($scan[0]['drift']) '库内容修改后应检出 drift'
    $r = Deploy-SmSkill $lib 'hello-skill' $agentDir $state 'agent' 'test-agent'
    Assert ($r['Ok']) '更新部署失败'
    $scan2 = Get-SmTargetSkills $agentDir $state 'agent' 'test-agent' $lib
    Assert (-not $scan2[0]['drift']) '更新后 drift 应消除'
    Assert ((Get-Content (Join-Path $agentDir 'hello-skill\SKILL.md') -Raw -Encoding UTF8) -match 'updated line') '目标内容未更新'
}

# 5. 非 tracked 目标冲突
Run-Case 'target-conflict' {
    $lib = New-TestDir 'case5-lib'
    [void](Import-SmSkill (Join-Path $fixtures 'hello-skill') $lib)
    $agentDir = New-TestDir 'case5-agent'
    $ext = Join-Path $agentDir 'hello-skill'
    [void][IO.Directory]::CreateDirectory($ext)
    [IO.File]::WriteAllText((Join-Path $ext 'SKILL.md'), "---`r`nname: hello-skill`r`ndescription: external`r`n---`r`nexternal body")
    $state = New-SmState
    $r = Deploy-SmSkill $lib 'hello-skill' $agentDir $state 'agent' 'test-agent'
    Assert (-not $r['Ok'] -and $r['Code'] -eq 'TARGET_CONFLICT') '外部同名目录应返回 TARGET_CONFLICT'
    Assert ((Get-Content (Join-Path $ext 'SKILL.md') -Raw -Encoding UTF8) -match 'external body') '冲突时不应改动外部内容'
    $r2 = Deploy-SmSkill $lib 'hello-skill' $agentDir $state 'agent' 'test-agent' -Force
    Assert ($r2['Ok']) 'Force 覆盖失败'
    Assert ((Get-Content (Join-Path $ext 'SKILL.md') -Raw -Encoding UTF8) -match 'tiny test skill') 'Force 后内容应为库版本'
}

# 6. 移除部署
Run-Case 'remove' {
    $lib = New-TestDir 'case6-lib'
    [void](Import-SmSkill (Join-Path $fixtures 'hello-skill') $lib)
    $agentDir = New-TestDir 'case6-agent'
    $state = New-SmState
    [void](Deploy-SmSkill $lib 'hello-skill' $agentDir $state 'agent' 'test-agent')
    $r = Remove-SmSkill $agentDir 'hello-skill' $state 'agent' 'test-agent'
    Assert ($r['Ok'] -and $r['Removed']) '移除应成功且 Removed=true'
    Assert (-not [IO.Directory]::Exists((Join-Path $agentDir 'hello-skill'))) '目标目录未删除'
    Assert ($null -eq (Get-SmDeployment $state 'hello-skill' 'agent' 'test-agent')) 'deployment 记录未删除'
    Assert ([IO.Directory]::Exists((Join-Path $lib 'hello-skill'))) '移除部署不应影响中央库'
    $r2 = Remove-SmSkill $agentDir 'hello-skill' $state 'agent' 'test-agent'
    Assert ($r2['Ok'] -and -not $r2['Removed']) '重复移除应 Removed=false'
}

# 7. 项目目录解析
Run-Case 'project-dir' {
    $state = New-SmState
    $agent = Find-SmAgent $state 'trae-cn'
    $proj = @{ id = 'p1'; name = '测试项目'; root = 'X:\proj'; agentId = 'trae-cn' }
    $dir = Resolve-SmProjectDir $proj $agent
    Assert ($dir -eq 'X:\proj\.trae\skills') "项目目录解析错误：$dir"
    $custom = @{ id = 'c1'; name = '自定义'; builtin = $false; globalDir = 'X:\g'; projectSubdir = ''; enabled = $true }
    Assert ($null -eq (Resolve-SmProjectDir $proj $custom)) 'projectSubdir 为空应返回 null'
}

# 8. 目标扫描含外部 Skill
Run-Case 'target-scan' {
    $lib = New-TestDir 'case8-lib'
    [void](Import-SmSkill (Join-Path $fixtures 'hello-skill') $lib)
    $agentDir = New-TestDir 'case8-agent'
    $state = New-SmState
    [void](Deploy-SmSkill $lib 'hello-skill' $agentDir $state 'agent' 'test-agent')
    $ext = Join-Path $agentDir 'external-skill'
    [void][IO.Directory]::CreateDirectory($ext)
    [IO.File]::WriteAllText((Join-Path $ext 'SKILL.md'), "---`r`nname: external-skill`r`ndescription: ext`r`n---`r`nbody")
    $scan = Get-SmTargetSkills $agentDir $state 'agent' 'test-agent' $lib
    Assert (@($scan).Count -eq 2) "扫描数量错误：$(@($scan).Count)"
    $h = @($scan | Where-Object { $_['id'] -eq 'hello-skill' })[0]
    $e = @($scan | Where-Object { $_['id'] -eq 'external-skill' })[0]
    Assert ($h['tracked'] -and $h['inLibrary'] -and -not $h['drift']) 'hello-skill 标注错误'
    Assert (-not $e['tracked'] -and -not $e['inLibrary']) 'external-skill 标注错误'
    $missing = Get-SmTargetSkills (Join-Path $run 'case8-not-exist') $state 'agent' 'test-agent' $lib
    Assert (@($missing).Count -eq 0) '不存在的目录应返回空列表'
}

# 9. 状态往返与备份恢复
Run-Case 'state-recovery' {
    $stateDir = New-TestDir 'case9-state'
    $env:SM_STATE_DIR = $stateDir
    Assert ((Get-SmStateDir) -eq $stateDir) 'SM_STATE_DIR 覆盖未生效'
    $s = New-SmState
    $s['agents'] += ,@{ id = 'custom-x'; name = '自定义X'; builtin = $false; globalDir = 'X:\custom'; projectSubdir = '.x\skills'; enabled = $true }
    $s['projects'] += ,@{ id = 'p9'; name = '项目9'; root = 'X:\p9'; agentId = 'trae-cn' }
    Set-SmDeployment $s @{ skill = 'hello-skill'; scope = 'project'; targetId = 'p9'; path = 'X:\p9\.trae\skills\hello-skill'; hash = 'abc'; deployedAt = '2026-01-01T00:00:00+08:00' }
    Save-SmState $stateDir $s
    $s['projects'][0]['name'] = '项目9改'
    Save-SmState $stateDir $s
    $load = Load-SmState $stateDir
    Assert (-not $load['Recovered']) '正常读取不应标记 Recovered'
    Assert ($load['State']['projects'][0]['name'] -eq '项目9改') '往返后项目名不一致'
    Assert ($null -ne (Find-SmAgent $load['State'] 'custom-x')) '自定义 Agent 丢失'
    Assert ($null -ne (Get-SmDeployment $load['State'] 'hello-skill' 'project' 'p9')) 'deployment 丢失'
    [IO.File]::WriteAllText((Join-Path $stateDir 'state.json'), '{broken', (New-Object Text.UTF8Encoding($false)))
    $load2 = Load-SmState $stateDir
    Assert ($load2['Recovered']) '主文件损坏应从备份恢复'
    Assert ($load2['State']['projects'][0]['name'] -eq '项目9') '备份内容应为上一次保存'
    $env:SM_STATE_DIR = $null
}

# 10. Agent 覆盖与自定义增删、内置补回
Run-Case 'agent-manage' {
    $s = New-SmState
    $a = Find-SmAgent $s 'trae-cn'
    $a['globalDir'] = 'X:\override\skills'
    Assert ((Get-SmAgentGlobalDir $a) -eq 'X:\override\skills') '路径覆盖未生效'
    $b = Find-SmAgent $s 'claude-code'
    Assert ((Get-SmAgentGlobalDir $b) -eq (Join-Path $env:USERPROFILE '.claude\skills')) '环境变量展开错误'
    $s['agents'] = @($s['agents'] | Where-Object { $_['id'] -ne 'trae-cn' })
    $s2 = Update-SmStateDefaults $s
    Assert ($null -ne (Find-SmAgent $s2 'trae-cn')) '缺失的内置 Agent 应补回'
    $s2['settings']['libraryDir'] = 'X:\lib'
    Assert ((Get-SmLibraryDir $s2) -eq 'X:\lib') 'libraryDir 覆盖未生效'
    $s2['settings']['libraryDir'] = $null
    Assert ((Get-SmLibraryDir $s2) -eq (Join-Path $ToolRoot 'library')) '默认库目录错误'
}

$resultsPath = Join-Path $run 'results.json'
[IO.File]::WriteAllText($resultsPath, (ConvertTo-Json -InputObject $script:Rows -Depth 8), (New-Object Text.UTF8Encoding($false)))
"Logic test evidence: $run"
$script:Rows | ForEach-Object { [pscustomobject]@{ Case = $_.Case; Passed = $_.Passed; Failures = ($_.Failures -join '；') } } | Format-Table -AutoSize
$failed = @($script:Rows | Where-Object { -not $_.Passed }).Count
"FAILED=$failed"
if ($failed -gt 0) { exit 1 }
