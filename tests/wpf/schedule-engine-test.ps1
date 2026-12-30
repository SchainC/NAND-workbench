# Core scheduling regression tests; compiles the two sources in memory.
# Run with Windows PowerShell 5.1, without touching the user's data or app DLLs.
param([string]$Repo = '')

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if (-not $Repo) { $Repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot) }
$Repo = [IO.Path]::GetFullPath($Repo)
$compiler = New-Object System.CodeDom.Compiler.CompilerParameters
$compiler.CompilerOptions = '/langversion:5 /codepage:65001'
[void]$compiler.ReferencedAssemblies.Add('System.dll')
[void]$compiler.ReferencedAssemblies.Add('System.Core.dll')
Add-Type -Path @(
    (Join-Path $Repo 'src\Workbench.Schedule\ScheduleModel.cs'),
    (Join-Path $Repo 'src\Workbench.Schedule\ScheduleEngine.cs')
) -CompilerParameters $compiler

$script:Pass = 0
$script:Failures = New-Object System.Collections.Generic.List[string]
function Assert-True([bool]$Condition, [string]$Name) {
    if ($Condition) { $script:Pass++ } else { [void]$script:Failures.Add($Name) }
}
function Assert-Eq($Expected, $Actual, [string]$Name) {
    Assert-True ($Expected -ceq $Actual) "$Name : expected [$Expected], got [$Actual]"
}
function Assert-Throws([scriptblock]$Action, [string]$Name, [string]$MessagePart = '') {
    try { $null = & $Action }
    catch {
        $message = $_.Exception.ToString()
        Assert-True ((-not $MessagePart) -or $message.Contains($MessagePart)) "$Name : unexpected exception [$message]"
        return
    }
    Assert-True $false "$Name : expected exception"
}
function New-Plan([string]$Start = '2026-01-09', [bool]$Skip = $true) {
    $plan = New-Object Workbench.Schedule.SchedulePlan
    $plan.Name = '示例排期'
    $plan.Start = [DateTime]::ParseExact($Start, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
    $plan.SkipWeekends = $Skip
    return $plan
}
function Add-Row($Plan, [string]$Name, [string]$Mode, [int]$Days, [string]$Calendar = 'Inherit', [string]$Fixed = '2026-01-09') {
    $row = New-Object Workbench.Schedule.ScheduleRow
    $row.Name = $Name
    $row.StartMode = [Workbench.Schedule.StartMode]::$Mode
    $row.Days = $Days
    $row.Calendar = [Workbench.Schedule.CalendarMode]::$Calendar
    $row.FixedDate = [DateTime]::ParseExact($Fixed, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
    [void]$Plan.Rows.Add($row)
    return $row
}
function Date-String([DateTime]$Date) { return $Date.ToString('yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture) }
function Dates-String($Scheduled) {
    return (($Scheduled.Dates | ForEach-Object { Date-String $_ }) -join ',')
}
function Invoke-Edit($Plan, [int[]]$Indices, [string]$Kind, [int]$Delta, [bool]$Independent = $false) {
    return [Workbench.Schedule.ScheduleEngine]::Edit($Plan, $Indices, [Workbench.Schedule.EditKind]::$Kind, $Delta, $Independent)
}

# Per-row calendars, exceptions, all dependency modes, and inclusive dates.
$p = New-Plan
[void]$p.DaysOff.Add([DateTime]'2026-01-12')
[void]$p.WorkDays.Add([DateTime]'2026-01-10')
[void](Add-Row $p 'A' 'Plan' 3)
[void](Add-Row $p 'B' 'AfterPrevious' 1 'Weekdays')
[void](Add-Row $p 'C' 'WithPrevious' 2 'Continuous')
[void](Add-Row $p 'D' 'Fixed' 1 'Weekdays' '2026-01-11')
[void](Add-Row $p 'E' 'Plan' 2 'Continuous')
[void](Add-Row $p 'F' 'Fixed' 2 'Continuous' '2026-01-11')
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($p)
Assert-Eq 6 $s.Length 'all rows calculated'
Assert-Eq '2026-01-09,2026-01-10,2026-01-13' (Dates-String $s[0]) 'holiday and weekend make-up override weekday calendar'
Assert-Eq '2026-01-14' (Date-String $s[1].Start) 'after previous is exclusive of previous end'
Assert-Eq '2026-01-14,2026-01-15' (Dates-String $s[2]) 'with previous starts on previous start'
Assert-Eq '2026-01-13' (Date-String $s[3].Start) 'fixed non-working date snaps forward'
Assert-Eq '2026-01-09,2026-01-10' (Dates-String $s[4]) 'continuous includes weekend'
Assert-Eq '2026-01-11,2026-01-12' (Dates-String $s[5]) 'continuous ignores rest and work overrides'

$p = New-Plan '2026-01-10' $false
[void](Add-Row $p 'first' 'AfterPrevious' 1)
[void](Add-Row $p 'weekdays' 'Plan' 1 'Weekdays')
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($p)
Assert-Eq '2026-01-10' (Date-String $s[0].Start) 'first after previous uses plan start and inherited continuous'
Assert-Eq '2026-01-12' (Date-String $s[1].Start) 'explicit weekdays override continuous plan'
$p.Rows[0].StartMode = [Workbench.Schedule.StartMode]::WithPrevious
Assert-Eq '2026-01-10' (Date-String ([Workbench.Schedule.ScheduleEngine]::Calculate($p))[0].Start) 'first with previous uses plan start'

# Editing uses the actual pre-edit dates and is transactional.
$p = New-Plan
[void](Add-Row $p 'A' 'Plan' 2)
[void](Add-Row $p 'B' 'AfterPrevious' 1)
[void](Add-Row $p 'C' 'AfterPrevious' 1)
[void](Add-Row $p 'D' 'Fixed' 1 'Weekdays' '2026-01-20')
$before = [Workbench.Schedule.ScheduleEngine]::Calculate($p)
$move = Invoke-Edit $p @(0) 'Move' 1
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($move)
Assert-Eq '2026-01-12' (Date-String $s[0].Start) 'move right snaps weekend forward'
Assert-Eq '2026-01-13' (Date-String $s[0].End) 'move preserves working-day duration'
Assert-Eq '2026-01-14' (Date-String $s[1].Start) 'move cascades to dependent'
Assert-Eq '2026-01-15' (Date-String $s[2].Start) 'move cascades through chain'
Assert-Eq '2026-01-20' (Date-String $s[3].Start) 'fixed unrelated task stays'
Assert-Eq 'Fixed' ([string]$move.Rows[0].StartMode) 'move makes row fixed'
Assert-Eq 'Plan' ([string]$p.Rows[0].StartMode) 'input mode unchanged'
Assert-Eq '2026-01-09' (Date-String $before[0].Start) 'input result unchanged'
Assert-True (-not [object]::ReferenceEquals($p, $move)) 'plan is copied'
Assert-True (-not [object]::ReferenceEquals($p.Rows, $move.Rows)) 'row list is copied'
Assert-True (-not [object]::ReferenceEquals($p.Rows[0], $move.Rows[0])) 'row objects are copied'
Assert-True (-not [object]::ReferenceEquals($p.WorkDays, $move.WorkDays)) 'calendar lists are copied'

$left = Invoke-Edit $p @(0) 'Move' -1
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($left)
Assert-Eq '2026-01-08' (Date-String $s[0].Start) 'move left shifts by calendar day'
Assert-Eq '2026-01-09' (Date-String $s[0].End) 'move left preserves duration'
$p2 = New-Plan '2026-01-12'
[void](Add-Row $p2 'Mon' 'Plan' 1)
$left = Invoke-Edit $p2 @(0) 'Move' -1
Assert-Eq '2026-01-09' (Date-String ([Workbench.Schedule.ScheduleEngine]::Calculate($left))[0].Start) 'move left snaps Sunday backward to Friday'

$resize = Invoke-Edit $p @(0) 'ResizeStart' -1
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($resize)
Assert-Eq '2026-01-08' (Date-String $s[0].Start) 'left edge expands start'
Assert-Eq '2026-01-12' (Date-String $s[0].End) 'left edge keeps end'
Assert-Eq 3 $resize.Rows[0].Days 'left edge counts working dates'
Assert-Eq 'Fixed' ([string]$resize.Rows[0].StartMode) 'left edge becomes fixed'
$resize = Invoke-Edit $p @(0) 'ResizeStart' 100
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($resize)
Assert-Eq '2026-01-12' (Date-String $s[0].Start) 'left edge clamps to end'
Assert-Eq 1 $resize.Rows[0].Days 'left edge preserves one day'
Assert-Eq '2026-01-13' (Date-String $s[1].Start) 'left edge keeps end and following start'

$resize = Invoke-Edit $p @(0) 'ResizeEnd' 1
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($resize)
Assert-Eq '2026-01-09' (Date-String $s[0].Start) 'right edge keeps start'
Assert-Eq '2026-01-13' (Date-String $s[0].End) 'right edge extends end'
Assert-Eq 'Plan' ([string]$resize.Rows[0].StartMode) 'right edge preserves start relation'
Assert-Eq '2026-01-14' (Date-String $s[1].Start) 'right edge cascades'
$resize = Invoke-Edit $p @(0) 'ResizeEnd' -100
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($resize)
Assert-Eq 1 $resize.Rows[0].Days 'right edge clamps to one day'
Assert-Eq '2026-01-09' (Date-String $s[0].End) 'right edge clamps to start'
Assert-Eq '2026-01-12' (Date-String $s[1].Start) 'shrinking cascades'

$ind = Invoke-Edit $p @(0) 'Move' 1 $true
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($ind)
Assert-Eq '2026-01-12' (Date-String $s[0].Start) 'independent selected row moves'
Assert-Eq '2026-01-13' (Date-String $s[1].Start) 'independent keeps dependent actual date'
Assert-Eq 'Fixed' ([string]$ind.Rows[1].StartMode) 'affected dependent converted to fixed'
Assert-Eq '2026-01-14' (Date-String $s[2].Start) 'independent preserves later row'
Assert-Eq 'AfterPrevious' ([string]$ind.Rows[2].StartMode) 'unaffected later relation preserved'
$group = Invoke-Edit $p @(0,2) 'Move' 1 $true
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($group)
Assert-Eq '2026-01-13' (Date-String $s[1].Start) 'group keeps unselected row'
Assert-Eq '2026-01-15' (Date-String $s[2].Start) 'group moves selected row based on original'
Assert-Eq 'Fixed' ([string]$group.Rows[2].StartMode) 'group-selected row fixed'
$zero = Invoke-Edit $p @(0) 'Move' 0
Assert-True (-not [object]::ReferenceEquals($p, $zero)) 'zero edit still returns independent clone'
Assert-Eq 'Plan' ([string]$zero.Rows[0].StartMode) 'zero edit preserves relationship'

$p.Rows[1].Locked = $true
Assert-Throws { Invoke-Edit $p @(0) 'Move' 1 } 'dependent locked row rejects cascade' '锁定'
Assert-Throws { Invoke-Edit $p @(0) 'Move' 1 $true } 'dependent locked row rejects automatic freezing' '锁定'
Assert-Throws { Invoke-Edit $p @(1) 'Move' 1 } 'selected locked row rejects editing' '锁定'
Assert-Eq 'AfterPrevious' ([string]$p.Rows[1].StartMode) 'failed edit does not mutate input'
$p.Rows[1].Locked = $false
$p.Rows[2].Locked = $true
$ok = Invoke-Edit $p @(0) 'Move' 1 $true
Assert-Eq 'AfterPrevious' ([string]$ok.Rows[2].StartMode) 'locked row allowed when previous freeze leaves it unchanged'
Assert-Throws { Invoke-Edit $p @(0) 'Move' 1 } 'later locked row rejects cascade' '锁定'
$p.Rows[2].Locked = $false

# Freezing can recover from an otherwise invalid dependency at the date ceiling.
$p = New-Plan '9998-12-29' $false
[void](Add-Row $p 'near maximum' 'Plan' 1 'Continuous')
[void](Add-Row $p 'dependent' 'AfterPrevious' 1 'Continuous')
$ceiling = Invoke-Edit $p @(0) 'Move' 2 $true
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($ceiling)
Assert-Eq '9998-12-31' (Date-String $s[0].Start) 'selected move can reach maximum date'
Assert-Eq '9998-12-30' (Date-String $s[1].Start) 'independent freezes overflowed dependent'
$p.Rows[1].Locked = $true
Assert-Throws { Invoke-Edit $p @(0) 'Move' 2 $true } 'locked overflowed dependent is identified' '锁定'

# Validation, bounds, and bounded work.
$empty = New-Plan
Assert-Eq 0 ([Workbench.Schedule.ScheduleEngine]::Calculate($empty)).Length 'empty plan is allowed'
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($null) } 'null plan rejected'
$bad = New-Plan
$bad.Name = '  '
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($bad) } 'empty plan name rejected'
$bad = New-Plan
[void](Add-Row $bad ' ' 'Plan' 1)
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($bad) } 'empty row name rejected'
$bad.Rows[0].Name = 'valid'
$bad.Rows[0].Days = 0
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($bad) } 'zero days rejected'
$bad.Rows[0].Days = -1
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($bad) } 'negative days rejected'
$bad.Rows[0].Days = 3661
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($bad) } 'excessive duration rejected'
$bad.Rows[0].Days = 1
$bad.Rows[0].Calendar = [Enum]::ToObject([Workbench.Schedule.CalendarMode], 99)
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($bad) } 'unknown calendar rejected'
$bad.Rows[0].Calendar = [Workbench.Schedule.CalendarMode]::Continuous
$bad.Rows[0].StartMode = [Enum]::ToObject([Workbench.Schedule.StartMode], 99)
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($bad) } 'unknown start mode rejected'
$bad.Rows[0].StartMode = [Workbench.Schedule.StartMode]::Plan
[void]$bad.DaysOff.Add([DateTime]'2026-01-10')
[void]$bad.WorkDays.Add([DateTime]'2026-01-10')
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($bad) } 'conflicting rest and work dates rejected'
$bad.WorkDays.Clear()
Assert-Throws { Invoke-Edit $bad @(1) 'Move' 1 } 'invalid selection rejected'
Assert-Throws { Invoke-Edit $bad @(0) 'Move' ([int]::MaxValue) } 'huge edit rejected'
Assert-Throws { Invoke-Edit $bad @(0) 'Move' ([int]::MinValue) } 'minimum integer edit rejected'
$bad.Start = [DateTime]'1899-12-31'
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($bad) } 'date below minimum rejected'
$bad.Start = [DateTime]'9999-01-01'
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($bad) } 'date above maximum rejected'

$p = New-Plan '2026-01-01' $false
[void](Add-Row $p 'long' 'Plan' 3660 'Continuous')
$s = [Workbench.Schedule.ScheduleEngine]::Calculate($p)
Assert-Eq 3660 $s[0].Dates.Length 'maximum duration is accepted'
Assert-Eq (Date-String $p.Start.AddDays(3659)) (Date-String $s[0].End) 'maximum inclusive span is accepted'
$p.Rows[0].Days = 1
$p.Rows[0].StartMode = [Workbench.Schedule.StartMode]::Fixed
$p.Rows[0].FixedDate = $p.Start.AddDays(3660)
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($p) } 'overall span includes plan start'
$p.Rows[0].FixedDate = $p.Start.AddDays(-3660)
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($p) } 'overall span before plan start is bounded'
$p.Rows[0].FixedDate = $p.Start.AddDays(-3659)
Assert-Eq (Date-String $p.Rows[0].FixedDate) (Date-String ([Workbench.Schedule.ScheduleEngine]::Calculate($p))[0].Start) 'maximum span before start is accepted'

$p = New-Plan '9998-12-31' $false
[void](Add-Row $p 'last date' 'Plan' 1 'Continuous')
Assert-Eq '9998-12-31' (Date-String ([Workbench.Schedule.ScheduleEngine]::Calculate($p))[0].Start) 'maximum date allowed'
$p.Rows[0].Days = 2
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($p) } 'date overflow rejected'
$p = New-Plan '1900-01-01' $false
[void](Add-Row $p 'first date' 'Plan' 1 'Continuous')
Assert-Throws { Invoke-Edit $p @(0) 'Move' -1 } 'date underflow rejected'

$p = New-Plan '2026-01-01' $false
for ($i = 0; $i -lt 500; $i++) { [void](Add-Row $p ('row' + $i) 'Plan' 1 'Continuous') }
Assert-Eq 500 ([Workbench.Schedule.ScheduleEngine]::Calculate($p)).Length '500 rows accepted'
[void](Add-Row $p 'row501' 'Plan' 1 'Continuous')
Assert-Throws { [Workbench.Schedule.ScheduleEngine]::Calculate($p) } '501 rows rejected'

Write-Host "Schedule engine: $script:Pass passed, $($script:Failures.Count) failed"
if ($script:Failures.Count -gt 0) {
    foreach ($failure in $script:Failures) { Write-Host "FAIL: $failure" }
    exit 1
}
