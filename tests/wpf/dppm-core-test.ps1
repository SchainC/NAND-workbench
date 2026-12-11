# Standalone DPPM numeric tests; no workbook, Excel, or third-party dependencies.
# powershell.exe -NoProfile -ExecutionPolicy Bypass -File tests\wpf\dppm-core-test.ps1
param([string]$Repo = '')

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
. (Join-Path $Repo 'app\DppmCore.ps1')

$script:Pass = 0
$script:Failures = New-Object System.Collections.Generic.List[string]

function Assert-True($Condition, [string]$Name) {
    if ($Condition) { $script:Pass++ }
    else { $script:Failures.Add($Name) }
}

function Assert-Eq($Expected, $Actual, [string]$Name) {
    Assert-True ($Expected -ceq $Actual) "$Name (expected [$Expected], got [$Actual])"
}

function Assert-Near([double]$Expected, $Actual, [double]$Tolerance, [string]$Name) {
    Assert-True ($null -ne $Actual -and [Math]::Abs([double]$Actual - $Expected) -le $Tolerance) `
        "$Name (expected [$Expected] +/- $Tolerance, got [$Actual])"
}

function Assert-Throws([scriptblock]$Action, [string]$MessagePart, [string]$Name) {
    try { $null = & $Action }
    catch {
        Assert-True ($_.Exception.Message.Contains($MessagePart)) "$Name (unexpected exception: $_)"
        return
    }
    Assert-True $false "$Name (expected an exception)"
}

# Plan sample, cross-checked using a separate 65-digit Poisson-tail sum/bisection.
$b = Get-DppmBatch -Total 301566 -Defective 48 -Confidence 0.60 -Target 500
Assert-Eq 'Rate,Dppm,Lower,Upper,UpperOne,PointVerdict,ConfidenceVerdict' ($b.PSObject.Properties.Name -join ',') 'batch fields'
Assert-Near 0.000159169137104315 $b.Rate 1e-18 'sample rate as a ratio'
Assert-Near 159.169137104315 $b.Dppm 5e-12 'sample DPPM'
Assert-Near 139.582531302903 $b.Lower 5e-12 'sample lower'
Assert-Near 181.629685096023 $b.Upper 5e-12 'sample upper'
Assert-Near 167.309659948215 $b.UpperOne 5e-12 'sample one-sided upper'
Assert-Eq '达标' $b.PointVerdict 'sample point verdict'
Assert-Eq '有把握达标' $b.ConfidenceVerdict 'sample confidence verdict'

$one = Get-DppmBatch -Total ' 301566 ' -Defective '48.0' -Confidence ' 0.60 ' -OneSidedOnly
Assert-Eq $b.UpperOne $one.UpperOne 'one-sided optimization uses identical formula'
Assert-Eq $null $one.Lower 'one-sided lower omitted'
Assert-Eq $null $one.Upper 'one-sided upper omitted'
Assert-Eq $null $one.PointVerdict 'omitted target gives no point verdict'
Assert-Eq $null $one.ConfidenceVerdict 'omitted target gives no confidence verdict'

foreach ($fixture in @(
    # total, defects, confidence, lower, upper, upperOne, absolute tolerance
    @(11, 0, .000001, 0, 63013.470960040483, 0.090909136363666667, 1e-9),
    @(11, 0, .999999, 0, 1318968.8853203836, 1255955.5052694795, 1e-8),
    @(1, 1, .000001, 693146.18056044531, 1678348.5858415227, 1414.880661479343, 3e-8),
    @(19, 1, .999999, 0.026315796052633772, 916958.68487003752, 878337.9363610484, 1e-8),
    @(97, 97, .6, 913699.27342648165, 1095048.0138606191, 1032900.3406766898, 1e-8),
    @(1000000000000, 15, .000001, 0.000014668010967426852, 0.000015667934496433785, 0.000003523467839099154, 3e-19),
    @(1000000000000, 16, .999999, 0.0000033379469491029333, 0.000045252247870137551, 0.000044191641198420648, 3e-19),
    # Large shapes: independent normal quantile plus inverse-Gamma asymptotic expansion.
    @(1000000000000, 1000000000000, .999999, 999995.10836916701, 1000004.8916471184, 1000004.7534325072, 5e-9),
    @(1000000000000, 999999999999, .000001, 999999.99999741335, 1000000.0000009200, 999995.24658288952, 5e-9),
    @(1000000000000, 500000000000, .6, 499999.40488382133, 500000.59511698423, 500000.17914414268, 5e-9)
)) {
    $actual = Get-DppmBatch -Total $fixture[0] -Defective $fixture[1] -Confidence $fixture[2]
    $case = "$($fixture[1])/$($fixture[0]), C=$($fixture[2])"
    Assert-Near $fixture[3] $actual.Lower $fixture[6] "$case lower"
    Assert-Near $fixture[4] $actual.Upper $fixture[6] "$case upper"
    Assert-Near $fixture[5] $actual.UpperOne $fixture[6] "$case one-sided upper"
}

# Relative check on the tiny exponential left-tail probability (not 1-q rounded to double).
Assert-Near 0.090909136363666667 (Get-DppmBatch 11 0 .000001).UpperOne 5e-17 'shape 1 tiny left tail'
Assert-Near 0.026315796052633772 (Get-DppmBatch 19 1 .999999).Lower 1e-16 'shape 1 tiny lower bound'
Assert-Near 1.0003334861907853 (Get-DppmBatch 1000 2 .999999).Lower 4e-13 'shape 2 tiny lower bound'
$all = Get-DppmBatch 97 97 .6 1000000
Assert-Eq 1 $all.Rate 'all defective rate'
Assert-Eq '达标' $all.PointVerdict 'point exactly at maximum target'
Assert-Eq '无法证明达标' $all.ConfidenceVerdict 'upper bound not capped at one million'
$none = Get-DppmBatch 37 0 .95 0
Assert-Eq 0 $none.Dppm 'zero observed point'
Assert-Eq '达标' $none.PointVerdict 'zero target equals zero point'
Assert-Eq '无法证明达标' $none.ConfidenceVerdict 'zero observed does not prove zero risk'

$ordinary = Get-DppmBatch 12500 5 .95 400
Assert-Eq '达标' $ordinary.PointVerdict 'point equals nonzero target'
Assert-Eq '无法证明达标' $ordinary.ConfidenceVerdict 'observed passes but upper exceeds target'
$below = Get-DppmBatch 12500 5 .95 399.999999
Assert-Eq ([Math]::Round($below.Dppm, 3)) ([Math]::Round(399.999999, 3)) 'below-target case appears equal when rounded'
Assert-Eq '未达标' $below.PointVerdict 'point comparison precedes display rounding'

# These two targets have the same double and the lower decimal product rounds to equality.
$lo = '123456.78901112345678901112345'
$hi = '123456.78901112345678901112346'
Assert-Eq ([double]$lo) ([double]$hi) 'precise targets are indistinguishable as doubles'
Assert-Eq '未达标' (Get-DppmBatch 999999999999 123456789011 .5 $lo -OneSidedOnly).PointVerdict 'exact cross-product below'
Assert-Eq '达标' (Get-DppmBatch 999999999999 123456789011 .5 $hi -OneSidedOnly).PointVerdict 'exact cross-product above'
Assert-Eq '临界，需复核' (Get-DppmBatch 301566 48 .6 '167.30965994821542333360534' -OneSidedOnly).ConfidenceVerdict 'confidence threshold within numeric error'
Assert-Eq '无法证明达标' (Get-DppmBatch 301566 48 .6 167.30965994 -OneSidedOnly).ConfidenceVerdict 'unrounded confidence threshold below'
Assert-Eq '有把握达标' (Get-DppmBatch 301566 48 .6 167.30965995 -OneSidedOnly).ConfidenceVerdict 'unrounded confidence threshold above'

$sample60 = Get-DppmZeroSample -Target 500 -Confidence .6
Assert-True ($sample60 -is [long]) 'sample result has type Int64'
Assert-Eq 1833 $sample60 '60% sample'
Assert-Eq 5992 (Get-DppmZeroSample -Target 500 -Confidence .95) '95% sample'
Assert-True ([Math]::Exp(-1833 * .0005) -lt .4 -and [Math]::Exp(-1832 * .0005) -gt .4) '1833 is sufficient and 1832 is not'
Assert-Eq 1834 (Get-DppmZeroSample -Target '499.88583299190126005039606138' -Confidence .6) 'double rounds m to 1833, decimal confirms 1834'
Assert-Eq 1000000000000 (Get-DppmZeroSample -Target '1.0000005000003334e-12' -Confidence .000001) 'smallest supported decimal target at count limit'
Assert-Throws { Get-DppmZeroSample -Target '1.0000005000003333e-12' -Confidence .000001 } '超过 10^12' 'adjacent decimal target below count limit'
Assert-Eq 1000000000000 (Get-DppmZeroSample -Target '1.0000005000004e-12' -Confidence .000001) 'sample at count limit'
Assert-Eq 999999999999 (Get-DppmZeroSample -Target '1.0000005000014e-12' -Confidence .000001) 'sample immediately below count limit'
Assert-Throws { Get-DppmZeroSample -Target '1.0000005000003e-12' -Confidence .000001 } '超过 10^12' 'sample exceeds count limit'
Assert-Throws { Get-DppmZeroSample -Target '693147.1805599453094172321215' -Confidence .5 } '无法确认' 'unresolved decimal sample boundary throws'
Assert-Throws { Get-DppmZeroSample -Target '476396.91579187152083130857684' -Confidence .999999 } '无法确认' 'high-confidence ceiling within accumulated decimal error'

foreach ($bad in @($null, '', '  ', '1,000', 'foo', '1.5', 1.5d, '999999999999.99999999999999999', $true, 0, -1, 1000000000001, [double]::PositiveInfinity)) {
    Assert-Throws { Get-DppmBatch -Total $bad -Defective 0 -Confidence .6 } '检验总数' "invalid total [$bad]"
}
foreach ($bad in @($null, ' ', 0.1, -1, 11, '1e-999', '0.00000000000000000000000000001', @('0', '1'))) {
    Assert-Throws { Get-DppmBatch -Total 10 -Defective $bad -Confidence .6 } '不良件数' "invalid defects [$bad]"
}
foreach ($bad in @($null, ' ', [double]::NaN, 0, -1, .0000009, .9999991, 1, '60%')) {
    Assert-Throws { Get-DppmBatch -Total 10 -Defective 0 -Confidence $bad } '置信水平' "invalid batch confidence [$bad]"
    Assert-Throws { Get-DppmZeroSample -Target 500 -Confidence $bad } '置信水平' "invalid sample confidence [$bad]"
}
foreach ($bad in @($null, '', ' ', -1, 1000000.001, '1,000', [double]::NegativeInfinity, '1000000.000000000000000000000001')) {
    Assert-Throws { Get-DppmBatch -Total 10 -Defective 0 -Confidence .6 -Target $bad } '目标 DPPM' "invalid batch target [$bad]"
    Assert-Throws { Get-DppmZeroSample -Target $bad -Confidence .6 } '抽样目标 DPPM' "invalid sample target [$bad]"
}
Assert-Throws { Get-DppmZeroSample -Target 0 -Confidence .6 } '大于 0' 'zero sample target'

# Loose regression ceiling to detect accidental loops proportional to the counts.
$trials = 25
$timer = [Diagnostics.Stopwatch]::StartNew()
for ($i = 0; $i -lt $trials; $i++) { $null = Get-DppmBatch 301566 48 .6 500 }
$ordinaryMs = $timer.Elapsed.TotalMilliseconds / $trials
$timer.Restart()
for ($i = 0; $i -lt $trials; $i++) { $null = Get-DppmBatch 1000000000000 1000000000000 .999999 }
$extremeMs = $timer.Elapsed.TotalMilliseconds / $trials
$timer.Restart()
for ($i = 0; $i -lt $trials; $i++) { $null = Get-DppmBatch 301566 48 .6 500 -OneSidedOnly }
$oneMs = $timer.Elapsed.TotalMilliseconds / $trials
Assert-True ($ordinaryMs -lt 100 -and $extremeMs -lt 100 -and $oneMs -lt 100) 'typical, extreme and one-sided calls average below 100 ms'
Write-Host ('DPPM mean: typical {0:F2} ms, extreme {1:F2} ms, one-sided {2:F2} ms' -f $ordinaryMs, $extremeMs, $oneMs)
Write-Host "DPPM core: $script:Pass passed, $($script:Failures.Count) failed"
if ($script:Failures.Count) {
    foreach ($failure in $script:Failures) { Write-Host "FAIL: $failure" }
    exit 1
}
