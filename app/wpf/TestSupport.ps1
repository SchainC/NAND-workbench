# TestSupport.ps1：冒烟、截图与主题回归辅助函数。
# 仅在测试/截图路径下由 WorkbenchWpf.ps1 按需 dot-source，共用其脚本作用域（$script: 变量与已定义函数）。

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
        Show-Page $parts[0]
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
            Toggle-Task $row.Task (-not [bool]$row.Task.done)
            Update-Overview
        }
        if ($parts.Count -ge 4 -and $parts[3] -eq 'estimate') {
            $target = $null
            foreach ($row in @($script:Ui.NandStageGrid.Items)) { if (-not $row.EstimateReadOnly) { $target = $row; break } }
            if ($target) {
                $script:Nand.Estimates[$target.StageKey] = 7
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
    $light = $script:Window.Resources['Theme.Light']
    $dark = $script:Window.Resources['Theme.Dark']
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
        @{ Panel = 'EtaDialogPanel'; Title = '确认并转待办'; File = 'Dialog-Eta'; Setup = { param($root) $root.FindName('EtaTitleInput').Text = 'Die85 PE Cycle（QA PE Single.json）'; $root.FindName('EtaInfo').Text = '截止：12-04 06:30:00    最近检查点：12-04 06:12:00' } }
    )
    foreach ($spec in $specs) {
        $d = New-PanelWindow $spec.Panel $spec.Title
        try { & $spec.Setup $d.Root } catch { }
        $d.Window.Show()
        $d.Window.UpdateLayout(); Pump-Ui
        $element = $d.Panel
        $w = [int][Math]::Ceiling($element.ActualWidth); $h = [int][Math]::Ceiling($element.ActualHeight)
        if ($w -gt 0 -and $h -gt 0) {
            $name = "$Theme-$($spec.File).png"
            $dialogDpi = Get-WindowDpi $d.Window
            $render = Save-Render $element (Join-Path $ScreenshotDir $name) $w $h $dialogDpi.X $dialogDpi.Y
            $Manifest += @{ Theme = $Theme; Requested = 'Auto'; Logical = "$($w)x$($h)"; Pixels = $render.Pixels; Page = $spec.File; File = $name; Dpi = $dialogDpi.X; DpiX = $dialogDpi.X; DpiY = $dialogDpi.Y }
        }
        $d.Window.Close()
    }
    return $Manifest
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
            $expected = $script:Window.Resources['Theme.' + $script:Theme]['Brush.Text'].Color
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
    $result = @{ Passed = ($failures.Count -eq 0); Errors = @($failures); CapturedAt = [datetimeoffset]::Now.ToString('o'); Entries = $entries }
    [System.IO.File]::WriteAllText((Join-Path $ThemeRegressionDir 'theme-regression.json'), (ConvertTo-Json -InputObject $result -Depth 7), (New-Object System.Text.UTF8Encoding($false)))
    if ($failures.Count -gt 0) { throw ($failures -join '；') }
}
function Capture-Screens {
    [void][System.IO.Directory]::CreateDirectory($ScreenshotDir)
    $sizes = @($ScreenshotSize.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^\d+x\d+$' })
    $themes = @($ScreenshotThemes.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ -in @('Light', 'Dark') })
    $pages = @($ScreenshotPages.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ -in @('Overview', 'Nand', 'Bake', 'Todo', 'Settings') })
    $manifest = @()
    foreach ($theme in $themes) {
        Apply-Theme $theme
        Update-Overview; Update-Todo; Update-Settings
        if ($script:Nand.Timing) { Update-NandView }
        Update-Bake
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
    [System.IO.File]::WriteAllText((Join-Path $ScreenshotDir 'capture-manifest.json'), (ConvertTo-Json -InputObject @{ CapturedAt = [datetimeoffset]::Now.ToString('o'); Items = $manifest } -Depth 5), (New-Object System.Text.UTF8Encoding($false)))
}