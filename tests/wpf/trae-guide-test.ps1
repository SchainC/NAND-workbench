param([string]$Repo = (Join-Path $PSScriptRoot '..\..'))
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework, WindowsBase
$script:WpfDir = (Get-Item -LiteralPath (Join-Path $Repo 'app\wpf')).FullName
$script:StateDir = Join-Path $env:TEMP ('wb-trae-guide-' + [guid]::NewGuid().ToString('N'))
$script:IsAutomatedRun = $true
$script:CurrentPage = 'Usage'
$script:Closed = $false
. (Join-Path $script:WpfDir 'TraeSync.ps1')
. (Join-Path $script:WpfDir 'UsageSupport.ps1')
function Test-WbUiVisible { return $true }
function Assert-Guide($Check, $Text) { if (-not $Check) { throw $Text } }
function Invoke-GuideClick($Name) {
    $button = $root.FindName($Name)
    if (-not $button.IsEnabled) { throw "disabled $Name" }
    $button.RaiseEvent((New-Object Windows.RoutedEventArgs([Windows.Controls.Primitives.ButtonBase]::ClickEvent)))
    $window.UpdateLayout()
}
function Wait-GuideState([scriptblock]$Condition) {
    $until = [datetime]::UtcNow.AddSeconds(8)
    while (-not (& $Condition)) {
        if ([datetime]::UtcNow -gt $until) { throw "等待超时 $Condition $script:TraeMode $script:TraeStatus" }
        Start-Sleep -Milliseconds 40
        if ($script:TraeJob) { Invoke-WbTraeTick }
    }
    $window.UpdateLayout()
}
function Save-GuideShot($Name) {
    $window.UpdateLayout()
    $bitmap = New-Object Windows.Media.Imaging.RenderTargetBitmap([int]$root.ActualWidth,[int]$root.ActualHeight,96,96,[Windows.Media.PixelFormats]::Pbgra32)
    $bitmap.Render($root)
    $encoder = New-Object Windows.Media.Imaging.PngBitmapEncoder
    $encoder.Frames.Add([Windows.Media.Imaging.BitmapFrame]::Create($bitmap))
    $file = [IO.File]::Create((Join-Path $script:StateDir "$Name.png"))
    try { $encoder.Save($file) } finally { $file.Dispose() }
}
$context = New-Object Windows.Markup.ParserContext
$context.BaseUri = [Uri]::new($script:WpfDir + '\', [UriKind]::Absolute)
$stream = [IO.File]::OpenRead((Join-Path $script:WpfDir 'PageUsage.xaml'))
try { $root = [Windows.Markup.XamlReader]::Load($stream, $context) } finally { $stream.Dispose() }
$window = New-Object Windows.Window
$window.Title = 'TRAE 连接回归'
$window.Width = 920; $window.Height = 690
$window.Content = $root
$window.ShowActivated = $false
$window.ShowInTaskbar = $false
try {
    Initialize-WbTraeBackground
    Initialize-WbUsageSupport $root
    $light = $root.Resources['Theme.Light']
    foreach ($key in $light.Keys) { $window.Resources[$key] = $light[$key] }
    $window.Show()
    $view = $script:Usage.View
    $view.App = $script:Usage.App = 'trae'
    $root.FindName('UsageAppTrae').IsChecked = $true
    Set-WbUsagePresentationData -Data @{IsTrae=$true; Rows=@(); Models=@(); Series=@(); TotalRows=0} -Quota $null -StatusText (Get-WbUsageStatusText)
    # Exercise the real worker boundary against an isolated deterministic browser.
    $script:WpfDir = Join-Path $script:StateDir 'mock\wpf'
    [void][IO.Directory]::CreateDirectory($script:WpfDir)
    $mock = Split-Path -Parent $script:WpfDir
    [IO.File]::WriteAllText((Join-Path $mock 'UsageStore.ps1'),'',(New-Object Text.UTF8Encoding($false)))
    $stub = @'
function Invoke-WbTraeBrowserSync($DbPath,[switch]$Automatic,$Progress,[switch]$Interactive) {
    if (-not $Interactive) { return @{NeedsLogin=$true} }
    $Progress.Step = 'Login'
    while (-not $Progress.Cancel -and -not $Progress.Finish) { Start-Sleep -Milliseconds 25 }
    if ($Progress.Cancel) { throw 'cancel' }
    if ($Progress.Finish -eq 'Fail') { throw '用量登录窗口已关闭' }
    $Progress.Step = 'Save'
    return @{RowCount=12; Downloaded=$true; TotalTokens=12345L; BillableTokens=6172.5; Calls=27}
}
'@
    [IO.File]::WriteAllText((Join-Path $mock 'UsageTraeBrowser.ps1'),$stub,(New-Object Text.UTF8Encoding($true)))
    function Start-WbUsageQuery { $script:queries++ }
    Save-GuideShot 'empty'
    Invoke-GuideClick 'UsageEmptySync'
    Assert-Guide ($script:TraeMode -eq 'Intro' -and -not $script:TraeJob -and $root.FindName('TraeSteps').Children.Count -eq 4) '首次同步没有先显示引导'
    Assert-Guide ($root.FindName('TraeUrl').Text -ceq 'https://console.enterprise.trae.cn/personal/usage?usageTab=usage') '复制地址错误'
    Save-GuideShot 'intro'
    Invoke-GuideClick 'TraeCancel'
    Assert-Guide ($root.FindName('UsageMain').IsEnabled -and -not $script:TraeJob) '取消说明时启动了任务'
    Invoke-GuideClick 'UsageSettings'
    Invoke-GuideClick 'UsageSettingsSync'
    Assert-Guide ($script:TraeMode -eq 'Intro' -and $root.FindName('UsageSettingsOverlay').Visibility -eq 'Collapsed') '设置入口未显示引导'
    Invoke-GuideClick 'TraeNext'
    Wait-GuideState { $script:TraeJob.Shown -eq 'Login' }
    Assert-Guide ($root.FindName('TraeAddress').Visibility -eq 'Visible' -and $root.FindName('TraeSteps').Children.Count -eq 5) '等候登录时缺少进度和地址'
    Invoke-GuideClick 'TraeNext'
    Assert-Guide (-not $script:TraeMode -and $script:TraeJob -and $root.FindName('UsageSyncLabel').Text -eq '查看进度') '后台继续状态错误'
    $old = $script:TraeJob
    Invoke-GuideClick 'UsageSync'
    Assert-Guide ($script:TraeJob -eq $old) '重复启动'
    Invoke-GuideClick 'TraeReopen'
    Wait-GuideState { $script:TraeJob -ne $old -and $script:TraeJob.Shown -eq 'Login' }
    Invoke-GuideClick 'TraeCancel'
    Wait-GuideState { -not $script:TraeJob }
    Assert-Guide (-not $script:TraeMode -and $script:TraeStatus -match '取消' -and $root.FindName('UsageSyncLabel').Text -eq '连接 TRAE') '取消任务后状态错误'
    [IO.File]::WriteAllText((Join-Path $script:StateDir 'usage\trae-usage-latest.json'),'{}',(New-Object Text.UTF8Encoding($false)))
    Start-WbUsageManualSync
    Wait-GuideState { $script:TraeMode -eq 'Intro' }
    Assert-Guide (-not $script:TraeJob -and $script:TraeState -eq 'Login') '失效时未重新引导'
    $dark = $root.Resources['Theme.Dark']
    foreach ($key in $dark.Keys) { $window.Resources[$key] = $dark[$key] }
    $window.Width = 730; $window.Height = 565
    Save-GuideShot 'dark'
    Invoke-GuideClick 'TraeNext'
    Wait-GuideState { $script:TraeJob.Shown -eq 'Login' }
    Save-GuideShot 'running'
    $script:TraeJob.Progress.Finish = 'Fail'
    Wait-GuideState { $script:TraeMode -eq 'Failed' }
    Assert-Guide ($root.FindName('TraeHint').Text -match '已关闭' -and $root.FindName('TraeNote').Text -match '上次') '错误未告知用户恢复方式'
    Invoke-GuideClick 'TraeNext'
    Invoke-GuideClick 'TraeNext'
    Wait-GuideState { $script:TraeJob.Shown -eq 'Login' }
    $script:TraeJob.Progress.Finish = 'Done'
    Wait-GuideState { $script:TraeMode -eq 'Done' }
    Assert-Guide ($root.FindName('TraeRows').Text -eq '12' -and $root.FindName('TraeCalls').Text -eq '27' -and $root.FindName('TraeNote').Text -like '*6,172.5*') '结果错误'
    Save-GuideShot 'done'
    $root.FindName('TraeAuto').IsChecked = $false
    Invoke-GuideClick 'TraeAuto'
    Assert-Guide (-not $script:Usage.Settings.AutoTrae) '未保存自动检查设置'
    Invoke-GuideClick 'TraeNext'
    Assert-Guide ($view.Range -eq '30d' -and $view.App -eq 'trae' -and -not $script:TraeMode -and $script:queries -ge 2) '查看用量未切换到近30天'
    Invoke-GuideClick 'TraeHelp'
    Assert-Guide ($script:TraeMode -eq 'Intro' -and -not $script:TraeJob) '已连接时也应能查看说明'
    Invoke-GuideClick 'TraeClose'
    Set-WbTraeFailure '当前默认浏览器暂不支持自动同步。' 'Check'
    Invoke-GuideClick 'UsageSync'
    Assert-Guide ($script:TraeMode -eq 'Failed' -and $root.FindName('TraeHint').Text -match 'Chrome' -and $root.FindName('TraeNext').Content -eq '查看官方用量') '不支持的浏览器缺少引导'
    Invoke-GuideClick 'TraeCancel'
    Assert-Guide ($script:TraeMode -eq 'Intro') '修改默认浏览器后无法再次连接'
    "TRAE guide passed. Evidence: $script:StateDir"
} finally {
    Stop-WbTraeBackground
    Stop-WbUsageSupport
    $window.Close()
}
