param(
    [string]$Repo = '',
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-wpf-nand-multi-folder'),
    [int]$AutoCloseSeconds = 8
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
$app = Join-Path $Repo 'app\WorkbenchWpf.ps1'
$fixtureRoot = Join-Path $Repo 'tests\wpf\fixtures'
$run = Join-Path $TempRoot ('run-' + [datetime]::Now.ToString('yyyyMMdd-HHmmss-fff'))
$state = Join-Path $run 'state'
[void][IO.Directory]::CreateDirectory($state)
$root = Join-Path $run 'input'
$die85 = Join-Path $root 'Die85\20261203_1000'
$die12 = Join-Path $root 'Die12\20261203_1200'
[void][IO.Directory]::CreateDirectory($die85)
[void][IO.Directory]::CreateDirectory($die12)
$sessionA = Join-Path $die85 'session100000.dat'
$sessionB = Join-Path $die12 'session120000.dat'
Copy-Item (Join-Path $fixtureRoot 'session100000.dat') $sessionA
Copy-Item (Join-Path $fixtureRoot 'multi-session120000.dat') $sessionB
Copy-Item (Join-Path $fixtureRoot 'QA PE Single.json') (Join-Path $root 'QA PE Single.json')
$scanDir = Join-Path $run 'scan-input'
$scanNested = Join-Path $scanDir 'nested'
[void][IO.Directory]::CreateDirectory($scanNested)
Copy-Item (Join-Path $fixtureRoot 'session100000.dat') (Join-Path $scanNested 'session900000.dat')
$missingJsonSession = Join-Path (Join-Path $root 'Die99') 'session999999.dat'
[void][IO.Directory]::CreateDirectory((Split-Path $missingJsonSession))
@('<Script>missing-plan.json','<Die>99','[20261203-120000]program_0001 <block>1') | Set-Content -Encoding UTF8 $missingJsonSession
$badSession = Join-Path (Join-Path $root 'Die98') 'sessionbad.dat'
[void][IO.Directory]::CreateDirectory((Split-Path $badSession))
[IO.File]::WriteAllText((Join-Path (Split-Path $badSession) 'bad-plan.json'), '{broken json', (New-Object Text.UTF8Encoding($false)))
@('<Script>bad-plan.json','<Die>98','[not a valid session') | Set-Content -Encoding UTF8 $badSession
$marker = Join-Path $run 'marker.json'
$diag = Join-Path $run 'diag.log'
$log = Join-Path $run 'stdout.log'
$env:PERSONAL_WORKBENCH_STATE_DIR = $state
$env:WB_NAND_MULTI_TEST = $run
$env:WB_TEST_AUTO_CLOSE = [string]$AutoCloseSeconds
$proc = Start-Process powershell.exe -ArgumentList @('-NoProfile','-STA','-ExecutionPolicy','Bypass','-File',$app,'-AutoCloseSeconds',[string]$AutoCloseSeconds,'-MarkerPath',$marker) -PassThru -RedirectStandardOutput $log -RedirectStandardError ($log + '.err')
$deadline = [datetime]::Now.AddSeconds(90)
while (-not (Test-Path $marker) -and -not $proc.HasExited -and [datetime]::Now -lt $deadline) { Start-Sleep -Milliseconds 250; $proc.Refresh() }
if (-not (Test-Path $marker)) { if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force }; throw "NAND 专项测试未生成 marker；证据目录：$run" }
$result = Get-Content -Raw -Encoding UTF8 $marker | ConvertFrom-Json
if ($result.NandMultiChecks -and $result.NandMultiChecks.Failed -eq 0) { Write-Output "NAND multi-folder PASS $($result.NandMultiChecks.Passed)/$($result.NandMultiChecks.Total) evidence=$run"; exit 0 }
Write-Output "NAND multi-folder FAIL evidence=$run"
if ($result.NandMultiChecks) { $result.NandMultiChecks.Checks | Where-Object { -not $_.Pass } | Format-Table -AutoSize | Out-String | Write-Output }
exit 1
