# .NET 10 框架依赖包发布脚本（锁定模式、零裁切、严禁带入 data\ 或凭证）
param(
    [string]$Configuration = 'Release',
    [string]$OutputDir = '',
    [string]$DotnetRoot = '',
    [string]$ManifestPath = ''
)

# 切换工具点导入这些发布路径和清单协议函数。
function Resolve-WorkbenchPath([string]$Path, [string]$BaseDir) {
    $Path = $Path.Replace('/', '\')
    if ($Path -notmatch '^(?:[A-Za-z]:\\|\\\\[^\\]+\\[^\\]+(?:\\|$))') {
        if (-not $BaseDir -or [IO.Path]::IsPathRooted($Path)) { throw "必须指定完整路径：$Path" }
        $Path = [IO.Path]::Combine($BaseDir, $Path)
    }
    if ($Path.StartsWith('\\?\') -or $Path.StartsWith('\\.\')) { throw "不支持设备路径：$Path" }
    $root = [IO.Path]::GetPathRoot($Path)
    foreach ($part in ($Path.Substring($root.Length) -split '\\')) {
        if ($part -in @('', '.')) { continue }
        # Do not normalize a caller-supplied reparse component out of the ancestor check.
        if ($part -eq '..') { throw "路径不得含父目录组件：$Path" }
        if ($part -match '[\x00-\x1f<>:"|?*]|[. ]$|^(?:CON|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³])(?:\.|$)') {
            throw "不支持的路径组件：$part"
        }
    }
    $full = [IO.Path]::GetFullPath($Path)
    if ($full.Length -eq [IO.Path]::GetPathRoot($full).Length) { return $full }
    return $full.TrimEnd('\')
}

function Test-WorkbenchPathWithin([string]$Path, [string]$Root) {
    return ([string]::Equals($Path, $Root, [StringComparison]::OrdinalIgnoreCase) -or
        $Path.StartsWith($Root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase))
}

function Test-WorkbenchPathOverlap([string]$First, [string]$Second) {
    return ((Test-WorkbenchPathWithin $First $Second) -or (Test-WorkbenchPathWithin $Second $First))
}

function Get-WorkbenchPathAttributes([string]$Path) {
    $root = [IO.Path]::GetPathRoot($Path)
    $parts = @($root) + @($Path.Substring($root.Length) -split '\\' | Where-Object { $_ })
    $current = $root
    for ($i = 0; $i -lt $parts.Count; $i++) {
        if ($i -gt 0) { $current = [IO.Path]::Combine($current, $parts[$i]) }
        try {
            $attributes = [IO.File]::GetAttributes($current)
        } catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] {
            return $null
        }
        if ($attributes -band [IO.FileAttributes]::ReparsePoint) { throw "拒绝重解析点 (reparse point)：$current" }
        if ($i -lt ($parts.Count - 1) -and -not ($attributes -band [IO.FileAttributes]::Directory)) {
            throw "路径祖先不是目录：$current"
        }
    }
    return $attributes
}

function Assert-WorkbenchPathType([string]$Path, [bool]$Directory, [switch]$Required) {
    $attributes = Get-WorkbenchPathAttributes $Path
    if ($null -eq $attributes) {
        if ($Required) { throw "缺少必需路径：$Path" }
        return
    }
    if ([bool]($attributes -band [IO.FileAttributes]::Directory) -ne $Directory) {
        throw "路径类型不符：$Path"
    }
}

function Get-WorkbenchTree([string]$Root, [switch]$RejectPublishExclusions) {
    Assert-WorkbenchPathType $Root $true -Required
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Root)
    while ($pending.Count -gt 0) {
        $dir = $pending.Pop()
        Assert-WorkbenchPathType $dir $true -Required
        foreach ($entry in [IO.DirectoryInfo]::new($dir).EnumerateFileSystemInfos()) {
            $attributes = $entry.Attributes
            if ($attributes -band [IO.FileAttributes]::ReparsePoint) { throw "拒绝重解析点 (reparse point)：$($entry.FullName)" }
            if ($RejectPublishExclusions -and
                ($entry.Name -in @('data', 'trae-browser-profile', 'usage.db', 'usage.db-wal', 'usage.db-shm') -or
                 $entry.Name -like '*credential*' -or $entry.Name -like '*.lock' -or $entry.Name -like '*.lock.info')) {
                throw "发布产物中检测到禁带目录或敏感文件：$($entry.FullName)"
            }
            if ($attributes -band [IO.FileAttributes]::Directory) {
                $pending.Push($entry.FullName)
            } else {
                $entry
            }
        }
    }
}

function Get-WorkbenchSha256([string]$Path, [byte[]]$Bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        if ($Path) {
            Assert-WorkbenchPathType $Path $false -Required
            $stream = [IO.File]::Open($Path, 'Open', 'Read', 'Read')
            try { $hash = $sha.ComputeHash($stream) } finally { $stream.Dispose() }
        } else {
            $hash = $sha.ComputeHash($Bytes)
        }
        return [BitConverter]::ToString($hash).Replace('-', '')
    } finally {
        $sha.Dispose()
    }
}

function Read-WorkbenchJson([string]$Path, [byte[]]$Bytes) {
    if ($Path) {
        Assert-WorkbenchPathType $Path $false -Required
        $Bytes = [IO.File]::ReadAllBytes($Path)
    }
    return ([Text.UTF8Encoding]::new($false, $true).GetString($Bytes) | ConvertFrom-Json)
}

function Get-DefaultWorkbenchPublishDir([string]$Repo) {
    return ($Repo + '.desktop-publish')
}

function Assert-WorkbenchPublishPaths([string]$Publish, [string]$Manifest, [string[]]$ProtectedRoots) {
    Assert-WorkbenchPathType $Publish $true
    Assert-WorkbenchPathType $Manifest $false
    if (Test-WorkbenchPathOverlap $Manifest $Publish) { throw "发布清单必须位于发布目录之外：$Manifest" }
    foreach ($root in $ProtectedRoots) {
        if (Test-WorkbenchPathOverlap $Publish $root) { throw "发布目录与受保护目录重叠：$Publish / $root" }
        if (Test-WorkbenchPathOverlap $Manifest $root) { throw "发布清单与受保护目录重叠：$Manifest / $root" }
    }
    foreach ($path in @($Publish, $Manifest)) {
        $parent = [IO.Directory]::GetParent($path)
        while ($null -ne $parent) {
            $marker = [IO.Path]::Combine($parent.FullName, '.workbench-publish-owner.json')
            if ($null -ne (Get-WorkbenchPathAttributes $marker)) {
                throw "发布路径位于已有发布目录内：$path"
            }
            $parent = $parent.Parent
        }
    }
}

function Assert-WorkbenchPublishIdentity($Document, [string]$Schema, [string]$Dir) {
    $id = [Guid]::Empty
    if ($Document -isnot [pscustomobject] -or
        $Document.schema -isnot [string] -or $Document.schema -cne $Schema -or
        $Document.project -isnot [string] -or $Document.project -cne 'Workbench.Desktop' -or
        $Document.publishDir -isnot [string] -or -not [string]::Equals($Document.publishDir, $Dir, [StringComparison]::OrdinalIgnoreCase) -or
        $Document.publicationId -isnot [string] -or
        -not [Guid]::TryParseExact($Document.publicationId, 'D', [ref]$id) -or $id -eq [Guid]::Empty) {
        throw "发布标记标识无效（$Schema）：$Dir"
    }
}

function Assert-WorkbenchPublishManifest($Manifest, [string]$Dir) {
    Assert-WorkbenchPublishIdentity $Manifest 'workbench-desktop-publish-v1' $Dir
    if ($Manifest.mode -cne 'FrameworkDependent' -or $Manifest.configuration -isnot [string] -or
        [string]::IsNullOrWhiteSpace($Manifest.configuration) -or $Manifest.generatedUtc -isnot [string] -or
        [string]::IsNullOrWhiteSpace($Manifest.generatedUtc) -or
        ($Manifest.fileCount -isnot [int] -and $Manifest.fileCount -isnot [long]) -or
        ($Manifest.totalBytes -isnot [int] -and $Manifest.totalBytes -isnot [long]) -or
        $Manifest.files -isnot [array] -or $Manifest.files.Count -lt 6 -or
        $Manifest.fileCount -ne $Manifest.files.Count) {
        throw "发布清单结构无效：$Dir"
    }
    $paths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $total = [long]0
    foreach ($entry in $Manifest.files) {
        if ($entry.path -isnot [string] -or $entry.path -match '(^|\\)(\.{1,2})($|\\)|^\\|\\\\|\\$|[/:*?"<>|\x00-\x1f]|[. ](\\|$)' -or
            -not $entry.path -or -not $paths.Add($entry.path) -or
            ($entry.size -isnot [int] -and $entry.size -isnot [long]) -or $entry.size -lt 0 -or
            $entry.sha256 -isnot [string] -or $entry.sha256 -cnotmatch '\A[0-9A-Fa-f]{64}\z') {
            throw "发布清单文件项无效、重复或越界：$($entry.path)"
        }
        $total += $entry.size
    }
    if ($total -ne $Manifest.totalBytes) { throw "发布清单文件总大小无效：$Dir" }
    foreach ($path in (Get-RequiredWorkbenchPublishFiles)) {
        if (-not $paths.Contains($path)) { throw "发布清单缺少必需产物：$path" }
    }
}

function Get-RequiredWorkbenchPublishFiles {
    'Workbench.Desktop.exe'
    'Workbench.Desktop.dll'
    'Workbench.Desktop.runtimeconfig.json'
    'Workbench.Desktop.deps.json'
    'Assets\Fonts\LICENSE.txt'
    'UsagePricing.json'
    '.workbench-publish-owner.json'
}

function Enter-WorkbenchMutex([string]$Purpose, [string]$Root) {
    $nameBytes = [Text.Encoding]::UTF8.GetBytes($Root.ToUpperInvariant())
    $mutex = [Threading.Mutex]::new($false, ('Global\PersonalWorkbench.' + $Purpose + '.' + (Get-WorkbenchSha256 -Bytes $nameBytes)))
    $owned = $false
    try {
        try { $owned = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned = $true }
        if ($owned) { return $mutex }
    } finally {
        if (-not $owned) { $mutex.Dispose() }
    }
}

function Exit-WorkbenchMutex([Threading.Mutex]$Mutex) {
    if ($null -ne $Mutex) {
        try { $Mutex.ReleaseMutex() } finally { $Mutex.Dispose() }
    }
}

if ($MyInvocation.InvocationName -eq '.') { return }

$ErrorActionPreference = 'Stop'
$utf8NoBom = [Text.UTF8Encoding]::new($false)
$repoRoot = Resolve-WorkbenchPath (Split-Path -Parent $PSScriptRoot)
Assert-WorkbenchPathType $repoRoot $true -Required
if (-not $OutputDir) { $OutputDir = Get-DefaultWorkbenchPublishDir $repoRoot }
$OutputDir = Resolve-WorkbenchPath $OutputDir $repoRoot
if (-not $ManifestPath) { $ManifestPath = $OutputDir + '.manifest.json' }
$ManifestPath = Resolve-WorkbenchPath $ManifestPath $repoRoot
$protectedRoots = @($repoRoot, [IO.Path]::Combine($repoRoot, 'data'))
if ($env:PERSONAL_WORKBENCH_STATE_DIR) {
    $protectedRoots += Resolve-WorkbenchPath $env:PERSONAL_WORKBENCH_STATE_DIR
}
foreach ($root in $protectedRoots) { Assert-WorkbenchPathType $root $true }
Assert-WorkbenchPublishPaths $OutputDir $ManifestPath $protectedRoots

function Assert-PriorOutput {
    Assert-WorkbenchPathType $OutputDir $true
    if (-not [IO.Directory]::Exists($OutputDir)) { return }
    $entries = [IO.Directory]::GetFileSystemEntries($OutputDir)
    if ($entries.Length -eq 0) { return }
    $ownerPath = [IO.Path]::Combine($OutputDir, '.workbench-publish-owner.json')
    if (-not [IO.File]::Exists($ownerPath)) { throw "拒绝替换非空目录，缺少发布所有权标记：$OutputDir" }
    Assert-WorkbenchPublishIdentity (Read-WorkbenchJson $ownerPath) 'workbench-desktop-publish-owner-v1' $OutputDir
    # 确认待清理的旧产物树没有重解析点。
    $null = @(Get-WorkbenchTree $OutputDir)
}

function Test-PriorManifest {
    Assert-WorkbenchPathType $ManifestPath $false
    if (-not [IO.File]::Exists($ManifestPath)) { return $false }
    try {
        Assert-WorkbenchPublishManifest (Read-WorkbenchJson $ManifestPath) $OutputDir
    } catch {
        throw "拒绝覆盖已有文件，发布清单身份校验失败：$ManifestPath。$($_.Exception.Message)"
    }
    return $true
}

function Invoke-PublishDotnet([string[]]$Arguments) {
    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $dotnetExe
    $psi.WorkingDirectory = $repoRoot
    $psi.Arguments = (($Arguments | ForEach-Object { '"' + ($_ -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"' }) -join ' ')
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
    $process = [Diagnostics.Process]::Start($psi)
    try {
        $process.StandardInput.Close()
        $output = $process.StandardOutput.ReadToEndAsync()
        $errors = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        if ($output.Result) { Write-Host $output.Result.TrimEnd() }
        if ($errors.Result) { Write-Host $errors.Result.TrimEnd() }
        if ($process.ExitCode -ne 0) { throw "dotnet $($Arguments[0]) 失败（退出码 $($process.ExitCode)）" }
    } finally {
        $process.Dispose()
    }
}

$publishMutex = Enter-WorkbenchMutex 'Publish' $OutputDir
if (-not $publishMutex) { throw "发布目录正在使用：$OutputDir" }
$stage = $null
$previous = $null
$manifestTemp = $null
$stageCreated = $false
$manifestTempCreated = $false
try {
    Assert-PriorOutput
    $null = Test-PriorManifest
    if (-not $DotnetRoot) { $DotnetRoot = if ($env:DOTNET_ROOT) { $env:DOTNET_ROOT } else { 'F:\dotnet' } }
    $DotnetRoot = Resolve-WorkbenchPath $DotnetRoot $repoRoot
    $dotnetExe = [IO.Path]::Combine($DotnetRoot, 'dotnet.exe')
    if (-not [IO.File]::Exists($dotnetExe)) { throw "找不到 .NET 10 SDK dotnet.exe：$dotnetExe" }
    $env:DOTNET_ROOT = $DotnetRoot
    if (-not $env:NUGET_PACKAGES) { $env:NUGET_PACKAGES = 'F:\nuget\packages' }

    $sln = [IO.Path]::Combine($repoRoot, 'PersonalWorkbench.sln')
    $project = [IO.Path]::Combine($repoRoot, 'src\Workbench.Desktop\Workbench.Desktop.csproj')
    $publicationId = [Guid]::NewGuid().ToString('D')
    $outputParent = [IO.Path]::GetDirectoryName($OutputDir)
    $manifestParent = [IO.Path]::GetDirectoryName($ManifestPath)
    $stage = [IO.Path]::Combine($outputParent, ".wb-publish-$publicationId.stage")
    $previous = [IO.Path]::Combine($outputParent, ".wb-publish-$publicationId.previous")
    $manifestTemp = [IO.Path]::Combine($manifestParent, ".wb-publish-$publicationId.manifest.tmp")

    Write-Host "使用 dotnet：$dotnetExe"
    Write-Host "输出目录   ：$OutputDir"
    Invoke-PublishDotnet @('restore', $sln, '--locked-mode')
    Assert-WorkbenchPathType $stage $true
    if ([IO.Directory]::Exists($stage)) { throw "发布暂存目录已存在：$stage" }
    [void][IO.Directory]::CreateDirectory($stage)
    $stageCreated = $true
    Invoke-PublishDotnet @('publish', $project, '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'false',
        '--no-restore', '-p:PublishTrimmed=false', '-p:PublishSingleFile=false', '-o', $stage)

    $owner = [ordered]@{
        schema        = 'workbench-desktop-publish-owner-v1'
        project       = 'Workbench.Desktop'
        publishDir    = $OutputDir
        publicationId = $publicationId
    }
    $ownerPath = [IO.Path]::Combine($stage, '.workbench-publish-owner.json')
    $batPath = [IO.Path]::Combine($stage, '启动新版工作台-预览.bat')
    foreach ($path in @($ownerPath, $batPath)) {
        if ($null -ne (Get-WorkbenchPathAttributes $path)) { throw "发布包占用工具保留路径：$path" }
    }
    [IO.File]::WriteAllText($ownerPath, (ConvertTo-Json -InputObject $owner), $utf8NoBom)
    $batLines = @(
        '@echo off',
        'chcp 65001 >nul',
        'setlocal',
        'set "APP_DIR=%~dp0"',
        'set "PREVIEW_STATE=%TEMP%\wb-cs-preview"',
        'if not exist "%PREVIEW_STATE%" mkdir "%PREVIEW_STATE%"',
        'if defined DOTNET_ROOT (set "HOST_DOTNET=%DOTNET_ROOT%\dotnet.exe") else (set "HOST_DOTNET=F:\dotnet\dotnet.exe")',
        'if "%WB_USE_DOTNET_HOST%"=="1" (',
        '    if not exist "%HOST_DOTNET%" (',
        '        echo 未找到 dotnet.exe：%HOST_DOTNET%',
        '        exit /b 1',
        '    )',
        '    "%HOST_DOTNET%" "%APP_DIR%Workbench.Desktop.dll" --state-dir "%PREVIEW_STATE%" %*',
        ') else (',
        '    "%APP_DIR%Workbench.Desktop.exe" --state-dir "%PREVIEW_STATE%" %*',
        ')',
        'endlocal'
    )
    [IO.File]::WriteAllText($batPath, (($batLines -join "`r`n") + "`r`n"), $utf8NoBom)

    [string[]]$files = @(Get-WorkbenchTree $stage -RejectPublishExclusions | ForEach-Object { $_.FullName })
    [Array]::Sort($files, [StringComparer]::OrdinalIgnoreCase)
    $totalBytes = [long]0
    $manifestFiles = @(foreach ($path in $files) {
        $info = [IO.FileInfo]::new($path)
        $totalBytes += $info.Length
        [ordered]@{
            path   = $path.Substring($stage.Length + 1)
            size   = $info.Length
            sha256 = Get-WorkbenchSha256 $path
        }
    })
    $manifest = [pscustomobject][ordered]@{
        schema        = 'workbench-desktop-publish-v1'
        project       = 'Workbench.Desktop'
        publishDir    = $OutputDir
        publicationId = $publicationId
        mode          = 'FrameworkDependent'
        configuration = $Configuration
        generatedUtc  = [DateTime]::UtcNow.ToString('o')
        fileCount     = $manifestFiles.Count
        totalBytes    = $totalBytes
        files         = $manifestFiles
    }
    Assert-WorkbenchPublishManifest $manifest $OutputDir
    Assert-WorkbenchPublishPaths $OutputDir $ManifestPath $protectedRoots
    Assert-PriorOutput
    $replaceManifest = Test-PriorManifest
    [void][IO.Directory]::CreateDirectory($manifestParent)
    Assert-WorkbenchPathType $manifestTemp $false
    $json = (ConvertTo-Json -InputObject $manifest -Depth 5) + "`r`n"
    $stream = [IO.File]::Open($manifestTemp, 'CreateNew', 'Write', 'None')
    $manifestTempCreated = $true
    try {
        $bytes = $utf8NoBom.GetBytes($json)
        $stream.Write($bytes, 0, $bytes.Length)
        $stream.Flush($true)
    } finally {
        $stream.Dispose()
    }

    $oldMoved = $false
    $newMoved = $false
    try {
        if ([IO.Directory]::Exists($OutputDir)) {
            [IO.Directory]::Move($OutputDir, $previous)
            $oldMoved = $true
        }
        [IO.Directory]::Move($stage, $OutputDir)
        $newMoved = $true
        if ($replaceManifest) {
            [IO.File]::Replace($manifestTemp, $ManifestPath, [NullString]::Value)
        } else {
            [IO.File]::Move($manifestTemp, $ManifestPath)
        }
    } catch {
        $publishError = $_
        try {
            if ($newMoved) { [IO.Directory]::Move($OutputDir, $stage) }
            if ($oldMoved) { [IO.Directory]::Move($previous, $OutputDir) }
        } catch {
            throw "发布恢复失败，请保留原产物暂存目录 $previous。发布错误：$($publishError.Exception.Message)。恢复错误：$($_.Exception.Message)"
        }
        throw $publishError
    }

    if ($oldMoved) {
        try {
            $null = @(Get-WorkbenchTree $previous)
            [IO.Directory]::Delete($previous, $true)
        } catch {
            Write-Warning "新发布已提交，旧产物暂存目录需清理：$previous。$($_.Exception.Message)"
        }
    }
    Write-Host "MANIFEST_OK Path=$ManifestPath Files=$($manifestFiles.Count)"
    Write-Host ("PUBLISH_OK Files={0} TotalMB={1} Mode=FrameworkDependent Output={2}" -f $files.Count, [Math]::Round($totalBytes / 1MB, 2), $OutputDir)
} finally {
    try {
        if ($manifestTempCreated -and [IO.File]::Exists($manifestTemp)) {
            Assert-WorkbenchPathType $manifestTemp $false -Required
            [IO.File]::Delete($manifestTemp)
        }
        if ($stageCreated -and [IO.Directory]::Exists($stage)) {
            # 若暂存树出现重解析点，保留它供人工处理，禁止递归清理。
            try {
                $null = @(Get-WorkbenchTree $stage)
                [IO.Directory]::Delete($stage, $true)
            } catch {
                Write-Warning "暂存目录需人工清理：$stage。$($_.Exception.Message)"
            }
        }
    } finally {
        Exit-WorkbenchMutex $publishMutex
    }
}
