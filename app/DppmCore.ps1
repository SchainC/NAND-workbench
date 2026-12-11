# Numeric core for the template's Poisson (Garwood) DPPM intervals.

function ConvertTo-DppmDecimal($Value, [string]$Label) {
    $culture = [System.Globalization.CultureInfo]::InvariantCulture
    if ($Value -is [string]) { $text = $Value.Trim() }
    elseif ($Value -is [double] -or $Value -is [single]) { $text = $Value.ToString('R', $culture) }
    elseif ($Value -is [decimal] -or $Value -is [long] -or $Value -is [uint64] -or
            $Value -is [int] -or $Value -is [uint32] -or $Value -is [int16] -or
            $Value -is [uint16] -or $Value -is [byte] -or $Value -is [sbyte]) { $text = $Value.ToString($culture) }
    else { throw "$Label 必须为数字。" }

    # Decimal.TryParse can round a fraction to an integer or underflow to zero.
    # Check the canonical significand and scale before parsing so neither can pass validation.
    if ($text -cnotmatch '^([+-]?)([0-9]*)(?:\.([0-9]*))?(?:[eE]([+-]?[0-9]+))?$' -or
        ($Matches[2].Length -eq 0 -and ([string]$Matches[3]).Length -eq 0)) {
        throw "$Label 必须为数字。"
    }
    $fraction = [string]$Matches[3]
    $digits = ($Matches[2] + $fraction).TrimStart('0')
    if ($digits.Length -eq 0) { return 0d }
    $significand = $digits.TrimEnd('0')
    [int]$exponent = 0
    if ($Matches[4] -and -not [int]::TryParse($Matches[4], [ref]$exponent)) {
        throw "$Label 超出支持的数值精度。"
    }
    $power = [long]$exponent - $fraction.Length + $digits.Length - $significand.Length
    $maxDigits = '79228162514264337593543950335' # Decimal.MaxValue as a significand.
    if ($power -lt -28 -or [Math]::Max($power, 0L) + $significand.Length -gt 29 -or
        ($significand.Length -eq 29 -and [string]::CompareOrdinal($significand, $maxDigits) -gt 0)) {
        throw "$Label 超出支持的数值精度。"
    }
    [decimal]$number = 0
    if (-not [decimal]::TryParse($text, [System.Globalization.NumberStyles]::Float, $culture, [ref]$number)) {
        throw "$Label 超出支持的数值范围。"
    }
    return $number
}

function Get-DppmConfidenceRatio($Value) {
    $ratio = ConvertTo-DppmDecimal $Value '置信水平'
    if ($ratio -lt 0.000001d -or $ratio -gt 0.999999d) { throw '置信水平须为 0.0001% 至 99.9999%。' }
    return $ratio
}

function Test-DppmPointLimit([long]$Total, [long]$Defective, [decimal]$Target) {
    $observed = [decimal]$Defective * 1000000d
    $allowed = $Target * [decimal]$Total
    if ($observed -ne $allowed) { return ($observed -lt $allowed) }
    # Decimal multiplication itself can round to equality. Resolve ties with the
    # original decimal significand and an exact scaled integer cross product.
    $bits = [decimal]::GetBits($Target)
    $numerator = [bigint]0
    for ($i = 2; $i -ge 0; $i--) {
        $numerator = ($numerator -shl 32) + ([long]$bits[$i] -band 4294967295L)
    }
    $scale = ($bits[3] -shr 16) -band 255
    return (([bigint]$Defective * 1000000 * [bigint]::Pow(10, $scale)) -le ($numerator * $Total))
}

# 16-point Gauss-Legendre rule on [-1,1], used only on panels of width <= 1.
[double[]]$script:DppmNodes = @(
   -0.9894009349916499, -0.9445750230732326, -0.8656312023878318, -0.7554044083550030,
   -0.6178762444026437, -0.4580167776572274, -0.2816035507792589, -0.09501250983763744,
    0.09501250983763744, 0.2816035507792589, 0.4580167776572274, 0.6178762444026437,
    0.7554044083550030, 0.8656312023878318, 0.9445750230732326, 0.9894009349916499
)
[double[]]$script:DppmWeights = @(
    0.02715245941175409, 0.06225352393864789, 0.09515851168249278, 0.1246289712555339,
    0.1495959888165767, 0.1691565193950025, 0.1826034150449236, 0.1894506104550685,
    0.1894506104550685, 0.1826034150449236, 0.1691565193950025, 0.1495959888165767,
    0.1246289712555339, 0.09515851168249278, 0.06225352393864789, 0.02715245941175409
)

function Get-DppmGammaPanel([double]$From, [double]$To, [double]$A, [double]$Root, [double]$Peak) {
    $half = 0.5 * ($To - $From)
    $center = $From + $half
    $sum = 0.0
    for ($i = 0; $i -lt 16; $i++) {
        $z = $center + $half * $script:DppmNodes[$i]
        $t = $z / $Root
        # log(1+t)-t. A short polynomial avoids cancellation at large shape.
        if ([Math]::Abs($t) -lt 0.05) {
            $diff = $t * $t * (-0.5 + $t * (0.3333333333333333 + $t * (-0.25 + $t * (0.2 + $t *
                (-0.1666666666666667 + $t * (0.1428571428571429 + $t * (-0.125 + $t *
                (0.1111111111111111 + $t * (-0.1 + $t * (0.09090909090909091 - $t / 12.0))))))))))
        } elseif ($t -lt -0.5) {
            $diff = [Math]::Log(($Root + $z) / $Root) - $t
        } else {
            $diff = [Math]::Log(1.0 + $t) - $t
        }
        $sum += $script:DppmWeights[$i] * [Math]::Exp(($A - 1.0) * $diff - $t)
    }
    return ($half * $Peak * $sum)
}

function Get-DppmGammaQuantile([double]$A, [double]$Probability, [bool]$RightTail) {
    if ($A -eq 1.0) {
        if ($RightTail) { return (-[Math]::Log($Probability)) }
        $q = 1.0 - $Probability
        # Correct the rounding in 1-p when p is small (log1p on .NET 4.x).
        return (-[Math]::Log($q) * ($Probability / (1.0 - $q)))
    }

    # z = (x-a)/sqrt(a). Compute the standardized density at z=0 without
    # subtracting large log-gamma terms. The Stirling remainder here is < 2e-18.
    $root = [Math]::Sqrt($A)
    if ($A -ge 16.0) {
        $v = 1.0 / $A
        $v2 = $v * $v
        $correction = $v * (1.0/12.0 + $v2 * (-1.0/360.0 + $v2 * (1.0/1260.0 + $v2 *
            (-1.0/1680.0 + $v2 * (1.0/1188.0 - $v2 * (691.0/360360.0))))))
        $peak = 0.3989422804014327 * [Math]::Exp(-$correction)
    } else {
        # a is an integer; the scaled density at x=a uses (a-1)!.
        $factorial = 1.0
        for ($i = 2; $i -lt $A; $i++) { $factorial *= $i }
        $peak = $root * [Math]::Pow($A, $A - 1.0) * [Math]::Exp(-$A) / $factorial
    }

    # Gamma Chernoff bounds: beyond the left and right integration limits
    # the omitted probability is at most exp(-72) and exp(-64), respectively.
    $left = -[Math]::Min($root, 12.0)
    $right = [Math]::Sqrt(128.0) + 64.0 / $root
    $remaining = $Probability
    # From the requested tail inward, integrate complete panels only once.
    if ($RightTail) { $edge = $right; $step = -1.0; $end = $left }
    else { $edge = $left; $step = 1.0; $end = $right }
    while ($edge -ne $end) {
        if ($RightTail) { $next = [Math]::Max($end, $edge + $step) }
        else { $next = [Math]::Min($end, $edge + $step) }
        $lo = [Math]::Min($edge, $next)
        $hi = [Math]::Max($edge, $next)
        $mass = Get-DppmGammaPanel $lo $hi $A $root $peak
        if ($mass -ge $remaining) {
            for ($i = 0; $i -lt 64; $i++) {
                $mid = $lo + 0.5 * ($hi - $lo)
                if ($mid -lt -0.5 * $root) { $x = ($root + $mid) * $root }
                else { $x = $A + $root * $mid }
                if ($hi - $lo -le 8.0e-15 * [Math]::Min(1.0, $x / $root) -or $mid -eq $lo -or $mid -eq $hi) {
                    return $x
                }
                if ($RightTail) {
                    $mass = Get-DppmGammaPanel $mid $hi $A $root $peak
                    if ($mass -lt $remaining) { $hi = $mid; $remaining -= $mass }
                    else { $lo = $mid }
                } else {
                    $mass = Get-DppmGammaPanel $lo $mid $A $root $peak
                    if ($mass -lt $remaining) { $lo = $mid; $remaining -= $mass }
                    else { $hi = $mid }
                }
            }
            break
        }
        $remaining -= $mass
        $edge = $next
    }
    throw '置信区间计算未收敛。'
}

function Get-DppmBatch {
    [CmdletBinding()]
    param($Total, $Defective, $Confidence, $Target, [switch]$OneSidedOnly)

    $n = ConvertTo-DppmDecimal $Total '检验总数'
    if ($n -lt 1d -or $n -gt 1000000000000d -or $n -ne [decimal]::Truncate($n)) {
        throw '检验总数须为 1 至 10^12 之间的整数。'
    }
    $d = ConvertTo-DppmDecimal $Defective '不良件数'
    if ($d -lt 0d -or $d -gt $n -or $d -ne [decimal]::Truncate($d)) {
        throw '不良件数须为 0 至检验总数之间的整数。'
    }
    $c = Get-DppmConfidenceRatio $Confidence
    $hasTarget = $PSBoundParameters.ContainsKey('Target')
    if ($hasTarget) {
        $t = ConvertTo-DppmDecimal $Target '目标 DPPM'
        if ($t -lt 0d -or $t -gt 1000000d) { throw '目标 DPPM 须为 0 至 1,000,000。' }
    }

    $rate = [double]$d / [double]$n
    $scale = 1.0e6 / [double]$n
    $shape = [double]$d + 1.0
    $tail = [double]((1d - $c) / 2d)
    $lower = $null
    $upper = $null
    if (-not $OneSidedOnly) {
        $lower = 0.0
        if ($d -ne 0d) { $lower = (Get-DppmGammaQuantile ([double]$d) $tail $false) * $scale }
        $upper = (Get-DppmGammaQuantile $shape $tail $true) * $scale
    }
    if ($c -le 0.5d) { $oneQuantile = Get-DppmGammaQuantile $shape ([double]$c) $false }
    else { $oneQuantile = Get-DppmGammaQuantile $shape ([double](1d - $c)) $true }
    $upperOne = $oneQuantile * $scale

    $pointVerdict = $null
    $confidenceVerdict = $null
    if ($hasTarget) {
        if (Test-DppmPointLimit ([long]$n) ([long]$d) $t) { $pointVerdict = '达标' }
        else { $pointVerdict = '未达标' }
        # For shape 1 the corrected closed form has relative double error.
        # Otherwise account for double rounding plus the standardized integral
        # and bisection error, including a tiny lower-tail root close to x=0.
        $errorBound = 1.8e-15 * $oneQuantile
        if ($shape -gt 1.0) {
            $deviation = [Math]::Abs($oneQuantile - $shape) / [Math]::Sqrt($shape)
            $errorBound += (1.0 + $deviation) * 4.0e-15 * [Math]::Sqrt($shape)
        }
        $delta = [double]$t - $upperOne
        if ([Math]::Abs($delta) -le $errorBound * $scale) { $confidenceVerdict = '临界，需复核' }
        elseif ($delta -gt 0.0) { $confidenceVerdict = '有把握达标' }
        else { $confidenceVerdict = '无法证明达标' }
    }

    return [pscustomobject]@{
        Rate = $rate; Dppm = $rate * 1.0e6; Lower = $lower; Upper = $upper; UpperOne = $upperOne
        PointVerdict = $pointVerdict; ConfidenceVerdict = $confidenceVerdict
    }
}

function Get-DppmZeroSample {
    [CmdletBinding()]
    param($Target, $Confidence)

    $t = ConvertTo-DppmDecimal $Target '抽样目标 DPPM'
    if ($t -le 0d -or $t -gt 1000000d) { throw '抽样目标 DPPM 须大于 0 且不超过 1,000,000。' }
    $c = Get-DppmConfidenceRatio $Confidence
    $q = 1d - $c
    $log = 0d
    # Use decimal precision for the ceiling decision. Scale q into [1/2,1)
    # then evaluate -ln(q) via 2*atanh((1-q)/(1+q)), where the argument is <= 1/3.
    if ($c -ge 0.0001d) {
        while ($q -lt 0.5d) {
            $q *= 2d
            $log += 0.6931471805599453094172321215d
        }
        $term = (1d - $q) / (1d + $q)
        $square = $term * $term
        for ($i = 1; $i -le 63 -and $term -ne 0d; $i += 2) {
            $log += 2d * $term / [decimal]$i
            $term *= $square
        }
        $required = $log * 1000000d
        # Bound accumulated decimal roundoff plus the truncated series.
        $uncertainty = 0.00000000000000000002d
    } else {
        # At tiny confidence, sum -ln(1-c) directly in DPPM units. Scaling
        # first preserves the decimal digits needed near the 10^12 count limit.
        $term = $c * 1000000d
        for ($i = 1; $i -le 9 -and $term -ne 0d; $i++) {
            $log += $term / [decimal]$i
            $term *= $c
        }
        $required = $log
        $uncertainty = 0.000000000000000000000000005d
    }
    # Check the accepted ceiling and its predecessor. Reject numerical ties
    # rather than recommending too few parts.
    if ($t * 1000000000000d -lt $required - $uncertainty) { throw '零不良抽样所需件数超过 10^12。' }
    if ($t * 1000000000000d -le $required + $uncertainty) {
        throw '零不良抽样的最少件数处于数值临界，无法确认，请复核。'
    }
    $m = [decimal]::Ceiling($required / $t)
    if ($m * $t - $required -le $uncertainty -or $required - ($m - 1d) * $t -le $uncertainty) {
        throw '零不良抽样的最少件数处于数值临界，无法确认，请复核。'
    }
    return [long]$m
}
