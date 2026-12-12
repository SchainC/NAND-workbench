# Encoding lint for Windows PowerShell 5.1 (keep this file ASCII-only).
#
# Why: PS 5.1 silently depends on the machine code page (GB2312 on zh-CN Windows):
#   - bare Get-Content/Set-Content/Out-File and file redirection (> / *>) use ANSI or UTF-16LE
#   - [Text.Encoding]::Default is the ANSI code page, not UTF-8
#   - a .ps1 with non-ASCII text but no UTF-8 BOM is parsed as ANSI
# Add '# encoding-lint: allow' at the end of a line to whitelist a deliberate use.
#
# Usage: powershell -NoProfile -File tests\wpf\encoding-lint.ps1 [-Repo <path>]
# Exit code: 0 = clean, 1 = violations found.
param([string]$Repo = '')
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)) }
$Repo = [IO.Path]::GetFullPath($Repo)
$problems = New-Object System.Collections.Generic.List[string]
$strictUtf8 = New-Object System.Text.UTF8Encoding($false, $true)
$fileCmdlets = @('Get-Content', 'Set-Content', 'Add-Content', 'Out-File')

function Get-Rel([string]$Path) { return $Path.Substring($Repo.Length).TrimStart('\') }
function Test-Skipped([string]$Path) {
    return ((Get-Rel $Path) -match '^(\.git|tmp|data|node_modules)(\\|$)')
}

$files = @(Get-ChildItem -LiteralPath $Repo -Recurse -File -Force -ErrorAction SilentlyContinue |
        Where-Object { -not (Test-Skipped $_.FullName) -and $_.Extension -in @('.ps1', '.bat', '.json', '.xaml') })

foreach ($file in $files) {
    $rel = Get-Rel $file.FullName
    $bytes = [IO.File]::ReadAllBytes($file.FullName)
    $hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
    $body = $bytes
    if ($hasBom) { $body = $bytes[3..($bytes.Length - 1)] }
    $text = $null
    try { $text = $strictUtf8.GetString($body) }
    catch { $problems.Add("$rel : not valid UTF-8 (saved as ANSI/GBK?)"); continue }
    $hasNonAscii = $false
    foreach ($b in $body) { if ($b -gt 127) { $hasNonAscii = $true; break } }

    if ($file.Extension -ne '.ps1') { continue }
    if ($hasNonAscii -and -not $hasBom) {
        $problems.Add("$rel : contains non-ASCII text but has no UTF-8 BOM; Windows PowerShell 5.1 will parse it as ANSI")
    }

    $lines = $text -split "`r?`n"
    $tokens = $null; $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseInput($text, [ref]$tokens, [ref]$errors)
    function Test-Allowed([int]$Line) { return ($Line -ge 1 -and $Line -le $lines.Count -and $lines[$Line - 1] -match 'encoding-lint:\s*allow') }

    $commands = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.CommandAst] }, $true)
    foreach ($cmd in $commands) {
        $name = $cmd.GetCommandName()
        if (-not $name -or $name -notin $fileCmdlets) { continue }
        if (Test-Allowed $cmd.Extent.StartLineNumber) { continue }
        $hasEncoding = $false
        foreach ($el in $cmd.CommandElements) {
            if ($el -is [System.Management.Automation.Language.CommandParameterAst] -and $el.ParameterName.Length -ge 1 -and 'Encoding'.StartsWith($el.ParameterName, [StringComparison]::OrdinalIgnoreCase)) { $hasEncoding = $true }
        }
        if (-not $hasEncoding) {
            $problems.Add("${rel}:$($cmd.Extent.StartLineNumber) : $name without -Encoding (use [IO.File]::ReadAllText/WriteAllText with an explicit UTF-8 encoding)")
        }
    }

    $redirects = $ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FileRedirectionAst] }, $true)
    foreach ($r in $redirects) {
        if (Test-Allowed $r.Extent.StartLineNumber) { continue }
        if ($r.Location.Extent.Text -eq '$null') { continue }
        $problems.Add("${rel}:$($r.Extent.StartLineNumber) : file redirection '$($r.Extent.Text)' encodes with the console/ANSI/UTF-16 default (capture output explicitly as UTF-8)")
    }

    $members = $ast.FindAll({
            param($n)
            $n -is [System.Management.Automation.Language.MemberExpressionAst] -and
            $n.Static -and $n.Member.Extent.Text -eq 'Default' -and
            $n.Expression -is [System.Management.Automation.Language.TypeExpressionAst] -and
            $n.Expression.TypeName.Name -match '(^|\.)Encoding$'
        }, $true)
    foreach ($m in $members) {
        if (Test-Allowed $m.Extent.StartLineNumber) { continue }
        $problems.Add("${rel}:$($m.Extent.StartLineNumber) : [Text.Encoding]::Default is the machine ANSI code page (use UTF8 or GetEncoding(936) explicitly)")
    }
}

if ($problems.Count -gt 0) {
    $problems | ForEach-Object { Write-Host "ENCODING: $_" }
    Write-Host "Encoding lint FAILED: $($problems.Count) problem(s) in $($files.Count) files"
    exit 1
}
Write-Host "Encoding lint passed: $($files.Count) files"
