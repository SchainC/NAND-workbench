# 应用级 WPF 资源与主题槽位管理：Controls.xaml 全局只加载一次，主题字典在应用级 MergedDictionaries 末尾切换。

function Ensure-WbWpfApplication {
    $app = [System.Windows.Application]::Current
    if ($null -eq $app) {
        Add-Type -AssemblyName PresentationFramework -ErrorAction Stop
        $app = [System.Windows.Application]::new()
        $app.ShutdownMode = [System.Windows.ShutdownMode]::OnExplicitShutdown
    }
    return $app
}

function Apply-WbAppTheme([string]$Theme) {
    if ($Theme -notin @('Light', 'Dark')) { $Theme = 'Light' }
    $app = Ensure-WbWpfApplication
    $themeDict = $app.TryFindResource('Theme.' + $Theme)
    if ($null -eq $themeDict -or $themeDict -isnot [System.Windows.ResourceDictionary]) {
        throw ('主题资源缺失：Theme.' + $Theme)
    }
    $merged = $app.Resources.MergedDictionaries
    $old = $app.Resources['Wb.ActiveThemeDict']
    $idx = -1
    if ($null -ne $old) { $idx = $merged.IndexOf($old) }
    if ($idx -lt 0) {
        $lightDict = $app.TryFindResource('Theme.Light')
        $darkDict = $app.TryFindResource('Theme.Dark')
        for ($i = 0; $i -lt $merged.Count; $i++) {
            if ([object]::ReferenceEquals($merged[$i], $lightDict) -or [object]::ReferenceEquals($merged[$i], $darkDict)) { $idx = $i; break }
        }
    }
    if ($idx -ge 0) {
        if (-not [object]::ReferenceEquals($merged[$idx], $themeDict)) { $merged[$idx] = $themeDict }
    } else {
        $merged.Add($themeDict)
    }
    $app.Resources['Wb.ActiveThemeDict'] = $themeDict
}

function Initialize-WbAppResources([string]$WpfDir, [string]$Theme = 'Light') {
    $app = Ensure-WbWpfApplication
    if (-not $app.Resources.Contains('Wb.ControlsLoaded')) {
        $fullDir = [System.IO.Path]::GetFullPath($WpfDir).TrimEnd('\')
        $pc = New-Object System.Windows.Markup.ParserContext
        $pc.BaseUri = [Uri]::new(($fullDir + '\'), [UriKind]::Absolute)
        $fs = [System.IO.File]::OpenRead((Join-Path $fullDir 'Controls.xaml'))
        try { $dict = [System.Windows.Markup.XamlReader]::Load($fs, $pc) } finally { $fs.Dispose() }
        $app.Resources.MergedDictionaries.Add($dict)
        $app.Resources['Wb.ControlsLoaded'] = $true
    }
    Apply-WbAppTheme -Theme $Theme
}

function Get-WbResource([string]$Key, $Element = $null) {
    $val = $null
    if ($null -ne $Element) { $val = $Element.TryFindResource($Key) }
    if ($null -eq $val -and $null -ne $script:Window) { $val = $script:Window.TryFindResource($Key) }
    if ($null -eq $val -and $null -ne [System.Windows.Application]::Current) { $val = [System.Windows.Application]::Current.TryFindResource($Key) }
    return $val
}
