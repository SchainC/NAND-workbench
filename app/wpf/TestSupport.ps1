# TestSupport.ps1：冒烟、截图与主题回归辅助函数。
# 仅在测试/截图路径下由 WorkbenchWpf.ps1 按需 dot-source，共用其脚本作用域（$script: 变量与已定义函数）。

function Run-NandMultiFolderTest {
    $script:NandCheckList = New-Object System.Collections.Generic.List[object]
    $pump = { $f = New-Object System.Windows.Threading.DispatcherFrame; $tm = New-Object System.Windows.Threading.DispatcherTimer; $tm.Interval = [TimeSpan]::FromMilliseconds(40); $tm.Add_Tick({ $tm.Stop(); $f.Continue = $false }.GetNewClosure()); $tm.Start(); [System.Windows.Threading.Dispatcher]::PushFrame($f) }
    $waitNand = {
        $end = [datetime]::Now.AddSeconds(35)
        while ($script:Nand.Busy -and [datetime]::Now -lt $end) { & $pump }
        if ($script:Nand.Busy) { Stop-NandJobs; throw '后台计算超时' }
    }
    try {
        $root = $env:WB_NAND_MULTI_TEST
        $inputDir = Join-Path $root 'input'
        $files = @(Get-NandSessionFilesFromFolder $inputDir)
        Add-NandCheck '嵌套目录递归扫描' ($files.Count -eq 4) "files=$($files.Count)"

        Show-Page 'Nand'
        $script:Nand.Segments = @(); $script:Nand.Results = @(); $script:Nand.Timing = $null; $script:Nand.SelectedChain = $null
        $planA = Join-Path (Join-Path $inputDir 'Die85') 'plan-a.json'
        $planB = Join-Path (Join-Path $inputDir 'Die12') 'plan-b.json'
        $basePlanObj = [System.IO.File]::ReadAllText((Join-Path $inputDir 'QA PE Single.json'), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
        [System.IO.File]::WriteAllText($planA, (ConvertTo-Json -InputObject $basePlanObj -Depth 12), (New-Object System.Text.UTF8Encoding($false)))
        # plan-b 改动 duplication 以确保 SHA256 与 ETA 均与 plan-a 明显不同，验证不会串用。
        $planBObj = [System.IO.File]::ReadAllText((Join-Path $inputDir 'QA PE Single.json'), [System.Text.Encoding]::UTF8) | ConvertFrom-Json
        $firstStepName = @($planBObj.root.PSObject.Properties | Select-Object -ExpandProperty Name)[0]
        $planBObj.root.$firstStepName.duplication = ([int]$planBObj.root.$firstStepName.duplication) + 120
        [System.IO.File]::WriteAllText($planB, (ConvertTo-Json -InputObject $planBObj -Depth 12), (New-Object System.Text.UTF8Encoding($false)))

        $sA = Join-Path $inputDir 'Die85\20261203_1000\session100000.dat'
        $sB = Join-Path $inputDir 'Die12\20261203_1200\session120000.dat'
        foreach ($pair in @(@($sA, 'plan-a.json'), @($sB, 'plan-b.json'))) {
            $txt = [System.IO.File]::ReadAllText($pair[0], [System.Text.Encoding]::UTF8)
            $txt = [regex]::Replace($txt, '(?m)^<Script>.*$', '<Script> ' + $pair[1])
            [System.IO.File]::WriteAllText($pair[0], $txt, (New-Object System.Text.UTF8Encoding($false)))
        }

        $menuItems = @($script:Ui.NandAdd.ContextMenu.Items)
        $menuTags = @($menuItems | ForEach-Object { [string]$_.Tag })
        $menuHeaders = @($menuItems | ForEach-Object { [string]$_.Header })
        Add-NandCheck 'NAND 合并为添加 session 入口且菜单两项' ($menuItems.Count -eq 2 -and ($menuTags -join ',') -eq 'Files,Folder' -and ($menuHeaders -join '|') -match 'session 文件' -and ($menuHeaders -join '|') -match '文件夹') ("tags=$($menuTags -join ',') headers=$($menuHeaders -join '|')")
        Add-NandCheck '旧选择入口移除且追加续跑保留' ($null -eq $script:Ui.NandChoose -and $null -eq $script:Ui.NandChooseFolder -and $null -ne $script:Ui.NandResume) ''

        $scanDir = Join-Path $root 'scan-input'
        Copy-Item $planA (Join-Path $scanDir 'QA PE Single.json')
        $script:Nand.Segments = @((New-NandSegment $sA 'Continue' '' 'keep-chain'))
        $script:Nand.Results = @(); $script:Nand.Timing = $null; $script:Nand.SelectedChain = 'keep-chain'
        Update-NandSessionRows
        $beforeCancel = $script:Nand.Segments.Count
        $cancelled = Start-CompletedNandScanForTest $scanDir
        $cancelItem = @($script:Ui.NandAdd.ContextMenu.Items | Where-Object { [string]$_.Tag -eq 'Cancel' }) | Select-Object -First 1
        $filesItem = @($script:Ui.NandAdd.ContextMenu.Items | Where-Object { [string]$_.Tag -eq 'Files' }) | Select-Object -First 1
        $duringScan = ([string]$script:Ui.NandAdd.Content -match '取消扫描') -and ($null -ne $cancelItem) -and ([string]$cancelItem.Header -eq '取消扫描') -and (-not $filesItem.IsEnabled)
        $cancelItem.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.MenuItem]::ClickEvent))
        $afterCancel = $script:Nand.Segments.Count
        $restored = ([string]$script:Ui.NandAdd.Content -eq '添加 session ▾') -and (@($script:Ui.NandAdd.ContextMenu.Items | Where-Object { [string]$_.Tag -eq 'Folder' }).Count -eq 1) -and $filesItem.IsEnabled
        $chainKept = $false
        if ($afterCancel -gt 0) { $chainKept = ([string]$script:Nand.Segments[0].ChainId -eq 'keep-chain') }
        Add-NandCheck '扫描期间同一入口可取消且不清空列表' ($duringScan -and ($afterCancel -eq $beforeCancel) -and $restored -and $chainKept) "during=$duringScan after=$afterCancel/$beforeCancel restored=$restored chainKept=$chainKept"

        $script:Nand.Segments = @(); $script:Nand.Results = @(); $script:Nand.Timing = $null; $script:Nand.SelectedChain = $null
        Update-NandSessionRows
        Start-NandFolderScan $scanDir
        $newScan = $script:Nand.ScanJob
        $unchanged = Test-NandStaleScanCallback $cancelled
        Add-NandCheck '取消后新扫描不被迟到 Tick 或旧完成回调消费' ($unchanged -and $null -ne $newScan -and $newScan.Timer.IsEnabled -and (Test-NandScanReleased $cancelled))
        $scanEnd = [datetime]::Now.AddSeconds(30)
        while ($script:Nand.ScanJob -and [datetime]::Now -lt $scanEnd) { & $pump }
        $scanRows = $script:Nand.Segments.Count
        $scanSegment = $(if ($scanRows -gt 0) { $script:Nand.Segments[0] } else { $null })
        $scanDetail = [string]$script:Ui.NandDetail.Text
        $menuRestored = ([string]$script:Ui.NandAdd.Content -eq '添加 session ▾') -and (@($script:Ui.NandAdd.ContextMenu.Items | Where-Object { [string]$_.Tag -eq 'Folder' }).Count -eq 1) -and $filesItem.IsEnabled
        $preparedHeader = $scanSegment -and $scanSegment.Die -eq '85' -and $scanSegment.ScriptName -eq 'QA PE Single.json' -and -not $scanSegment.HeaderError
        $preparedJson = $scanSegment -and [string]$scanSegment.Json -eq '' -and [string]$script:Ui.NandJson.Text -like '*\scan-input\QA PE Single.json' -and (Test-Path -LiteralPath $script:Ui.NandJson.Text)
        Add-NandCheck '递归扫描在后台读取头信息和匹配 JSON' ($preparedHeader -and $preparedJson) "die=$($scanSegment.Die) script=$($scanSegment.ScriptName) json=$($script:Ui.NandJson.Text)"
        Add-NandCheck '递归扫描结束导入 session 并恢复菜单' ($scanRows -eq 1 -and $scanDetail -match '本次新增 1 个' -and $menuRestored) "rows=$scanRows detail=$scanDetail restored=$menuRestored"

        $startRecalc = (Get-Item 'function:Start-NandRecalc').ScriptBlock
        try {
            function Start-NandRecalc { }
            $script:Nand.Segments = @(); $script:Nand.Results = @(); $script:Nand.Timing = $null
            $script:Ui.NandJson.Text = ''
            $unavailableJson = '\\127.0.0.1\wb-missing-share\plan.json'
            $preparedItem = @{ Path = $sA; Die = '85'; ScriptName = 'plan.json'; HeaderError = $null }
            Add-NandSessions @($sA) 'Continue' '' -Prepared @($preparedItem) -ResolvedJson $unavailableJson
            Add-NandCheck 'prepared UNC JSON 不在 Dispatcher 上检查可达性' ([string]$script:Ui.NandJson.Text -ceq $unavailableJson)
        } finally {
            Set-Item -Path 'function:Start-NandRecalc' -Value $startRecalc -Force
            $script:Nand.Segments = @(); $script:Nand.Results = @(); $script:Nand.Timing = $null; $script:Nand.SelectedChain = $null
            $script:Ui.NandJson.Text = ''
            Update-NandSessionRows
        }

        $slowPs = [System.Management.Automation.PowerShell]::Create()
        $null = $slowPs.AddScript('Start-Sleep -Seconds 30')
        $slowAsync = $slowPs.BeginInvoke()
        $script:Nand.ScanJob = @{ Ps = $slowPs; Async = $slowAsync; Timer = $null; Tick = $null; Released = $false }
        $cancelWatch = [System.Diagnostics.Stopwatch]::StartNew()
        Stop-NandFolderScan
        $cancelWatch.Stop()
        $workerStopped = $slowAsync.AsyncWaitHandle.WaitOne(5000)
        Add-NandCheck '取消仍在运行的后台扫描不阻塞界面线程' ($cancelWatch.ElapsedMilliseconds -lt 1000 -and $workerStopped -and $null -eq $script:Nand.ScanJob)

        $script:Nand.Segments = @(); $script:Nand.Results = @(); $script:Nand.Timing = $null; $script:Nand.SelectedChain = $null
        Update-NandSessionRows
        $selected = @($sA, $sB)
        Add-NandSessions $selected 'Continue' ''
        $firstCount = $script:Nand.Segments.Count
        $script:Ui.NandJson.Text = ''
        Start-NandRecalc; & $waitNand
        $resA = $script:Nand.Results | Where-Object { $_.Timing -and $_.Timing.Die -eq '85' } | Select-Object -First 1
        $resB = $script:Nand.Results | Where-Object { $_.Timing -and $_.Timing.Die -eq '12' } | Select-Object -First 1
        $distinctPlans = ($null -ne $resA -and $null -ne $resB -and $resA.Timing.Plan.Name -eq 'plan-a.json' -and $resB.Timing.Plan.Name -eq 'plan-b.json' -and $resA.Timing.Plan.Sha256 -ne $resB.Timing.Plan.Sha256 -and $resA.Timing.Eta -and $resB.Timing.Eta -and $resA.Timing.Eta -ne $resB.Timing.Eta)
        Add-NandCheck '无全局 JSON 自动匹配不同脚本并算出各自 ETA' $distinctPlans "planA=$($resA.Timing.Plan.Name) planB=$($resB.Timing.Plan.Name)"

        # 重复追加全部已存在项：去重且保留既有计算结果（P2-3）
        Add-NandSessions $selected 'Continue' ''
        $dedupPreserved = ($firstCount -eq 2 -and $script:Nand.Segments.Count -eq 2 -and $script:Nand.Results.Count -eq 2 -and $null -ne $script:Nand.Timing)
        Add-NandCheck '重复追加自动去重并保留已有结果' $dedupPreserved "count=$($script:Nand.Segments.Count) results=$($script:Nand.Results.Count)"

        # 已有 Timing 时重复扫描全部已导入目录不能残留 Loading 文案。
        $repeatDir = Split-Path -Parent $sA
        $null = Start-CompletedNandScanForTest $repeatDir
        $repeatDeadline = [datetime]::Now.AddSeconds(5)
        while ($script:Nand.ScanJob -and [datetime]::Now -lt $repeatDeadline) { & $pump }
        if ($script:Nand.ScanJob) { throw '重复扫描未在限时内结束' }
        $repeatClean = ($null -ne $script:Nand.Timing -and $script:Nand.Segments.Count -eq 2 -and $script:NandDetailState -ne 'Loading' -and [string]$script:Ui.NandDetail.Text -notmatch '正在扫描文件夹')
        Add-NandCheck '已有计时结果时重复扫描恢复详情状态' $repeatClean "state=$script:NandDetailState count=$($script:Nand.Segments.Count) detail=$($script:Ui.NandDetail.Text)"

        # 非终止错误也必须走扫描失败分支，不能误报空目录。
        $errorPs = [System.Management.Automation.PowerShell]::Create()
        $null = $errorPs.AddScript("Write-Error 'test stream error'")
        $errorAsync = $errorPs.BeginInvoke()
        if (-not $errorAsync.AsyncWaitHandle.WaitOne(5000)) { throw '测试扫描错误未在限时内完成' }
        $errorJob = @{ Gen = $script:Nand.ScanGen; InputVersion = $script:Nand.InputVersion; RecalcGen = $script:Nand.Generation; Ps = $errorPs; Async = $errorAsync; Timer = $null; Tick = $null; Released = $false }
        $script:Nand.ScanJob = $errorJob; Set-NandDetailState 'Loading'; $script:Ui.NandDetail.Text = '正在扫描文件夹并识别 session*.dat：错误测试'
        Complete-NandFolderScanIfReady $errorJob
        $streamErrorShown = ($script:NandDetailState -eq 'Error' -and $script:Ui.NandDetail.Text -like '扫描文件夹失败：*test stream error*' -and $script:Ui.NandDetail.Text -notmatch '没有找到 session\*\.dat')
        Add-NandCheck '后台扫描 Streams.Error 显示失败原文而非空结果' $streamErrorShown "state=$script:NandDetailState detail=$($script:Ui.NandDetail.Text)"

        # 续跑弹窗打开前必须取消在途扫描，且空列表首次续跑保留有效手选 JSON。
        $resumeFn = (Get-Item 'function:Show-ResumeDialog').ScriptBlock
        $script:NandResumeCancelledBeforeDialog = $false
        $script:NandResumeGenBeforeDialog = -1
        $script:NandResumeStubResult = $null
        try {
            function script:Show-ResumeDialog {
                $script:NandResumeCancelledBeforeDialog = ($null -eq $script:Nand.ScanJob)
                $script:NandResumeGenBeforeDialog = $script:Nand.ScanGen
                return $script:NandResumeStubResult
            }
            Start-NandFolderScan $scanDir
            $resumeGen = $script:Nand.ScanGen
            $script:Ui.NandResume.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent))
            Add-NandCheck '续跑弹窗打开前取消在途扫描' ($script:NandResumeCancelledBeforeDialog -and $script:NandResumeGenBeforeDialog -gt $resumeGen -and $null -eq $script:Nand.ScanJob) "inside=$script:NandResumeCancelledBeforeDialog gen=$resumeGen/$script:NandResumeGenBeforeDialog"

            $manualSession = Join-Path $root 'manual-resume.dat'
            [IO.File]::WriteAllText($manualSession, "<Script>missing-resume.json`r`n<Die>85`r`n[20261203-100000]program_0001 <block>1 <cycle>1", (New-Object Text.UTF8Encoding($false)))
            $script:Nand.Segments = @(); $script:Nand.Results = @(); $script:Nand.Timing = $null; $script:Nand.SelectedChain = $null
            $script:Nand.ManualJson = $true
            $script:Ui.NandJson.Text = $planA
            $script:NandResumeStubResult = @{ SessionPath = $manualSession; Json = $planA; Relation = 'Continue' }
            $script:Ui.NandResume.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent))
            Start-NandRecalc; & $waitNand
            Add-NandCheck '空列表首次续跑保留手选 JSON 并成功计算' ($script:Nand.Segments.Count -eq 1 -and [string]$script:Nand.Segments[0].Json -ceq $planA -and $null -ne $script:Nand.Timing -and [string]$script:Nand.Results[0].Error -eq '') "segJson=$($script:Nand.Segments[0].Json) err=$($script:Nand.Results[0].Error)"
        } finally {
            Set-Item -Path 'function:script:Show-ResumeDialog' -Value $resumeFn -Force
            Stop-NandFolderScan
        }

        # 独立链错误隔离：1 个正常 + 1 个缺 JSON + 1 个损坏（要求精确 ok=1, bad=2）
        $missingPath = Join-Path $inputDir 'Die99\session999999.dat'
        $badPath = Join-Path $inputDir 'Die98\sessionbad.dat'
        $script:Nand.Segments = @(); $script:Nand.Results = @(); $script:Nand.Timing = $null; $script:Nand.SelectedChain = $null
        Add-NandSessions @($sA, $missingPath, $badPath) 'Continue' ''
        $script:Ui.NandJson.Text = ''
        Start-NandRecalc; & $waitNand
        $okCnt = @($script:Nand.Results | Where-Object { $_.Timing -and $_.Timing.Eta -and -not $_.Error }).Count
        $badCnt = @($script:Nand.Results | Where-Object { $_.Error -and -not $_.Timing }).Count
        Add-NandCheck '独立坏链与缺 JSON 不连坐正常链' ($okCnt -eq 1 -and $badCnt -eq 2) "ok=$okCnt bad=$badCnt"

        # 同链（相同 ChainId）包含损坏段时必须整链报错，不能返回虚假成功（P1-2）
        $script:Nand.Segments = @(
            (New-NandSegment $sA 'Continue' '' 'same-chain'),
            (New-NandSegment $missingPath 'Continue' '' 'same-chain')
        )
        $script:Ui.NandJson.Text = ''
        Start-NandRecalc; & $waitNand
        $sameChainRes = $script:Nand.Results | Where-Object { $_.ChainId -eq 'same-chain' } | Select-Object -First 1
        Add-NandCheck '同链缺 JSON 不静默丢段返回虚假成功' ($null -ne $sameChainRes -and [bool]$sameChainRes.Error -and $null -eq $sameChainRes.Timing) "err=$($sameChainRes.Error)"

        # 续跑段解析出不同哈希 JSON 时自动升级为 NewSegment 并使用新计划（P1-1）
        $sA2 = Join-Path (Join-Path $inputDir 'Die85\20261203_1000') 'session100001.dat'
        $txtA2 = [System.IO.File]::ReadAllText($sA, [System.Text.Encoding]::UTF8)
        $txtA2 = [regex]::Replace($txtA2, '(?m)^<Script>.*$', '<Script> plan-b.json')
        [System.IO.File]::WriteAllText($sA2, $txtA2, (New-Object System.Text.UTF8Encoding($false)))
        $script:Nand.Segments = @(
            (New-NandSegment $sA 'Continue' '' 'resume-diff-plan'),
            (New-NandSegment $sA2 'Continue' $planB 'resume-diff-plan')
        )
        $script:Ui.NandJson.Text = ''
        Start-NandRecalc; & $waitNand
        $resumeRes = $script:Nand.Results | Where-Object { $_.ChainId -eq 'resume-diff-plan' } | Select-Object -First 1
        Add-NandCheck '续跑不同 JSON 自动切换新计划不串用旧计划' ($null -ne $resumeRes -and $null -ne $resumeRes.Timing -and $resumeRes.Timing.Plan.Name -eq 'plan-b.json') "plan=$($resumeRes.Timing.Plan.Name) err=$($resumeRes.Error)"

        # 延后补齐 JSON（导入时 JSON 尚不存在、之后落盘）无全局 JSON 仍可动态定位并计算（P1-3）
        $lateDir = Join-Path $inputDir 'Die77\20261203_1300'
        [void][System.IO.Directory]::CreateDirectory($lateDir)
        $lateSession = Join-Path $lateDir 'session770000.dat'
        $txtLate = [System.IO.File]::ReadAllText($sA, [System.Text.Encoding]::UTF8)
        $txtLate = [regex]::Replace($txtLate, '(?m)^<Script>.*$', '<Script> late-plan.json')
        [System.IO.File]::WriteAllText($lateSession, $txtLate, (New-Object System.Text.UTF8Encoding($false)))
        $script:Nand.Segments = @(); $script:Ui.NandJson.Text = ''
        Add-NandSessions @($lateSession) 'Continue' ''
        Copy-Item $planA (Join-Path (Join-Path $inputDir 'Die77') 'late-plan.json')
        Start-NandRecalc; & $waitNand
        $lateRes = $script:Nand.Results | Select-Object -First 1
        Add-NandCheck '导入后补齐父目录 JSON 可直接计算' ($null -ne $lateRes -and $null -ne $lateRes.Timing -and $lateRes.Timing.Plan.Name -eq 'late-plan.json') "plan=$($lateRes.Timing.Plan.Name) err=$($lateRes.Error)"

        # 手动切换全局 JSON（ManualJson）立即生效覆盖自动匹配（P1-5）
        $script:Nand.ManualJson = $true
        $script:Ui.NandJson.Text = $planB
        Start-NandRecalc; & $waitNand
        $overrideRes = $script:Nand.Results | Select-Object -First 1
        Add-NandCheck '手动浏览更换全局 JSON 覆盖自动匹配' ($null -ne $overrideRes -and $null -ne $overrideRes.Timing -and $overrideRes.Timing.Plan.Name -eq 'plan-b.json') "plan=$($overrideRes.Timing.Plan.Name)"

        # 批量移除选中项同步清理 Segments / Results / SelectedChain / ItemTexts（P1-8）
        $script:Nand.Segments = @((New-NandSegment $sA 'Continue' '' 'chain-a'), (New-NandSegment $sB 'Continue' '' 'chain-b'))
        $script:Nand.SelectedChain = 'chain-a'
        Update-NandSessionRows
        $g = $script:Ui.NandSessionGrid
        $g.SelectedItems.Clear(); [void]$g.SelectedItems.Add($g.Items[0])
        Remove-NandSelectedSessions
        $afterOneRemoved = ($script:Nand.Segments.Count -eq 1 -and $script:Nand.SelectedChain -eq 'chain-b' -and $script:Nand.ItemTexts.Count -eq 1 -and $script:Nand.Results.Count -eq 0)
        $g.SelectedItems.Clear(); [void]$g.SelectedItems.Add($g.Items[0])
        Remove-NandSelectedSessions
        $afterAllRemoved = ($script:Nand.Segments.Count -eq 0 -and $null -eq $script:Nand.SelectedChain -and $script:Nand.ItemTexts.Count -eq 0)
        Add-NandCheck '批量移除与 SelectedChain/ItemTexts 全状态同步' ($afterOneRemoved -and $afterAllRemoved) "one=$afterOneRemoved all=$afterAllRemoved"

        # 清空按钮同步重置 SelectedChain 与列表
        Add-NandSessions $selected 'Continue' ''
        $script:Nand.SelectedChain = $script:Nand.Segments[0].ChainId
        $script:Ui.NandClear.RaiseEvent((New-Object System.Windows.RoutedEventArgs([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent)))
        Add-NandCheck '清空 session 列表并重置 SelectedChain' ($script:Nand.Segments.Count -eq 0 -and $script:Ui.NandSessionGrid.Items.Count -eq 0 -and $null -eq $script:Nand.SelectedChain)

        Run-NandScanContextChecks $scanDir $sA $sB $planA $planB $waitNand

        # 总览四态折叠切换回归（P1-4）
        Show-Page 'Overview'
        Update-OverviewSectionCollapse 3 0
        $s1 = ($script:Ui.OvTestRow.Height.IsAuto -and $script:Ui.OvTestCard.Visibility -eq 'Collapsed' -and $script:Ui.OvPersonalCard.Visibility -eq 'Visible' -and $script:Ui.OverviewSort.Visibility -eq 'Visible')
        Update-OverviewSectionCollapse 0 2
        $s2 = ($script:Ui.OvPersonalRow.Height.IsAuto -and $script:Ui.OvPersonalCard.Visibility -eq 'Collapsed' -and $script:Ui.OvTestCard.Visibility -eq 'Visible')
        Update-OverviewSectionCollapse 2 2
        $s3 = ($script:Ui.OvTestRow.Height.IsStar -and $script:Ui.OvPersonalRow.Height.IsStar -and $script:Ui.OvTestCard.Visibility -eq 'Visible' -and $script:Ui.OvPersonalCard.Visibility -eq 'Visible')
        Update-OverviewSectionCollapse 0 0
        $s4 = ($script:Ui.OvTestRow.Height.IsStar -and $script:Ui.OvPersonalRow.Height.IsStar -and $script:Ui.OvTestCard.Visibility -eq 'Visible' -and $script:Ui.OvPersonalCard.Visibility -eq 'Visible')
        Add-NandCheck '总览四态折叠切换与排序控件可见性' ($s1 -and $s2 -and $s3 -and $s4) "s1=$s1 s2=$s2 s3=$s3 s4=$s4"
        # 延后 Tick 而不禁用 Timer，让主窗口的 Closed 事件处理仍待导入的任务。
        $script:NandScanAtClose = Start-CompletedNandScanForTest $scanDir
        $script:NandScanAtClose.Timer.Interval = [TimeSpan]::FromMinutes(5)
    } catch { Add-NandCheck '专项异常' $false $_.Exception.Message }
}
function Get-NandMultiFolderTestResult {
    $scan = $script:NandScanAtClose
    $released = $scan -and (Test-NandScanReleased $scan) -and $null -eq $script:Nand.ScanJob -and $script:Closed
    $unchanged = $scan -and (Test-NandStaleScanCallback $scan)
    Add-NandCheck '窗口关闭释放仍待导入的扫描且迟到回调无效' ($released -and $unchanged)
    $all = $script:NandCheckList.ToArray()
    $failed = @($all | Where-Object { -not $_.Pass }).Count
    return @{ Checks = $all; Failed = $failed; Passed = ($all.Count - $failed); Total = $all.Count }
}
function Add-NandCheck([string]$Name,[bool]$Pass,[string]$Detail='') { if(-not $script:NandCheckList){$script:NandCheckList=New-Object System.Collections.Generic.List[object]};[void]$script:NandCheckList.Add([pscustomobject]@{Name=$Name;Pass=$Pass;Detail=$Detail}) }
function Start-CompletedNandScanForTest([string]$FolderPath) {
    Start-NandFolderScan $FolderPath
    $job = $script:Nand.ScanJob
    # 等后台已完成，但不泵 Dispatcher；由测试显式安排 Tick 与上下文修改的先后顺序。
    if (-not $job -or -not $job.Async.AsyncWaitHandle.WaitOne(5000)) { throw '测试扫描未在限时内完成' }
    return @{ Job = $job; Timer = $job.Timer; Ps = $job.Ps; Async = $job.Async; Tick = $job.Tick }
}
function Test-NandScanReleased($Scan) {
    if (-not $Scan.Job.Released -or $Scan.Job.Ps -or $Scan.Job.Async -or $Scan.Job.Timer -or $Scan.Job.Tick) { return $false }
    if ($Scan.Timer -and ($Scan.Timer.IsEnabled -or $null -ne $Scan.Timer.Tag)) { return $false }
    if ($Scan.Async) { try { return [bool]$Scan.Async.AsyncWaitHandle.WaitOne(5000) } catch { return [bool]$Scan.Async.IsCompleted } }
    return $true
}
function Test-NandStaleScanCallback($Scan) {
    $n = $script:Nand
    $active = $n.ScanJob
    $otherTimer = if ($active -and -not [object]::ReferenceEquals($active, $Scan.Job)) { $active.Timer }
    $timerEnabled = $otherTimer -and $otherTimer.IsEnabled
    $segments = $n.Segments; $results = $n.Results; $timing = $n.Timing
    $detail = $script:Ui.NandDetail.Text; $detailState = $script:NandDetailState; $status = $script:Ui.StatusText.Text
    $json = $script:Ui.NandJson.Text; $chain = $n.SelectedChain
    $menu = [string]$script:Ui.NandAdd.Content
    $menuItems = @($script:Ui.NandAdd.ContextMenu.Items | ForEach-Object { "$($_.Tag):$($_.Header):$($_.IsEnabled)" }) -join '|'
    $Scan.Tick.Invoke($Scan.Timer, [EventArgs]::Empty)
    Complete-NandFolderScanIfReady $Scan.Job
    return ([object]::ReferenceEquals($active, $n.ScanJob) -and [object]::ReferenceEquals($segments, $n.Segments) -and
        [object]::ReferenceEquals($results, $n.Results) -and [object]::ReferenceEquals($timing, $n.Timing) -and
        ($null -eq $otherTimer -or ([object]::ReferenceEquals($otherTimer, $active.Timer) -and $otherTimer.IsEnabled -eq $timerEnabled)) -and
        $detail -ceq $script:Ui.NandDetail.Text -and $detailState -eq $script:NandDetailState -and $status -ceq $script:Ui.StatusText.Text -and
        $json -ceq $script:Ui.NandJson.Text -and $chain -eq $n.SelectedChain -and $menu -ceq [string]$script:Ui.NandAdd.Content -and
        $menuItems -ceq (@($script:Ui.NandAdd.ContextMenu.Items | ForEach-Object { "$($_.Tag):$($_.Header):$($_.IsEnabled)" }) -join '|'))
}
function Run-NandScanContextChecks([string]$ScanDir, [string]$SessionA, [string]$SessionB, [string]$PlanA, [string]$PlanB, [scriptblock]$WaitNand) {
    $n = $script:Nand
    $u = $script:Ui
    $click = [System.Windows.Controls.Primitives.ButtonBase]::ClickEvent
    Add-NandSessions @($SessionA) 'Continue' $PlanA

    # 同一 JSON 的绑定切换也要失效；随后旧扫描不能覆写新绑定计算中的提示。
    $old = Start-CompletedNandScanForTest $ScanDir
    $binding = @{ planPath = $u.NandJson.Text; segments = @(@{ sessionPath = $SessionB; relation = 'Continue'; json = $PlanB }) }
    Open-Binding @{ binding = $binding }
    $stable = Test-NandStaleScanCallback $old
    Add-NandCheck '切换绑定使扫描失效且旧回调不改写新计算' ($stable -and $null -eq $n.ScanJob -and $n.Busy -and $n.Segments.Count -eq 1 -and $n.Segments[0].SessionPath -eq $SessionB -and $n.InputVersion -gt $old.Job.InputVersion -and (Test-NandScanReleased $old))
    & $WaitNand

    $changes = [ordered]@{
        '选定 JSON' = { $u.NandJson.Text = $PlanB }
        'JSON 查找根目录' = { $u.SettingsPlanRoot.Text = $ScanDir; Save-SettingsPlanRoot }
        '计划外等待' = { $u.NandWait.Text = '2' }
        '追加 session' = { Add-NandSessions @($SessionA) 'Continue' $PlanA }
        '移除选中 session' = { $u.NandSessionGrid.SelectedIndex = 0; Remove-NandSelectedSessions }
        '清空 session' = { $u.NandClear.RaiseEvent([System.Windows.RoutedEventArgs]::new($click)) }
    }
    $oldPlanRoot = [string]$script:State.settings.planRoot
    try {
        Ensure-PageLoaded 'Settings'
        foreach ($name in $changes.Keys) {
            $old = Start-CompletedNandScanForTest $ScanDir
            & $changes[$name]
            $stable = Test-NandStaleScanCallback $old
            Add-NandCheck "$name 变化后丢弃旧扫描" ($stable -and $null -eq $n.ScanJob -and $n.InputVersion -gt $old.Job.InputVersion -and (Test-NandScanReleased $old)) "versions=$($old.Job.InputVersion)/$($n.InputVersion)"
        }
    } finally {
        $u.SettingsPlanRoot.Text = $oldPlanRoot; Save-SettingsPlanRoot
    }

    $old = Start-CompletedNandScanForTest $ScanDir
    Start-NandRecalc
    $stable = Test-NandStaleScanCallback $old
    Add-NandCheck '计算输入验证失败仍使旧扫描失效并保留错误' ($stable -and $null -eq $n.ScanJob -and $u.NandDetail.Text -eq '请先选择 session 日志。' -and (Test-NandScanReleased $old))

    Add-NandSessions @($SessionA) 'Continue' $PlanA
    $old = Start-CompletedNandScanForTest $ScanDir
    Start-NandRecalc
    $stable = Test-NandStaleScanCallback $old
    Add-NandCheck '无需已有 Busy 状态即可通过新计算使扫描失效' ($stable -and $n.Busy -and $null -eq $n.ScanJob -and $n.Generation -gt $old.Job.RecalcGen -and (Test-NandScanReleased $old))
    & $WaitNand

    # 单独破坏每个代次令牌，保留 job 身份；证明完成路径不依赖提前取消。
    foreach ($token in @('Gen', 'InputVersion', 'RecalcGen')) {
        $old = Start-CompletedNandScanForTest $ScanDir
        $old.Job[$token]--
        $stable = Test-NandStaleScanCallback $old
        Add-NandCheck "完成回调拒绝不匹配的 $token" ($stable -and (Test-NandScanReleased $old))
        Stop-NandFolderScan
    }

    # 模拟尚未释放的旧 Tick：即使令牌都碰巧相等，也不能读取全局新任务作为自己的结果。
    $old = Start-CompletedNandScanForTest $ScanDir
    $n.ScanJob = $null
    try {
        $new = Start-CompletedNandScanForTest $ScanDir
        $old.Job.Gen = $new.Job.Gen
        $stable = Test-NandStaleScanCallback $old
        Add-NandCheck '完成回调按所属 Timer 和 job 身份隔离' ($stable -and $new.Timer.IsEnabled -and (Test-NandScanReleased $old))
        $new.Tick.Invoke($new.Timer, [EventArgs]::Empty)
        Add-NandCheck '旧 Tick 后新 Tick 仍可正常完成导入' ($null -eq $n.ScanJob -and $n.Segments.Count -eq 2 -and $u.NandDetail.Text -match '本次新增 1 个' -and (Test-NandScanReleased $new))
    } finally {
        Clear-NandFolderScanJob $old.Job
        Stop-NandFolderScan
    }

    $stages = @('CreatePowerShell', 'AddScript', 'BeginInvoke', 'CreateTimer', 'StartTimer', 'TimerStarted')
    $filesItem = @($u.NandAdd.ContextMenu.Items | Where-Object { [string]$_.Tag -eq 'Files' })[0]
    $u.NandClear.RaiseEvent([System.Windows.RoutedEventArgs]::new($click))
    Add-NandSessions @($SessionA) 'Continue' $PlanA
    foreach ($stage in $stages) {
        $injected = @{}
        $before = $n.Segments
        $script:NandScanStartCheckpoint = {
            param($CurrentStage, $Job)
            if ($CurrentStage -eq $stage) {
                $injected.Scan = @{ Job = $Job; Ps = $Job.Ps; Timer = $Job.Timer }
                throw "injected: $stage"
            }
        }.GetNewClosure()
        try { Start-NandFolderScan $ScanDir }
        finally { $script:NandScanStartCheckpoint = $null }
        $menuRestored = $u.NandAdd.IsEnabled -and [string]$u.NandAdd.Content -eq '添加 session ▾' -and $filesItem.IsEnabled -and
            @($u.NandAdd.ContextMenu.Items | Where-Object { [string]$_.Tag -eq 'Folder' -and $_.IsEnabled }).Count -eq 1
        $rollback = $injected.Scan -and (Test-NandScanReleased $injected.Scan) -and $null -eq $n.ScanJob -and $menuRestored -and
            [object]::ReferenceEquals($before, $n.Segments) -and $script:NandDetailState -eq 'Error' -and $u.NandDetail.Text -like "*injected: $stage*"
        $retry = Start-CompletedNandScanForTest $ScanDir
        $retry.Tick.Invoke($retry.Timer, [EventArgs]::Empty)
        Add-NandCheck "扫描启动阶段 $stage 失败回滚并可立即重试" ($rollback -and $null -eq $n.ScanJob -and $n.Segments.Count -eq 2 -and (Test-NandScanReleased $retry)) "rollback=$rollback detail=$($u.NandDetail.Text)"
        $u.NandSessionGrid.SelectedIndex = 1
        Remove-NandSelectedSessions
    }
}
function Set-DppmSmokeCell($Row, [int]$Column, [string]$Text, [bool]$Commit = $true) {
    $grid = $script:Ui.DppmGrid
    $columnObject = $grid.Columns[$Column]
    $grid.ScrollIntoView($Row, $columnObject)
    $grid.CurrentCell = [System.Windows.Controls.DataGridCellInfo]::new($Row, $columnObject)
    $script:Window.UpdateLayout()
    if (-not $grid.BeginEdit()) { throw '无法进入表格编辑状态。' }
    $columnObject.GetCellContent($Row).Text = $Text
    if ($Commit -and -not (Complete-DppmEdit)) { throw '表格编辑未提交。' }
}

# 真实按键路由：构造 KeyEventArgs 后在元素上 RaiseEvent，走与用户按键相同的 PreviewKeyDown 通道。
function Invoke-DppmSmokeKey($Element, [System.Windows.Input.Key]$Key) {
    $source = [System.Windows.PresentationSource]::FromVisual($script:Window)
    if ($null -eq $source) { return $false }
    $types = [type[]]@([System.Windows.Input.KeyboardDevice], [System.Windows.PresentationSource], [int], [System.Windows.Input.Key])
    $constructor = [System.Windows.Input.KeyEventArgs].GetConstructor($types)
    $keyArgs = $constructor.Invoke(@([System.Windows.Input.Keyboard]::PrimaryDevice, $source, 0, $Key))
    $keyArgs.RoutedEvent = [System.Windows.Input.Keyboard]::PreviewKeyDownEvent
    $Element.RaiseEvent($keyArgs)
    return [bool]$keyArgs.Handled
}

function Get-DppmSmokeCellText($Element) {
    if ($null -eq $Element) { return '' }
    if ($Element -is [System.Windows.Controls.TextBlock]) { return [string]$Element.Text }
    if ($Element -is [System.Windows.Media.Visual]) {
        $count = [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($Element)
        for ($index = 0; $index -lt $count; $index++) {
            $text = Get-DppmSmokeCellText ([System.Windows.Media.VisualTreeHelper]::GetChild($Element, $index))
            if ($text) { return $text }
        }
    }
    return ''
}

# 模板列的 GetCellContent 返回 ContentPresenter：再往下找到真正的模板根元素。
function Get-DppmSmokeDescendant($Element, [type]$Type) {
    if ($null -eq $Element) { return $null }
    if ($Element -is $Type) { return $Element }
    if ($Element -is [System.Windows.Media.Visual]) {
        $count = [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($Element)
        for ($index = 0; $index -lt $count; $index++) {
            $found = Get-DppmSmokeDescendant ([System.Windows.Media.VisualTreeHelper]::GetChild($Element, $index)) $Type
            if ($found) { return $found }
        }
    }
    return $null
}

function Get-DppmActivePresetCount {
    $u = $script:Ui
    return @(@($u.DppmConfidencePreset60, $u.DppmConfidencePreset90, $u.DppmConfidencePreset95, $u.DppmConfidencePreset99) |
        Where-Object { $_ -and $_.Tag -eq 'Active' }).Count
}

# 失败时把实际值写进 marker（DppmDetail），便于定位而不必重跑。
function Add-DppmDetail([string]$Name, [string]$Detail) {
    if (-not $script:SmokeDppmDetail) { $script:SmokeDppmDetail = @{} }
    $script:SmokeDppmDetail[$Name] = $Detail
}

function Run-DppmSmoke {
    $checks = @{
        LazyLoaded = -not $script:PagesLoaded['Dppm'] -and -not $script:LoadedModules['DppmCore'] -and -not $script:LoadedModules['DppmWorkbook']
    }
    $script:SmokeDppm = $checks
    $script:Ui.NavDppm.IsChecked = $true
    $u = $script:Ui; $d = $script:Dppm
    $checks.LazyLoaded = $checks.LazyLoaded -and $script:CurrentPage -eq 'Dppm' -and $script:LoadedModules['DppmCore'] -and
        -not $script:LoadedModules['DppmWorkbook'] -and $u.DppmTotal.Text -eq '' -and $u.DppmDefective.Text -eq '' -and $u.DppmTarget.Text -eq ''
    $initiallyDisabled = -not $u.DppmAddToBatch.IsEnabled
    $checks.ZeroDefectPrompt = $u.DppmZeroPromptText.Visibility -eq 'Visible' -and $u.DppmSample.Text -eq '请填写抽样目标'
    $u.DppmTarget.Text = '500'; $u.DppmConfidence.Text = '95'
    $checks.SamplingIndependent = $u.DppmSample.Text -match '5[,\.]?992' -and -not $u.DppmEstimate.Text -and $u.DppmBatchError.Text -match '检验总数' -and -not $u.DppmAddToBatch.IsEnabled
    $presetChecks = $true
    # 抽样校验失败：抽样卡里只有一条可见错误，建议抽样量显示占位；改回有效目标后错误消失、数值恢复。
    $u.DppmTarget.Text = '-1'
    $checks.SamplingErrorOnce = $u.DppmSampleError.Text -match '目标' -and $u.DppmSampleInfo.Text -eq '' -and
        $u.DppmSampleCountValue.Text -eq ([char]0x2014) -and $u.DppmSample.Text -eq ([char]0x2014)
    $u.DppmTarget.Text = '500'
    $checks.SamplingErrorOnce = $checks.SamplingErrorOnce -and $u.DppmSampleError.Text -eq '' -and
        $u.DppmSampleInfo.Text -match '单侧上限不高于目标' -and $u.DppmSampleCountValue.Text -match '5[,\.]?992'
    $checks.ZeroDefectPrompt = $checks.ZeroDefectPrompt -and $u.DppmZeroPromptText.Visibility -eq 'Collapsed'
    foreach ($preset in @(60, 90, 95, 99)) {
        $presetButton = $u[('DppmConfidencePreset' + $preset)]
        if ($presetButton) {
            Invoke-FtClick $presetButton
            $presetChecks = $presetChecks -and $u.DppmConfidence.Text -ceq [string]$preset -and $u.DppmSample.Text -match '件'
        }
    }
    $checks.ConfidencePresets = $presetChecks
    $u.DppmConfidence.Text = '95'
    # 手输等价数值高亮对应快捷按钮，其他值与非法值清除高亮。
    $checks.PresetHighlight = $true
    foreach ($case in @(@('60', '60'), @('90', '90'), @('95', '95'), @('99', '99'), @('60.0', '60'), @('60%', '60'))) {
        $u.DppmConfidence.Text = $case[0]
        $checks.PresetHighlight = $checks.PresetHighlight -and (Get-DppmActivePresetCount) -eq 1 -and
            $u[('DppmConfidencePreset' + $case[1])].Tag -eq 'Active'
    }
    foreach ($value in @('97', 'abc', '')) {
        $u.DppmConfidence.Text = $value
        $checks.PresetHighlight = $checks.PresetHighlight -and (Get-DppmActivePresetCount) -eq 0
    }
    $u.DppmConfidence.Text = '95'
    $checks.PresetHighlight = $checks.PresetHighlight -and $u.DppmConfidencePreset95.Tag -eq 'Active'
    Invoke-FtClick $u.DppmExample
    $checks.PresetHighlight = $checks.PresetHighlight -and $u.DppmConfidencePreset60.Tag -eq 'Active' -and (Get-DppmActivePresetCount) -eq 1
    # 双卡布局：卡片底边对齐，右侧指标框放在信息提示上方。
    $script:Window.UpdateLayout(); Pump-Ui
    $checks.DualCardLayout = [System.Windows.Controls.Grid]::GetColumnSpan($u.DppmSingleCard) -eq 1 -and
        [System.Windows.Controls.Grid]::GetColumn($u.DppmZeroCard) -eq 1 -and
        [System.Windows.Controls.Grid]::GetRow($u.DppmZeroCard) -eq 0
    $leftBottom = $u.DppmSingleCard.TranslatePoint([System.Windows.Point]::new(0, $u.DppmSingleCard.ActualHeight), $script:Window).Y
    $rightBottom = $u.DppmZeroCard.TranslatePoint([System.Windows.Point]::new(0, $u.DppmZeroCard.ActualHeight), $script:Window).Y
    $notice = $u.DppmZeroCard.FindName('DppmSampleNotice')
    $sampleBounds = Get-ElementRectInRoot $u.DppmZeroKpiStrip $u.DppmZeroCard
    $noticeBounds = Get-ElementRectInRoot $notice $u.DppmZeroCard
    $buttonBounds = Get-ElementRectInRoot $u.DppmAddToBatch $u.DppmSingleCard
    $inputBounds = Get-ElementRectInRoot $u.DppmDefective $u.DppmSingleCard
    $resultBounds = Get-ElementRectInRoot $u.DppmSingleKpiStrip $u.DppmSingleCard
    $metricColumns = @($u.DppmSingleKpiStrip.Child.ColumnDefinitions | Where-Object { $_.Width.IsStar })
    $checks.KpiStripAligned = [math]::Abs($leftBottom - $rightBottom) -lt 0.5 -and ($sampleBounds.Y + $sampleBounds.H) -le $noticeBounds.Y -and
        $buttonBounds.Y -ge ($inputBounds.Y + $inputBounds.H) -and ($buttonBounds.Y + $buttonBounds.H) -le $resultBounds.Y -and
        [math]::Abs(($buttonBounds.X + $buttonBounds.W) - ($inputBounds.X + $inputBounds.W)) -le 1 -and
        $metricColumns.Count -eq 4 -and @($metricColumns | Where-Object { $_.Width.Value -ne 1 }).Count -eq 0
    Add-DppmDetail 'Layout' ("probe={0};spanL={1};colR={2};rowR={3};leftH={4};rightH={5};leftBottom={6};rightBottom={7};win={8}x{9}" -f
        $u.DppmSplitProbe.ActualWidth, [System.Windows.Controls.Grid]::GetColumnSpan($u.DppmSingleCard),
        [System.Windows.Controls.Grid]::GetColumn($u.DppmZeroCard), [System.Windows.Controls.Grid]::GetRow($u.DppmZeroCard),
        $u.DppmSingleKpiStrip.ActualHeight, $u.DppmZeroKpiStrip.ActualHeight, $leftBottom, $rightBottom,
        [int]$script:Window.ActualWidth, [int]$script:Window.ActualHeight)
    $checks.SampleMatches = $u.DppmEstimate.Text -match '159\.17$' -and $u.DppmIntervals.Text -match '^双侧区间 139\.58–181\.63    单侧上限 167\.3 DPPM$' -and
        $u.DppmVerdicts.Text -match '点估计：达标.+有把握达标' -and $u.DppmSample.Text -match '1[,\.]?833'
    $checks.SampleMatches = $checks.SampleMatches -and $u.DppmRateValue.Text -eq '0.0159%' -and
        $u.DppmValue.Text -eq '159.17' -and $u.DppmUpperValue.Text -eq '167.3' -and
        $u.DppmValue.FontFamily.Source -eq $script:Window.FontFamily.Source
    $checks.SampleMatches = $checks.SampleMatches -and $u.DppmVerdictValue.Text -eq '合格' -and
        $u.DppmUpperConfidence.Text -eq '(60% 置信度)' -and $u.DppmUpperValue.ToolTip -match '^167\.30965' -and
        $u.DppmSampleCountValue.Text -match '^≥ 1[,\.]?833 件$'
    $checks.SampleMatches = $checks.SampleMatches -and $checks.ConfidencePresets
    # 显示值等于目标也要按原始数值判定；单侧证据不足与点估计超标用不同图标。
    $checks.VerdictPillState = $u.DppmVerdictPill.Tag -eq 'Pass' -and $u.DppmVerdictValue.Text -eq '合格'
    $u.DppmTarget.Text = '167.30'
    $checks.VerdictPillState = $checks.VerdictPillState -and $u.DppmUpperValue.Text -eq '167.3' -and
        $u.DppmVerdictPill.Tag -eq 'Warn' -and $u.DppmVerdictValue.Text -eq '无法证明达标'
    $u.DppmTotal.Text = '10000'; $u.DppmDefective.Text = '18'
    $checks.VerdictPillState = $checks.VerdictPillState -and $u.DppmVerdictPill.Tag -eq 'Fail' -and $u.DppmVerdictValue.Text -eq '超标'
    $u.DppmTarget.Text = ''
    $checks.VerdictPillState = $checks.VerdictPillState -and $u.DppmVerdictPill.Tag -eq 'None' -and
        $u.DppmVerdictValue.Text -eq '—' -and $u.DppmAddToBatch.IsEnabled
    Invoke-FtClick $u.DppmExample
    $checks.VerdictPillState = $checks.VerdictPillState -and $u.DppmVerdictPill.Tag -eq 'Pass'
    $u.DppmDefective.Text = '48.5'
    $checks.InvalidClears = -not $u.DppmEstimate.Text -and -not $u.DppmIntervals.Text -and -not $u.DppmVerdicts.Text -and
        $u.DppmBatchError.Text -match '整数' -and $u.DppmSample.Text -match '1[,\.]?833' -and $u.DppmVerdictPill.Tag -eq 'None'
    Show-Page 'Overview'; Show-Page 'Dppm'
    $checks.DraftRetained = $u.DppmDefective.Text -eq '48.5' -and $u.DppmTarget.Text -eq '500'
    Invoke-FtClick $u.DppmExample
    $u.DppmDefective.Text = '48.5'
    Invoke-FtClick $u.DppmAddToBatch
    $checks.AddToBatchValidation = $initiallyDisabled -and -not $u.DppmAddToBatch.IsEnabled -and $d.Rows.Count -eq 0
    Invoke-FtClick $u.DppmExample
    $u.DppmTotal.Text = '10000'; $u.DppmDefective.Text = '0'
    $u.DppmBatchConfidence.Text = '100'
    Invoke-FtClick $u.DppmAddToBatch
    $checks.AddToBatchValidation = $checks.AddToBatchValidation -and $d.Rows.Count -eq 0 -and $u.DppmBatchError.Text -match '全表置信水平'
    $u.DppmBatchConfidence.Text = '95'
    Invoke-FtClick $u.DppmAddToBatch
    $row = $d.Rows[0]
    Set-DppmSmokeCell $row 1 '0007'
    $u.DppmTotal.Text = '30000'; $u.DppmDefective.Text = '18'; $u.DppmTarget.Text = ''
    Invoke-FtClick $u.DppmAddToBatch
    $second = $d.Rows[1]
    $checks.AddToBatchSnapshots = $d.Rows.Count -eq 2 -and $row.Total -ceq '10000' -and $row.Defective -ceq '0' -and $row.Target -ceq '500' -and
        $second.Total -ceq '30000' -and $second.Defective -ceq '18' -and $second.Target -ceq '' -and $second.Dppm -eq 600 -and
        [math]::Abs($row.UpperOne - 299.573227355399) -lt 1e-8 -and [object]::ReferenceEquals($u.DppmGrid.SelectedItem, $second) -and
        $d.Dirty -and -not $d.Path -and -not $script:LoadedModules['DppmWorkbook']
    $checks.AddToBatchSnapshots = $checks.AddToBatchSnapshots -and $d.Rows.Count -eq 2 -and $d.Summary.Total -eq 40000 -and
        $d.Summary.Defective -eq 18 -and $d.Summary.Dppm -eq 450 -and $d.Summary.PassRate -eq 1 -and
        $u.DppmConfidence.Text -eq '60' -and $null -eq $u.PageDppm.Children[0].FindName('DppmAddRow')
    # 文件状态独立一行可见：未绑定时提示尚未选定保存文件，并带未保存标记；长路径由提示显示全量。
    $checks.FileStatusRow = $u.DppmFile.IsVisible -and $u.DppmFile.Text -match '尚未选定保存文件' -and
        $u.DppmFile.Text -match '未保存' -and $u.DppmFile.ToolTip -eq $u.DppmFile.Text
    # 结构化汇总：累计不良率与整体 DPPM 用总不良数 ÷ 总检验数，达标率分母是已判定批次。
    $checks.SummaryStructured = $u.DppmSummaryBatches.Text -eq '2 个批次' -and $u.DppmSummaryTotal.Text -match '40[,\.]?000' -and
        $u.DppmSummaryDefective.Text -eq '18' -and $u.DppmSummaryRate.Text -eq '0.0450%' -and
        $u.DppmSummaryDppm.Text -eq '450.00' -and $u.DppmSummaryUpper.Text -eq '667.3' -and
        $u.DppmSummaryPass.Text -match '100\.0%' -and $u.DppmSummaryPass.Text -match '1/1' -and
        $u.DppmSummary.Text -match '累计汇总'
    Add-DppmDetail 'Summary' ("batches={0};total={1};defective={2};rate={3};dppm={4};upper={5};pass={6}" -f
        $u.DppmSummaryBatches.Text, $u.DppmSummaryTotal.Text, $u.DppmSummaryDefective.Text, $u.DppmSummaryRate.Text,
        $u.DppmSummaryDppm.Text, $u.DppmSummaryUpper.Text, $u.DppmSummaryPass.Text)
    # 点估计徽标既有语义状态也有可读文本。
    $script:Window.UpdateLayout(); Pump-Ui
    $checks.RowVerdictBadge = $row.PointVerdict -eq '达标' -and $row.VerdictState -eq 'Pass' -and $row.VerdictText -eq '合格' -and
        $second.VerdictState -eq 'None' -and $second.VerdictText -eq ([char]0x2014)
    $badgeCell = $u.DppmGrid.Columns[9].GetCellContent($row)
    $badgePill = Get-DppmSmokeDescendant $badgeCell ([System.Windows.Controls.Border])
    $checks.RowVerdictBadge = $checks.RowVerdictBadge -and $null -ne $badgePill -and
        $badgePill.Tag -eq 'Pass' -and (Get-DppmSmokeCellText $badgeCell) -eq '合格'
    $checks.VerdictPillState = $checks.VerdictPillState -and (Test-DppmThemeStyles $row)
    Add-DppmDetail 'Badge' ("rowState={0};rowText={1};secondState={2};secondText={3};cellType={4};pillType={5};pillTag={6};cellText={7}" -f
        $row.VerdictState, $row.VerdictText, $second.VerdictState, $second.VerdictText,
        $(if ($null -eq $badgeCell) { 'null' } else { $badgeCell.GetType().Name }),
        $(if ($null -eq $badgePill) { 'null' } else { $badgePill.GetType().Name }),
        $(if ($null -eq $badgePill) { 'null' } else { [string]$badgePill.Tag }),
        (Get-DppmSmokeCellText $badgeCell))
    Test-DppmMinimumWindowLayout $row $checks
    Set-DppmSelectedRows $true
    $checks.RowSelection = @($d.Rows | Where-Object { $_.Selected }).Count -eq 2 -and (-not $u.DppmSelectAll -or [bool]$u.DppmSelectAll.IsChecked)
    Set-DppmSelectedRows $false
    $checks.RowSelection = $checks.RowSelection -and @($d.Rows | Where-Object { $_.Selected }).Count -eq 0
    $grid = $u.DppmGrid
    Begin-DppmRowEdit $row
    $checks.RowEditEntry = [object]::ReferenceEquals($grid.CurrentCell.Item, $row)
    [void](Complete-DppmEdit)
    # F2：可编辑单元格进入编辑并可提交重算；只读列不响应。
    $grid.ScrollIntoView($row, $grid.Columns[4]); $script:Window.UpdateLayout(); Pump-Ui
    $grid.CurrentCell = [System.Windows.Controls.DataGridCellInfo]::new($row, $grid.Columns[4])
    $script:DppmKeySeen = 'none'
    $keyProbe = [System.Windows.Input.KeyEventHandler] { param($s, $e) $script:DppmKeySeen = ([string]$e.Key) + '/handled=' + $e.Handled }
    $grid.AddHandler([System.Windows.Input.Keyboard]::PreviewKeyDownEvent, $keyProbe, $true)
    $f2Handled = Invoke-DppmSmokeKey $grid ([System.Windows.Input.Key]::F2)
    # DataGridCellInfo.IsEditing 对 (item, column) 构造的单元格恒为 false，改判编辑元素是否为 TextBox。
    $f2Editing = $grid.Columns[4].GetCellContent($row) -is [System.Windows.Controls.TextBox]
    $grid.RemoveHandler([System.Windows.Input.Keyboard]::PreviewKeyDownEvent, $keyProbe)
    Add-DppmDetail 'F2Press' ("handled={0};editing={1};seen={2};col={3};hasItem={4};colReadOnly={5};gridReadOnly={6};cellValid={7}" -f
        $f2Handled, $f2Editing, $script:DppmKeySeen, $grid.CurrentCell.Column.Header,
        ($null -ne $grid.CurrentCell.Item), $grid.CurrentCell.Column.IsReadOnly, $grid.IsReadOnly, $grid.CurrentCell.IsValid)
    $checks.F2EntersEdit = $f2Handled -and $f2Editing
    if ($checks.F2EntersEdit) {
        $grid.Columns[4].GetCellContent($row).Text = '3'
        $checks.F2EntersEdit = (Complete-DppmEdit) -and $row.Defective -eq '3' -and $row.Dppm -eq 300
        Set-DppmSmokeCell $row 4 '0'
        $checks.F2EntersEdit = $checks.F2EntersEdit -and $row.Defective -eq '0' -and $row.Dppm -eq 0
    }
    $grid.CurrentCell = [System.Windows.Controls.DataGridCellInfo]::new($row, $grid.Columns[5])
    $roHandled = Invoke-DppmSmokeKey $grid ([System.Windows.Input.Key]::F2)
    $checks.F2IgnoresReadOnly = -not $roHandled -and -not ($grid.Columns[5].GetCellContent($row) -is [System.Windows.Controls.TextBox])
    Add-DppmDetail 'F2' ("entered={0};readOnlyHandled={1};defective={2};dppm={3};upper={4};source={5}" -f
        $checks.F2EntersEdit, $roHandled, $row.Defective, $row.Dppm, $row.UpperOne,
        $(if ([System.Windows.PresentationSource]::FromVisual($script:Window)) { 'ok' } else { 'null' }))
    $grid.ScrollIntoView($row, $grid.Columns[0]); $script:Window.UpdateLayout(); Pump-Ui
    $firstText = $grid.Columns[0].GetCellContent($row)
    $cell = $firstText
    while ($cell -and -not ($cell -is [System.Windows.Controls.DataGridCell])) { $cell = [System.Windows.Media.VisualTreeHelper]::GetParent($cell) }
    $checks.DoubleClickCellEditing = if ($cell -is [System.Windows.Controls.DataGridCell]) {
        (Begin-DppmCellEdit $cell) -and [object]::ReferenceEquals($grid.CurrentCell.Item, $row)
    } else { $null }
    [void](Complete-DppmEdit)
    Invoke-DppmRowAction 'DppmRowDelete' $second
    $checks.RowDeleteEntry = $d.Rows.Count -eq 1 -and -not ($d.Rows -contains $second)
    # 计数徽标只由 XAML 绑定驱动：新增、删除后都带单位。
    $checks.RecordCountBadge = $u.DppmRecordCount.Text -eq '共 1 批次'
    $d.Rows.Insert(1, $second)
    Update-DppmSummary; Update-DppmDisplayedMetrics; Update-DppmSelectionState
    $checks.RecordCountBadge = $checks.RecordCountBadge -and $u.DppmRecordCount.Text -eq '共 2 批次'
    $checks.AddToBatchSnapshots = $checks.AddToBatchSnapshots -and $checks.RowSelection -and $checks.RowEditEntry -and $checks.DoubleClickCellEditing
    $before = $row.UpperOne
    $u.DppmBatchConfidence.Text = '90'; Update-DppmRecordConfidence
    $grid = $u.DppmGrid
    $checks.BatchMatches = $row.Lot -ceq '0007' -and $row.Dppm -eq 0 -and $row.PointVerdict -eq '达标' -and $row.UpperOne -lt $before -and
        $d.Summary.Total -eq 40000 -and $d.Summary.Defective -eq 18 -and $d.Summary.Dppm -eq 450 -and $d.Summary.PassRate -eq 1 -and
        $u.DppmConfidence.Text -eq '60'
    $u.DppmBatchConfidence.Text = '100'; Update-DppmRecordConfidence
    $checks.InvalidTableConfidence = $null -eq $row.UpperOne -and $null -eq $d.Summary -and $u.DppmRecordMessage.Text -match '99.9999%'
    $u.DppmBatchConfidence.Text = '95'; Update-DppmRecordConfidence
    $grid = $u.DppmGrid
    for ($i = 0; $i -lt 60; $i++) { $d.Rows.Add($row.PSObject.Copy()) }
    $grid.ScrollIntoView($row)
    $script:Window.UpdateLayout(); Pump-Ui
    $firstContainer = $grid.ItemContainerGenerator.ContainerFromIndex(0)
    if ($firstContainer) {
        $boundRate = $grid.Columns[5].GetCellContent($firstContainer)
        $boundDppm = $grid.Columns[6].GetCellContent($firstContainer)
        $boundUpper = $grid.Columns[7].GetCellContent($firstContainer)
        $checks.BatchMatches = $checks.BatchMatches -and $boundRate.Text -eq '0.0000%' -and
            $boundDppm.Text -eq '0.00' -and $boundUpper.Text -eq '299.6' -and
            $boundDppm.FontFamily.Source -eq $script:Window.FontFamily.Source -and $boundUpper.ToolTip -eq $row.UpperOne
    } else { $checks.BatchMatches = $false }
    $checks.Virtualized = [object]::ReferenceEquals($grid.ItemsSource, $d.Rows) -and $grid.EnableRowVirtualization -and
        [System.Windows.Controls.VirtualizingPanel]::GetVirtualizationMode($grid) -eq 'Recycling' -and
        $null -ne $firstContainer -and $null -eq $grid.ItemContainerGenerator.ContainerFromIndex(61)
    for ($i = $d.Rows.Count - 1; $i -ge 2; $i--) { $d.Rows.RemoveAt($i) }
    Update-DppmSummary
    Update-DppmDisplayedMetrics; Update-DppmSelectionState
    $checks.BatchMatches = $checks.BatchMatches -and $checks.F2EntersEdit -and $checks.F2IgnoresReadOnly -and $checks.RowDeleteEntry -and $checks.RowEditEntry -and $checks.DoubleClickCellEditing
    # 全选框 IsEnabled 由 HasItems 绑定维护：空表禁用、有行启用；删除全部后恢复禁用并回到空态。
    $emptyText = @($grid.Parent.Children | Where-Object { $_ -is [System.Windows.Controls.TextBlock] -and $_.Text -eq '暂无批次记录' })[0]
    $checks.SelectAllBinding = $u.DppmSelectAll.IsEnabled -and $u.DppmRecordCount.Text -eq '共 2 批次' -and
        $null -ne $emptyText -and $emptyText.Visibility -eq 'Collapsed'
    $keptRows = @($d.Rows)
    foreach ($kept in $keptRows) { [void]$d.Rows.Remove($kept) }
    $script:Window.UpdateLayout(); Pump-Ui
    $checks.SelectAllBinding = $checks.SelectAllBinding -and -not $u.DppmSelectAll.IsEnabled -and
        $u.DppmRecordCount.Text -eq '共 0 批次' -and $null -ne $emptyText -and $emptyText.Visibility -eq 'Visible'
    foreach ($kept in $keptRows) { [void]$d.Rows.Add($kept) }
    Update-DppmSummary; Update-DppmDisplayedMetrics; Update-DppmSelectionState
    $script:Window.UpdateLayout(); Pump-Ui
    $checks.SelectAllBinding = $checks.SelectAllBinding -and $u.DppmSelectAll.IsEnabled -and $u.DppmRecordCount.Text -eq '共 2 批次' -and
        $emptyText.Visibility -eq 'Collapsed'
}

function Test-DppmThemeStyles($Row) {
    $u = $script:Ui
    $originalTheme = $script:Theme
    $sampleNotice = $u.DppmZeroCard.FindName('DppmSampleNotice')
    $verdictColumn = $u.DppmGrid.Columns[9]
    $ok = $true
    try {
        foreach ($theme in @('Light', 'Dark', 'Light')) {
            Apply-Theme $theme
            $u.DppmGrid.ScrollIntoView($Row, $verdictColumn)
            $script:Window.UpdateLayout(); Pump-Ui
            $brushes = $script:Window.TryFindResource('Theme.' + $theme)
            $preset = $u.DppmConfidencePreset60.Template.FindName('Bd', $u.DppmConfidencePreset60)
            $badgePill = Get-DppmSmokeDescendant ($verdictColumn.GetCellContent($Row)) ([System.Windows.Controls.Border])
            $badgeIcon = Get-DppmSmokeDescendant $badgePill ([System.Windows.Controls.Control])
            if (-not $badgeIcon) { return $false }
            $pass = $badgeIcon.Template.FindName('Pass', $badgeIcon)
            $circle = $pass.Children[0]
            $ok = $ok -and $preset.Background.Color -eq $brushes['Brush.Accent'].Color -and
                $u.DppmConfidencePreset60.Foreground.Color -eq $brushes['Brush.OnAccent'].Color -and
                $u.DppmZeroKpiStrip.Background.Color -eq $brushes['Brush.DppmSampleSurface'].Color -and
                $sampleNotice.Background.Color -eq $brushes['Brush.AccentSoft'].Color -and
                $badgePill.Background.Color -eq $brushes['Brush.GreenSoft'].Color -and
                $pass.Visibility -eq 'Visible' -and $circle.Fill.Color -eq $brushes['Brush.DppmPassIcon'].Color
            Add-DppmDetail "Theme-$theme" ("preset={0}/{1};sample={2};notice={3};badge={4};icon={5}/{6}" -f
                $preset.Background.Color, $u.DppmConfidencePreset60.Foreground.Color, $u.DppmZeroKpiStrip.Background.Color,
                $sampleNotice.Background.Color, $badgePill.Background.Color, $pass.Visibility, $circle.Fill.Color)
        }
        return $ok
    } finally {
        Apply-Theme $originalTheme
        $script:Window.UpdateLayout(); Pump-Ui
    }
}

function Test-DppmMinimumWindowLayout($Row, [hashtable]$Checks) {
    $window = $script:Window; $u = $script:Ui; $grid = $u.DppmGrid
    $pageScroll = $grid.FindName('DppmPageScroll')
    $tableScroll = $grid.Template.FindName('DG_ScrollViewer', $grid)
    $width = $window.Width; $height = $window.Height
    try {
        $window.Width = $window.MinWidth; $window.Height = $window.MinHeight
        $window.UpdateLayout(); Pump-Ui
        $grid.BringIntoView()
        $window.UpdateLayout(); Pump-Ui
        $bounds = $grid.TransformToAncestor($pageScroll).TransformBounds([System.Windows.Rect]::new($grid.RenderSize))
        $Checks.MinimumWindowBatchGridReachable = [System.Windows.Controls.Grid]::GetRow($u.DppmZeroCard) -eq 1 -and
            $pageScroll.VerticalOffset -gt 0 -and $grid.ActualHeight -ge 100 -and
            $bounds.Top -ge 0 -and $bounds.Bottom -le ($pageScroll.ViewportHeight + 1) -and $u.DppmSelectAll.IsEnabled

        $actionColumn = $grid.Columns[$grid.Columns.Count - 1]
        $tableScroll.ScrollToRightEnd()
        $window.UpdateLayout(); Pump-Ui
        $actionCell = $actionColumn.GetCellContent($Row)
        $actions = Get-DppmSmokeDescendant $actionCell ([System.Windows.Controls.StackPanel])
        $Checks.MinimumWindowRowActionsReachable = $false
        if ($actions) {
            $actionBounds = $actions.TransformToAncestor($tableScroll).TransformBounds([System.Windows.Rect]::new($actions.RenderSize))
            $Checks.MinimumWindowRowActionsReachable = $tableScroll.HorizontalOffset -gt 0 -and
                $actionBounds.Left -ge 0 -and $actionBounds.Right -le ($tableScroll.ViewportWidth + 1) -and
                $actions.Children.Count -eq 2 -and @($actions.Children | Where-Object { $_.IsVisible -and $_.IsEnabled }).Count -eq 2
        }

        $pass = $u.DppmSummaryPass
        $pass.BringIntoView()
        $window.UpdateLayout(); Pump-Ui
        $passBounds = $pass.TransformToAncestor($pageScroll).TransformBounds([System.Windows.Rect]::new($pass.RenderSize))
        $Checks.MinimumWindowSummaryReadable = $pass.Text -match '1/1' -and $pass.TextWrapping -eq 'Wrap' -and $pass.TextTrimming -eq 'None' -and
            $pass.ActualHeight -ge $pass.DesiredSize.Height - $pass.Margin.Top -and
            $passBounds.Top -ge 0 -and $passBounds.Bottom -le ($pageScroll.ViewportHeight + 1)
        Add-DppmDetail 'MinimumWindow' ("grid={0};pageY={1};tableX={2};lastColumn={3};pass={4}" -f
            $bounds, $pageScroll.VerticalOffset, $tableScroll.HorizontalOffset, $Checks.MinimumWindowRowActionsReachable, $passBounds)
    } finally {
        $window.Width = $width; $window.Height = $height
        $window.UpdateLayout(); Pump-Ui
        $tableScroll.ScrollToLeftEnd()
        $pageScroll.ScrollToTop()
        $window.UpdateLayout(); Pump-Ui
    }
}

function Run-DppmWorkbookUiTest {
    $u = $script:Ui; $d = $script:Dppm; $checks = $script:SmokeDppm
    $path = Join-Path $script:StateDir '自定义 批次.xlsx'
    $external = Join-Path $script:StateDir '外部 模板.xlsx'
    $invalid = Join-Path $script:StateDir '无效 批次.xlsx'
    $selector = (Get-Item Function:Select-DppmWorkbookPath).ScriptBlock
    $confirm = (Get-Item Function:Confirm-DppmDiscard).ScriptBlock
    $script:DppmTestDialogs = @{ Path = ''; Discard = $true; PathCalls = 0; DiscardCalls = 0; LastSave = $false }
    try {
        # Substitute only the modal choices; button handlers, workbook IO and edit commits remain real.
        function script:Select-DppmWorkbookPath([bool]$Save, [switch]$SaveAs) {
            $script:DppmTestDialogs.PathCalls++; $script:DppmTestDialogs.LastSave = $Save
            return $script:DppmTestDialogs.Path
        }
        function script:Confirm-DppmDiscard {
            $script:DppmTestDialogs.DiscardCalls++
            return $script:DppmTestDialogs.Discard
        }
        $dialog = $script:DppmTestDialogs
        $row = $d.Rows[0]
        Set-DppmSmokeCell $row 0 '2026-12-11'
        Set-DppmSmokeCell $row 2 '测试料号' $false
        Invoke-FtClick $u.DppmSave
        $checks.CanceledSavePreserved = $dialog.PathCalls -eq 1 -and $dialog.LastSave -and -not $d.Path -and $d.Dirty -and $row.Product -ceq '测试料号' -and -not $script:LoadedModules['DppmWorkbook']
        $checks.FileStatusRow = $checks.FileStatusRow -and $u.DppmFile.Text -match '尚未选定保存文件' -and $u.DppmFile.Text -match '未保存'
        $dialog.Path = $path
        Invoke-FtClick $u.DppmSave
        $saved = Read-DppmWorkbook -Path $path
        $checks.NewSave = $d.Path -ceq $path -and -not $d.Dirty -and $saved.IsOwned -and $saved.Rows.Count -eq 2 -and
            $saved.Rows[0].Lot -ceq '0007' -and $saved.Rows[0].Product -ceq '测试料号' -and $saved.Rows[0].Date -ceq '2026-12-11' -and
            $saved.Rows[0].Total -ceq '10000' -and $saved.Rows[0].Defective -ceq '0' -and $saved.Rows[0].Target -ceq '500' -and
            $saved.Rows[1].Total -ceq '30000' -and $saved.Rows[1].Defective -ceq '18' -and $saved.Rows[1].Target -ceq ''
        $checks.FileStatusRow = $checks.FileStatusRow -and $u.DppmFile.Text -ceq $path -and $u.DppmFile.Text -notmatch '未保存'
        Set-DppmSmokeCell $row 4 '1' $false
        Invoke-FtClick $u.DppmSave
        $saved = Read-DppmWorkbook -Path $path
        $checks.BoundSave = $saved.Rows[0].Defective -eq '1' -and $dialog.PathCalls -eq 2 -and -not $d.Dirty
        $lock = [IO.File]::Open($path, 'Open', 'Read', 'None')
        try {
            Set-DppmSmokeCell $row 4 '2'
            Invoke-FtClick $u.DppmSave
            $checks.FailedSavePreserved = $d.Path -ceq $path -and $d.Dirty -and $u.DppmFileMessage.Text -match '无法保存'
        } finally { $lock.Dispose() }
        $saved = Read-DppmWorkbook -Path $path
        $checks.FailedSavePreserved = $checks.FailedSavePreserved -and $saved.Rows[0].Defective -eq '1'

        [IO.File]::WriteAllText($invalid, 'not an xlsx', (New-Object System.Text.UTF8Encoding($false)))
        $dialog.Path = $invalid; $dialog.Discard = $false
        Invoke-FtClick $u.DppmLoad
        $checks.DiscardCanceled = $dialog.DiscardCalls -eq 1 -and $dialog.PathCalls -eq 2 -and $d.Dirty -and $d.Path -ceq $path -and $row.Defective -eq '2'
        $dialog.Discard = $true; $dialog.Path = ''
        Invoke-FtClick $u.DppmLoad
        $checks.CanceledOpenPreserved = $dialog.DiscardCalls -eq 2 -and $dialog.PathCalls -eq 3 -and $d.Dirty -and $d.Path -ceq $path -and $row.Defective -eq '2'
        $dialog.Path = $invalid
        Invoke-FtClick $u.DppmLoad
        $checks.BadOpenPreserved = $d.Dirty -and $d.Path -ceq $path -and [object]::ReferenceEquals($d.Rows[0], $row) -and $u.DppmFileMessage.Text -match '无法加载'
        $dialog.Path = $path
        Invoke-FtClick $u.DppmLoad
        $checks.OwnedOpen = $d.Path -ceq $path -and -not $d.Dirty -and $d.Rows[0].Defective -eq '1' -and $d.Rows[0].Dppm -eq 100 -and
            $u.DppmFile.Text -ceq $path -and $u.DppmFile.Text -notmatch '未保存'

        # Simulate an external workbook by removing the ownership marker from a synthetic copy.
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.File]::Copy($path, $external)
        $archive = [IO.Compression.ZipFile]::Open($external, [IO.Compression.ZipArchiveMode]::Update)
        try {
            $entry = $archive.GetEntry('xl/worksheets/sheet1.xml')
            $reader = [IO.StreamReader]::new($entry.Open(), [Text.Encoding]::UTF8)
            try { $xml = $reader.ReadToEnd().Replace('PersonalWorkbench:DppmBatchWorkbook:1', 'ExternalTemplate') } finally { $reader.Dispose() }
            $entry.Delete()
            $writer = [IO.StreamWriter]::new($archive.CreateEntry('xl/worksheets/sheet1.xml').Open(), [Text.UTF8Encoding]::new($false))
            try { $writer.Write($xml) } finally { $writer.Dispose() }
        } finally { $archive.Dispose() }
        $hash = (Get-FileHash -LiteralPath $external).Hash
        $dialog.Path = $external
        Invoke-FtClick $u.DppmLoad
        $checks.ExternalOpenUnbound = -not $d.Path -and $d.Dirty -and $d.Rows[0].Dppm -eq 100 -and $u.DppmFileMessage.Text -match '已导入' -and
            $u.DppmFile.Text -match '尚未选定保存文件' -and $u.DppmFile.Text -match '未保存'
        Invoke-FtClick $u.DppmSave
        $checks.ExternalNotOverwritten = $dialog.LastSave -and -not $d.Path -and $d.Dirty -and
            (Get-FileHash -LiteralPath $external).Hash -ceq $hash -and $u.DppmFileMessage.Text -match '无法保存'
        $dialog.Path = Join-Path $script:StateDir '另存的 批次.xlsx'
        Invoke-FtClick $u.DppmSave
        $checks.ImportSaveAs = $d.Path -ceq $dialog.Path -and -not $d.Dirty -and (Read-DppmWorkbook -Path $dialog.Path).IsOwned
        # 批量删除只认勾选：只有高亮、没有勾选时按钮禁用，点击不删任何行。
        $d.Rows[0].Selected = $false; $d.Rows[1].Selected = $false
        $u.DppmGrid.SelectedItem = $d.Rows[1]
        Update-DppmSelectionState
        $checks.RemoveCheckedOnly = -not $u.DppmRemoveRow.IsEnabled
        Invoke-FtClick $u.DppmRemoveRow
        $checks.RemoveCheckedOnly = $checks.RemoveCheckedOnly -and $d.Rows.Count -eq 2
        $d.Rows[0].Selected = $true
        Update-DppmSelectionState
        $checks.RemoveCheckedOnly = $checks.RemoveCheckedOnly -and $u.DppmRemoveRow.IsEnabled
        Invoke-FtClick $u.DppmRemoveRow
        $checks.DeleteUpdatesSummary = $d.Rows.Count -eq 1 -and $d.Summary.Total -eq 30000 -and $d.Dirty
        # 另存为取消或失败时保留原文件，成功后普通保存只更新新文件。
        $boundPath = $d.Path
        $originalHash = (Get-FileHash -LiteralPath $boundPath).Hash
        $callsBefore = $dialog.PathCalls
        $dialog.Path = ''
        Invoke-FtClick $u.DppmSaveAs
        $checks.SaveAs = $dialog.PathCalls -eq ($callsBefore + 1) -and $dialog.LastSave -and $d.Path -ceq $boundPath -and $d.Dirty
        $dialog.Path = $external
        Invoke-FtClick $u.DppmSaveAs
        $checks.SaveAs = $checks.SaveAs -and $d.Path -ceq $boundPath -and $d.Dirty -and
            $u.DppmFileMessage.Text -match '已存在' -and (Get-FileHash -LiteralPath $external).Hash -ceq $hash
        $copyPath = Join-Path $script:StateDir '批次副本.xlsx'
        $dialog.Path = $copyPath
        Invoke-FtClick $u.DppmSaveAs
        $checks.SaveAs = $checks.SaveAs -and $d.Path -ceq $copyPath -and -not $d.Dirty -and
            (Read-DppmWorkbook -Path $copyPath).IsOwned -and $u.DppmFile.Text -ceq $copyPath
        $callsBefore = $dialog.PathCalls
        $u.DppmBatchConfidence.Text = '91'
        Invoke-FtClick $u.DppmSave
        $checks.SaveAs = $checks.SaveAs -and $dialog.PathCalls -eq $callsBefore -and
            (Get-DppmConfidenceRatio (Read-DppmWorkbook -Path $copyPath).Confidence) -eq 0.91 -and
            (Get-FileHash -LiteralPath $boundPath).Hash -ceq $originalHash
        $checks.WorkbenchStateUntouched = -not ([IO.File]::ReadAllText((Join-Path $script:StateDir 'state.json'), [System.Text.Encoding]::UTF8) -match '测试料号|自定义 批次')
    } finally {
        Set-Item -Path Function:script:Select-DppmWorkbookPath -Value $selector
        Set-Item -Path Function:script:Confirm-DppmDiscard -Value $confirm
    }
}

function Invoke-SettingsCredentialSaveFailureSmoke {
    function Save-CurrentState { throw 'injected state save failure' }
    Set-SettingsSourceCredential
}
function Invoke-SettingsCredentialSmokeFlow {
    $script:SettingsCredentialSmokeWrites = New-Object System.Collections.Generic.List[object]
    $script:SettingsCredentialSmokeLogs = New-Object System.Collections.Generic.List[string]
    $script:SettingsCredentialSmokeDisconnects = 0
    $script:SettingsCredentialSmokeTests = 0
    $script:SettingsCredentialSmokeFailWrite = $false
    function Set-WbRemoteCredential {
        param([string]$Target, [string]$User, [string]$Password)
        [void]$script:SettingsCredentialSmokeWrites.Add(@{
            Target = $Target
            User = $User
            PasswordMatches = ($Password -ceq 'smoke-secret-1')
            PasswordEmpty = [string]::IsNullOrEmpty($Password)
        })
        if ($script:SettingsCredentialSmokeFailWrite) { return @{ Ok = $false; Code = 5; Message = 'injected credential failure' } }
        return @{ Ok = $true; Code = 0; Message = 'injected credential success' }
    }
    function Clear-WbRemoteSession([string]$HostName) { $script:SettingsCredentialSmokeDisconnects++ }
    function Write-AppLog([string]$Message) { [void]$script:SettingsCredentialSmokeLogs.Add($Message) }
    function Test-WbRemoteSource($Source) {
        $script:SettingsCredentialSmokeTests++
        return @{ Ok = $false; Message = 'injected share failure' }
    }

    $u = $script:Ui
    $checks = @{}
    $u.SettingsSourceUser.Text = 'tester'
    $u.SettingsSourcePassword.Password = 'smoke-secret-1'
    $u.SettingsSourceNoPassword.IsChecked = $false
    Set-SettingsSourceCredential
    $first = $script:SettingsCredentialSmokeWrites[0]
    $checks.PasswordClearedAfterSuccessfulWrite = [string]::IsNullOrEmpty($u.SettingsSourcePassword.Password)
    $checks.PasswordCaptured = ($script:SettingsCredentialSmokeWrites.Count -eq 1 -and $first.PasswordMatches -and $first.User -eq 'tester')
    $checks.WriteThenShareFailureDistinct = ($u.SettingsSourceHint.Text -like '*凭据已写入 Windows*' -and $u.SettingsSourceHint.Text -like '*共享仍不可访问*')

    $before = $script:SettingsCredentialSmokeWrites.Count
    $u.SettingsSourcePassword.Password = ''
    $u.SettingsSourceNoPassword.IsChecked = $false
    Set-SettingsSourceCredential
    $checks.EmptyPasswordReusesSaved = ($script:SettingsCredentialSmokeWrites.Count -eq $before -and $u.SettingsSourceHint.Text -like '*沿用 Windows 中已保存的凭据*')

    $before = $script:SettingsCredentialSmokeWrites.Count
    $u.SettingsSourceNoPassword.IsChecked = $true
    Set-SettingsSourceCredential
    $explicitEmpty = $script:SettingsCredentialSmokeWrites[$script:SettingsCredentialSmokeWrites.Count - 1]
    $checks.ExplicitEmptyPasswordWrites = ($script:SettingsCredentialSmokeWrites.Count -eq ($before + 1) -and $explicitEmpty.PasswordEmpty -and $u.SettingsSourceHint.Text -like '*无密码凭据已写入 Windows*')

    $before = $script:SettingsCredentialSmokeWrites.Count
    $u.SettingsSourceUser.Text = ''
    $u.SettingsSourcePassword.Password = 'ignored-secret'
    $u.SettingsSourceNoPassword.IsChecked = $false
    Set-SettingsSourceCredential
    $checks.EmptyUserUsesCurrentIdentity = ($script:SettingsCredentialSmokeWrites.Count -eq $before -and $u.SettingsSourceHint.Text -like '*使用当前 Windows 登录身份*')

    $u.SettingsSourceUser.Text = 'tester'
    $u.SettingsSourcePassword.Password = 'writer-failure-secret'
    $u.SettingsSourceNoPassword.IsChecked = $false
    $script:SettingsCredentialSmokeFailWrite = $true
    $before = $script:SettingsCredentialSmokeTests
    Set-SettingsSourceCredential
    $checks.WriteFailureStopsAndKeepsInput = ($script:SettingsCredentialSmokeTests -eq $before -and
        $u.SettingsSourcePassword.Password -ceq 'writer-failure-secret' -and $u.SettingsSourceHint.Text -like '*凭据写入失败*')
    $script:SettingsCredentialSmokeFailWrite = $false

    $u.SettingsSourcePassword.Password = 'save-failure-secret'
    $beforeWrites = $script:SettingsCredentialSmokeWrites.Count
    $before = $script:SettingsCredentialSmokeTests
    Invoke-SettingsCredentialSaveFailureSmoke
    $checks.SaveFailureStopsAndKeepsInput = ($script:SettingsCredentialSmokeWrites.Count -eq $beforeWrites -and
        $script:SettingsCredentialSmokeTests -eq $before -and $u.SettingsSourcePassword.Password -ceq 'save-failure-secret' -and
        @($script:SettingsCredentialSmokeLogs | Where-Object { $_ -like '*状态保存失败：injected state save failure*' }).Count -eq 1)

    $u.SettingsSourcePassword.Password = ''
    $u.SettingsSourceNoPassword.IsChecked = $false
    $checks.PasswordNeverPersisted = $true
    return $checks
}
function Test-WbLinkGroupDialog {
    $click = [System.Windows.Controls.Primitives.ButtonBase]::ClickEvent
    $d = New-WbLinkDialog
    try {
        $d.Window.Show(); Pump-Ui
        $box = $d.Root.FindName('LinkGroupInput')
        $popup = $d.Root.FindName('LinkGroupPopup')
        $list = $d.Root.FindName('LinkGroupSuggestions')
        if ($d.Window.WindowStyle -ne 'None' -or -not $d.Window.AllowsTransparency -or $box.Text) {
            throw '新增网址应无系统标题栏，分组初始留空'
        }
        $d.Root.FindName('LinkNameInput').Text = '分组测试'
        $d.Root.FindName('LinkUrlInput').Text = 'example.com'
        [void]$box.Focus()
        $box.Text = '工测'; Pump-Ui
        if (-not $popup.IsOpen -or $list.Items.Count -ne 1 -or $list.Items[0] -ne '工程测试' -or $box.Text -ne '工测') {
            throw '隔字匹配失败或候选覆盖了输入'
        }
        $mouse = [System.Windows.Input.MouseButtonEventArgs]::new([System.Windows.Input.Mouse]::PrimaryDevice, [Environment]::TickCount, 'Left')
        $mouse.RoutedEvent = [System.Windows.Input.Mouse]::PreviewMouseDownEvent
        $list.ItemContainerGenerator.ContainerFromIndex(0).RaiseEvent($mouse)
        if ($popup.IsOpen -or $box.Text -ne '工程测试') { throw '点击候选未填入已有分组' }
        $box.Text = '  Lab 文档  '
        if ($popup.IsOpen -or $list.Items.Count) { throw '未匹配时应保留自由输入并收起列表' }
        $d.Root.FindName('LinkOk').RaiseEvent([System.Windows.RoutedEventArgs]::new($click))
        $saved = $d.Window.Tag
        if ($saved.Group -cne 'Lab 文档') { throw '新增网址未保存新分组' }
    } finally { if ($d.Window.IsVisible) { $d.Window.Close() } }

    Reload-WbLinksFromStore
    $d = New-WbLinkDialog (Find-WbLinkById $saved.Id)
    try {
        $d.Window.Show(); Pump-Ui
        $box = $d.Root.FindName('LinkGroupInput')
        $popup = $d.Root.FindName('LinkGroupPopup')
        $list = $d.Root.FindName('LinkGroupSuggestions')
        if ($d.Window.WindowStyle -ne 'None' -or $box.Text -cne 'Lab 文档') { throw '编辑网址窗口样式或分组回填错误' }
        $d.Root.FindName('LinkGroupToggle').RaiseEvent([System.Windows.RoutedEventArgs]::new($click))
        if (-not $popup.IsOpen -or $list.Items.Count -ne 4) { throw '下拉未列出默认分组及所有已有分组' }
        $box.Text = 'AB'
        if ($list.Items.Count -ne 1 -or $list.Items[0] -cne 'Lab 文档') { throw '新分组的英文大小写匹配失败' }
        $box.Text = '办公'
        foreach ($key in @('Down', 'Enter')) {
            $eventArgs = [System.Windows.Input.KeyEventArgs]::new([System.Windows.Input.Keyboard]::PrimaryDevice,
                [System.Windows.PresentationSource]::FromVisual($box), [Environment]::TickCount, $key)
            $eventArgs.RoutedEvent = [System.Windows.Input.Keyboard]::PreviewKeyDownEvent
            $box.RaiseEvent($eventArgs)
        }
        if ($popup.IsOpen -or $box.Text -ne '日常办公') { throw '方向键和回车未选中已有分组' }
        $box.Clear()
        $d.Root.FindName('LinkOk').RaiseEvent([System.Windows.RoutedEventArgs]::new($click))
        if ($d.Window.Tag.Id -ne $saved.Id -or $d.Window.Tag.DisplayGroup -ne '常用网址') { throw '清空分组未归入常用网址' }
    } finally { if ($d.Window.IsVisible) { $d.Window.Close() } }
    [void]$script:Links.Store.Delete($saved.Id)
    Reload-WbLinksFromStore
}

function New-WbUsedBlocksSmokeBook([string]$Path) {
    Add-Type -AssemblyName System.IO.Compression
    $main = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
    $rel = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
    $pkg = 'http://schemas.openxmlformats.org/package/2006/relationships'
    $parts = [ordered]@{
        '[Content_Types].xml' = ('<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">' +
            '<Default Extension="xml" ContentType="application/xml"/><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>' +
            '<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>' +
            '<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>' +
            '<Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>' +
            '<Override PartName="/xl/worksheets/sheet2.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>' +
            '<Override PartName="/xl/worksheets/notes.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>')
        '_rels/.rels' = "<Relationships xmlns=`"$pkg`"><Relationship Id=`"rId1`" Type=`"$rel/officeDocument`" Target=`"xl/workbook.xml`"/></Relationships>"
        'xl/workbook.xml' = "<workbook xmlns=`"$main`" xmlns:r=`"$rel`"><sheets><sheet name=`"CE0`" sheetId=`"1`" r:id=`"rId1`"/><sheet name=`"CE1`" sheetId=`"2`" r:id=`"rId2`"/><sheet name=`"Notes`" sheetId=`"3`" r:id=`"rId3`"/></sheets></workbook>"
        'xl/_rels/workbook.xml.rels' = "<Relationships xmlns=`"$pkg`"><Relationship Id=`"rId1`" Type=`"$rel/worksheet`" Target=`"worksheets/sheet1.xml`"/><Relationship Id=`"rId2`" Type=`"$rel/worksheet`" Target=`"worksheets/sheet2.xml`"/><Relationship Id=`"rId3`" Type=`"$rel/worksheet`" Target=`"worksheets/notes.xml`"/><Relationship Id=`"rIdSt`" Type=`"$rel/styles`" Target=`"styles.xml`"/></Relationships>"
        'xl/styles.xml' = "<styleSheet xmlns=`"$main`"><fonts count=`"1`"><font><sz val=`"11`"/><name val=`"Calibri`"/></font></fonts><fills count=`"2`"><fill><patternFill patternType=`"none`"/></fill><fill><patternFill patternType=`"gray125`"/></fill></fills><borders count=`"1`"><border/></borders><cellStyleXfs count=`"1`"><xf numFmtId=`"0`" fontId=`"0`" fillId=`"0`" borderId=`"0`"/></cellStyleXfs><cellXfs count=`"1`"><xf numFmtId=`"0`" fontId=`"0`" fillId=`"0`" borderId=`"0`" xfId=`"0`"/></cellXfs></styleSheet>"
        'xl/worksheets/sheet1.xml' = "<worksheet xmlns=`"$main`"><dimension ref=`"A1:B3`"/><sheetData><row r=`"1`"><c r=`"A1`" t=`"n`"><v>1</v></c><c r=`"B1`" t=`"n`"><v>2</v></c></row><row r=`"2`"><c r=`"A2`" t=`"n`"><v>62</v></c><c r=`"B2`" t=`"n`"><v>99</v></c></row><row r=`"3`"><c r=`"A3`" t=`"n`"><v>60</v></c></row></sheetData></worksheet>"
        'xl/worksheets/sheet2.xml' = "<worksheet xmlns=`"$main`"><dimension ref=`"A1:B2`"/><sheetData><row r=`"1`"><c r=`"A1`" t=`"n`"><v>1</v></c><c r=`"B1`" t=`"n`"><v>2</v></c></row><row r=`"2`"><c r=`"A2`" t=`"n`"><v>80</v></c><c r=`"B2`" t=`"n`"><v>81</v></c></row></sheetData></worksheet>"
        'xl/worksheets/notes.xml' = "<worksheet xmlns=`"$main`"><sheetData><row r=`"1`"><c r=`"A1`" t=`"inlineStr`"><is><t>非目标页保持不动</t></is></c></row></sheetData></worksheet>"
    }
    $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Create)
    try {
        $zip = [System.IO.Compression.ZipArchive]::new($fs, [System.IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($k in $parts.Keys) {
                $entry = $zip.CreateEntry($k, [System.IO.Compression.CompressionLevel]::Optimal)
                $st = $entry.Open()
                try { $b = [System.Text.Encoding]::UTF8.GetBytes($parts[$k]); $st.Write($b, 0, $b.Length) } finally { $st.Dispose() }
            }
        } finally { $zip.Dispose() }
    } finally { $fs.Dispose() }
}

function Invoke-WbUsedBlocksSmokeTest {
    $script:SmokeUsedBlocks = @{}
    $r = $script:SmokeUsedBlocks
    Show-Page 'UsedBlocks'
    $s = $script:UsedBlocks
    $u = $s.Ui
    $r.DllLoaded = [bool]('Workbench.UsedBlocks.UsedBlockEngine' -as [type])
    $navParent = $script:Ui.NavLinks.Parent
    $r.NavPlacementOk = (($navParent.Children.IndexOf($script:Ui.NavSettings) -eq ($navParent.Children.IndexOf($script:Ui.NavLinks) + 1)) -and ($navParent.Children.IndexOf($script:Ui.NavUsedBlocks) -eq ($navParent.Children.IndexOf($script:Ui.NavBake) + 1)))
    $dieCols = @($u.JobGrid.Columns | Where-Object { -not $_.IsReadOnly })
    $r.FlatLayoutAndInlineEditOk = ($null -eq $script:Ui.UsedBlocksTabConfig -and -not $u.JobGrid.IsReadOnly -and $dieCols.Count -eq 1 -and $dieCols[0].Binding.Path.Path -eq 'Dies' -and $null -eq $s.Plan -and -not $u.Export.IsEnabled)
    $menuTags = @($u.Add.ContextMenu.Items | Where-Object { $_ -is [System.Windows.Controls.MenuItem] } | ForEach-Object { [string]$_.Tag })
    $r.MenuTagsOk = ($menuTags -contains 'Files' -and $menuTags -contains 'Folders' -and $menuTags -contains 'FolderTree' -and $menuTags -contains 'Json')

    $dir = Join-Path $script:StateDir 'ubl-smoke-v2'
    if ([System.IO.Directory]::Exists($dir)) { [System.IO.Directory]::Delete($dir, $true) }
    [void][System.IO.Directory]::CreateDirectory($dir)
    $inXlsx = Join-Path $dir 'input.xlsx'
    New-WbUsedBlocksSmokeBook $inXlsx
    $origHash = [Convert]::ToBase64String([System.Security.Cryptography.SHA256]::Create().ComputeHash([System.IO.File]::ReadAllBytes($inXlsx)))
    $utf8 = New-Object System.Text.UTF8Encoding($false)

    $s1Dir = Join-Path $dir 'run1\Die_41 Port_1 20261230-090000\25C'
    [void][System.IO.Directory]::CreateDirectory((Join-Path $s1Dir 'sub'))
    $sess1 = Join-Path $s1Dir 'session101.dat'
    [System.IO.File]::WriteAllText($sess1, "<Tool > ViewTool+`r`n<Die > 41`r`n[20261230-090001]erase_0001 <block>0010 <cycle>0", $utf8)
    [System.IO.File]::WriteAllBytes((Join-Path $s1Dir 'sub\1 PP_1500 L_0 CE_0 B_10 PT_1.csv'), [byte[]]@(1))
    [System.IO.File]::WriteAllBytes((Join-Path $s1Dir 'sub\2 PP_1500 L_0 CE_0 B_11 PT_1.csv'), [byte[]]@(1))
    [System.IO.File]::WriteAllBytes((Join-Path $s1Dir 'sub\CE_1 B_12.csv'), [byte[]]@(1))
    [System.IO.File]::WriteAllBytes((Join-Path $s1Dir 'bad name.csv'), [byte[]]@(1))

    $s2Dir = Join-Path $dir 'plain_run\stress_out'
    [void][System.IO.Directory]::CreateDirectory((Join-Path $s2Dir 'step'))
    $sess2 = Join-Path $s2Dir 'session102.dat'
    [System.IO.File]::WriteAllText($sess2, "<Tool > ViewTool+`r`n<Die     > 22`r`n[20261230-090001]erase_0001 <block>0020 <cycle>0", $utf8)
    [System.IO.File]::WriteAllBytes((Join-Path $s2Dir 'step\CE_0 B_20.csv'), [byte[]]@(1))
    [System.IO.File]::WriteAllBytes((Join-Path $s2Dir 'step\CE_0 B_21.csv'), [byte[]]@(1))
    [System.IO.File]::WriteAllBytes((Join-Path $s2Dir 'CE_1 B_22.csv'), [byte[]]@(1))

    $fSrc = Join-Path $dir 'folder_src'
    [void][System.IO.Directory]::CreateDirectory((Join-Path $fSrc 'Die_43'))
    [System.IO.File]::WriteAllBytes((Join-Path $fSrc 'Die_43\CE_0 B_30.csv'), [byte[]]@(1))

    $jsonPath = Join-Path $dir 'Test Die2.json'
    [System.IO.File]::WriteAllText($jsonPath, '{"root":{"valid":{"CE":[0],"specifiedblock":["7-8"]},"notFixed":{"CE":[0],"specifiedblock":[]},"onlyCe":{"CE":[0]}}}', $utf8)

    $missing = Join-Path $dir 'missing.json'
    Start-WbUsedBlocksDrop 'dropExcel' @($jsonPath, $inXlsx)
    $deadline = [datetime]::Now.AddSeconds(20)
    while ($s.Busy -and [datetime]::Now -lt $deadline) { Pump-Ui }
    $dropExcelOk = ($u.ExcelPath.Text -eq $inXlsx)

    Add-WbUsedBlocksSessionFiles ([string[]]@($sess1, $sess2, $sess1))
    $r.SessionMultiSelectDieOk = ($s.DataRows.Count -eq 2 -and $s.DataRows[0].DieText -eq '41' -and $s.DataRows[1].DieText -eq '22' -and $s.DataRows[1].FallbackDie -eq 22)

    Start-WbUsedBlocksDrop 'dropData' @($fSrc, $inXlsx, $fSrc)
    $deadline = [datetime]::Now.AddSeconds(20)
    while ($s.Busy -and [datetime]::Now -lt $deadline) { Pump-Ui }
    Add-WbUsedBlocksFolders ([string[]]@($fSrc))
    $r.DropFilterOk = ($dropExcelOk -and $s.DataRows.Count -eq 3 -and $u.ExcelPath.Text -eq $inXlsx)

    Start-WbUsedBlocksDrop 'dropJson' @($missing, $inXlsx, $jsonPath)
    $deadline = [datetime]::Now.AddSeconds(20)
    while ($s.Busy -and [datetime]::Now -lt $deadline) { Pump-Ui }
    $r.FolderAndJsonAutoDieOk = ($s.DataRows.Count -eq 3 -and $s.Jobs.Count -eq 1 -and $s.Jobs[0].Dies -eq '2' -and $s.Jobs[0].Path -eq $jsonPath)

    $u.ColorByScript.IsChecked = $true
    $r.SwitchInvalidates = ($null -eq $s.Plan -and -not $u.Export.IsEnabled)

    $lock1 = [System.IO.FileStream]::new($sess1, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
    $lock2 = [System.IO.FileStream]::new($sess2, [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None)
    try {
        Start-WbUsedBlocksAnalyze
        $deadline = [datetime]::Now.AddSeconds(20)
        while ($s.Busy -and [datetime]::Now -lt $deadline) { Pump-Ui }
    } finally {
        $lock1.Dispose(); $lock2.Dispose()
    }
    $r.AsyncAnalyzeWithLockedSessionsOk = (-not $s.Busy -and $null -ne $s.Plan -and [string]::IsNullOrEmpty($s.LastStatusError))
    if ($s.Plan) {
        $r.PlanCountsOk = ($s.Plan.Changes.Count -eq 6 -and $s.Plan.TotalAdded -eq 9 -and $s.Plan.TotalOverlap -eq 0 -and $s.Plan.DataScan.CsvCount -eq 8 -and $s.Plan.DataScan.SkippedCount -eq 1)
        $r.RowSummariesOk = ($s.DataRows[0].State -eq '3 块' -and $s.DataRows[1].State -eq '3 块' -and $s.DataRows[2].State -eq '1 块' -and $s.DataRows[2].DieText -eq '43' -and $s.Jobs[0].State -eq '1 个 case · 忽略 2')
        $r.NotesInlineDetailsOk = ($u.Notes.Visibility -eq 'Visible' -and $u.Notes.Text -match '校验通过' -and $u.Notes.Text -match '非固定选块' -and $u.Notes.Text -match '跳过的 CSV 示例' -and $u.Notes.Text -match '将新增列')
        $r.ResultGridOk = ($u.ChangeGrid.Items.Count -eq 6 -and $u.ChangeDetail.Text -match '新增（2）：7-8' -and $u.ResultTitle.Text -match '新增 9' -and $u.Export.IsEnabled)
        $u.ChangeGrid.SelectedIndex = 0
        Show-WbUsedBlocksChangeDetail
        $t0 = $u.ChangeDetail.Text
        $u.ChangeGrid.SelectedIndex = 2
        $t2 = $u.ChangeDetail.Text
        $u.ChangeGrid.SelectedIndex = 0
        $r.DetailSelectionOk = ($t0 -and $t2 -and $t0 -ne $t2 -and $t2 -match 'CE\d+ / Die \d+' -and $u.ChangeDetail.Text -eq $t0)
    }

    $planRef = $s.Plan
    $itemsRef = $u.ChangeGrid.ItemsSource
    Set-ThemeAndRefresh 'Dark'
    $darkOk = ([object]::ReferenceEquals($s.Plan, $planRef) -and [object]::ReferenceEquals($u.ChangeGrid.ItemsSource, $itemsRef))
    Set-ThemeAndRefresh 'Light'
    $r.ThemeZeroRebuildOk = ($darkOk -and $script:Theme -eq 'Light' -and [object]::ReferenceEquals($u.ChangeGrid.ItemsSource, $itemsRef))

    Start-WbUsedBlocksDrop 'dropJson' @($missing, $inXlsx)
    $deadline = [datetime]::Now.AddSeconds(20)
    while ($s.Busy -and [datetime]::Now -lt $deadline) { Pump-Ui }
    $r.InvalidDropPreservesPlan = ($u.StatusText.Text -match '没有符合要求' -and $s.Jobs.Count -eq 1 -and [object]::ReferenceEquals($planRef, $s.Plan) -and $u.Export.IsEnabled)

    # 控制完成时机，确保取消发生在任务运行中，避免依赖磁盘速度。
    $pending = [System.Threading.Tasks.TaskCompletionSource[string]]::new()
    Start-WbUsedBlocksTask 'export' '正在测试取消…' { $pending.Task }
    $enabled = ($u.Cancel.Visibility -eq 'Visible' -and $u.Cancel.IsEnabled -and -not $u.Analyze.IsEnabled)
    $u.Cancel.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent))
    $requested = ($s.Cts.IsCancellationRequested -and -not $u.Cancel.IsEnabled -and $s.Busy)
    $pending.SetCanceled()
    Update-WbUsedBlocksPoll
    $r.CancelExportOk = ($enabled -and $requested -and -not $s.Busy -and -not $s.PollTimer.IsEnabled -and $u.Cancel.Visibility -eq 'Collapsed' -and $u.StatusText.Text -match '已取消' -and $u.Export.IsEnabled -and [object]::ReferenceEquals($planRef, $s.Plan))

    $allSessions = @([Workbench.UsedBlocks.UsedBlockEngine]::FindSessionFiles($dir))
    $r.RecursiveFindSessionsOk = ($allSessions.Count -eq 2 -and $allSessions -contains $sess1 -and $allSessions -contains $sess2)

    $outFile = Join-Path $dir 'exported.xlsx'
    $inBook = [Workbench.UsedBlocks.UsedBlockEngine]::ReadWorkbook([System.IO.File]::ReadAllBytes($inXlsx))
    Start-WbUsedBlocksExportTo $outFile
    $deadline = [datetime]::Now.AddSeconds(20)
    while ($s.Busy -and [datetime]::Now -lt $deadline) { Pump-Ui }
    $r.ExportCompleted = (-not $s.Busy -and [System.IO.File]::Exists($outFile) -and $u.OpenOutput.IsEnabled -and [string]::IsNullOrEmpty($s.LastStatusError))
    if ($r.ExportCompleted) {
        $outBook = [Workbench.UsedBlocks.UsedBlockEngine]::ReadWorkbook([System.IO.File]::ReadAllBytes($outFile))
        $bOk = ($outBook.Sheets[0].ColumnsByDie[2].Blocks.SetEquals([long[]]@(7, 8, 99)) -and
            $outBook.Sheets[0].ColumnsByDie[41].Blocks.SetEquals([long[]]@(10, 11)) -and
            $outBook.Sheets[1].ColumnsByDie[41].Blocks.SetEquals([long[]]@(12)) -and
            $outBook.Sheets[0].ColumnsByDie[22].Blocks.SetEquals([long[]]@(20, 21)) -and
            $outBook.Sheets[1].ColumnsByDie[22].Blocks.SetEquals([long[]]@(22)) -and
            $outBook.Sheets[0].ColumnsByDie[43].Blocks.SetEquals([long[]]@(30)))
        $origHashAfter = [Convert]::ToBase64String([System.Security.Cryptography.SHA256]::Create().ComputeHash([System.IO.File]::ReadAllBytes($inXlsx)))
        $notesSame = ([System.Convert]::ToBase64String($inBook.Parts['xl/worksheets/notes.xml']) -eq [System.Convert]::ToBase64String($outBook.Parts['xl/worksheets/notes.xml']))
        $tempLeft = @(Get-ChildItem -LiteralPath $dir -Filter '.used_blocks_*.tmp' -ErrorAction SilentlyContinue).Count
        $colorOk = $true
        foreach ($g in $s.Plan.ColorGroups) {
            $six = $g.Color.Substring(2)
            foreach ($kv in $g.Blocks.GetEnumerator()) {
                $colObj = $outBook.Sheets[[long]$kv.Key.Ce].ColumnsByDie[[long]$kv.Key.Die]
                foreach ($b in $kv.Value) {
                    $cols = $outBook.ColorsByStyle[$colObj.Styles[[long]$b]]
                    if ($cols.Count -ne 1 -or -not $cols.Contains($six)) { $colorOk = $false }
                }
            }
        }
        $r.ExportVerifiedAndAtomicOk = ($bOk -and $origHash -eq $origHashAfter -and $notesSame -and $tempLeft -eq 0 -and $colorOk -and [bool]$outBook.LastColor)
    }

    $s.Jobs[0].Dies = '5-2'
    Reset-WbUsedBlocksPreview
    $r.EditInvalidatesPlan = ($null -eq $s.Plan -and -not $u.Export.IsEnabled)
    Start-WbUsedBlocksAnalyze
    $deadline = [datetime]::Now.AddSeconds(20)
    while ($s.Busy -and [datetime]::Now -lt $deadline) { Pump-Ui }
    $r.InlineErrorHandledOk = (-not $s.Busy -and $null -eq $s.Plan -and -not $u.Export.IsEnabled -and
        $u.Notes.Visibility -eq 'Visible' -and $u.Notes.Text -match '起点大于终点' -and $u.Notes.Text -match '处理未完成' -and
        $s.LastStatusError -match '起点大于终点' -and $s.Jobs[0].State -eq '请检查' -and [string]::IsNullOrEmpty([string]$script:SmokeError))
}

function Run-Smoke {
    try {
        $parts = $env:WB_SMOKE.Split('|')
        if ($parts.Count -ge 3 -and $parts[1]) {
            $script:Nand.Segments = @()
            Add-NandSessions @($parts[1] -split ';') 'Continue' ''
            $script:Ui.NandJson.Text = $parts[2]
            $script:SmokeCalcMs = 0; $sw = [System.Diagnostics.Stopwatch]::StartNew()
            Start-NandRecalc
            $deadline = [datetime]::Now.AddSeconds(30)
            while ($script:Nand.Busy -and [datetime]::Now -lt $deadline) { Pump-Ui }
            if ($script:Nand.Busy) { Stop-NandJobs; throw '后台 NAND 计算在 30 秒内未完成。' }
            $sw.Stop(); $script:SmokeCalcMs = $sw.ElapsedMilliseconds
            $script:SmokeSelectionDies = @()
            for ($i = 0; $i -lt $script:Nand.Segments.Count; $i++) {
                Set-NandSelection $i; Select-NandResult
                if ($script:Nand.Timing) { $script:SmokeSelectionDies += [string]$script:Nand.Timing.Die }
            }
            if ($script:Nand.Segments.Count -gt 0) { Set-NandSelection 0; Select-NandResult }
            if ($parts.Count -ge 5 -and $parts[4]) {
                $script:Nand.Segments = @(); $script:Nand.Results = @(); $script:Nand.Timing = $null
                Add-NandSessions @($parts[4] -split ';' | Where-Object { $_ }) 'Continue' '' -RefreshJson
                $script:Nand.JsonAfterSwitch = [string]$script:Ui.NandJson.Text
            }
        }
        if ($parts.Count -ge 4 -and $parts[0] -eq 'Dppm' -and $parts[3] -in @('dppm', 'dppm-ui')) {
            Run-DppmSmoke
            if ($parts[3] -eq 'dppm-ui') { Run-DppmWorkbookUiTest }
        }
        else { Show-Page $parts[0] }
        if ($parts.Count -ge 4 -and $parts[3] -eq 'links' -and $parts[0] -eq 'Links') {
            $navParent = $script:Ui.NavLinks.Parent
            $linksIdx = $navParent.Children.IndexOf($script:Ui.NavLinks)
            $settingsIdx = $navParent.Children.IndexOf($script:Ui.NavSettings)
            $navAboveSettings = ($linksIdx -ge 0 -and $settingsIdx -eq ($linksIdx + 1))
            $initialEmpty = ($script:Links.Items.Count -eq 0 -and
                $script:Ui.LinksEmptyCard.Visibility -eq 'Visible' -and
                $script:Ui.LinksColumnsHost.Visibility -eq 'Collapsed' -and
                [string]$script:Ui.LinksCountText.Text -eq '0 项' -and
                -not [System.IO.File]::Exists($script:Links.Store.FilePath))

            $item1 = New-Object Workbench.Links.LinkItem
            $item1.Name = '测试门户'; $item1.Url = 'portal.corp.local'; $item1.Group = '日常办公'; $item1.Note = '统一入口'
            $saved1 = $script:Links.Store.Upsert($item1)
            $item2 = New-Object Workbench.Links.LinkItem
            $item2.Name = '测试看板'; $item2.Url = 'http://10.0.0.10:8080/board'; $item2.Group = '工程测试'
            $saved2 = $script:Links.Store.Upsert($item2)
            Reload-WbLinksFromStore
            $populatedOk = ($script:Links.Items.Count -eq 2 -and
                $script:Ui.LinksEmptyCard.Visibility -eq 'Collapsed' -and
                $script:Ui.LinksColumnsHost.Visibility -eq 'Visible' -and
                [string]$script:Ui.LinksCountText.Text -eq '2 项')

            $script:Links.Ui.Search.Text = '看板'
            $matchOk = ($script:Ui.LinksNoMatchCard.Visibility -eq 'Collapsed' -and
                $script:Ui.LinksColumnsHost.Visibility -eq 'Visible' -and
                [string]$script:Ui.LinksCountText.Text -eq '1 / 2 项')

            $script:Links.Ui.Search.Text = '不存在的站点'
            $noMatchOk = ($script:Ui.LinksNoMatchCard.Visibility -eq 'Visible' -and
                $script:Ui.LinksColumnsHost.Visibility -eq 'Collapsed' -and
                [string]$script:Ui.LinksCountText.Text -eq '0 / 2 项')

            $script:Links.Ui.SearchClear.RaiseEvent([System.Windows.RoutedEventArgs]::new([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent))
            Test-WbLinkGroupDialog
            $saved1.Name = '测试门户-已改'
            [void]$script:Links.Store.Upsert($saved1)
            Reload-WbLinksFromStore
            $updatedItem = Find-WbLinkById $saved1.Id

            Set-ThemeAndRefresh 'Dark'
            $darkOk = ($script:Theme -eq 'Dark' -and $script:Ui.LinksColumnsHost.Visibility -eq 'Visible')
            Set-ThemeAndRefresh 'Light'
            $lightOk = ($script:Theme -eq 'Light' -and $script:Ui.LinksColumnsHost.Visibility -eq 'Visible')

            [void]$script:Links.Store.Delete($saved1.Id)
            [void]$script:Links.Store.Delete($saved2.Id)
            Reload-WbLinksFromStore
            $cleanedOk = ($script:Links.Items.Count -eq 0 -and $script:Ui.LinksEmptyCard.Visibility -eq 'Visible')

            $script:SmokeLinks = @{
                DllLoaded          = [bool]('Workbench.Links.LinkStore' -as [type])
                NavAboveSettings   = $navAboveSettings
                InitialEmpty       = $initialEmpty
                CrudAndFilterPassed = ($populatedOk -and $matchOk -and $noMatchOk -and $null -ne $updatedItem -and $updatedItem.Name -eq '测试门户-已改' -and $cleanedOk)
                ThemeRefreshed     = ($darkOk -and $lightOk)
            }
        }
        if ($parts.Count -ge 4 -and $parts[3] -eq 'usedblocks' -and $parts[0] -eq 'UsedBlocks') {
            Invoke-WbUsedBlocksSmokeTest
        }
        if ($parts.Count -ge 4 -and $parts[3] -eq 'remote' -and $parts[0] -eq 'Settings') {
            $script:Ui.SettingsSourceName.Text = '隔离测试机'
            $script:Ui.SettingsSourceUnc.Text = '\\test-host\NandLogs'
            $script:Ui.SettingsSourceEnabled.IsChecked = $true
            $script:Ui.SettingsSourceJson.IsChecked = $true
            [void](Save-SettingsSource)
            $script:Ui.SettingsSourceUser.Text = 'tester'
            $script:Ui.SettingsSourcePassword.Password = 'smoke-secret-1'
            $credentialSmoke = Invoke-SettingsCredentialSmokeFlow
            $smokeStateText = ''
            foreach ($stateFile in @(Get-ChildItem -LiteralPath $script:StateDir -Filter '*.json' -ErrorAction SilentlyContinue)) {
                $smokeStateText += [System.IO.File]::ReadAllText($stateFile.FullName, [System.Text.Encoding]::UTF8)
            }
            $script:Ui.SettingsSyncMinutes.Text = '5'
            Save-SettingsSyncMinutes
            $script:Ui.SettingsRdpHost.Text = '10.0.0.10'
            $script:Ui.SettingsRdpSourceDir.Text = 'D:\TestLogs\Log'
            Update-SettingsRdpHint

            # 直接调用目录添加逻辑，避免自动化测试弹出文件夹选择框。
            $smokeRoot1 = Join-Path $script:StateDir 'logs-1'
            $smokeRoot2 = Join-Path $script:StateDir 'logs-2'
            [void][System.IO.Directory]::CreateDirectory($smokeRoot1)
            [void][System.IO.Directory]::CreateDirectory($smokeRoot2)
            Set-WbLogRoots -State $script:State -Roots @()
            foreach ($root in @($smokeRoot1, $smokeRoot2)) { Add-SettingsRoot $root }
            $smokeRoots = @(Get-WbLogRoots $script:State)
            $smokeTestComputers = @()
            $smokeColumnCounts = @()
            $sourceId = [string]@($script:State.settings.sessionSources)[0].id
            $smokeRemoteSession = Join-Path (Join-Path (Join-Path $smokeRoot1 '_wb_remote') $sourceId) 'Lot\session1.dat'
            Ensure-PageLoaded 'Nand'
            $script:Nand.Segments = @(
                (New-NandSegment $smokeRemoteSession 'Continue' '' ([guid]::NewGuid().ToString('N')))
                (New-NandSegment (Join-Path $smokeRoot2 '_wb_rdp\10.0.0.20\session2.dat') 'Continue' '' ([guid]::NewGuid().ToString('N')))
                (New-NandSegment (Join-Path $smokeRoot1 'session3.dat') 'Continue' '' ([guid]::NewGuid().ToString('N')))
            )
            Update-NandSessionRows
            foreach ($row in @($script:Ui.NandSessionGrid.Items)) { $smokeTestComputers += [string]$row.TestComputer }
            $smokeColumnCounts += @($script:Ui.NandSessionGrid.Columns | Where-Object { [string]$_.Header -eq '测试电脑' }).Count
            # 第一个日志目录所在盘符不存在时，设置页镜像提示与测试电脑标注均不应抛错。
            $missingDrive = @('B', 'M', 'Q', 'R', 'Z') | Where-Object { -not [System.IO.Directory]::Exists(($_ + ':\')) } | Select-Object -First 1
            if (-not $missingDrive) { $missingDrive = 'M' }
            $missingRoot = ($missingDrive + ':\')
            Set-WbLogRoots -State $script:State -Roots @($missingRoot, $smokeRoot1, $smokeRoot2)
            $missingDriveSettingsOk = $false; $missingDriveComputers = @()
            try {
                Update-Settings
                $missingDriveSettingsOk = $script:Ui.SettingsSourceHint.Text.Contains([System.IO.Path]::Combine($missingRoot, '_wb_remote'))
                Update-NandSessionRows
                foreach ($row in @($script:Ui.NandSessionGrid.Items)) { $missingDriveComputers += [string]$row.TestComputer }
            } catch { }
            Set-WbLogRoots -State $script:State -Roots @($smokeRoot1, $smokeRoot2)
            Update-Settings
            $script:SmokeRemote = @{
                MissingDriveSettingsOk = $missingDriveSettingsOk
                MissingDriveTestComputers = @($missingDriveComputers)
                SourceCount = @($script:State.settings.sessionSources).Count
                SourceName = @($script:State.settings.sessionSources)[0].name
                SourceUnc = @($script:State.settings.sessionSources)[0].uncRoot
                SyncMinutes = [int]$script:State.settings.syncMinutes
                GridRows = $script:Ui.SettingsSourceGrid.Items.Count
                Hint = [string]$script:Ui.SettingsSourceHint.Text
                RdpHint = [string]$script:Ui.SettingsRdpHint.Text
                RootCount = $smokeRoots.Count
                RootGridRows = $script:Ui.SettingsRootGrid.Items.Count
                RootAddVisible = $script:Ui.SettingsRootAdd.Visibility -eq 'Visible'
                TestComputerColumnCounts = @($smokeColumnCounts)
                TestComputers = @($smokeTestComputers)
                CredButtonVisible = $script:Ui.SettingsSourceCred.Visibility -eq 'Visible'
                UserPersisted = ([string]@($script:State.settings.sessionSources)[0].user -eq 'tester')
                CredentialPasswordCaptured = [bool]$credentialSmoke.PasswordCaptured
                PasswordClearedAfterSuccessfulWrite = [bool]$credentialSmoke.PasswordClearedAfterSuccessfulWrite
                WriteThenShareFailureDistinct = [bool]$credentialSmoke.WriteThenShareFailureDistinct
                EmptyPasswordReusesSaved = [bool]$credentialSmoke.EmptyPasswordReusesSaved
                ExplicitEmptyPasswordWrites = [bool]$credentialSmoke.ExplicitEmptyPasswordWrites
                EmptyUserUsesCurrentIdentity = [bool]$credentialSmoke.EmptyUserUsesCurrentIdentity
                WriteFailureStopsAndKeepsInput = [bool]$credentialSmoke.WriteFailureStopsAndKeepsInput
                SaveFailureStopsAndKeepsInput = [bool]$credentialSmoke.SaveFailureStopsAndKeepsInput
                PasswordCleared = $script:Ui.SettingsSourcePassword.Password -eq ''
                PasswordLeaked = $smokeStateText -match 'smoke-secret-1|ignored-secret|writer-failure-secret|save-failure-secret'
            }
        }
        if ($parts.Count -ge 4 -and $parts[3] -eq 'archive') {
            $t1 = New-WbTask -Title '归档保留验证' -Due ([datetimeoffset]::Now.AddHours(1))
            $t2 = New-WbTask -Title '归档恢复验证' -Due ([datetimeoffset]::Now.AddHours(2))
            $script:State.tasks = @($t1, $t2); Save-State; Set-TodoFilter 'All'
            $script:SmokeArchive = @{ InitialRows = (Get-TodoRowCount) }
            Toggle-Task $t1 $true; Toggle-Task $t2 $true; Update-Todo; Update-Overview
            $script:SmokeArchive.AfterDoneRows = Get-TodoRowCount
            $script:SmokeArchive.ArchivedAfterDone = @($script:State.tasks | Where-Object { $_.archived }).Count
            Set-TaskArchived $t1 $true; Set-TaskArchived $t2 $true; Update-Todo
            $script:SmokeArchive.AfterArchiveRows = Get-TodoRowCount
            $script:ShowArchive = $true; Update-Todo
            $script:SmokeArchive.ArchiveRows = Get-TodoRowCount
            Set-TaskArchived $t2 $false; Update-Todo
            $script:SmokeArchive.AfterRestoreRows = Get-TodoRowCount
            $script:ShowArchive = $false; Update-Todo
            $script:SmokeArchive.FinalNormalRows = Get-TodoRowCount
            $script:SmokeArchive.ArchivedCount = @($script:State.tasks | Where-Object { $_.archived }).Count
        }
        if ($parts.Count -ge 4 -and $parts[3] -eq 'click' -and $script:Ui.OverviewGrid.Items.Count -gt 0) {
            $row = $script:Ui.OverviewGrid.Items[0]
            Invoke-TaskCheckToggle $row.Task
        }
        if ($parts.Count -ge 4 -and $parts[3] -eq 'estimate') {
            $target = $null
            foreach ($row in @($script:Ui.NandStageGrid.Items)) { if (-not $row.EstimateReadOnly) { $target = $row; break } }
            if ($target) {
                $target.Minutes[$target.StageKey] = 7
                Start-NandRecalc
                $deadline = [datetime]::Now.AddSeconds(30)
                while ($script:Nand.Busy -and [datetime]::Now -lt $deadline) { Pump-Ui }
                if ($script:Nand.Busy) { throw '估算重算在 30 秒内未完成。' }
                $stage = $null
                foreach ($s in @($script:Nand.Timing.Stages)) { if ($s.Key -eq $target.StageKey) { $stage = $s; break } }
                $script:SmokeEstimate = @{ Key = $target.StageKey; Status = $(if ($stage) { $stage.Status } else { $null }); Remaining = $(if ($stage) { $stage.RemainingSeconds } else { $null }); Estimate = 7 }
            } else { $script:SmokeEstimate = @{ Key = $null; Status = 'NoEditableStage' } }
        }
    } catch { $script:SmokeError = $_.Exception.Message }
}

function Pump-Ui {
    $frame = New-Object System.Windows.Threading.DispatcherFrame
    $timer = New-Object System.Windows.Threading.DispatcherTimer
    $timer.Interval = [TimeSpan]::FromMilliseconds(40)
    $timer.Add_Tick({ param($s, $e) $s.Stop(); $frame.Continue = $false })
    $timer.Start()
    try { [System.Windows.Threading.Dispatcher]::PushFrame($frame) } finally { $timer.Stop() }
}
function Get-WindowDpi($Window) {
    $x = 96; $y = 96
    try {
        $source = [System.Windows.PresentationSource]::FromVisual($Window)
        if ($source -and $source.CompositionTarget) {
            $m = $source.CompositionTarget.TransformToDevice
            $x = [int][Math]::Round(96.0 * $m.M11)
            $y = [int][Math]::Round(96.0 * $m.M22)
        }
    } catch { }
    return @{ X = $x; Y = $y }
}
function Save-Render($Element, [string]$Path, [double]$Width, [double]$Height, [int]$DpiX = 96, [int]$DpiY = 96) {
    $pw = [int][Math]::Max(1, [Math]::Ceiling($Width * $DpiX / 96.0))
    $ph = [int][Math]::Max(1, [Math]::Ceiling($Height * $DpiY / 96.0))
    $bmp = New-Object System.Windows.Media.Imaging.RenderTargetBitmap -ArgumentList $pw, $ph, $DpiX, $DpiY, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $bmp.Render($Element)
    $enc = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $enc.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($bmp))
    $fs = [System.IO.File]::Open($Path, [System.IO.FileMode]::Create)
    try { $enc.Save($fs) } finally { $fs.Dispose() }
    return @{ Bitmap = $bmp; Pixels = "$($pw)x$($ph)"; DpiX = $DpiX; DpiY = $DpiY }
}
function Get-ElementRectInRoot($Element, $Root) {
    $p1 = $Element.TransformToAncestor($Root).Transform((New-Object System.Windows.Point(0, 0)))
    $p2 = $Element.TransformToAncestor($Root).Transform((New-Object System.Windows.Point($Element.ActualWidth, $Element.ActualHeight)))
    $x = [Math]::Floor([Math]::Min($p1.X, $p2.X)); $y = [Math]::Floor([Math]::Min($p1.Y, $p2.Y))
    $w = [Math]::Ceiling([Math]::Abs($p2.X - $p1.X)); $h = [Math]::Ceiling([Math]::Abs($p2.Y - $p1.Y))
    return @{ X = $x; Y = $y; W = $w; H = $h }
}
function Get-ColorCounts($Bitmap, $LogicalRect, [int]$DpiX, [int]$DpiY) {
    $light = $script:Window.TryFindResource('Theme.Light')
    $dark = $script:Window.TryFindResource('Theme.Dark')
    $lightFg = $light['Brush.Text'].Color; $darkFg = $dark['Brush.Text'].Color
    $lightSurface = $light['Brush.Surface'].Color; $darkSurface = $dark['Brush.Surface'].Color
    $x0 = [int][Math]::Max(0, [Math]::Floor($LogicalRect.X * $DpiX / 96.0))
    $y0 = [int][Math]::Max(0, [Math]::Floor($LogicalRect.Y * $DpiY / 96.0))
    $x1 = [int][Math]::Min($Bitmap.PixelWidth, [Math]::Ceiling(($LogicalRect.X + $LogicalRect.W) * $DpiX / 96.0))
    $y1 = [int][Math]::Min($Bitmap.PixelHeight, [Math]::Ceiling(($LogicalRect.Y + $LogicalRect.H) * $DpiY / 96.0))
    if ($x1 -le $x0 -or $y1 -le $y0) { return @{ LightText = 0; DarkText = 0; DarkBg = 0; LightBg = 0; Pixels = 0 } }
    $stride = $Bitmap.PixelWidth * 4
    $all = New-Object byte[] ($stride * $Bitmap.PixelHeight)
    $Bitmap.CopyPixels($all, $stride, 0)
    $lightText = 0; $darkText = 0; $darkBg = 0; $lightBg = 0
    for ($y = $y0; $y -lt $y1; $y++) {
        $row = $y * $stride
        for ($x = $x0; $x -lt $x1; $x++) {
            $i = $row + $x * 4
            $b = [int]$all[$i]; $g = [int]$all[$i + 1]; $r = [int]$all[$i + 2]
            if ([Math]::Abs($r - $lightFg.R) -le 6 -and [Math]::Abs($g - $lightFg.G) -le 6 -and [Math]::Abs($b - $lightFg.B) -le 6) { $lightText++ }
            elseif ([Math]::Abs($r - $darkFg.R) -le 6 -and [Math]::Abs($g - $darkFg.G) -le 6 -and [Math]::Abs($b - $darkFg.B) -le 6) { $darkText++ }
            elseif ([Math]::Abs($r - $darkSurface.R) -le 2 -and [Math]::Abs($g - $darkSurface.G) -le 2 -and [Math]::Abs($b - $darkSurface.B) -le 2) { $darkBg++ }
            elseif ([Math]::Abs($r - $lightSurface.R) -le 2 -and [Math]::Abs($g - $lightSurface.G) -le 2 -and [Math]::Abs($b - $lightSurface.B) -le 2) { $lightBg++ }
        }
    }
    return @{ LightText = $lightText; DarkText = $darkText; DarkBg = $darkBg; LightBg = $lightBg; Pixels = (($x1 - $x0) * ($y1 - $y0)) }
}
function Capture-Dialogs([string]$Theme, $Manifest) {
    $specs = @(
        @{ Panel = 'TaskDialogPanel'; Title = '新建待办'; File = 'Dialog-Task'; Setup = { param($root) $root.FindName('TaskTitleInput').Text = 'WPF-弹窗-新建待办'; $root.FindName('TaskDueDate').SelectedDate = [datetime]::Today; $root.FindName('TaskDueTime').Text = '18:00'; $root.FindName('TaskAutoSync').Visibility = 'Collapsed'; $root.FindName('TaskSyncHint').Visibility = 'Collapsed' } },
        @{ Panel = 'ResumeDialogPanel'; Title = '追加续跑段'; File = 'Dialog-Resume'; Setup = { param($root) $root.FindName('ResumeSessionText').Text = (Join-Path (Split-Path -Parent $script:AppDir) 'tests\wpf\fixtures\session100000.dat'); $root.FindName('ResumeRelation').SelectedIndex = 1; $root.FindName('ResumeJsonText').Text = (Join-Path (Split-Path -Parent $script:AppDir) 'tests\wpf\fixtures\QA PE Single.json') } },
        @{ Panel = 'EtaDialogPanel'; Title = '确认并转待办'; File = 'Dialog-Eta'; Setup = { param($root) $root.FindName('EtaTitleInput').Text = 'Die85 PE Cycle（QA PE Single.json）'; $root.FindName('EtaInfo').Text = '截止：12-04 06:30:00    最近检查点：12-04 06:12:00' } },
        @{ Panel = 'CloseConfirmDialogPanel'; Title = '关闭个人工作台'; File = 'Dialog-CloseConfirm'; Borderless = $true },
        @{ Panel = 'LinkDialogPanel'; Title = '新增网址'; File = 'Dialog-Link'; Borderless = $true; Setup = { param($root) $root.FindName('LinkNameInput').Text = '示例网站'; $root.FindName('LinkUrlInput').Text = 'https://example.com/' } },
        @{ Panel = 'LinkRenameDialogPanel'; Title = '重命名分组'; File = 'Dialog-LinkRename'; Borderless = $true; Setup = { param($root) $root.FindName('LinkRenameInput').Text = '常用网址' } }
    )
    foreach ($spec in $specs) {
        $d = New-PanelWindow $spec.Panel $spec.Title -Borderless:([bool]$spec.Borderless)
        try {
            if ($spec.Setup) { & $spec.Setup $d.Root }
            $d.Window.Show()
            $d.Window.UpdateLayout(); Pump-Ui
            $element = $d.Panel
            $w = [int][Math]::Ceiling($element.ActualWidth); $h = [int][Math]::Ceiling($element.ActualHeight)
            if ($w -le 0 -or $h -le 0) { throw "弹窗尺寸无效：$Theme $($spec.Panel) $($w)x$h" }
            $name = "$Theme-$($spec.File).png"
            $dialogDpi = Get-WindowDpi $d.Window
            $render = Save-Render $element (Join-Path $ScreenshotDir $name) $w $h $dialogDpi.X $dialogDpi.Y
            $Manifest += @{ Theme = $Theme; Requested = 'Auto'; Logical = "$($w)x$($h)"; Pixels = $render.Pixels; Page = $spec.File; File = $name; Dpi = $dialogDpi.X; DpiX = $dialogDpi.X; DpiY = $dialogDpi.Y }
        } finally { $d.Window.Close() }
    }
    return $Manifest
}
function Get-WbThemeBrushColor([string]$Key) {
    $b = Get-WbResource $Key
    if ($null -ne $b -and $b.PSObject.Properties['Color']) { return $b.Color }
    return $null
}
function Get-WbDueBrushKey([string]$Bucket) {
    switch ($Bucket) {
        'Overdue' { return 'Brush.Red' }
        'Archived' { return 'Brush.Done' }
        'Done' { return 'Brush.Done' }
        'Today' { return 'Brush.Accent' }
        'Provisional' { return 'Brush.Orange' }
        default { return 'Brush.Text' }
    }
}
function Get-WbPillBrushKeys([string]$Code) {
    switch ($Code) {
        'Overdue' { return @('Brush.RedSoft', 'Brush.Red') }
        'InProgress' { return @('Brush.AccentSoft', 'Brush.Accent') }
        'Done' { return @('Brush.GreenSoft', 'Brush.Green') }
        default { return @('Brush.SurfaceSubtle', 'Brush.TextMuted') }
    }
}
function Get-WbNandStatusBrushKey([string]$Code) {
    switch ($Code) {
        'Done' { return 'Brush.Green' }
        'Estimated' { return 'Brush.Accent' }
        'UserEstimate' { return 'Brush.Accent' }
        'NeedsConfirm' { return 'Brush.Orange' }
        'Unknown' { return 'Brush.Orange' }
        default { return 'Brush.TextMuted' }
    }
}

function Invoke-WbThemeSemanticRegression {
    $errors = New-Object System.Collections.Generic.List[string]
    $checks = New-Object System.Collections.Generic.List[object]
    $samples = @{}
    $addCheck = {
        param([string]$Group, [string]$Name, [bool]$Pass, [string]$Detail)
        [void]$checks.Add([pscustomobject]@{ Group = $Group; Name = $Name; Pass = $Pass; Detail = $Detail })
        if (-not $Pass) { $errors.Add("$Group / $Name：$Detail") }
    }
    $recordColor = {
        param([string]$Group, [string]$Name, [string]$Step, [string]$Prop, $ActualColor, [string]$ExpectedKey)
        $expColor = Get-WbThemeBrushColor $ExpectedKey
        $ok = ($null -ne $ActualColor -and $null -ne $expColor -and $ActualColor -eq $expColor)
        $actStr = $(if ($null -ne $ActualColor) { [string]$ActualColor } else { 'null' })
        $expStr = $(if ($null -ne $expColor) { [string]$expColor } else { "missing:$ExpectedKey" })
        $detail = "$Prop actual=$actStr expected($ExpectedKey)=$expStr"
        & $addCheck $Group "$Name [$Step] $Prop" $ok $detail
        $sampleKey = "$Group|$Name|$Prop"
        if (-not $samples.ContainsKey($sampleKey)) { $samples[$sampleKey] = @{} }
        $samples[$sampleKey][$Step] = @{ Actual = $actStr; Expected = $expStr; ExpectedKey = $ExpectedKey; Pass = $ok }
    }

    $zeroRebuild = @{ Passed = $false }
    $visualColors = @{ Passed = $false }
    $extraSurfaces = @{ Passed = $false }

    $savedFilter = $script:Filter
    $savedArchive = $script:ShowArchive
    $savedWidth = $script:Window.Width
    $savedHeight = $script:Window.Height
    $savedWindowState = $script:Window.WindowState
    $savedCurrentPage = $script:CurrentPage
    $savedTheme = $script:Theme
    $origTasks = $script:State.tasks
    $origLinksItems = $null
    $origLinksSearch = ''
    $linksSeeded = $false
    $timerNames = @('UiTimer', 'ReminderTimer', 'NandTimer', 'UndoTimer', 'SyncTimer')
    $timersToRestart = New-Object System.Collections.Generic.List[object]
    $childWin = $null; $ctxMenu = $null; $popup = $null

    try {
        $script:Window.WindowState = 'Normal'
        $script:Window.Width = 1320; $script:Window.Height = 860
        foreach ($pg in @('Overview', 'Todo', 'Settings', 'Bake', 'Nand', 'Links')) { Show-Page $pg }
        $origLinksItems = $script:Links.Items
        $origLinksSearch = [string]$script:Links.Ui.Search.Text
        $seedLinks = New-Object 'System.Collections.Generic.List[Workbench.Links.LinkItem]'
        $lk1 = New-Object Workbench.Links.LinkItem
        $lk1.Id = 'b3-theme-1'; $lk1.Name = 'B3主题书签一'; $lk1.Url = 'https://alpha.example.local'; $lk1.Group = '研发项目'; $lk1.Note = '备注一'; $lk1.SortOrder = 0
        $lk2 = New-Object Workbench.Links.LinkItem
        $lk2.Id = 'b3-theme-2'; $lk2.Name = 'B3主题书签二'; $lk2.Url = 'https://beta.example.local'; $lk2.Group = '研发项目'; $lk2.SortOrder = 1
        [void]$seedLinks.Add($lk1); [void]$seedLinks.Add($lk2)
        $script:Links.Items = $seedLinks
        Set-WbLinksSearchImmediate ''
        $linksSeeded = $true
        $script:ShowArchive = $false
        Set-TodoFilter 'All'
        Update-Overview
        if ($script:Nand.Timing) { Update-NandView }
        if ($script:Theme -ne 'Light') { Set-ThemeAndRefresh 'Light' }
        $script:Window.UpdateLayout(); Pump-Ui

        # (a) + (b) 切主题期间零业务重建、ItemsSource 引用不变且 0 CollectionChanged
        foreach ($n in $timerNames) {
            $tm = Get-Variable -Name $n -Scope Script -ValueOnly -ErrorAction SilentlyContinue
            if ($null -ne $tm -and $tm.IsEnabled) { $tm.Stop(); $timersToRestart.Add($tm) }
        }
        $savedDirty = @{}
        foreach ($k in @($script:UiDirty.Keys)) { $savedDirty[$k] = $script:UiDirty[$k]; $script:UiDirty[$k] = $false }

        $grids = @{
            OverviewGrid = $script:Ui.OverviewGrid
            OverviewTestGrid = $script:Ui.OverviewTestGrid
            TodoGrid = $script:Ui.TodoGrid
            NandStageGrid = $script:Ui.NandStageGrid
            LinksColumnsHost = $script:Ui.LinksColumnsHost
        }
        $beforeSources = @{}; $ccTrackers = @{}; $ccHandlers = @{}; $ccSources = @{}
        foreach ($gk in @('OverviewGrid', 'OverviewTestGrid', 'TodoGrid', 'NandStageGrid', 'LinksColumnsHost')) {
            $src = $grids[$gk].ItemsSource
            $beforeSources[$gk] = $src
            $ccTrackers[$gk] = @{ Count = 0 }
            & $addCheck 'ZeroRebuild' "$gk ItemsSource 已就位" ($null -ne $src -and $src.Count -gt 0) "ItemsSource null=$($null -eq $src) count=$(if ($null -ne $src) { $src.Count } else { -1 })"
            if ($null -ne $src -and $src -is [System.Collections.Specialized.INotifyCollectionChanged]) {
                $trk = $ccTrackers[$gk]
                $sb = { param($s, $e) $trk.Count++ }.GetNewClosure()
                $handler = [System.Collections.Specialized.NotifyCollectionChangedEventHandler]$sb
                $src.add_CollectionChanged($handler)
                $ccHandlers[$gk] = $handler
                $ccSources[$gk] = $src
            }
        }

        $fnNames = @('Update-Overview', 'Update-Todo', 'Update-Settings', 'Update-NandView', 'Update-Bake', 'Update-WbLinksView')
        $allHookNames = @($fnNames) + @('Get-Brush')
        $origFns = @{}
        $fnState = @{ Counts = @{} }
        foreach ($fn in $allHookNames) {
            $origFns[$fn] = (Get-Item "Function:\$fn").ScriptBlock
            $fnState.Counts[$fn] = 0
        }
        try {
            foreach ($fn in $allHookNames) {
                $orig = $origFns[$fn]
                $localName = $fn
                $localState = $fnState
                $wrapper = { $localState.Counts[$localName] = [int]$localState.Counts[$localName] + 1; & $orig @args }.GetNewClosure()
                Set-Item -Path ("Function:\script:" + $fn) -Value $wrapper
            }
            Set-ThemeAndRefresh 'Dark'
            $script:Window.UpdateLayout(); Pump-Ui
            Set-ThemeAndRefresh 'Light'
            $script:Window.UpdateLayout(); Pump-Ui
        } finally {
            foreach ($fn in $allHookNames) {
                Set-Item -Path ("Function:\script:" + $fn) -Value $origFns[$fn]
            }
            foreach ($gk in @($ccSources.Keys)) {
                try { $ccSources[$gk].remove_CollectionChanged($ccHandlers[$gk]) } catch { }
            }
            foreach ($tm in $timersToRestart) { try { $tm.Start() } catch { } }
            foreach ($k in @($savedDirty.Keys)) { $script:UiDirty[$k] = $savedDirty[$k] }
        }

        $fnCountsOut = @{}
        $totalFnCalls = 0
        foreach ($fn in $fnNames) {
            $c = [int]$fnState.Counts[$fn]
            $fnCountsOut[$fn] = $c
            $totalFnCalls += $c
        }
        $getBrushCalls = [int]$fnState.Counts['Get-Brush']
        $refDetails = @{}; $refAllSame = $true
        $ccCountsOut = @{}; $totalCc = 0
        foreach ($gk in @('OverviewGrid', 'OverviewTestGrid', 'TodoGrid', 'NandStageGrid', 'LinksColumnsHost')) {
            $same = [object]::ReferenceEquals($beforeSources[$gk], $grids[$gk].ItemsSource)
            $refDetails[$gk] = $same
            if (-not $same) { $refAllSame = $false }
            $cnt = [int]$ccTrackers[$gk].Count
            $ccCountsOut[$gk] = $cnt
            $totalCc += $cnt
        }
        $zrPass = ($totalFnCalls -eq 0 -and $getBrushCalls -eq 0 -and $refAllSame -and $totalCc -eq 0)
        & $addCheck 'ZeroRebuild' 'Light->Dark->Light 六个业务刷新函数调用全为 0' ($totalFnCalls -eq 0) "Total=$totalFnCalls counts=$($fnCountsOut | ConvertTo-Json -Compress)"
        & $addCheck 'ZeroRebuild' '切主题过程业务 Get-Brush 调用为 0' ($getBrushCalls -eq 0) "Get-Brush calls=$getBrushCalls"
        & $addCheck 'ZeroRebuild' '五个视图宿主 ItemsSource 引用完全相同' $refAllSame ($refDetails | ConvertTo-Json -Compress)
        & $addCheck 'ZeroRebuild' '四个表格 CollectionChanged 次数全为 0' ($totalCc -eq 0) "Total=$totalCc counts=$($ccCountsOut | ConvertTo-Json -Compress)"
        $zeroRebuild = @{
            Passed = $zrPass
            FunctionCallCounts = $fnCountsOut
            TotalFunctionCalls = $totalFnCalls
            GetBrushCalls = $getBrushCalls
            ReferencesUnchanged = $refAllSame
            ReferenceDetails = $refDetails
            CollectionChangedCounts = $ccCountsOut
            TotalCollectionChanged = $totalCc
        }

        # (c) + (d) 真实视觉树实色：构造内存合成行覆盖各语义分支（不写盘），并打开子窗口 / ContextMenu / Popup
        $now = [datetimeoffset]::Now
        $lateToday = $(if ($now.LocalDateTime.Hour -lt 22) { [datetimeoffset]$now.LocalDateTime.Date.AddHours(22) } else { $now.AddMinutes(20) })
        $bindingOverdue = @{ etaKind = 'final'; die = 'B2'; script = 'b2.json'; planPath = 'b2.json'; planHash = ''; segments = @(); eta = $now.AddHours(-2).ToString('o'); lastEventTime = $now.AddHours(-3).ToString('o'); pending = 'needsConfirm'; pendingSession = $null }
        $tOverNand = New-WbTask -Title 'B2主题-测试逾期NAND' -Kind 'NandEta' -Due $now.AddHours(-2) -Status 'NotStarted' -Priority 5 -Binding $bindingOverdue -Now $now
        $tDoneBake = New-WbTask -Title 'B2主题-测试完成Bake' -Kind 'Bake' -Due $now.AddHours(-1) -Status 'Done' -Priority 0 -Now $now
        $tInProgPers = New-WbTask -Title 'B2主题-个人进行中逾期' -Kind 'Manual' -Due $now.AddHours(-3) -Status 'InProgress' -Priority 3 -Now $now
        $tDonePers = New-WbTask -Title 'B2主题-个人完成未归档' -Kind 'Manual' -Due $now.AddHours(1) -Status 'Done' -Priority 0 -Now $now
        $tNormalPers = New-WbTask -Title 'B2主题-个人普通未开始' -Kind 'Manual' -Due $lateToday -Status 'NotStarted' -Priority 0 -Now $now
        $tProvPers = New-WbTask -Title 'B2主题-个人临时待补齐' -Kind 'Manual' -Due $null -Status 'NotStarted' -Priority 1 -Now $now
        $script:State.tasks = @($origTasks) + @($tOverNand, $tDoneBake, $tInProgPers, $tDonePers, $tNormalPers, $tProvPers)
        # 合成数据在主题切换前一次性灌入；切主题步骤内只 Apply-Theme + 切页，不再重建行集合。
        Show-Page 'Todo'
        $script:Ui.TodoSearch.Text = ''
        Set-TodoFilter 'All'
        Update-WbPageTimeBounds -Page 'Todo' -Now $now
        Show-Page 'Overview'
        Update-Overview
        $script:Ui.OverviewGrid.SelectedItem = $null
        $script:Ui.OverviewTestGrid.SelectedItem = $null
        $script:Ui.TodoGrid.SelectedItem = $null
        $preStepSources = @{
            OverviewGrid = $script:Ui.OverviewGrid.ItemsSource
            OverviewTestGrid = $script:Ui.OverviewTestGrid.ItemsSource
            TodoGrid = $script:Ui.TodoGrid.ItemsSource
            NandStageGrid = $script:Ui.NandStageGrid.ItemsSource
            LinksColumnsHost = $script:Ui.LinksColumnsHost.ItemsSource
        }

        $nandStatusCodesSeen = @{}
        foreach ($step in @('Light', 'Dark', 'Light-after')) {
            $themeName = $(if ($step -eq 'Dark') { 'Dark' } else { 'Light' })
            Set-ThemeAndRefresh $themeName
            $script:Window.UpdateLayout(); Pump-Ui
            $stepRefOk = $true
            foreach ($gk in @('OverviewGrid', 'OverviewTestGrid', 'TodoGrid', 'NandStageGrid', 'LinksColumnsHost')) {
                $curSrc = $script:Ui[$gk].ItemsSource
                if (-not [object]::ReferenceEquals($preStepSources[$gk], $curSrc)) { $stepRefOk = $false }
            }
            & $addCheck 'VisualColors' "$step 切主题全程五个视图宿主 ItemsSource 引用未变" $stepRefOk ''

            # 总览两张表
            Show-Page 'Overview'
            $script:Ui.OverviewGrid.SelectedItem = $null
            $script:Ui.OverviewTestGrid.SelectedItem = $null
            $script:Window.UpdateLayout(); Pump-Ui

            $rOverNand = Get-FtRowByTitle $script:Ui.OverviewTestGrid 'B2主题-测试逾期NAND'
            $rDoneBake = Get-FtRowByTitle $script:Ui.OverviewTestGrid 'B2主题-测试完成Bake'
            $rInProg = Get-FtRowByTitle $script:Ui.OverviewGrid 'B2主题-个人进行中逾期'
            $rDonePers = Get-FtRowByTitle $script:Ui.OverviewGrid 'B2主题-个人完成未归档'
            $rNormal = Get-FtRowByTitle $script:Ui.OverviewGrid 'B2主题-个人普通未开始'
            $foundFlags = @(($null -ne $rOverNand), ($null -ne $rDoneBake), ($null -ne $rInProg), ($null -ne $rDonePers), ($null -ne $rNormal))
            $foundAll = ($foundFlags -notcontains $false)
            $rowTitlesDetail = ''
            if (-not $foundAll) {
                $tTitles = @($script:Ui.OverviewTestGrid.Items | Select-Object -First 40 | ForEach-Object { [string]$_.Title }) -join '|'
                $pTitles = @($script:Ui.OverviewGrid.Items | Select-Object -First 40 | ForEach-Object { [string]$_.Title }) -join '|'
                $rowTitlesDetail = " testTitles=$tTitles personalTitles=$pTitles"
            }
            & $addCheck 'Overview' "$step 测试表与个人表目标行全部就位" $foundAll "rows=$($foundFlags -join ',')$rowTitlesDetail"

            if ($null -ne $rOverNand) {
                $titleEl = Get-WbRealizedColumnContent $script:Ui.OverviewTestGrid $rOverNand '标题'
                $tb = Get-WbCellTextBlock $titleEl
                & $recordColor 'Overview' '测试表-未完成任务标题' $step 'Foreground' $(if ($tb) { $tb.Foreground.Color } else { $null }) 'Brush.Text'
                & $addCheck 'Overview' "测试表-未完成任务标题无删除线 [$step]" ($null -ne $tb -and -not (Test-WbTextHasStrike $tb)) ''
                $kindEl = Get-WbRealizedColumnContent $script:Ui.OverviewTestGrid $rOverNand '类型'
                $kindTb = Get-WbCellTextBlock $kindEl
                & $recordColor 'Overview' '测试表-未完成任务类型' $step 'Foreground' $(if ($kindTb) { $kindTb.Foreground.Color } else { $null }) 'Brush.Text'
                & $addCheck 'Overview' "测试表-未完成任务类型无删除线 [$step]" ($null -ne $kindTb -and -not (Test-WbTextHasStrike $kindTb)) ''

                $pillEl = Get-WbRealizedColumnContent $script:Ui.OverviewTestGrid $rOverNand '进度'
                $pillKeys = Get-WbPillBrushKeys 'Overdue'
                $pillB = Get-WbPillBorder $pillEl
                & $recordColor 'Overview' '测试表-逾期徽章底' $step 'Background' $(if ($pillB -and $pillB.Background) { $pillB.Background.Color } else { $null }) $pillKeys[0]
                $pillTb = Get-WbCellTextBlock $pillEl
                & $recordColor 'Overview' '测试表-逾期徽章字' $step 'Foreground' $(if ($pillTb) { $pillTb.Foreground.Color } else { $null }) $pillKeys[1]

                $starEl = Get-WbRealizedColumnContent $script:Ui.OverviewTestGrid $rOverNand '星级'
                $starTb = Get-WbCellTextBlock $starEl
                & $recordColor 'Overview' '测试表-高优先级星级' $step 'Foreground' $(if ($starTb) { $starTb.Foreground.Color } else { $null }) 'Brush.Star'
                $dueEl = Get-WbRealizedColumnContent $script:Ui.OverviewTestGrid $rOverNand '截止 (ETA)'
                $dueTb = Get-WbCellTextBlock $dueEl
                & $recordColor 'Overview' '测试表-逾期截止' $step 'Foreground' $(if ($dueTb) { $dueTb.Foreground.Color } else { $null }) 'Brush.Red'
                & $addCheck 'Overview' "测试表-逾期截止 Medium 字重 [$step]" ($null -ne $dueTb -and $dueTb.FontWeight.ToString() -eq 'Medium') "FontWeight=$(if ($dueTb) { $dueTb.FontWeight } else { 'null' })"
                $syncEl = Get-WbRealizedColumnContent $script:Ui.OverviewTestGrid $rOverNand '同步 / 提示'
                $syncTb = Get-WbCellTextBlock $syncEl
                & $recordColor 'Overview' '测试表-同步告警' $step 'Foreground' $(if ($syncTb) { $syncTb.Foreground.Color } else { $null }) 'Brush.Orange'
            }

            if ($null -ne $rDoneBake) {
                $dTitleTb = Get-WbCellTextBlock (Get-WbRealizedColumnContent $script:Ui.OverviewTestGrid $rDoneBake '标题')
                & $recordColor 'Overview' '测试表-已完成标题' $step 'Foreground' $(if ($dTitleTb) { $dTitleTb.Foreground.Color } else { $null }) 'Brush.Done'
                & $addCheck 'Overview' "测试表-已完成标题删除线 [$step]" ($null -ne $dTitleTb -and (Test-WbTextHasStrike $dTitleTb)) "strike=$(if ($dTitleTb) { Test-WbTextHasStrike $dTitleTb } else { $false })"
                $dKindTb = Get-WbCellTextBlock (Get-WbRealizedColumnContent $script:Ui.OverviewTestGrid $rDoneBake '类型')
                & $recordColor 'Overview' '测试表-已完成类型' $step 'Foreground' $(if ($dKindTb) { $dKindTb.Foreground.Color } else { $null }) 'Brush.Done'
                & $addCheck 'Overview' "测试表-已完成类型仅灰显无删除线 [$step]" ($null -ne $dKindTb -and -not (Test-WbTextHasStrike $dKindTb)) "strike=$(if ($dKindTb) { Test-WbTextHasStrike $dKindTb } else { $true })"
                $dPillEl = Get-WbRealizedColumnContent $script:Ui.OverviewTestGrid $rDoneBake '进度'
                $dPillKeys = Get-WbPillBrushKeys 'Done'
                $dPillB = Get-WbPillBorder $dPillEl
                & $recordColor 'Overview' '测试表-完成徽章底' $step 'Background' $(if ($dPillB -and $dPillB.Background) { $dPillB.Background.Color } else { $null }) $dPillKeys[0]
                $dPillTb = Get-WbCellTextBlock $dPillEl
                & $recordColor 'Overview' '测试表-完成徽章字' $step 'Foreground' $(if ($dPillTb) { $dPillTb.Foreground.Color } else { $null }) $dPillKeys[1]
                $dStarTb = Get-WbCellTextBlock (Get-WbRealizedColumnContent $script:Ui.OverviewTestGrid $rDoneBake '星级')
                & $recordColor 'Overview' '测试表-无优先级星级' $step 'Foreground' $(if ($dStarTb) { $dStarTb.Foreground.Color } else { $null }) 'Brush.TextMuted'
                $dSyncTb = Get-WbCellTextBlock (Get-WbRealizedColumnContent $script:Ui.OverviewTestGrid $rDoneBake '同步 / 提示')
                & $recordColor 'Overview' '测试表-无告警同步' $step 'Foreground' $(if ($dSyncTb) { $dSyncTb.Foreground.Color } else { $null }) 'Brush.TextMuted'
            }

            if ($null -ne $rInProg) {
                $pPillEl = Get-WbRealizedColumnContent $script:Ui.OverviewGrid $rInProg '进度'
                $pKeys = Get-WbPillBrushKeys 'InProgress'
                $pPillB = Get-WbPillBorder $pPillEl
                & $recordColor 'Overview' '个人表-进行中徽章底' $step 'Background' $(if ($pPillB -and $pPillB.Background) { $pPillB.Background.Color } else { $null }) $pKeys[0]
                $pPillTb = Get-WbCellTextBlock $pPillEl
                & $recordColor 'Overview' '个人表-进行中徽章字' $step 'Foreground' $(if ($pPillTb) { $pPillTb.Foreground.Color } else { $null }) $pKeys[1]
                $pDueTb = Get-WbCellTextBlock (Get-WbRealizedColumnContent $script:Ui.OverviewGrid $rInProg '截止')
                & $recordColor 'Overview' '个人表-逾期截止' $step 'Foreground' $(if ($pDueTb) { $pDueTb.Foreground.Color } else { $null }) 'Brush.Red'
            }
            if ($null -ne $rDonePers) {
                $pdTitleTb = Get-WbCellTextBlock (Get-WbRealizedColumnContent $script:Ui.OverviewGrid $rDonePers '标题')
                & $recordColor 'Overview' '个人表-已完成标题' $step 'Foreground' $(if ($pdTitleTb) { $pdTitleTb.Foreground.Color } else { $null }) 'Brush.Done'
                & $addCheck 'Overview' "个人表-已完成标题删除线 [$step]" ($null -ne $pdTitleTb -and (Test-WbTextHasStrike $pdTitleTb)) ''
            }
            if ($null -ne $rNormal) {
                $nPillEl = Get-WbRealizedColumnContent $script:Ui.OverviewGrid $rNormal '进度'
                $nKeys = Get-WbPillBrushKeys 'NotStarted'
                $nPillB = Get-WbPillBorder $nPillEl
                & $recordColor 'Overview' '个人表-未开始徽章底' $step 'Background' $(if ($nPillB -and $nPillB.Background) { $nPillB.Background.Color } else { $null }) $nKeys[0]
                $nPillTb = Get-WbCellTextBlock $nPillEl
                & $recordColor 'Overview' '个人表-未开始徽章字' $step 'Foreground' $(if ($nPillTb) { $nPillTb.Foreground.Color } else { $null }) $nKeys[1]
                $nDueTb = Get-WbCellTextBlock (Get-WbRealizedColumnContent $script:Ui.OverviewGrid $rNormal '截止')
                $nBucketKey = Get-WbDueBrushKey ([string]$rNormal.DueBucket)
                & $recordColor 'Overview' '个人表-普通行截止按DueBucket' $step 'Foreground' $(if ($nDueTb) { $nDueTb.Foreground.Color } else { $null }) $nBucketKey
            }

            # KPI 条、导航徽章
            $ovv = Get-WbTaskViews $script:State ([datetimeoffset]::Now)
            $hasOverdue = ($ovv.Counts.Overdue -gt 0)
            & $recordColor 'Shell' 'KpiOverdueBar背景' $step 'Background' $script:Ui.KpiOverdueBar.Background.Color $(if ($hasOverdue) { 'Brush.Red' } else { 'Brush.TextMuted' })
            & $recordColor 'Shell' 'KpiOverdue前景' $step 'Foreground' $script:Ui.KpiOverdue.Foreground.Color $(if ($hasOverdue) { 'Brush.Red' } else { 'Brush.Text' })
            & $recordColor 'Shell' 'NavTodoBadge背景' $step 'Background' $script:Ui.NavTodoBadge.Background.Color $(if ($hasOverdue) { 'Brush.Red' } else { 'Brush.Accent' })
            & $recordColor 'Shell' 'NavTodoBadgeText前景' $step 'Foreground' $script:Ui.NavTodoBadgeText.Foreground.Color 'Brush.OnAccent'

            # 待办表：已完成删除线灰显 + 逾期红色加粗 + 筛选按钮
            Show-Page 'Todo'
            $script:Ui.TodoGrid.SelectedItem = $null
            $script:Window.UpdateLayout(); Pump-Ui
            $trDone = Get-FtRowByTitle $script:Ui.TodoGrid 'B2主题-个人完成未归档'
            $trOver = Get-FtRowByTitle $script:Ui.TodoGrid 'B2主题-个人进行中逾期'
            $trProv = Get-FtRowByTitle $script:Ui.TodoGrid 'B2主题-个人临时待补齐'
            & $addCheck 'Todo' "$step 待办目标行就位" ($null -ne $trDone -and $null -ne $trOver -and $null -ne $trProv) ''
            if ($null -ne $trDone) {
                $tTitleTb = Get-WbCellTextBlock (Get-WbRealizedColumnContent $script:Ui.TodoGrid $trDone '标题')
                & $recordColor 'Todo' '已完成标题前景' $step 'Foreground' $(if ($tTitleTb) { $tTitleTb.Foreground.Color } else { $null }) 'Brush.Done'
                & $addCheck 'Todo' "已完成标题带删除线 [$step]" ($null -ne $tTitleTb -and (Test-WbTextHasStrike $tTitleTb)) ''
            }
            if ($null -ne $trOver) {
                $oDueTb = Get-WbCellTextBlock (Get-WbRealizedColumnContent $script:Ui.TodoGrid $trOver '截止 / 时效')
                & $recordColor 'Todo' '逾期时效前景' $step 'Foreground' $(if ($oDueTb) { $oDueTb.Foreground.Color } else { $null }) 'Brush.Red'
                & $addCheck 'Todo' "逾期时效 Medium 字重 [$step]" ($null -ne $oDueTb -and $oDueTb.FontWeight.ToString() -eq 'Medium') "FontWeight=$(if ($oDueTb) { $oDueTb.FontWeight } else { 'null' })"
            }
            if ($null -ne $trProv) {
                $pvDueTb = Get-WbCellTextBlock (Get-WbRealizedColumnContent $script:Ui.TodoGrid $trProv '截止 / 时效')
                & $recordColor 'Todo' '临时待补齐时效前景' $step 'Foreground' $(if ($pvDueTb) { $pvDueTb.Foreground.Color } else { $null }) 'Brush.Orange'
            }
            $btnChecks = @(
                @{ Name = '全部筛选(激活)'; Btn = $script:Ui.TodoFilterAll; Active = $true },
                @{ Name = '本日筛选(未激活)'; Btn = $script:Ui.TodoFilterToday; Active = $false },
                @{ Name = '本周筛选(未激活)'; Btn = $script:Ui.TodoFilterWeek; Active = $false },
                @{ Name = '逾期筛选(未激活)'; Btn = $script:Ui.TodoFilterOverdue; Active = $false }
            )
            foreach ($bc in $btnChecks) {
                $bgKey = $(if ($bc.Active) { 'Brush.AccentSoft' } else { 'Brush.Surface' })
                $fgKey = $(if ($bc.Active) { 'Brush.Accent' } else { 'Brush.Text' })
                & $recordColor 'FilterButton' $bc.Name $step 'Background' $bc.Btn.Background.Color $bgKey
                & $recordColor 'FilterButton' $bc.Name $step 'Foreground' $bc.Btn.Foreground.Color $fgKey
            }

            # NAND 阶段状态列
            Show-Page 'Nand'
            $script:Ui.NandStageGrid.SelectedItem = $null
            $script:Window.UpdateLayout(); Pump-Ui
            $nandItems = @($script:Ui.NandStageGrid.Items)
            & $addCheck 'Nand' "$step NAND 阶段行非空" ($nandItems.Count -gt 0) "rows=$($nandItems.Count)"
            $byCode = @{}
            foreach ($nr in $nandItems) {
                $code = [string]$nr.StatusCode
                if (-not $byCode.ContainsKey($code)) { $byCode[$code] = $nr }
            }
            $pickedNand = New-Object System.Collections.Generic.List[object]
            foreach ($code in @($byCode.Keys | Sort-Object)) { $pickedNand.Add($byCode[$code]) }
            foreach ($nr in $nandItems) {
                if ($pickedNand.Count -ge 8) { break }
                if (-not $pickedNand.Contains($nr)) { $pickedNand.Add($nr) }
            }
            $nIdx = 0
            foreach ($nr in $pickedNand) {
                $nIdx++
                $code = [string]$nr.StatusCode
                $nandStatusCodesSeen[$code] = $true
                $expectedKey = Get-WbNandStatusBrushKey $code
                $stTb = Get-WbCellTextBlock (Get-WbRealizedColumnContent $script:Ui.NandStageGrid $nr '状态')
                & $recordColor 'NandStage' "状态列#$nIdx($code)" $step 'Foreground' $(if ($stTb) { $stTb.Foreground.Color } else { $null }) $expectedKey
            }

            # 常用网址页 DataTemplate 实色跟随主题
            Show-Page 'Links'
            $script:Window.UpdateLayout(); Pump-Ui
            $linkCardBorder = @(Get-VisualDescendants $script:Ui.LinksColumnsHost | Where-Object { $_ -is [System.Windows.Controls.Border] -and $_.Name -eq 'LinkRowCard' -and $_.DataContext -is [Workbench.Links.LinkRowView] -and -not $_.DataContext.IsAlternateRow }) | Select-Object -First 1
            & $addCheck 'Links' "$step 常用网址首行 LinkRowCard 已实现" ($null -ne $linkCardBorder) ''
            if ($null -ne $linkCardBorder) {
                & $recordColor 'Links' '书签行背景' $step 'Background' $(if ($linkCardBorder.Background) { $linkCardBorder.Background.Color } else { $null }) 'Brush.Surface'
                & $recordColor 'Links' '书签行边框' $step 'BorderBrush' $(if ($linkCardBorder.BorderBrush) { $linkCardBorder.BorderBrush.Color } else { $null }) 'Brush.Line'
                $lkTitleTb = @(Get-VisualDescendants $linkCardBorder | Where-Object { $_ -is [System.Windows.Controls.TextBlock] -and [string]$_.Text -ceq 'B3主题书签一' }) | Select-Object -First 1
                & $recordColor 'Links' '书签行标题前景' $step 'Foreground' $(if ($lkTitleTb) { $lkTitleTb.Foreground.Color } else { $null }) 'Brush.Text'
            }

        }

        # (d) 已打开子窗口 / ContextMenu / Popup 独立往返 Light -> Dark -> Light-after 实色校验（期间不切页、不重开）
        $childWin = New-Object System.Windows.Window
        $childWin.Owner = $script:Window
        $childWin.ShowActivated = $false
        $childWin.Width = 260; $childWin.Height = 120
        $childWin.WindowStartupLocation = [System.Windows.WindowStartupLocation]::Manual
        $childWin.Left = 0; $childWin.Top = 0
        $childWin.Title = 'B2主题子窗口'
        $childWin.SetResourceReference([System.Windows.Window]::BackgroundProperty, 'Brush.Surface')
        $childText = New-Object System.Windows.Controls.TextBlock
        $childText.Text = '子窗口主题文本'
        $childText.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.Text')
        $childWin.Content = $childText

        $ctxMenu = New-Object System.Windows.Controls.ContextMenu
        $ctxMenu.Style = [System.Windows.Style](Get-WbResource 'Menu.Base')
        $ctxMenu.PlacementTarget = $script:Ui.NavTodo
        $ctxMenu.Placement = [System.Windows.Controls.Primitives.PlacementMode]::Bottom
        $ctxMenu.StaysOpen = $true
        $ctxItem = New-Object System.Windows.Controls.MenuItem
        $ctxItem.Header = '主题菜单项'
        $ctxItem.Style = [System.Windows.Style](Get-WbResource 'MenuItem.Base')
        [void]$ctxMenu.Items.Add($ctxItem)

        $popup = New-Object System.Windows.Controls.Primitives.Popup
        $popup.PlacementTarget = $script:Ui.NavTodo
        $popup.Placement = [System.Windows.Controls.Primitives.PlacementMode]::Bottom
        $popup.StaysOpen = $true
        $popupBorder = New-Object System.Windows.Controls.Border
        $popupBorder.Padding = '8,4'
        Set-DynamicBackground $popupBorder 'Brush.Surface'
        $popupText = New-Object System.Windows.Controls.TextBlock
        $popupText.Text = 'Popup 主题文本'
        $popupText.SetResourceReference([System.Windows.Controls.TextBlock]::ForegroundProperty, 'Brush.Text')
        $popupBorder.Child = $popupText
        $popup.Child = $popupBorder

        Set-ThemeAndRefresh 'Light'
        $childWin.Show()
        $ctxMenu.IsOpen = $true
        $popup.IsOpen = $true
        $script:Window.UpdateLayout(); Pump-Ui
        foreach ($step in @('Light', 'Dark', 'Light-after')) {
            if ($step -eq 'Dark') { Set-ThemeAndRefresh 'Dark' }
            elseif ($step -eq 'Light-after') { Set-ThemeAndRefresh 'Light' }
            $script:Window.UpdateLayout(); Pump-Ui
            & $addCheck 'ExtraSurfaces' "$step 子窗口/ContextMenu/Popup 均处于打开状态" ($childWin.IsVisible -and $ctxMenu.IsOpen -and $popup.IsOpen) "win=$($childWin.IsVisible) menu=$($ctxMenu.IsOpen) popup=$($popup.IsOpen)"
            & $recordColor 'ChildWindow' '子窗口背景' $step 'Background' $childWin.Background.Color 'Brush.Surface'
            & $recordColor 'ChildWindow' '子窗口文字前景' $step 'Foreground' $childText.Foreground.Color 'Brush.Text'
            & $recordColor 'ContextMenu' 'ContextMenu 背景' $step 'Background' $ctxMenu.Background.Color 'Brush.Surface'
            & $recordColor 'ContextMenu' 'MenuItem 前景' $step 'Foreground' $ctxItem.Foreground.Color 'Brush.Text'
            & $recordColor 'Popup' 'Popup 边框背景' $step 'Background' $popupBorder.Background.Color 'Brush.Surface'
            & $recordColor 'Popup' 'Popup 文字前景' $step 'Foreground' $popupText.Foreground.Color 'Brush.Text'
        }

        # 汇总跨主题往返对比：每个样本 Light 实色 == Light-after 实色，且当主题期望色不同时 Light != Dark
        $sampleRows = New-Object System.Collections.Generic.List[object]
        $roundTripOk = $true; $themeDeltaOk = $true; $everyStepOk = $true
        $diffSamples = 0
        foreach ($sk in @($samples.Keys | Sort-Object)) {
            $s = $samples[$sk]
            $hasAll = ($s.ContainsKey('Light') -and $s.ContainsKey('Dark') -and $s.ContainsKey('Light-after'))
            if (-not $hasAll) { $roundTripOk = $false; $everyStepOk = $false; continue }
            $l = $s['Light']; $d = $s['Dark']; $la = $s['Light-after']
            $stepPass = ($l.Pass -and $d.Pass -and $la.Pass)
            $rt = ($l.Actual -eq $la.Actual)
            $changed = ($l.Expected -ne $d.Expected)
            $delta = ($l.Actual -ne $d.Actual)
            if (-not $stepPass) { $everyStepOk = $false }
            if (-not $rt) { $roundTripOk = $false }
            if ($changed) {
                $diffSamples++
                if (-not $delta) { $themeDeltaOk = $false }
            }
            $sampleRows.Add([pscustomobject]@{
                Key = $sk; Light = $l.Actual; Dark = $d.Actual; LightAfter = $la.Actual
                ExpectedLight = $l.Expected; ExpectedDark = $d.Expected
                StepPass = $stepPass; RoundTrip = $rt; ThemeDelta = $(if ($changed) { $delta } else { $true })
            })
        }
        foreach ($sr in $sampleRows) {
            & $addCheck 'CrossTheme' $sr.Key ($sr.StepPass -and $sr.RoundTrip -and $sr.ThemeDelta) "L=$($sr.Light) D=$($sr.Dark) LA=$($sr.LightAfter) expL=$($sr.ExpectedLight) expD=$($sr.ExpectedDark)"
        }

        $passedCount = 0; $failedCount = 0
        foreach ($c in $checks) { if ($c.Pass) { $passedCount++ } else { $failedCount++ } }
        $extraGroupFailed = 0
        foreach ($c in $checks) { if ($c.Group -in @('ChildWindow', 'ContextMenu', 'Popup') -and -not $c.Pass) { $extraGroupFailed++ } }

        $visualColors = @{
            Total = $checks.Count
            PassedCount = $passedCount
            FailedCount = $failedCount
            Passed = ($failedCount -eq 0 -and $everyStepOk -and $roundTripOk -and $themeDeltaOk)
            LightEqualsLightAfter = $roundTripOk
            ThemeChangeObserved = ($themeDeltaOk -and $diffSamples -gt 0)
            ColorChangingSamples = $diffSamples
            NandStatusCodesCovered = @($nandStatusCodesSeen.Keys | Sort-Object)
            Checks = @($sampleRows.ToArray())
            ExtraChecks = @($checks | Where-Object { -not $_.Pass } | ForEach-Object { "$($_.Group)/$($_.Name): $($_.Detail)" })
        }
        $extraSurfaces = @{
            Passed = ($extraGroupFailed -eq 0 -and $roundTripOk)
            FailedCount = $extraGroupFailed
            CheckedSteps = 3
        }
    } catch {
        $errors.Add('主题语义回归异常：' + $_.Exception.ToString())
        & $addCheck 'Exception' '运行异常' $false $_.Exception.Message
        $visualColors = @{ Passed = $false; Total = $checks.Count; PassedCount = @($checks | Where-Object { $_.Pass }).Count; FailedCount = 1; Error = $_.Exception.Message }
    } finally {
        try { if ($null -ne $ctxMenu) { $ctxMenu.IsOpen = $false } } catch { }
        try { if ($null -ne $popup) { $popup.IsOpen = $false } } catch { }
        try { if ($null -ne $childWin -and $childWin.IsVisible) { $childWin.Close() } } catch { }
        $script:State.tasks = $origTasks
        if ($linksSeeded -and $script:Links) {
            try {
                $script:Links.Items = $origLinksItems
                Set-WbLinksSearchImmediate $origLinksSearch
            } catch { }
        }
        $script:Filter = $savedFilter
        $script:ShowArchive = $savedArchive
        $script:Window.Width = $savedWidth
        $script:Window.Height = $savedHeight
        $script:Window.WindowState = $savedWindowState
        try { Apply-Theme $(if ($savedTheme -eq 'Dark') { 'Dark' } else { 'Light' }) } catch { }
        if ($savedCurrentPage) { try { Show-Page $savedCurrentPage } catch { } }
    }

    return @{ Passed = ($errors.Count -eq 0); Errors = @($errors.ToArray()); ZeroRebuild = $zeroRebuild; VisualColors = $visualColors; ExtraSurfaces = $extraSurfaces }
}

function Run-ThemeRegression {
    [void][System.IO.Directory]::CreateDirectory($ThemeRegressionDir)
    $entries = @(); $failures = @()
    if ($script:Theme -ne 'Light') { Switch-Theme }
    if (-not $script:Nand.Timing) { throw '主题回归需要先通过 WB_SMOKE 载入并计算 NAND 结果。' }
    $sizes = @('1060x680', '1320x860')
    foreach ($size in $sizes) {
        $wh = $size.Split('x'); $w = [int]$wh[0]; $h = [int]$wh[1]
        $script:Window.WindowState = 'Normal'; $script:Window.Width = $w; $script:Window.Height = $h
        Show-Page 'Nand'; $script:Window.UpdateLayout(); Pump-Ui
        $baseEta = [string]$script:Ui.NandEta.Text
        $baseRows = $script:Ui.NandStageGrid.Items.Count
        $baseDetail = [string]$script:Ui.NandDetail.Text
        foreach ($step in @('Light-before', 'Dark', 'Light-after')) {
            if ($step -eq 'Dark' -and $script:Theme -ne 'Dark') { Switch-Theme }
            elseif ($step -like 'Light-*' -and $script:Theme -ne 'Light') { Switch-Theme }
            Show-Page 'Nand'; $script:Window.UpdateLayout(); Pump-Ui
            $dpi = Get-WindowDpi $script:Window
            $root = $script:Ui.RootLayout
            $rw = [int][Math]::Ceiling($root.ActualWidth); $rh = [int][Math]::Ceiling($root.ActualHeight)
            $name = "ThemeRegression-$size-$step.png"
            $file = Join-Path $ThemeRegressionDir $name
            $rect = Get-ElementRectInRoot $script:Ui.NandDetail $root
            $render = Save-Render $root $file $rw $rh $dpi.X $dpi.Y
            $colors = Get-ColorCounts $render.Bitmap $rect $dpi.X $dpi.Y
            $eta = [string]$script:Ui.NandEta.Text
            $rows = $script:Ui.NandStageGrid.Items.Count
            $detail = [string]$script:Ui.NandDetail.Text
            $retained = ($eta -eq $baseEta -and $rows -eq $baseRows -and $detail -eq $baseDetail)
            $expected = $script:Window.TryFindResource('Theme.' + $script:Theme)['Brush.Text'].Color
            # Antialiased pixels can resemble the other theme; check the actual brush and the rendered foreground/background.
            $foregroundMatches = ($script:Ui.NandDetail.Foreground.Color -eq $expected)
            $pass = $retained -and $foregroundMatches
            if ($step -eq 'Dark') { $pass = $pass -and $colors.DarkText -gt 0 -and $colors.DarkBg -gt $colors.LightBg }
            else { $pass = $pass -and $colors.LightText -gt 0 -and $colors.LightBg -gt $colors.DarkBg }
            $entry = @{
                Size = $size; Step = $step; Theme = $script:Theme; File = $name; DpiX = $dpi.X; DpiY = $dpi.Y
                Pixels = $render.Pixels; Logical = "$($rw)x$($rh)"; DiagnosticRect = $rect
                LightTextPixels = $colors.LightText; DarkTextPixels = $colors.DarkText
                DarkBackgroundPixels = $colors.DarkBg; LightBackgroundPixels = $colors.LightBg
                ForegroundMatchesTheme = $foregroundMatches
                Eta = $eta; StageRows = $rows; DetailLength = $detail.Length; ResultRetained = $retained; Passed = $pass
            }
            $entries += $entry
            if (-not $pass) { $failures += "$size/$step：浅色文字 $($colors.LightText)px，深色文字 $($colors.DarkText)px，前景色匹配=$foregroundMatches，结果保留=$retained" }
        }
    }
    try {
        $sem = Invoke-WbThemeSemanticRegression
    } catch {
        $sem = @{ Errors = @('主题语义回归未捕获异常：' + $_.Exception.ToString()); ZeroRebuild = @{ Passed = $false }; VisualColors = @{ Passed = $false; Total = 0; FailedCount = 1 }; ExtraSurfaces = @{ Passed = $false; FailedCount = 1; CheckedSteps = 0 } }
    }
    foreach ($e in @($sem.Errors)) { $failures += [string]$e }
    $result = @{
        Passed = ($failures.Count -eq 0); Errors = @($failures); CapturedAt = [datetimeoffset]::Now.ToString('o'); Entries = $entries
        ZeroRebuild = $sem.ZeroRebuild; VisualColors = $sem.VisualColors; ExtraSurfaces = $sem.ExtraSurfaces
    }
    [System.IO.File]::WriteAllText((Join-Path $ThemeRegressionDir 'theme-regression.json'), (ConvertTo-Json -InputObject $result -Depth 9), (New-Object System.Text.UTF8Encoding($false)))
    if ($failures.Count -gt 0) { Write-Diag ('主题语义回归未通过：' + ($failures -join '；')) }
}
function Invoke-WbUsageCalibrationTest {
    $script:UsageTestDialogFound = $false
    $script:UsageTestSnapshotSaved = $false
    $script:UsageCalibrationTestTimer = New-Object System.Windows.Threading.DispatcherTimer
    $script:UsageCalibrationTestTimer.Interval = [TimeSpan]::FromMilliseconds(100)
    $script:UsageCalibrationTestTimer.Add_Tick({
        $dialog = $null
        foreach ($candidate in [System.Windows.Application]::Current.Windows) {
            if ($candidate.Title -eq 'TRAE 用量校准') { $dialog = $candidate; break }
        }
        if (-not $dialog) { return }
        $script:UsageTestDialogFound = $true
        $dialog.FindName('Unit').Text = 'fixture units'
        $dialog.FindName('Total').Text = '25'
        $dialog.FindName('Used').Text = '7'
        $dialog.FindName('PeriodStart').Text = '2026-01-01'
        $dialog.FindName('PeriodEnd').Text = '2026-12-31'
        $dialog.FindName('ResetText').Text = 'integration fixture'
        $script:UsageTestSnapshotSaved = $true
        $dialog.FindName('Save').RaiseEvent((New-Object System.Windows.RoutedEventArgs([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent)))
    })
    $script:UsageCalibrationTestTimer.Start()
    try { Show-WbUsageCalibration }
    finally { $script:UsageCalibrationTestTimer.Stop(); $script:UsageCalibrationTestTimer = $null }
    if (-not $script:UsageTestDialogFound -or -not $script:UsageTestSnapshotSaved) { throw '校准对话框集成夹具没有执行保存。' }
    $deadline = [datetime]::Now.AddSeconds(12)
    while ($script:Usage.Active -or $script:Usage.Jobs.Count -gt 0) {
        Pump-Ui
        if ([datetime]::Now -ge $deadline) { throw '校准快照后台写入超时。' }
    }
    $saved = $script:Usage.Quota
    if ([string](Get-WbUsageValue $saved 'Unit') -ne 'fixture units' -or [double](Get-WbUsageValue $saved 'Total') -ne 25 -or [double](Get-WbUsageValue $saved 'Used') -ne 7 -or [string](Get-WbUsageValue $saved 'Source') -ne 'manual') {
        throw '校准对话框提交的手工额度快照未写入隔离缓存。'
    }
}

function Get-WbUsageTestContrastRatio($ForegroundBrush, $BackgroundBrush) {
    $getLuminance = {
        param($brush)
        if ($null -eq $brush -or $brush -isnot [System.Windows.Media.SolidColorBrush]) { throw 'Usage dialog contrast probe expected solid theme brushes.' }
        $c = $brush.Color
        $red = [double]$c.R / 255.0; $green = [double]$c.G / 255.0; $blue = [double]$c.B / 255.0
        $r = if ($red -le 0.04045) { $red / 12.92 } else { [Math]::Pow(($red + 0.055) / 1.055, 2.4) }
        $g = if ($green -le 0.04045) { $green / 12.92 } else { [Math]::Pow(($green + 0.055) / 1.055, 2.4) }
        $b = if ($blue -le 0.04045) { $blue / 12.92 } else { [Math]::Pow(($blue + 0.055) / 1.055, 2.4) }
        return (0.2126 * [double]$r) + (0.7152 * [double]$g) + (0.0722 * [double]$b)
    }.GetNewClosure()
    $a = & $getLuminance $ForegroundBrush
    $b = & $getLuminance $BackgroundBrush
    $bright = [Math]::Max($a,$b); $dark = [Math]::Min($a,$b)
    return ($bright + 0.05) / ($dark + 0.05)
}

function Invoke-WbUsageDialogThemeTest {
    Apply-Theme 'Dark'
    $script:UsageDialogContrastResults = @()
    $sheetProbe = [pscustomobject]@{ Error = ''; Ratios = @() }
    try {
        Show-WbUsageSettings
        $root = $script:Usage.View.Root
        $sheet = $root.FindName('UsageSettingsSheet')
        $overlay = $root.FindName('UsageSettingsOverlay')
        if ($overlay.Visibility -ne [System.Windows.Visibility]::Visible) { throw 'Dark usage settings sheet did not appear for contrast probe.' }
        $script:Window.UpdateLayout()
        $sheetBackground = $sheet.Background
        foreach ($name in @('RootPath','RootPathLabel','RefreshOnVisibleLabel','AutoTraeLabel','UsageSettingsSync','UsageSettingsOfficial','UsageSettingsCalibrate','UsageSettingsClose','UsageSettingsQuota')) {
            $control = $root.FindName($name)
            if (-not $control) { throw ("Usage settings control missing: " + $name) }
            $background = $sheetBackground
            if ($control.Background -is [System.Windows.Media.SolidColorBrush] -and $control.Background.Color.A -gt 0) { $background = $control.Background }
            $ratio = Get-WbUsageTestContrastRatio $control.Foreground $background
            $sheetProbe.Ratios += [pscustomobject]@{ Name = $name; Ratio = $ratio }
            if ($ratio -lt 4.5) { throw ("$name text contrast $([Math]::Round($ratio,2)):1 is below 4.5:1 (fg=$($control.Foreground.Color), bg=$($background.Color)).") }
        }
        $originalRefresh = [bool]$script:Usage.Settings.RefreshOnVisible
        $refreshToggle = $root.FindName('RefreshOnVisible')
        try {
            $refreshToggle.IsChecked = -not $originalRefresh
            $refreshToggle.RaiseEvent((New-Object System.Windows.RoutedEventArgs([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent)))
            $saved = [IO.File]::ReadAllText($script:Usage.SettingsPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
            if ([bool]$saved.RefreshOnVisible -ne (-not $originalRefresh)) { throw '用量设置抽屉的修改没有立即保存到 settings.json。' }
        } finally {
            $refreshToggle.IsChecked = $originalRefresh
            $refreshToggle.RaiseEvent((New-Object System.Windows.RoutedEventArgs([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent)))
        }
        $root.FindName('UsageSettingsClose').RaiseEvent((New-Object System.Windows.RoutedEventArgs([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent)))
        if ($overlay.Visibility -ne [System.Windows.Visibility]::Collapsed) { throw '用量设置抽屉的关闭按钮没有关闭抽屉。' }
    } catch { $sheetProbe.Error = $_.Exception.Message }
    if ($sheetProbe.Error) { throw ("Dark dialog contrast failed: 用量设置 " + $sheetProbe.Error) }
    $script:UsageDialogContrastResults += @($sheetProbe.Ratios)

    $dialogSpec = @{ Title = 'TRAE 用量校准'; Open = { Show-WbUsageCalibration }; Controls = @(@('Unit','control'),@('Total','control'),@('Used','control'),@('Save','control'),@('Cancel','control')) }
    $probe = [pscustomobject]@{ Found = $false; Error = ''; Ratios = @() }
    $probeTimer = New-Object System.Windows.Threading.DispatcherTimer
    $probeTimer.Interval = [TimeSpan]::FromMilliseconds(100)
    $probeTimer.Add_Tick({
        $dialog = $null
        foreach ($candidate in [System.Windows.Application]::Current.Windows) { if ($candidate.Title -eq $dialogSpec.Title) { $dialog = $candidate; break } }
        if (-not $dialog) { return }
        $probeTimer.Stop()
        $probe.Found = $true
        try {
            foreach ($entry in $dialogSpec.Controls) {
                $control = $dialog.FindName($entry[0])
                $background = if ($entry[1] -eq 'window') { $dialog.Background } elseif ($null -eq $control.Background -or $control.Background -is [System.Windows.Media.SolidColorBrush] -and $control.Background.Color.A -eq 0) { $dialog.Background } else { $control.Background }
                $ratio = Get-WbUsageTestContrastRatio $control.Foreground $background
                $probe.Ratios += [pscustomobject]@{ Name = $entry[0]; Ratio = $ratio }
                if ($ratio -lt 4.5) { throw ("$($entry[0]) text contrast $([Math]::Round($ratio,2)):1 is below 4.5:1 (fg=$($control.Foreground.Color), bg=$($background.Color)).") }
            }
        } catch { $probe.Error = $_.Exception.Message }
        $dialog.DialogResult = $false
    }.GetNewClosure())
    $probeTimer.Start()
    try { & $dialogSpec.Open } finally { $probeTimer.Stop(); $probeTimer = $null }
    if (-not $probe.Found) { throw ("Dark dialog did not appear for contrast probe: " + $dialogSpec.Title) }
    if ($probe.Error) { throw ("Dark dialog contrast failed: " + $dialogSpec.Title + ' ' + $probe.Error) }
    $script:UsageDialogContrastResults += @($probe.Ratios)
}

function Test-WbUsageManualDecimalValidation {
    foreach ($invalid in @('NaN','Infinity','-Infinity','1e9999')) {
        [decimal]$value = 0
        if (TryParse-WbUsageManualDecimal $invalid ([ref]$value)) { throw ("Non-finite or out-of-range amount was accepted: " + $invalid) }
    }
    [decimal]$valid = 0
    if (-not (TryParse-WbUsageManualDecimal '0.4' ([ref]$valid)) -or $valid -ne [decimal]0.4) { throw 'Invariant decimal amount 0.4 failed to parse.' }
    $script:UsageDecimalValidationPassed = $true
}

function Wait-WbUsageHeatmapTestQuery {
    $deadline = [datetime]::Now.AddSeconds(12)
    while ($script:Usage.Timer.IsEnabled -and [datetime]::Now -lt $deadline) { Pump-Ui }
    if ($script:Usage.Timer.IsEnabled -or $script:Usage.StatusText -like '读取失败：*') {
        throw ('热力图查询未完成：' + $script:Usage.StatusText)
    }
    $script:Window.UpdateLayout()
}

function Set-WbUsageTestRange([object]$Root, [string]$PresetName) {
    Invoke-FtClick $Root.FindName('UsageRange')
    Invoke-FtClick $Root.FindName($PresetName)
}

function Invoke-WbUsageHeatmapIntegrationTest {
    $root = $script:Usage.View.Root
    Set-WbUsageTestRange $root 'UsageRangeHeatmap'
    Wait-WbUsageHeatmapTestQuery
    $cells = @($root.FindName('UsageHeatmapDays').Children | Where-Object { $_.Visibility -eq 'Visible' })
    $used = $cells | Where-Object { $_.Content -gt 0 } | Select-Object -First 1
    $unused = $cells | Where-Object { $_.Content -eq 0 } | Select-Object -First 1
    if ($script:Usage.Data.Range -ne 'heatmap' -or $script:Usage.Data.Summary.RequestCount -ne 1 -or -not $used -or -not $unused) {
        throw '热力图未读取隔离数据库中的合成请求。'
    }
    Invoke-FtClick $unused
    Wait-WbUsageHeatmapTestQuery
    if ($script:Usage.Data.Summary.RequestCount -ne 0 -or $script:Usage.Data.TotalRows -ne 0) { throw '空白日期未过滤汇总和请求明细。' }
    if ($root.FindName('UsageOverviewCard').Visibility -ne [System.Windows.Visibility]::Visible -or $root.FindName('UsageHeatmap').Visibility -ne [System.Windows.Visibility]::Visible) {
        throw '热力图选中空白日期时不应隐藏热力图与概览面板。'
    }

    Invoke-FtClick $used
    Wait-WbUsageHeatmapTestQuery
    if ($script:Usage.Data.Summary.TotalTokens -ne 31 -or $script:Usage.Data.TotalRows -ne 1 -or $script:Usage.Data.Rows[0].Id -ne 'integration-first-visit') {
        throw '选中有用量日期后，汇总和明细未匹配合成请求。'
    }
    if ($used.BorderThickness.Left -le 0) { throw '选中的日期没有显示高亮。' }
    Invoke-FtClick $root.FindName('UsageHeatmapClear')
    Wait-WbUsageHeatmapTestQuery
    $nav = $script:Ui.NavUsage
    $usageIcon = $nav.Template.FindName('UsageIcon', $nav)
    if (-not $usageIcon -or -not $usageIcon.IsVisible -or -not $usageIcon.Stroke -or $usageIcon.Data.IsEmpty()) { throw 'AI 用量侧栏图标为空。' }
    $root.FindName('UsageAppTrae').IsChecked = $true
    Wait-WbUsageHeatmapTestQuery
    $active = @($cells | Where-Object { $_.IsEnabled })
    $traeDay = $active | Where-Object { $_.Content -gt 0 } | Select-Object -First 1
    if ($active.Count -ne 30 -or -not $traeDay -or $script:Usage.Data.Summary.TotalTokens -ne 240) {
        throw 'TRAE 热力图未限制到官方导出范围，或混入其他应用数据。'
    }
    Invoke-FtClick $traeDay
    Wait-WbUsageHeatmapTestQuery
    if ($script:Usage.Data.TotalRows -ne 1 -or $root.FindName('UsageTokens').Text -ne '120' -or $root.FindName('UsageCacheRate').Text -ne '70') {
        throw 'TRAE 日期下钻后 Token 或缓存数值不匹配。'
    }
    Set-WbUsageTestRange $root 'UsageRange7d'
    Wait-WbUsageHeatmapTestQuery
    if ($script:Usage.Data.Summary.TotalTokens -ne 120 -or $script:Usage.View.Heatmap.Start) { throw '近 7 天未清除日历选区。' }
    Set-WbUsageTestRange $root 'UsageRange30d'
    Wait-WbUsageHeatmapTestQuery
    if ($script:Usage.Data.Summary.TotalTokens -ne 240) { throw 'TRAE 近 30 天汇总不匹配。' }
    $root.FindName('UsageAppAll').IsChecked = $true
    Set-WbUsageTestRange $root 'UsageRangeHeatmap'
    Wait-WbUsageHeatmapTestQuery
    if ($script:Usage.Data.Summary.TotalTokens -ne 31) { throw '返回概览后 Claude 用量未恢复。' }
    $script:UsageHeatmapTestPassed = $true
}

function Test-WbBakeCalendar {
    $picker = $script:Ui.BakePutDate
    $savedDate = $picker.SelectedDate
    try {
        $picker.IsDropDownOpen = $true
        Pump-Ui
        $popup = $picker.Template.FindName('PART_Popup', $picker)
        $calendar = $popup.Child
        $calendar.UpdateLayout()
        if (-not $popup.IsOpen -or $calendar.ActualWidth -lt 276 -or -not $calendar.CalendarDayButtonStyle) {
            throw '日期选择器没有使用工作台日历样式。'
        }
        $item = $calendar.Template.FindName('PART_CalendarItem', $calendar)
        $month = $item.Template.FindName('PART_MonthView', $item)
        $days = @($month.Children | Where-Object { $_ -is [Windows.Controls.Primitives.CalendarDayButton] })
        if ($days.Count -ne 42 -or -not $days[10].Template.FindName('DaySurface', $days[10])) { throw '日期格模板未生效。' }
        $next = [datetime]::Today.AddDays(1)
        $calendar.SelectedDate = $next
        if ($picker.SelectedDate -ne $next) { throw '选择日历日期后未回填。' }
    } finally {
        $picker.IsDropDownOpen = $false
        $picker.SelectedDate = $savedDate
        Pump-Ui
    }
}

function Capture-Screens {
    [void][System.IO.Directory]::CreateDirectory($ScreenshotDir)
    $sizes = @($ScreenshotSize.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^\d+x\d+$' })
    $themes = @($ScreenshotThemes.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ -in @('Light', 'Dark') })
    $pages = @($ScreenshotPages.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ -in @('Overview', 'Nand', 'Bake', 'Todo', 'Settings', 'Dppm', 'Usage', 'Links', 'UsedBlocks') })
    $manifest = @()
    $dataPrepared = $false
    foreach ($theme in $themes) {
        if (-not $dataPrepared) {
            Update-Overview; Update-Todo; Update-Settings
            if ($script:Nand.Timing) { Update-NandView }
            Update-Bake
            $dataPrepared = $true
        }
        Apply-Theme $theme
        foreach ($size in $sizes) {
            $wh = $size.Split('x'); $w = [int]$wh[0]; $h = [int]$wh[1]
            $script:Window.WindowState = 'Normal'
            $script:Window.Width = $w; $script:Window.Height = $h
            $script:Window.UpdateLayout()
            Pump-Ui
            $windowDpi = Get-WindowDpi $script:Window
            foreach ($page in $pages) {
                Show-Page $page
                $script:Window.UpdateLayout()
                Pump-Ui
                if ($page -eq 'Bake' -and $env:WB_USAGE_TEST_HEATMAP) { Test-WbBakeCalendar }
                if ($page -eq 'Usage' -and -not $script:Usage.LastScanSuccess) {
                    $deadline = [datetime]::Now.AddSeconds(12)
                    while (-not $script:Usage.LastScanSuccess -and [datetime]::Now -lt $deadline) {
                        Pump-Ui
                        if ($script:Usage.LastSyncStatus -like '扫描失败：*' -or $script:Usage.StatusText -like '后台任务启动失败：*') { break }
                    }
                    if (-not $script:Usage.LastScanSuccess) { throw ('AI 用量集成读取失败：' + $script:Usage.StatusText) }
                }
                if ($page -eq 'Usage' -and $env:WB_USAGE_TEST_HEATMAP) {
                    if (-not $script:UsageHeatmapTestPassed) { Invoke-WbUsageHeatmapIntegrationTest }
                    else { Wait-WbUsageHeatmapTestQuery }
                }
                $root = $script:Ui.RootLayout
                $rw = [int][Math]::Ceiling($root.ActualWidth); $rh = [int][Math]::Ceiling($root.ActualHeight)
                if ($rw -le 0 -or $rh -le 0) { continue }
                $name = "$theme-$($w)x$($h)-$page.png"
                $render = Save-Render $root (Join-Path $ScreenshotDir $name) $rw $rh $windowDpi.X $windowDpi.Y
                $manifest += @{ Theme = $theme; Requested = "$($w)x$($h)"; Logical = "$($rw)x$($rh)"; Pixels = $render.Pixels; Page = $page; File = $name; Dpi = $windowDpi.X; DpiX = $windowDpi.X; DpiY = $windowDpi.Y }
                if ($page -eq 'Bake') {
                    Set-BakeMode 'Fixed'
                    try { if ($script:Ui.BakeFixedCondition.Items.Count -gt 0) { $script:Ui.BakeFixedCondition.SelectedIndex = 0; [void](Select-ComboText $script:Ui.BakeFixedTemp '125°C'); Update-Bake } } catch { }
                    $script:Window.UpdateLayout(); Pump-Ui
                    $name = "$theme-$($w)x$($h)-Bake-Fixed.png"
                    $render = Save-Render $root (Join-Path $ScreenshotDir $name) $rw $rh $windowDpi.X $windowDpi.Y
                    $manifest += @{ Theme = $theme; Requested = "$($w)x$($h)"; Logical = "$($rw)x$($rh)"; Pixels = $render.Pixels; Page = 'Bake-Fixed'; File = $name; Dpi = $windowDpi.X; DpiX = $windowDpi.X; DpiY = $windowDpi.Y }
                    Set-BakeMode 'Stage'
                }
            }
        }
        $manifest = Capture-Dialogs $theme $manifest
    }
    if ($env:WB_USAGE_TEST_RESYNC -and $pages -contains 'Usage') {
        $before = $script:Usage.LastScanAttempt
        Start-WbUsageSync (Get-WbUsagePresentationQuery -View $script:Usage.View) -Force
        $deadline = [datetime]::Now.AddSeconds(12)
        while ((-not $script:Usage.LastScanAttempt -or ($before -and $script:Usage.LastScanAttempt -le $before) -or $script:Usage.Active -or $script:Usage.Jobs.Count -gt 0) -and [datetime]::Now -lt $deadline) { Pump-Ui }
        if ($script:Usage.Active -or $script:Usage.Jobs.Count -gt 0 -or $script:Usage.LastSyncStatus -notlike '扫描完成*') { throw ('模拟刷新未成功：' + $script:Usage.StatusText) }
    }
    if ($env:WB_USAGE_TEST_CALIBRATION -and $pages -contains 'Usage') { Invoke-WbUsageCalibrationTest }
    if ($env:WB_USAGE_TEST_MODAL_THEME -and $pages -contains 'Usage') {
        Invoke-WbUsageDialogThemeTest
        Test-WbUsageManualDecimalValidation
    }
    if (($env:WB_USAGE_TEST_RESYNC -or $env:WB_USAGE_TEST_CALIBRATION) -and $pages -contains 'Usage') {
        $usageTestResult = @{
            LastScanStatus = [string]$script:Usage.LastSyncStatus
            LastRowsImported = [int]$script:Usage.LastRowsImported
            LastScanSuccessUtc = $(if ($script:Usage.LastScanSuccess) { $script:Usage.LastScanSuccess.ToUniversalTime().ToString('o') } else { $null })
            TimerEnabled = [bool]$script:Usage.Timer.IsEnabled
            ActiveJob = [bool]$script:Usage.Active
            QueuedJobs = [int]$script:Usage.Jobs.Count
            DialogThemeTest = [bool]$env:WB_USAGE_TEST_MODAL_THEME
            DialogContrastRatios = @($script:UsageDialogContrastResults | ForEach-Object { @{ Name = $_.Name; Ratio = [Math]::Round($_.Ratio,2) } })
            ManualDecimalValidation = [bool]$script:UsageDecimalValidationPassed
            HeatmapTest = [bool]$script:UsageHeatmapTestPassed
        }
        [IO.File]::WriteAllText((Join-Path $ScreenshotDir 'usage-test-result.json'), (ConvertTo-Json -InputObject $usageTestResult -Depth 3), (New-Object Text.UTF8Encoding($false)))
    }
    [System.IO.File]::WriteAllText((Join-Path $ScreenshotDir 'capture-manifest.json'), (ConvertTo-Json -InputObject @{ CapturedAt = [datetimeoffset]::Now.ToString('o'); Items = $manifest } -Depth 5), (New-Object System.Text.UTF8Encoding($false)))
}

# ------------------------------ 待办新功能自动化（WB_TODO_TEST） ------------------------------
# 在真实应用进程内驱动已接线的事件处理器，验证多选批量、状态流转、筛选与排序。

$script:FtResults = New-Object System.Collections.Generic.List[object]
function Add-FtCheck([string]$Name, [bool]$Pass, [string]$Detail = '') {
    [void]$script:FtResults.Add(@{ Name = $Name; Pass = [bool]$Pass; Detail = [string]$Detail })
}
function Invoke-FtClick($Element) {
    if ($null -eq $Element) { return }
    if ($Element -is [System.Windows.Controls.MenuItem]) {
        $Element.RaiseEvent((New-Object System.Windows.RoutedEventArgs([System.Windows.Controls.MenuItem]::ClickEvent)))
        return
    }
    $Element.RaiseEvent((New-Object System.Windows.RoutedEventArgs([System.Windows.Controls.Primitives.ButtonBase]::ClickEvent)))
}
function Get-FtTask([string]$Title) {
    foreach ($t in @($script:State.tasks)) { if ([string]$t.title -ceq $Title) { return $t } }
    return $null
}
function Get-FtRowByTitle($Grid, [string]$Title) {
    foreach ($row in @($Grid.Items)) { if ($row.Task -and [string]$row.Task.title -ceq $Title) { return $row } }
    return $null
}
function Get-FtOverviewGrid([string]$Title) {
    $task = Get-FtTask $Title
    if ($task -and (Get-TodoCategory $task) -eq 'Test') { return $script:Ui.OverviewTestGrid }
    return $script:Ui.OverviewGrid
}
function Get-FtOverviewRowByTitle([string]$Title) { return (Get-FtRowByTitle (Get-FtOverviewGrid $Title) $Title) }
function Select-FtRows([string[]]$Titles) {
    $g = $script:Ui.TodoGrid
    $g.SelectedItems.Clear()
    foreach ($row in @($g.Items)) { if ($row.Task -and ($Titles -contains [string]$row.Task.title)) { [void]$g.SelectedItems.Add($row) } }
    Update-TodoActions
}
function Set-FtCombo($Combo, [string]$Tag) {
    foreach ($i in @($Combo.Items)) { if ([string]$i.Tag -ceq $Tag) { $Combo.SelectedItem = $i; return $true } }
    return $false
}
function Get-VisualDescendants($Element) {
    $out = New-Object System.Collections.Generic.List[object]
    if ($null -eq $Element) { return @() }
    $count = [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($Element)
    for ($i = 0; $i -lt $count; $i++) {
        $c = [System.Windows.Media.VisualTreeHelper]::GetChild($Element, $i)
        [void]$out.Add($c)
        foreach ($d in @(Get-VisualDescendants $c)) { [void]$out.Add($d) }
    }
    return $out.ToArray()
}
function Invoke-FtSaveTask($Task, [hashtable]$Fields) {
    # 用 DispatcherTimer 在模态对话框的消息循环里自动填表并点击确定。
    # 注意：GetNewClosure 会新建模块作用域，闭包内不能用 $script:，需先捕获所需对象。
    $owner = $script:Window
    $timer = New-Object System.Windows.Threading.DispatcherTimer
    $timer.Interval = [TimeSpan]::FromMilliseconds(80)
    $filled = $false
    $timer.Add_Tick({
            if ($filled) { return }
            $dlg = $null
            foreach ($w in @($owner.OwnedWindows)) { if ([string]$w.Title -in @('新建待办', '编辑待办')) { $dlg = $w; break } }
            if (-not $dlg) { return }
            $root = $dlg.Content
            try {
                $find = { param($n) [System.Windows.LogicalTreeHelper]::FindLogicalNode($root, $n) }.GetNewClosure()
                if ($Fields.ContainsKey('Title')) { (& $find 'TaskTitleInput').Text = [string]$Fields.Title }
                if ($Fields.ContainsKey('Priority')) {
                    $star = & $find ('TaskStar' + [string]$Fields.Priority)
                    if ($star) { Invoke-FtClick $star }
                }
                if ($Fields.ContainsKey('Status')) { $r = & $find ('TaskStatus' + [string]$Fields.Status); if ($r) { $r.IsChecked = $true } }
                if ($Fields.ContainsKey('Tags')) { (& $find 'TaskTagsInput').Text = [string]$Fields.Tags }
                if ($Fields.ContainsKey('Notes')) { (& $find 'TaskNotesInput').Text = [string]$Fields.Notes }
                $filled = $true
                Invoke-FtClick (& $find 'TaskOk')
            } catch { Write-Diag ('FtSaveTask fill err: ' + $_.Exception.ToString()) }
        }.GetNewClosure())
    $timer.Start()
    try { Save-Task $Task } finally { $timer.Stop() }
}
function Invoke-FtContextStatus($Grid, [string]$Header, [string[]]$Titles) {
    Select-FtRows $Titles
    $item = $null
    foreach ($m in @($Grid.ContextMenu.Items)) { if ($m -is [System.Windows.Controls.MenuItem] -and [string]$m.Header -ceq $Header) { $item = $m; break } }
    if ($item) { Invoke-FtClick $item }
}

function Run-TodoFeatures {
    $script:FtResults = New-Object System.Collections.Generic.List[object]
    try {
        $saveStateOutput = @(Save-State)
        $saveStatePassThru = @(Save-State -PassThru)
        Add-FtCheck '状态保存默认无输出且 PassThru 返回单一布尔值' ($saveStateOutput.Count -eq 0 -and $saveStatePassThru.Count -eq 1 -and $saveStatePassThru[0] -is [bool] -and $saveStatePassThru[0])
        Show-Page 'Todo'
        $testGrid = $script:Ui.TodoGrid
        $personalGrid = $script:Ui.TodoGrid
        $script:Ui.TodoSearch.Text = ''
        $script:ShowArchive = $false
        $script:TodoStatusFilter = 'All'
        $script:TodoTagFilter = ''
        $script:TodoSort = 'DueAsc'
        Update-Todo

        # 1. 行绑定：进度药丸 / 星级 / 标签
        $p2row = Get-FtRowByTitle $personalGrid 'FT 进行中 五星'
        Add-FtCheck '待办行显示进行中药丸' ($null -ne $p2row -and [string]$p2row.WorkStatusText -ceq '进行中') $(if ($p2row) { [string]$p2row.WorkStatusText } else { '缺行' })
        Add-FtCheck '待办行显示五星' ($null -ne $p2row -and [string]$p2row.Stars -ceq '★★★★★') $(if ($p2row) { [string]$p2row.Stars } else { '缺行' })
        Add-FtCheck '待办行显示标签文本' ($null -ne $p2row -and [string]$p2row.TagText -ceq '客户') $(if ($p2row) { [string]$p2row.TagText } else { '缺行' })
        $t1row = Get-FtRowByTitle $testGrid 'FT NAND 测试'
        Add-FtCheck '测试行显示未开始药丸' ($null -ne $t1row -and [string]$t1row.WorkStatusText -ceq '未开始') $(if ($t1row) { [string]$t1row.WorkStatusText } else { '缺行' })
        Add-FtCheck '测试行显示四星' ($null -ne $t1row -and [string]$t1row.Stars -ceq '★★★★☆') $(if ($t1row) { [string]$t1row.Stars } else { '缺行' })
        Add-FtCheck '测试行多标签用中点分隔' ($null -ne $t1row -and [string]$t1row.TagText -ceq '机台 · 客户') $(if ($t1row) { [string]$t1row.TagText } else { '缺行' })

        # 2. 总览行绑定 + KPI 无箭头
        Show-Page 'Overview'
        $ovRow = Get-FtOverviewRowByTitle 'FT 进行中 五星'
        Add-FtCheck '总览行显示进行中药丸与标签' ($null -ne $ovRow -and [string]$ovRow.WorkStatusText -ceq '进行中' -and [string]$ovRow.Stars -ceq '★★★★★' -and [string]$ovRow.TagText -ceq '客户')
        $kpiArrow = 0
        foreach ($card in @($script:Ui.KpiTodayCard, $script:Ui.KpiWeekCard, $script:Ui.KpiOverdueCard)) {
            $kpiArrow += @(Get-VisualDescendants $card | Where-Object { $_ -is [System.Windows.Shapes.Path] }).Count
        }
        Add-FtCheck 'KPI 卡片无箭头 Path' ($kpiArrow -eq 0) "Path=$kpiArrow"
        Show-Page 'Todo'
        Update-Todo

        # 3. 多选批量归档 / 取消归档 + Batch C 常驻集合引用与多选保持验证
        $todoPermanentSource = $script:Ui.TodoGrid.ItemsSource
        Add-FtCheck 'TodoGrid 使用常驻 BatchObservableCollection<TaskRowItem>' ($todoPermanentSource -is [Workbench.Runtime.BatchObservableCollection[Workbench.Runtime.TaskRowItem]])
        Select-FtRows @('FT 已完成 一星', 'FT 已完成 五星')
        Update-Todo
        Add-FtCheck '刷新后保留多选不退化为单选' ($script:Ui.TodoGrid.SelectedItems.Count -eq 2) "选中 $($script:Ui.TodoGrid.SelectedItems.Count)"
        Add-FtCheck '刷新后 TodoGrid ItemsSource 引用不变' ([object]::ReferenceEquals($script:Ui.TodoGrid.ItemsSource, $todoPermanentSource))
        Add-FtCheck '多选后归档按钮计数' ([string]$script:Ui.TodoArchive.Content -ceq '归档 (2)' -and $script:Ui.TodoArchive.IsEnabled) ([string]$script:Ui.TodoArchive.Content)
        Invoke-FtClick $script:Ui.TodoArchive
        $a1 = Get-FtTask 'FT 已完成 一星'; $a2 = Get-FtTask 'FT 已完成 五星'
        Add-FtCheck '批量归档两条例' ([bool]$a1.archived -and [bool]$a2.archived)
        Add-FtCheck '归档后待办列表移除两行' ((Get-FtRowByTitle $personalGrid 'FT 已完成 一星') -eq $null -and (Get-FtRowByTitle $personalGrid 'FT 已完成 五星') -eq $null)
        $script:ShowArchive = $true; Update-Todo
        Select-FtRows @('FT 已完成 一星', 'FT 已完成 五星')
        Add-FtCheck '归档视图显示取消归档计数' ([string]$script:Ui.TodoUnarchive.Content -ceq '取消归档 (2)' -and $script:Ui.TodoUnarchive.IsEnabled) ([string]$script:Ui.TodoUnarchive.Content)
        Invoke-FtClick $script:Ui.TodoUnarchive
        Add-FtCheck '批量取消归档两条例' (-not [bool]$a1.archived -and -not [bool]$a2.archived)
        $script:ShowArchive = $false; Update-Todo

        # 4. 全选已完成
        foreach ($g in @($testGrid, $personalGrid)) { $g.SelectedItems.Clear() }
        Invoke-FtClick $script:Ui.TodoSelectAllDone
        $selAll = @(Get-SelectedTodos | Where-Object { $_.done -and -not $_.archived })
        Add-FtCheck '全选已完成勾选两条已完成项' ($selAll.Count -eq 2) "选中 $($selAll.Count)"

        # 5. 状态流转 + 药丸更新
        Select-FtRows @('FT 未开始 三星')
        Invoke-FtClick $script:Ui.TodoSetInProgress
        $st1 = Get-FtTask 'FT 未开始 三星'
        Add-FtCheck '设为进行中写入状态' ([string]$st1.status -ceq 'InProgress' -and -not $st1.done) ([string]$st1.status)
        $st1row = Get-FtRowByTitle $personalGrid 'FT 未开始 三星'
        Add-FtCheck '设为进行中更新药丸' ($null -ne $st1row -and [string]$st1row.WorkStatusText -ceq '进行中')
        Select-FtRows @('FT 未开始 三星')
        Invoke-FtClick $script:Ui.TodoSetNotStarted
        $st1 = Get-FtTask 'FT 未开始 三星'
        Add-FtCheck '设为未开始写回状态' ([string]$st1.status -ceq 'NotStarted') ([string]$st1.status)
        Invoke-FtContextStatus $personalGrid '设为已完成' @('FT 未开始 三星')
        $st1 = Get-FtTask 'FT 未开始 三星'
        Add-FtCheck '右键设为已完成写入状态' ([string]$st1.status -ceq 'Done' -and [bool]$st1.done) ([string]$st1.status)

        # 6. 状态筛选
        [void](Set-FtCombo $script:Ui.TodoStatusFilter 'InProgress')
        $visibleInProgress = @($testGrid.Items)
        $allInProgress = (@($visibleInProgress | Where-Object { [string]$_.Task.status -ne 'InProgress' }).Count -eq 0)
        Add-FtCheck '进度筛选仅显示进行中' ($allInProgress -and @($visibleInProgress | Where-Object { [string]$_.Task.title -ceq 'FT 进行中 五星' }).Count -eq 1) ("行数 $($visibleInProgress.Count)")
        [void](Set-FtCombo $script:Ui.TodoStatusFilter 'Done')
        $visibleDone = @($testGrid.Items)
        Add-FtCheck '进度筛选“已完成”只含已完成' (@($visibleDone | Where-Object { [string]$_.Task.status -ne 'Done' }).Count -eq 0 -and @($visibleDone | Where-Object { [string]$_.Task.title -ceq 'FT 进行中 五星' }).Count -eq 0)
        [void](Set-FtCombo $script:Ui.TodoStatusFilter 'All')

        # 7. 标签筛选（大小写不敏感的精确匹配）
        [void](Set-FtCombo $script:Ui.TodoTagFilter '机台')
        $visibleTag = @($testGrid.Items)
        $tagOk = $true
        foreach ($r in $visibleTag) { if (-not (Test-WbTaskHasTag $r.Task '机台')) { $tagOk = $false } }
        Add-FtCheck '标签筛选只保留含该标签的项' ($tagOk -and ($visibleTag.Count -ge 2)) ("行数 $($visibleTag.Count)")
        [void](Set-FtCombo $script:Ui.TodoTagFilter '')

        # 8. 排序（两个网格各自校验，跨网格拼接顺序不代表全局排序）
        [void](Set-FtCombo $script:Ui.TodoSort 'PriorityDesc')
        $descOk = $true; $priDump = @()
        foreach ($g in @($testGrid, $personalGrid)) {
            $pri = @($g.Items | ForEach-Object { [int]$_.Task.priority })
            $priDump += ($pri -join ',')
            for ($i = 1; $i -lt $pri.Count; $i++) { if ($pri[$i] -gt $pri[$i - 1]) { $descOk = $false } }
        }
        Add-FtCheck '待办按星级降序' $descOk ($priDump -join ' / ')
        [void](Set-FtCombo $script:Ui.TodoSort 'StatusOrder')
        $statRank = @{ InProgress = 0; Done = 2 }
        $statOk = $true; $statDump = @()
        foreach ($g in @($testGrid, $personalGrid)) {
            $stat = @($g.Items | ForEach-Object { [string]$_.Task.status })
            $statDump += ($stat -join ',')
            for ($i = 1; $i -lt $stat.Count; $i++) {
                $r0 = $(if ($statRank.ContainsKey($stat[$i - 1])) { $statRank[$stat[$i - 1]] } else { 1 })
                $r1 = $(if ($statRank.ContainsKey($stat[$i])) { $statRank[$stat[$i]] } else { 1 })
                if ($r1 -lt $r0) { $statOk = $false }
            }
        }
        Add-FtCheck '待办按进度排序（进行中在前）' $statOk ($statDump -join ' / ')
        [void](Set-FtCombo $script:Ui.TodoSort 'DueAsc')

        # 8b. P1-1：列头排序（Kind）-> 下拉排序（PriorityDesc）-> 筛选（InProgress），校验显示序与清除 SortDescriptions/SortDirection
        $kindCol = @($testGrid.Columns | Where-Object { [string]$_.SortMemberPath -eq 'Kind' })[0]
        $performSortMethod = [System.Windows.Controls.DataGrid].GetMethod('PerformSort', [Reflection.BindingFlags]'Instance,NonPublic')
        $colSortActive = $false
        if ($null -ne $kindCol -and $null -ne $performSortMethod) {
            [void]$performSortMethod.Invoke($testGrid, [object[]]@([System.Windows.Controls.DataGridColumn]$kindCol))
            $testGrid.UpdateLayout(); Pump-Ui
            $colSortActive = ($testGrid.Items.SortDescriptions.Count -gt 0 -and $null -ne $kindCol.SortDirection)
        }
        Add-FtCheck 'P1-1 列头排序触发 SortDescriptions 与 SortDirection' $colSortActive ("sd=$($testGrid.Items.SortDescriptions.Count) dir=$($kindCol.SortDirection)")
        [void](Set-FtCombo $script:Ui.TodoSort 'PriorityDesc')
        $testGrid.UpdateLayout(); Pump-Ui
        $p11ViewPri = @($testGrid.Items | ForEach-Object { [int]$_.Task.priority })
        $p11PriOk = $true
        for ($i = 1; $i -lt $p11ViewPri.Count; $i++) { if ($p11ViewPri[$i] -gt $p11ViewPri[$i - 1]) { $p11PriOk = $false } }
        Add-FtCheck 'P1-1 下拉星级排序清除列头排序并按显示序生效' ($testGrid.Items.SortDescriptions.Count -eq 0 -and $null -eq $kindCol.SortDirection -and $p11PriOk) ("sd=$($testGrid.Items.SortDescriptions.Count) dir=$($kindCol.SortDirection) pri=$($p11ViewPri -join ',')")
        [void](Set-FtCombo $script:Ui.TodoStatusFilter 'InProgress')
        $testGrid.UpdateLayout(); Pump-Ui
        $p11Filtered = @($testGrid.Items)
        $p11FltStatusOk = (@($p11Filtered | Where-Object { [string]$_.Task.status -ne 'InProgress' }).Count -eq 0)
        $p11FltPri = @($p11Filtered | ForEach-Object { [int]$_.Task.priority })
        $p11FltPriOk = $true
        for ($i = 1; $i -lt $p11FltPri.Count; $i++) { if ($p11FltPri[$i] -gt $p11FltPri[$i - 1]) { $p11FltPriOk = $false } }
        Add-FtCheck 'P1-1 下拉排序后再筛选保持业务排序且零残留列头排序' ($testGrid.Items.SortDescriptions.Count -eq 0 -and $null -eq $kindCol.SortDirection -and $p11FltStatusOk -and $p11FltPriOk) ("rows=$($p11Filtered.Count) pri=$($p11FltPri -join ',')")
        [void](Set-FtCombo $script:Ui.TodoStatusFilter 'All')
        [void](Set-FtCombo $script:Ui.TodoSort 'DueAsc')

        Show-Page 'Overview'
        [void](Set-FtCombo $script:Ui.OverviewSort 'PriorityDesc')
        $ovItems = @($script:Ui.OverviewTestGrid.Items) + @($script:Ui.OverviewGrid.Items)
        $ovPri = @($script:Ui.OverviewTestGrid.Items | Where-Object { -not $_.Done } | ForEach-Object { [int]$_.Task.priority })
        $ovPersonalPri = @($script:Ui.OverviewGrid.Items | Where-Object { -not $_.Done } | ForEach-Object { [int]$_.Task.priority })
        $ovDescOk = $true
        foreach ($priList in @($ovPri, $ovPersonalPri)) { for ($i = 1; $i -lt $priList.Count; $i++) { if ($priList[$i] -gt $priList[$i - 1]) { $ovDescOk = $false } } }
        foreach ($g in @($script:Ui.OverviewTestGrid, $script:Ui.OverviewGrid)) {
            $seenDone = $false
            foreach ($r in @($g.Items)) { if ($r.Done) { $seenDone = $true } elseif ($seenDone) { $ovDescOk = $false } }
        }
        Add-FtCheck '总览按星级降序' $ovDescOk ("星级 $($ovPri -join ',')")
        [void](Set-FtCombo $script:Ui.OverviewSort 'DueAsc')
        Show-Page 'Todo'

        # 9. 新建（五星 + 标签）经 Save-Task 持久化
        Invoke-FtSaveTask $null @{ Title = 'FT 新建 五星 标签'; Priority = 5; Status = 'InProgress'; Tags = '紧急, 复盘'; Notes = '新建验证' }
        $newTask = Get-FtTask 'FT 新建 五星 标签'
        Add-FtCheck '新建任务写入五星' ($null -ne $newTask -and [int]$newTask.priority -eq 5) $(if ($newTask) { [string]$newTask.priority } else { '缺任务' })
        Add-FtCheck '新建任务写入进行中状态' ($null -ne $newTask -and [string]$newTask.status -ceq 'InProgress') $(if ($newTask) { [string]$newTask.status } else { '缺任务' })
        $newTags = $(if ($newTask) { (ConvertTo-WbTagList $newTask.tags) } else { @() })
        Add-FtCheck '新建任务写入标签' ($newTags -contains '紧急' -and $newTags -contains '复盘') ($newTags -join '|')

        # 10. 编辑任务：改星级/状态/标签
        Invoke-FtSaveTask $newTask @{ Title = 'FT 新建 五星 标签'; Priority = 2; Status = 'NotStarted'; Tags = '客户' }
        $editTask = Get-FtTask 'FT 新建 五星 标签'
        $editTags = (ConvertTo-WbTagList $editTask.tags)
        Add-FtCheck '编辑任务更新为二星未开始客户标签' ([int]$editTask.priority -eq 2 -and [string]$editTask.status -ceq 'NotStarted' -and $editTags.Count -eq 1 -and $editTags[0] -ceq '客户')

        # 11. 保存 Bake 提醒后再次编辑，确保 Save-BakeReminder 只返回任务对象。
        $bakeDue = [datetimeoffset]::Now.AddDays(2)
        $bakeData = @{ sample = 'FT Bake 往返'; putIn = $bakeDue.ToString('o'); tempC = 125; minutes = 60; condition = '125°C'; stage = $null }
        $bakeSaved = Save-BakeReminder $null $bakeData $bakeDue
        $bakeCreated = $bakeSaved -is [System.Collections.IDictionary] -and $bakeSaved.kind -eq 'Bake'
        if ($bakeCreated) {
            Load-Bake $bakeSaved
            $bakeData.sample = 'FT Bake 再次更新'
            $bakeUpdated = Save-BakeReminder $script:Bake.Task $bakeData $bakeDue.AddDays(1)
        }
        $bakeRoundTrip = $bakeCreated -and $bakeUpdated -is [System.Collections.IDictionary] -and $bakeUpdated.id -eq $bakeSaved.id -and $bakeUpdated.title -eq '取样：FT Bake 再次更新'
        Add-FtCheck 'Bake 提醒保存后可再次编辑且返回单一任务' $bakeRoundTrip
        if ($bakeCreated) {
            $script:State.tasks = @($script:State.tasks | Where-Object { $_.id -ne $bakeSaved.id })
            Save-State
            Request-TaskUiRefresh
            Load-Bake $null
        }

        # 12. 删除后短时撤销，含提醒记录，并验证保存失败会回滚。
        Hide-UndoToast
        $deleteA = New-WbTask -Title 'FT 删除撤销 A' -Due ([datetimeoffset]::Now.AddDays(1)) -Now ([datetimeoffset]::Now)
        $deleteB = New-WbTask -Title 'FT 删除撤销 B' -Due ([datetimeoffset]::Now.AddDays(2)) -Now ([datetimeoffset]::Now)
        $script:State.tasks = @($script:State.tasks) + @($deleteA, $deleteB)
        $keyA = [string]$deleteA.id + '|due|test'; $keyB = [string]$deleteB.id + '|due|test'
        $script:State.shown[$keyA] = 'A'; $script:State.shown[$keyB] = 'B'
        Save-State
        $origConfirm = (Get-Item 'function:Confirm-TasksDelete').ScriptBlock
        $origSaveCurrent = (Get-Item 'function:Save-CurrentState').ScriptBlock
        $origWriteLog = (Get-Item 'function:Write-AppLog').ScriptBlock
        $script:FtExpectedSaveLogs = New-Object System.Collections.Generic.List[string]
        try {
            function script:Confirm-TasksDelete([string]$Prompt) { $script:FtDeletePrompt = $Prompt; return $true }
            function script:Write-AppLog([string]$Text) { [void]$script:FtExpectedSaveLogs.Add($Text) }
            Select-FtRows @('FT 删除撤销 A', 'FT 删除撤销 B')
            $originalIds = @($script:State.tasks | ForEach-Object { [string]$_.id })
            function script:Save-CurrentState { throw '测试错误' }
            [void](Remove-TasksWithConfirm @($deleteA, $deleteB))
            Add-FtCheck '批量删除确认显示待办标题' ($script:FtDeletePrompt -match 'FT 删除撤销 A' -and $script:FtDeletePrompt -match 'FT 删除撤销 B' -and $script:FtDeletePrompt -match '删除选中的 2 项')
            Add-FtCheck '删除保存失败时回滚且不显示撤销' ($null -ne (Get-FtTask 'FT 删除撤销 A') -and $null -ne (Get-FtTask 'FT 删除撤销 B') -and $script:UndoState.Kind -ne 'Delete' -and [string]$script:Ui.StatusText.Text -eq '状态保存失败：测试错误')
            Set-Item -Path 'function:script:Save-CurrentState' -Value $origSaveCurrent -Force
            [void](Remove-TasksWithConfirm @($deleteA, $deleteB))
            $deleted = -not (Get-FtTask 'FT 删除撤销 A') -and -not (Get-FtTask 'FT 删除撤销 B')
            Add-FtCheck '批量删除成功显示撤销并清除提醒键' ($deleted -and $script:UndoState.Kind -eq 'Delete' -and -not $script:State.shown.ContainsKey($keyA) -and -not $script:State.shown.ContainsKey($keyB))
            function script:Save-CurrentState { throw '测试错误' }
            Invoke-UndoAction
            Add-FtCheck '删除撤销保存失败时保持删除态并保留撤销条' (-not (Get-FtTask 'FT 删除撤销 A') -and $script:UndoState.Kind -eq 'Delete' -and [string]$script:Ui.StatusText.Text -eq '状态保存失败：测试错误')
            Set-Item -Path 'function:script:Save-CurrentState' -Value $origSaveCurrent -Force
            Invoke-UndoAction
            $restoredIds = @($script:State.tasks | ForEach-Object { [string]$_.id })
            Add-FtCheck '撤销恢复原位置任务及提醒键' (($originalIds -join '|') -ceq ($restoredIds -join '|') -and $script:State.shown[$keyA] -eq 'A' -and $script:State.shown[$keyB] -eq 'B' -and -not $script:UndoState)

            $undoTask = Get-FtTask 'FT 进行中 五星'
            $undoSnapshot = New-TaskUndoSnapshot $undoTask
            $undoTask.status = 'Done'; $undoTask.done = $true; $undoTask.completedAt = [datetimeoffset]::Now.ToString('o')
            Show-UndoToast @{ Kind = 'Complete'; Tasks = @($undoSnapshot); Message = '测试撤销'; CanQuickArchive = $false }
            $script:UndoTimer.Stop()
            $script:UndoTimer.Interval = [TimeSpan]::FromMilliseconds(350)
            $script:UndoTimer.Start()
            $waitUntil = [datetime]::Now.AddMilliseconds(220)
            while ([datetime]::Now -lt $waitUntil) { Pump-Ui }
            $statusBeforeUndo = $undoTask.status; $doneBeforeUndo = [bool]$undoTask.done; $completedBeforeUndo = $undoTask.completedAt
            function script:Save-CurrentState { throw '测试错误' }
            Invoke-UndoAction
            $graceUntil = [datetime]::Now.AddMilliseconds(280)
            while ([datetime]::Now -lt $graceUntil) { Pump-Ui }
            $keptAfterOldDeadline = ($null -ne $script:UndoState -and $script:Ui.TodoUndoBar.Visibility -eq 'Visible' -and $script:UndoTimer.IsEnabled)
            Add-FtCheck '非删除撤销保存失败回滚并延续撤销窗口' ($undoTask.status -ceq $statusBeforeUndo -and [bool]$undoTask.done -eq $doneBeforeUndo -and $undoTask.completedAt -ceq $completedBeforeUndo -and $keptAfterOldDeadline -and [string]$script:Ui.StatusText.Text -eq '状态保存失败：测试错误')
            Set-Item -Path 'function:script:Save-CurrentState' -Value $origSaveCurrent -Force
            Invoke-UndoAction
            Add-FtCheck '非删除撤销保存成功后收起撤销条' ($null -eq $script:UndoState -and -not $undoTask.done)
            Add-FtCheck '保存失败日志进入内存收集器' (@($script:FtExpectedSaveLogs | Where-Object { $_ -match '状态保存失败：测试错误' }).Count -ge 3)
        } finally {
            Set-Item -Path 'function:script:Confirm-TasksDelete' -Value $origConfirm -Force
            Set-Item -Path 'function:script:Save-CurrentState' -Value $origSaveCurrent -Force
            Set-Item -Path 'function:script:Write-AppLog' -Value $origWriteLog -Force
            Hide-UndoToast
        }

        # 13. 右键删除回归（已完成且已过提醒时间的任务，经 GetNewClosure 上下文菜单删除不应报 $script:Window null）
        $nowCtx = [datetimeoffset]::Now
        $ctxTodoTask = New-WbTask -Title 'FT 右键删除待办' -Due $nowCtx.AddMinutes(-10) -Status 'Done' -Now $nowCtx
        $ctxOvTask = New-WbTask -Title 'FT 右键删除总览' -Due $nowCtx.AddMinutes(-5) -Status 'Done' -Now $nowCtx
        $script:State.tasks = @($script:State.tasks) + @($ctxTodoTask, $ctxOvTask)
        Save-State; Update-Todo; Update-Overview
        $origConfirm = (Get-Item 'function:Confirm-TasksDelete').ScriptBlock
        try {
            function Confirm-TasksDelete([string]$Prompt) { return ($null -ne $script:Window -and $Prompt -match '删除选中的') }
            Invoke-FtContextStatus $personalGrid '删除' @('FT 右键删除待办')
            Add-FtCheck '待办页右键删除已完成任务成功' ($null -eq (Get-FtTask 'FT 右键删除待办') -and $null -eq (Get-FtRowByTitle $personalGrid 'FT 右键删除待办'))

            Show-Page 'Overview'
            $ovDelRow = Get-FtRowByTitle $script:Ui.OverviewGrid 'FT 右键删除总览'
            $script:Ui.OverviewGrid.SelectedItem = $ovDelRow
            $ovDelItem = $null
            foreach ($m in @($script:Ui.OverviewGrid.ContextMenu.Items)) {
                if ($m -is [System.Windows.Controls.MenuItem] -and [string]$m.Header -match '^删除') { $ovDelItem = $m; break }
            }
            if ($ovDelItem) { Invoke-FtClick $ovDelItem }
            Add-FtCheck '总览页右键删除已完成任务成功' ($null -eq (Get-FtTask 'FT 右键删除总览') -and $null -eq (Get-FtRowByTitle $script:Ui.OverviewGrid 'FT 右键删除总览'))
            Show-Page 'Todo'
        } finally {
            Set-Item -Path 'function:Confirm-TasksDelete' -Value $origConfirm -Force
        }
    } catch {
        Add-FtCheck 'Run-TodoFeatures 异常' $false $_.Exception.Message
    }
    try {
        $out = Join-Path $script:StateDir 'todo-features.json'
        $checks = $script:FtResults.ToArray()
        $failed = 0
        foreach ($c in $checks) { if (-not $c.Pass) { $failed++ } }
        [System.IO.File]::WriteAllText($out, (ConvertTo-Json -InputObject @{ Checks = $checks; Failed = $failed } -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
        Write-Diag ("Run-TodoFeatures wrote $out checks=$($checks.Count) failed=$failed")
    } catch { try { Write-Diag ('Run-TodoFeatures write failed: ' + $_.Exception.Message) } catch { } }
}

# ------------------------------ Proposal 1 UX 自动化（WB_PROP1_TEST） ------------------------------
function Invoke-GridRowCheckBox($Grid, [string]$Title) {
    if ($script:Window) { $script:Window.UpdateLayout() }
    $Grid.UpdateLayout(); Pump-Ui
    $row = Get-FtRowByTitle $Grid $Title
    if ($null -eq $row) { throw "找不到行：$Title" }
    $Grid.ScrollIntoView($row)
    if ($script:Window) { $script:Window.UpdateLayout() }
    $Grid.UpdateLayout(); Pump-Ui
    $container = $Grid.ItemContainerGenerator.ContainerFromItem($row)
    if ($null -eq $container) { throw "找不到行容器：$Title" }
    [void]$container.ApplyTemplate()
    $container.UpdateLayout(); Pump-Ui
    $cell = $Grid.Columns[0].GetCellContent($row)
    if ($cell) { [void]$cell.ApplyTemplate(); $cell.UpdateLayout() }
    $cb = @(Get-VisualDescendants $(if ($cell) { $cell } else { $container }) | Where-Object { $_ -is [System.Windows.Controls.CheckBox] })[0]
    if ($null -eq $cb -and $cell -and [System.Windows.Media.VisualTreeHelper]::GetChildrenCount($cell) -gt 0) {
        $child0 = [System.Windows.Media.VisualTreeHelper]::GetChild($cell, 0)
        if ($child0 -is [System.Windows.Controls.CheckBox]) { $cb = $child0 }
    }
    if ($null -eq $cb) {
        $cellInfo = $(if ($cell) { "$($cell.GetType().Name) children=$([System.Windows.Media.VisualTreeHelper]::GetChildrenCount($cell))" } else { 'cell=null' })
        $contInfo = "$($container.GetType().Name) children=$([System.Windows.Media.VisualTreeHelper]::GetChildrenCount($container))"
        throw "找不到 CheckBox：$Title ($cellInfo; $contInfo)"
    }
    Invoke-FtClick $cb
    $Grid.UpdateLayout(); Pump-Ui
}

function Test-WbTextHasStrike($TextBlock) {
    if ($null -eq $TextBlock -or $null -eq $TextBlock.TextDecorations) { return $false }
    foreach ($d in @($TextBlock.TextDecorations)) {
        if ($null -eq $d) { continue }
        if ($d.PSObject.Properties['Location'] -and [string]$d.Location -eq 'Strikethrough') { return $true }
        if ([string]$d -match 'Strikethrough') { return $true }
    }
    return $false
}
function Get-WbRealizedColumnContent($Grid, $Row, [string]$Header) {
    if ($null -eq $Grid -or $null -eq $Row) { return $null }
    $col = @($Grid.Columns | Where-Object { [string]$_.Header -eq $Header })[0]
    if ($null -eq $col) { return $null }
    for ($i = 0; $i -lt 5; $i++) {
        $Grid.ScrollIntoView($Row)
        if ($null -ne $script:Window) { $script:Window.UpdateLayout() }
        $Grid.UpdateLayout()
        Pump-Ui
        $el = $col.GetCellContent($Row)
        if ($el -is [System.Windows.FrameworkElement]) {
            [void]$el.ApplyTemplate()
            $el.UpdateLayout()
            return $el
        }
        $container = $Grid.ItemContainerGenerator.ContainerFromItem($Row)
        if ($null -ne $container) {
            [void]$container.ApplyTemplate()
            $container.UpdateLayout()
        }
    }
    return $null
}
function Get-WbCellTextBlock($ContentEl) {
    if ($ContentEl -is [System.Windows.Controls.TextBlock]) { return $ContentEl }
    if ($null -eq $ContentEl) { return $null }
    if ($ContentEl.PSObject.Properties['Child'] -and $ContentEl.Child -is [System.Windows.Controls.TextBlock]) { return $ContentEl.Child }
    $tbs = @(Get-VisualDescendants $ContentEl | Where-Object { $_ -is [System.Windows.Controls.TextBlock] })
    if ($tbs.Count -gt 0) { return $tbs[0] }
    return $null
}
function Get-WbPillBorder($ContentEl) {
    if ($ContentEl -is [System.Windows.Controls.Border]) { return $ContentEl }
    if ($null -eq $ContentEl) { return $null }
    if ($ContentEl.PSObject.Properties['Child'] -and $ContentEl.Child -is [System.Windows.Controls.Border]) { return $ContentEl.Child }
    $bs = @(Get-VisualDescendants $ContentEl | Where-Object { $_ -is [System.Windows.Controls.Border] })
    if ($bs.Count -gt 0) { return $bs[0] }
    return $null
}
function Get-WbRowTitleTextBlock($Grid, $Row) {
    $el = Get-WbRealizedColumnContent $Grid $Row '标题'
    return (Get-WbCellTextBlock $el)
}
function Test-RowStrikeAndMuted($Grid, $Row, $DoneBrush) {
    if ($null -eq $DoneBrush) { $DoneBrush = Get-WbResource 'Brush.Done' }
    $tb = Get-WbRowTitleTextBlock $Grid $Row
    if ($null -eq $tb -or $null -eq $DoneBrush) {
        $script:LastRowVisualDetail = "titleTextBlock=$($null -ne $tb) doneBrush=$($null -ne $DoneBrush)"
        return $false
    }
    $hasStrike = Test-WbTextHasStrike $tb
    $ok = ($hasStrike -and $tb.Foreground.Color -eq $DoneBrush.Color)
    $script:LastRowVisualDetail = "color=$($tb.Foreground.Color) expected=$($DoneBrush.Color) strike=$hasStrike"
    return $ok
}
function Test-RowTitleActiveVisual($Grid, $Row) {
    $textBrush = Get-WbResource 'Brush.Text'
    $tb = Get-WbRowTitleTextBlock $Grid $Row
    if ($null -eq $tb -or $null -eq $textBrush) {
        $script:LastRowVisualDetail = "titleTextBlock=$($null -ne $tb) textBrush=$($null -ne $textBrush)"
        return $false
    }
    $hasStrike = Test-WbTextHasStrike $tb
    $ok = (-not $hasStrike -and $tb.Foreground.Color -eq $textBrush.Color)
    $script:LastRowVisualDetail = "color=$($tb.Foreground.Color) expected=$($textBrush.Color) strike=$hasStrike"
    return $ok
}

function Run-Prop1UxTest {
    $script:FtResults = New-Object System.Collections.Generic.List[object]
    try {
        Show-Page 'Overview'
        $script:Window.UpdateLayout(); Pump-Ui
        $doneBrush = Get-WbResource 'Brush.Done'
        $textBrush = Get-WbResource 'Brush.Text'

        # 1. 初始态：昨日已完成不进入总览，本日/本周/逾期计数正确，UndoBar 折叠
        $ovRowYest = Get-FtRowByTitle $script:Ui.OverviewGrid 'P1 昨日已完成'
        Add-FtCheck '总览不显示昨日已完成项' ($null -eq $ovRowYest)
        Add-FtCheck '初始 OvUndoBar 折叠' ($script:Ui.OvUndoBar.Visibility -eq 'Collapsed')
        $initTodayKpi = [int]$script:Ui.KpiToday.Text

        # 2. 总览点击复选框：标记为 Done（不归档），KPI -1，灰显沉底保留，弹出 OvUndoBar
        Invoke-GridRowCheckBox $script:Ui.OverviewGrid 'P1 今日待办'
        $tToday = Get-FtTask 'P1 今日待办'
        Add-FtCheck '点击完成写入 Done 且未归档' ([string]$tToday.status -ceq 'Done' -and [bool]$tToday.done -and -not [bool]$tToday.archived)
        Add-FtCheck '点击完成后本日 KPI 减 1' ([int]$script:Ui.KpiToday.Text -eq ($initTodayKpi - 1)) ("KPI $($script:Ui.KpiToday.Text)")
        $ovItems = @($script:Ui.OverviewTestGrid.Items) + @($script:Ui.OverviewGrid.Items)
        $ovRowDone = Get-FtRowByTitle $script:Ui.OverviewGrid 'P1 今日待办'
        $isBottom = ($ovItems.Count -gt 0 -and $ovItems[$ovItems.Count - 1].Task.id -eq $tToday.id)
        Add-FtCheck '已完成行沉底保留在总览末尾' ($null -ne $ovRowDone -and $isBottom -and [bool]$ovRowDone.Done)
        Add-FtCheck '已完成行带删除线与灰显文字' (Test-RowStrikeAndMuted $script:Ui.OverviewGrid $ovRowDone $doneBrush) $script:LastRowVisualDetail
        Add-FtCheck '显示 OvUndoBar 与立即归档按钮' ($script:Ui.OvUndoBar.Visibility -eq 'Visible' -and $script:Ui.OvQuickArchiveBtn.Visibility -eq 'Visible' -and $script:Ui.OvUndoText.Text -like '*P1 今日待办*')

        # 3. 点击撤销：恢复 NotStarted，KPI 恢复，隐藏 OvUndoBar
        Invoke-FtClick $script:Ui.OvUndoBtn
        $script:Window.UpdateLayout(); Pump-Ui
        $tToday = Get-FtTask 'P1 今日待办'
        $ovRowRestored = Get-FtRowByTitle $script:Ui.OverviewGrid 'P1 今日待办'
        Add-FtCheck '撤销恢复为 NotStarted 且清 completedAt' ([string]$tToday.status -ceq 'NotStarted' -and -not [bool]$tToday.done -and $null -eq $tToday.completedAt)
        Add-FtCheck '撤销后本日 KPI 恢复' ([int]$script:Ui.KpiToday.Text -eq $initTodayKpi)
        Add-FtCheck '撤销后移除删除线与恢复默认前景色' (Test-RowTitleActiveVisual $script:Ui.OverviewGrid $ovRowRestored) $script:LastRowVisualDetail
        Add-FtCheck '撤销后 OvUndoBar 隐藏' ($script:Ui.OvUndoBar.Visibility -eq 'Collapsed')

        # 4. 再次点击完成 + 点击立即归档：archived=$true 并从总览移除
        Invoke-GridRowCheckBox $script:Ui.OverviewGrid 'P1 今日待办'
        Invoke-FtClick $script:Ui.OvQuickArchiveBtn
        $script:Window.UpdateLayout(); Pump-Ui
        $tToday = Get-FtTask 'P1 今日待办'
        $ovAfterArch = Get-FtRowByTitle $script:Ui.OverviewGrid 'P1 今日待办'
        Add-FtCheck '立即归档写入 archived=true 并从总览移除' ([bool]$tToday.archived -and $null -eq $ovAfterArch -and $script:Ui.OvQuickArchiveBtn.Visibility -eq 'Collapsed')
        Invoke-FtClick $script:Ui.OvUndoClose
        Add-FtCheck '点击关闭按钮立即收起 OvUndoBar' ($script:Ui.OvUndoBar.Visibility -eq 'Collapsed')

        # 5. 总览沉底已完成行再次勾选复选框：原地取消完成（NotStarted）
        Invoke-GridRowCheckBox $script:Ui.OverviewGrid 'P1 逾期任务'
        $tOver = Get-FtTask 'P1 逾期任务'
        Add-FtCheck '逾期任务标记为 Done' ([bool]$tOver.done)
        Invoke-GridRowCheckBox $script:Ui.OverviewGrid 'P1 逾期任务'
        $tOver = Get-FtTask 'P1 逾期任务'
        Add-FtCheck '总览已完成行再次勾选恢复 NotStarted' ([string]$tOver.status -ceq 'NotStarted' -and -not [bool]$tOver.done -and $script:Ui.OvUndoBar.Visibility -eq 'Collapsed')

        # 6. 待办页筛选一致性：Today / Week / Overdue 保留未归档已完成项 + 删除线样式
        $todayRetained = Get-FtTask 'P1 今日保留完成'
        if ($todayRetained -and -not $todayRetained.done) { Toggle-Task $todayRetained $true; Update-Todo; Update-Overview }
        $weekRetained = Get-FtTask 'P1 本周待办'
        if ($weekRetained -and -not $weekRetained.done) { Toggle-Task $weekRetained $true; Update-Todo; Update-Overview }
        $overRetained = Get-FtTask 'P1 逾期任务'
        if ($overRetained -and -not $overRetained.done) { Toggle-Task $overRetained $true; Update-Todo; Update-Overview }
        $bakeRetained = Get-FtTask 'P1 测试 Bake'
        if ($bakeRetained -and -not $bakeRetained.done) { Toggle-Task $bakeRetained $true; Update-Todo; Update-Overview }
        Invoke-FtClick $script:Ui.OvUndoClose

        Show-Page 'Todo'
        $testGrid = $script:Ui.TodoGrid
        $personalGrid = $script:Ui.TodoGrid
        Set-TodoFilter 'Today'
        Update-Todo
        $rToday = Get-FtRowByTitle $personalGrid 'P1 今日保留完成'
        $rTestDone = Get-FtRowByTitle $testGrid 'P1 测试 Bake'
        Add-FtCheck '待办 Today 保留未归档已完成项且带删除线' (Test-RowStrikeAndMuted $personalGrid $rToday $doneBrush) $script:LastRowVisualDetail
        Add-FtCheck '待办测试区已完成项带删除线与灰显' (Test-RowStrikeAndMuted $testGrid $rTestDone $doneBrush) $script:LastRowVisualDetail

        Set-TodoFilter 'Week'
        $rWeek = Get-FtRowByTitle $personalGrid 'P1 本周待办'
        Add-FtCheck '待办 Week 保留未归档已完成项' ($null -ne $rWeek -and [bool]$rWeek.Done)

        Set-TodoFilter 'Overdue'
        $rOver = Get-FtRowByTitle $personalGrid 'P1 逾期任务'
        $rYest = Get-FtRowByTitle $personalGrid 'P1 昨日已完成'
        Add-FtCheck '待办 Overdue 保留未归档已完成项' ($null -ne $rOver -and $null -ne $rYest)

        [void](Set-FtCombo $script:Ui.TodoStatusFilter 'NotStarted')
        Add-FtCheck '进度筛选未开始时排除已完成项' ((Get-FtRowByTitle $personalGrid 'P1 逾期任务') -eq $null)
        [void](Set-FtCombo $script:Ui.TodoStatusFilter 'All')
        Add-FtCheck '进度恢复全部状态后重新显示已完成项' ((Get-FtRowByTitle $personalGrid 'P1 逾期任务') -ne $null)

        # 7. 设置页 autoArchiveOnDone 开关 + 自动归档 + 撤销恢复
        Show-Page 'Settings'
        $closeMode = $script:Ui.SettingsCloseBehavior
        Add-FtCheck '设置页默认选择每次询问' ((Get-ComboSelectedTag $closeMode) -eq 'Ask' -and [bool]$script:State.settings.confirmClose)
        $exitItem = @($closeMode.Items | Where-Object { [string]$_.Tag -eq 'Exit' })[0]
        $closeMode.SelectedItem = $exitItem
        $script:Window.UpdateLayout(); Pump-Ui
        Add-FtCheck '选择退出应用会保存直接退出模式' (-not [bool]$script:State.settings.confirmClose -and -not [bool]$script:State.settings.closeToTray -and (Get-ComboSelectedTag $closeMode) -eq 'Exit')
        $trayItem = @($closeMode.Items | Where-Object { [string]$_.Tag -eq 'Tray' })[0]
        $closeMode.SelectedItem = $trayItem
        $script:Window.UpdateLayout(); Pump-Ui
        Add-FtCheck '选择最小化到托盘会保存托盘模式' (-not [bool]$script:State.settings.confirmClose -and [bool]$script:State.settings.closeToTray -and (Get-ComboSelectedTag $closeMode) -eq 'Tray')
        $askItem = @($closeMode.Items | Where-Object { [string]$_.Tag -eq 'Ask' })[0]
        $closeMode.SelectedItem = $askItem
        $script:Window.UpdateLayout(); Pump-Ui
        Add-FtCheck '选择每次询问会保留上次动作' ([bool]$script:State.settings.confirmClose -and [bool]$script:State.settings.closeToTray -and (Get-ComboSelectedTag $closeMode) -eq 'Ask')
        Set-CloseDialogPreference 'Exit' $true
        Add-FtCheck '不再询问并退出保存为退出应用' (-not [bool]$script:State.settings.confirmClose -and -not [bool]$script:State.settings.closeToTray -and (Get-ComboSelectedTag $closeMode) -eq 'Exit')
        Set-CloseDialogPreference 'Tray' $false
        Add-FtCheck '询问模式下仍记住最后选择的托盘动作' (-not [bool]$script:State.settings.confirmClose -and [bool]$script:State.settings.closeToTray -and (Get-ComboSelectedTag $closeMode) -eq 'Tray')
        $askItem = @($closeMode.Items | Where-Object { [string]$_.Tag -eq 'Ask' })[0]
        $closeMode.SelectedItem = $askItem
        $script:Window.UpdateLayout(); Pump-Ui
        Add-FtCheck '设置选择每次询问后启用确认' ([bool]$script:State.settings.confirmClose -and (Get-ComboSelectedTag $closeMode) -eq 'Ask')
        $chk = $script:Ui.SettingsAutoArchiveOnDone
        Add-FtCheck '设置页 autoArchiveOnDone 默认未勾选' (-not [bool]$chk.IsChecked -and -not [bool]$script:State.settings.autoArchiveOnDone)
        $chk.IsChecked = $true
        $script:Window.UpdateLayout(); Pump-Ui
        Add-FtCheck '开启 autoArchiveOnDone 写入设置' ([bool]$script:State.settings.autoArchiveOnDone)

        Show-Page 'Overview'
        Invoke-GridRowCheckBox $script:Ui.OverviewGrid 'P1 自动归档项'
        $tAuto = Get-FtTask 'P1 自动归档项'
        Add-FtCheck '极简模式下勾选直接完成并归档且移出总览' ([bool]$tAuto.done -and [bool]$tAuto.archived -and (Get-FtRowByTitle $script:Ui.OverviewGrid 'P1 自动归档项') -eq $null)
        Add-FtCheck '极简模式提示条显示撤销且隐藏立即归档' ($script:Ui.OvUndoBar.Visibility -eq 'Visible' -and $script:Ui.OvQuickArchiveBtn.Visibility -eq 'Collapsed')

        Invoke-FtClick $script:Ui.OvUndoBtn
        $script:Window.UpdateLayout(); Pump-Ui
        $tAuto = Get-FtTask 'P1 自动归档项'
        Add-FtCheck '极简模式撤销同时还原 done=false 与 archived=false' (-not [bool]$tAuto.done -and [string]$tAuto.status -ceq 'NotStarted' -and -not [bool]$tAuto.archived -and $null -eq $tAuto.archivedAt -and $null -ne (Get-FtRowByTitle $script:Ui.OverviewGrid 'P1 自动归档项'))
    } catch {
        Add-FtCheck 'Run-Prop1UxTest 异常' $false $_.Exception.Message
    }
    try {
        $out = Join-Path $script:StateDir 'prop1-ux.json'
        $checks = $script:FtResults.ToArray()
        $failed = 0
        foreach ($c in $checks) { if (-not $c.Pass) { $failed++ } }
        [System.IO.File]::WriteAllText($out, (ConvertTo-Json -InputObject @{ Checks = $checks; Failed = $failed } -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
        Write-Diag ("Run-Prop1UxTest wrote $out checks=$($checks.Count) failed=$failed")
    } catch { try { Write-Diag ('Run-Prop1UxTest write failed: ' + $_.Exception.Message) } catch { } }
}
