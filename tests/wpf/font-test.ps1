param([string]$Repo = (Join-Path $PSScriptRoot '..\..'))

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationCore, PresentationFramework

$wpfDir = (Get-Item -LiteralPath (Join-Path $Repo 'app\wpf')).FullName
$fontDir = Join-Path $wpfDir 'fonts'

function Import-WpfXaml([string]$Name) {
    $context = New-Object System.Windows.Markup.ParserContext
    $context.BaseUri = [Uri]::new($wpfDir + '\', [UriKind]::Absolute)
    $stream = [IO.File]::OpenRead((Join-Path $wpfDir $Name))
    try { return [System.Windows.Markup.XamlReader]::Load($stream, $context) }
    finally { $stream.Dispose() }
}

function Set-LightResources($Window, $Theme) {
    foreach ($key in $Theme.Keys) { $Window.Resources[$key] = $Theme[$key] }
}

function Get-DrawnTypefaces($Drawing) {
    if ($Drawing -is [System.Windows.Media.GlyphRunDrawing]) {
        return $Drawing.GlyphRun.GlyphTypeface
    }
    if ($Drawing -is [System.Windows.Media.DrawingGroup]) {
        foreach ($child in $Drawing.Children) { Get-DrawnTypefaces $child }
    }
}

function Assert-DrawnFont($Element, [string]$Face, [int]$Weight) {
    $expected = Join-Path $fontDir "HarmonyOS_Sans_SC_$Face.ttf"
    $drawing = [System.Windows.Media.VisualTreeHelper]::GetDrawing($Element)
    $typefaces = @(Get-DrawnTypefaces $drawing)
    if ($typefaces.Count -eq 0) { throw "No glyphs rendered for $($Element.Name)" }
    foreach ($typeface in $typefaces) {
        if ($typeface.FontUri.LocalPath -ne $expected -or $typeface.Weight.ToOpenTypeWeight() -ne $Weight) {
            throw "$($Element.Name) used $($typeface.FontUri) / $($typeface.Weight) instead of $expected / $Weight"
        }
    }
    "$($Element.Name): $Face ($Weight)"
}

if (-not (Test-Path -LiteralPath (Join-Path $fontDir 'LICENSE.txt') -PathType Leaf)) {
    throw 'Missing bundled font license'
}

$main = Import-WpfXaml 'MainWindow.xaml'
$light = $main.Resources['Theme.Light']
Set-LightResources $main $light
$heading = $main.FindName('OverviewTitle')
$body = $main.FindName('StatusText')
$body.Text = $heading.Text + ' NAND 123'
$main.Show()
try {
    $main.UpdateLayout()
    Assert-DrawnFont $heading 'Medium' 500
    Assert-DrawnFont $body 'Regular' 400

    $dialogRoot = Import-WpfXaml 'Dialogs.xaml'
    $panel = $dialogRoot.FindName('TaskDialogPanel')
    $dialogHeading = $dialogRoot.FindName('TaskDialogHeading')
    $dialog = New-Object System.Windows.Window
    [void]$dialogRoot.Children.Remove($panel)
    $dialog.Content = $panel
    $dialog.Owner = $main
    $dialog.ShowInTaskbar = $false
    $dialog.SizeToContent = 'WidthAndHeight'
    Set-LightResources $dialog $light
    $dialog.Show()
    try {
        $dialog.UpdateLayout()
        Assert-DrawnFont $dialogHeading 'Medium' 500
    } finally { $dialog.Close() }
} finally { $main.Close() }
