# BakeTiming.ps1：Bake 样品取样时间。取样时间 = 实际放入时间 + 烘烤时长。
# 预设表 BakePresets.json 中的“时＋分”是提醒采用的时长；小数小时仅作对照展示。

function Import-BakePresets([string]$Path) {
    $doc = Import-WbJsonFile $Path
    if (-not $doc.Contains('presets')) { throw "预设文件缺少 presets：$Path" }
    return @($doc['presets'])
}

function Find-BakePreset($Presets, [int]$TempC, [string]$Condition) {
    foreach ($p in $Presets) {
        if ([int]$p['tempC'] -eq $TempC -and [string]$p['condition'] -eq $Condition) { return $p }
    }
    return $null
}

function Get-BakeDue([datetimeoffset]$PutIn, [int]$Minutes) {
    return $PutIn.AddMinutes($Minutes)
}

function ConvertFrom-BakeNumber([string]$Text, [string]$Field) {
    $value = 0.0
    if (-not [double]::TryParse($Text.Trim(), [Globalization.NumberStyles]::Float,
            [Globalization.CultureInfo]::InvariantCulture, [ref]$value) -or
            [double]::IsNaN($value) -or [double]::IsInfinity($value)) { throw "${Field}请输入有效数字（小数用点）。" }
    return $value
}

function ConvertTo-BakeMinutes([double]$Duration, [string]$Unit) {
    $factor = switch ($Unit) { '分钟' { 1 } '小时' { 60 } '天' { 1440 } '年' { 525600 } default { throw '请选择时间单位。' } }
    if ($Duration -le 0) { throw '条件时长必须大于零。' }
    return ($Duration * $factor)
}

function Get-BakeEquivalentMinutes([double]$Minutes, [double]$FromTempC, [double]$ToTempC, [double]$Ea) {
    $fromK = $FromTempC + 273.15
    $toK = $ToTempC + 273.15
    if ($fromK -le 0 -or $toK -le 0) { throw '温度必须高于 -273.15 °C。' }
    if ($Ea -le 0) { throw '活化能 Ea 必须大于零。' }
    $equivalent = $Minutes * [math]::Exp(($Ea / 8.617333262145e-5) * (1.0 / $toK - 1.0 / $fromK))
    if ($equivalent -le 0 -or [double]::IsNaN($equivalent) -or [double]::IsInfinity($equivalent)) { throw '换算结果超出可计算范围，请检查温度、时长和活化能。' }
    return $equivalent
}

function Get-BakeStage($Target, $Previous, [double]$BakeTempC, [double]$Ea) {
    $total = Get-BakeEquivalentMinutes (ConvertTo-BakeMinutes $Target.duration $Target.unit) $Target.tempC $BakeTempC $Ea
    $credited = 0.0
    if ($Previous) {
        $credited = Get-BakeEquivalentMinutes (ConvertTo-BakeMinutes $Previous.duration $Previous.unit) $Previous.tempC $BakeTempC $Ea
    }
    $remaining = $total - $credited
    # 消除不同条件换算为同一结果时产生的浮点尾差。
    if ($remaining -le ([math]::Max($total, $credited) * 1e-12)) { $remaining = 0.0 }
    return @{ Total = $total; Credited = $credited; Remaining = $remaining }
}

function ConvertTo-BakeDuration([string]$HoursText, [string]$MinutesText) {
    $h = 0; $m = 0
    $okH = [int]::TryParse($HoursText.Trim(), [ref]$h)
    $okM = [int]::TryParse($MinutesText.Trim(), [ref]$m)
    if (-not $okH -or -not $okM) { return @{ Ok = $false; Minutes = 0; Error = '小时和分钟必须为整数' } }
    if ($h -lt 0 -or $m -lt 0 -or $m -gt 59) { return @{ Ok = $false; Minutes = 0; Error = '分钟范围 0–59，小时不能为负' } }
    $total = $h * 60 + $m
    if ($total -le 0) { return @{ Ok = $false; Minutes = 0; Error = '烘烤时长必须大于零' } }
    return @{ Ok = $true; Minutes = $total; Error = $null }
}
