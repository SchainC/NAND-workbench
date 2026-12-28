# PathProbeService 与 SettingsRootRow 纯 C# 双池探测、状态机与 INPC 回归测试
param(
    [string]$Repo = ''
)
$ErrorActionPreference = 'Stop'
if (-not $Repo) { $Repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..')) }
$Repo = [IO.Path]::GetFullPath($Repo)

$runtimeDll = Join-Path $Repo 'app\lib\Workbench.Runtime.dll'
if (-not [IO.File]::Exists($runtimeDll)) {
    throw "找不到 Workbench.Runtime.dll：$runtimeDll（请先运行 tools\build-native-dlls.ps1 -Targets Runtime）"
}
Add-Type -Path $runtimeDll
Add-Type -AssemblyName PresentationFramework, PresentationCore, WindowsBase

# 纯 C# 测试桩与并发压力工具：避免在 C# 后台线程中直接调用 PowerShell ScriptBlock。
if (-not ('PathProbeTestStubV2' -as [type])) {
    $stubCode = @'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Workbench.Runtime;

public sealed class ManualClockStub
{
    private long _nowMs;
    public long Now() { return Interlocked.Read(ref _nowMs); }
    public void Set(long ms) { Interlocked.Exchange(ref _nowMs, ms); }
    public void Advance(long deltaMs) { Interlocked.Add(ref _nowMs, deltaMs); }
    public Func<long> CreateFunc() { return new Func<long>(Now); }
}

public sealed class PathProbeTestStubV2 : IDisposable
{
    private readonly ConcurrentDictionary<string, bool> _results = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _errors = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PathProbePoolKind> _pools = new ConcurrentDictionary<string, PathProbePoolKind>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ManualResetEventSlim> _gates = new ConcurrentDictionary<string, ManualResetEventSlim>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ManualResetEventSlim> _entered = new ConcurrentDictionary<string, ManualResetEventSlim>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ManualResetEventSlim> _exited = new ConcurrentDictionary<string, ManualResetEventSlim>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _calls = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<char, PathProbePoolKind> _driveKinds = new ConcurrentDictionary<char, PathProbePoolKind>();
    private int _driveDelayMs;
    private int _activeProbes;

    public void SetPool(string path, PathProbePoolKind pool) { _pools[path] = pool; }
    public void SetResult(string path, bool exists) { _results[path] = exists; string unused; _errors.TryRemove(path, out unused); }
    public void SetException(string path, string message) { _errors[path] = message ?? "boom"; }
    public void SetDriveKind(char letter, PathProbePoolKind kind) { _driveKinds[char.ToUpperInvariant(letter)] = kind; }
    public void SetDriveDelayMs(int delayMs) { Volatile.Write(ref _driveDelayMs, delayMs); }

    public void Block(string path)
    {
        _entered.GetOrAdd(path, _ => new ManualResetEventSlim(false)).Reset();
        _exited.GetOrAdd(path, _ => new ManualResetEventSlim(false)).Reset();
        _gates.GetOrAdd(path, _ => new ManualResetEventSlim(false)).Reset();
    }

    public void PrepareExitSignal(string path)
    {
        _exited.GetOrAdd(path, _ => new ManualResetEventSlim(false)).Reset();
    }

    public void Release(string path)
    {
        ManualResetEventSlim g;
        if (_gates.TryGetValue(path, out g)) { g.Set(); }
    }

    public void ReleaseAll()
    {
        foreach (ManualResetEventSlim g in _gates.Values) { g.Set(); }
    }

    public bool WaitEntered(string path, int timeoutMs)
    {
        return _entered.GetOrAdd(path, _ => new ManualResetEventSlim(false)).Wait(timeoutMs);
    }

    public bool WaitExited(string path, int timeoutMs)
    {
        return _exited.GetOrAdd(path, _ => new ManualResetEventSlim(false)).Wait(timeoutMs);
    }

    public bool WaitAllIdle(int timeoutMs)
    {
        int elapsed = 0;
        while (Volatile.Read(ref _activeProbes) > 0 && elapsed < timeoutMs)
        {
            Thread.Sleep(5);
            elapsed += 5;
        }
        return Volatile.Read(ref _activeProbes) == 0;
    }

    public int GetCalls(string path)
    {
        int n;
        return _calls.TryGetValue(path, out n) ? n : 0;
    }

    public PathProbePoolKind Classify(string path)
    {
        PathProbePoolKind p;
        if (_pools.TryGetValue(path, out p)) return p;
        if (!string.IsNullOrEmpty(path) && (path.StartsWith("\\\\") || path.StartsWith("//"))) return PathProbePoolKind.Network;
        return PathProbePoolKind.Local;
    }

    public PathProbePoolKind DriveTypeProvider(char letter)
    {
        int delay = Volatile.Read(ref _driveDelayMs);
        if (delay > 0) { Thread.Sleep(delay); }
        PathProbePoolKind k;
        return _driveKinds.TryGetValue(char.ToUpperInvariant(letter), out k) ? k : PathProbePoolKind.Network;
    }

    public bool Probe(string path)
    {
        Interlocked.Increment(ref _activeProbes);
        try
        {
            _calls.AddOrUpdate(path, 1, (_, old) => old + 1);
            ManualResetEventSlim entered;
            if (_entered.TryGetValue(path, out entered)) { entered.Set(); }
            ManualResetEventSlim gate;
            if (_gates.TryGetValue(path, out gate)) { gate.Wait(); }
            string err;
            if (_errors.TryGetValue(path, out err)) { throw new InvalidOperationException(err); }
            bool exists;
            return _results.TryGetValue(path, out exists) && exists;
        }
        finally
        {
            ManualResetEventSlim exited;
            if (_exited.TryGetValue(path, out exited)) { exited.Set(); }
            Interlocked.Decrement(ref _activeProbes);
        }
    }

    public Func<string, bool> CreateProbeFunc() { return new Func<string, bool>(Probe); }
    public Func<string, PathProbePoolKind> CreateClassifierFunc() { return new Func<string, PathProbePoolKind>(Classify); }
    public Func<char, PathProbePoolKind> CreateDriveProviderFunc() { return new Func<char, PathProbePoolKind>(DriveTypeProvider); }

    public int StressHasPendingNormal(int rounds)
    {
        int falseIdle = 0;
        using (PathProbeService svc = new PathProbeService(1000, 0, 2, 2, 16, 16, _ => true, _ => PathProbePoolKind.Local))
        {
            for (int i = 0; i < rounds; i++)
            {
                long g = svc.NextGeneration();
                string p = "C:\\Stress\\" + i;
                PathProbeResult init = svc.Submit(p, g, true, "StressN");
                if (init.State == PathProbeState.Pending)
                {
                    if (!svc.HasPendingWork) { falseIdle++; }
                    bool got = false;
                    int spins = 0;
                    while (!got && spins < 10000)
                    {
                        List<PathProbeResult> drained = svc.DrainResults();
                        for (int j = 0; j < drained.Count; j++)
                        {
                            if (drained[j].RequestId == init.RequestId) { got = true; }
                        }
                        if (!got)
                        {
                            if (!svc.HasPendingWork) { falseIdle++; }
                            Thread.SpinWait(50);
                            spins++;
                        }
                    }
                    if (!got) { throw new TimeoutException("StressHasPendingNormal round " + i + " missed result"); }
                }
            }
        }
        return falseIdle;
    }

    public int StressHasPendingTimeout(int rounds)
    {
        int falseIdle = 0;
        ManualClockStub clk = new ManualClockStub();
        ManualResetEventSlim hangGate = new ManualResetEventSlim(false);
        ManualResetEventSlim entered = new ManualResetEventSlim(false);
        try
        {
            using (PathProbeService svc = new PathProbeService(
                50, 0, 1, 1, 4, 4,
                _ => { entered.Set(); hangGate.Wait(); return true; },
                _ => PathProbePoolKind.Network,
                clk.CreateFunc()))
            {
                long g0 = svc.NextGeneration();
                PathProbeResult blocker = svc.Submit("\\\\hang\\blocker", g0, true, "Block");
                if (!entered.Wait(1000)) { throw new TimeoutException("blocker did not enter"); }
                clk.Advance(50);
                svc.CheckTimeouts();
                svc.DrainResults();

                for (int i = 0; i < rounds; i++)
                {
                    long g = svc.NextGeneration();
                    PathProbeResult init = svc.Submit("\\\\hang\\blocker", g, true, "StressT");
                    if (init.State != PathProbeState.Pending) { throw new InvalidOperationException("expected Pending on round " + i); }
                    if (!svc.HasPendingWork) { falseIdle++; }
                    clk.Advance(50);
                    svc.CheckTimeouts();
                    if (!svc.HasPendingWork) { falseIdle++; }
                    List<PathProbeResult> drained = svc.DrainResults();
                    if (drained.Count != 1 || drained[0].RequestId != init.RequestId || drained[0].State != PathProbeState.Timeout)
                    {
                        throw new InvalidOperationException("unexpected timeout drain on round " + i);
                    }
                    if (svc.HasPendingWork) { falseIdle++; }
                }
            }
        }
        finally
        {
            hangGate.Set();
            Thread.Sleep(30);
            hangGate.Dispose();
            entered.Dispose();
        }
        return falseIdle;
    }

    public void Dispose()
    {
        ReleaseAll();
        WaitAllIdle(2000);
        foreach (ManualResetEventSlim g in _gates.Values) { try { g.Dispose(); } catch { } }
        foreach (ManualResetEventSlim e in _entered.Values) { try { e.Dispose(); } catch { } }
        foreach (ManualResetEventSlim x in _exited.Values) { try { x.Dispose(); } catch { } }
    }
}
'@
    Add-Type -TypeDefinition $stubCode -ReferencedAssemblies @($runtimeDll, 'System.Core.dll')
}

$failures = New-Object 'System.Collections.Generic.List[string]'
$passCount = 0
function Assert-True([bool]$Cond, [string]$Msg) {
    if ($Cond) { $script:passCount++ } else { $failures.Add("FAIL: $Msg") }
}
function Assert-Equal($Actual, $Expected, [string]$Msg) {
    if ($Actual -eq $Expected) { $script:passCount++ } else { $failures.Add("FAIL: $Msg (actual='$Actual', expected='$Expected')") }
}

function Wait-UntilResults([Workbench.Runtime.PathProbeService]$Svc, [int]$ExpectedCount, [int]$TimeoutMs = 2000) {
    $acc = New-Object 'System.Collections.Generic.List[Workbench.Runtime.PathProbeResult]'
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($acc.Count -lt $ExpectedCount -and $sw.ElapsedMilliseconds -lt $TimeoutMs) {
        foreach ($item in $Svc.DrainResults()) { $acc.Add($item) }
        if ($acc.Count -lt $ExpectedCount) { [Threading.Thread]::Sleep(10) }
    }
    foreach ($item in $Svc.DrainResults()) { $acc.Add($item) }
    return ,$acc
}

function Get-UnusedDriveLetter {
    $used = New-Object 'System.Collections.Generic.HashSet[char]'
    foreach ($d in [IO.DriveInfo]::GetDrives()) {
        if ($d.Name -and [char]::IsLetter($d.Name[0])) {
            [void]$used.Add([char]::ToUpperInvariant($d.Name[0]))
        }
    }
    for ($code = [int][char]'Z'; $code -ge [int][char]'D'; $code--) {
        $ch = [char]$code
        if (-not $used.Contains($ch)) { return $ch }
    }
    return [char]'Z'
}

try {
    # ==================== 测试 1：逐项 WaitEntered 占满网络池 + 本地隔离 + Busy/Timeout 分离 + 唯一 RequestId ====================
    $stub1 = New-Object PathProbeTestStubV2
    $svc1 = New-Object Workbench.Runtime.PathProbeService(150, 15000, 2, 4, 8, 2, $stub1.CreateProbeFunc(), $stub1.CreateClassifierFunc())
    try {
        $netHangPaths = @('\\smb1\s', '\\smb2\s', '\\smb3\s', '\\smb4\s')
        foreach ($np in $netHangPaths) {
            $stub1.SetPool($np, [Workbench.Runtime.PathProbePoolKind]::Network)
            $stub1.SetResult($np, $true)
            $stub1.Block($np)
        }
        $stub1.SetPool('\\smb5\q1', [Workbench.Runtime.PathProbePoolKind]::Network)
        $stub1.SetPool('\\smb6\q2', [Workbench.Runtime.PathProbePoolKind]::Network)
        $stub1.SetPool('\\smb7\overflow', [Workbench.Runtime.PathProbePoolKind]::Network)
        $stub1.SetPool('D:\LocalOk', [Workbench.Runtime.PathProbePoolKind]::Local); $stub1.SetResult('D:\LocalOk', $true)
        $stub1.SetPool('D:\LocalMiss', [Workbench.Runtime.PathProbePoolKind]::Local); $stub1.SetResult('D:\LocalMiss', $false)

        $g1 = $svc1.NextGeneration()
        $pendingIds = New-Object 'System.Collections.Generic.HashSet[long]'
        foreach ($np in $netHangPaths) {
            $init = $svc1.Submit($np, $g1, $true, 'NetHang')
            Assert-Equal $init.State ([Workbench.Runtime.PathProbeState]::Pending) "挂起网络路径 $np 初始返回 Pending"
            [void]$pendingIds.Add($init.RequestId)
            # 每提交一项立即等该项进入物理工作线程，杜绝慢调度下误塞满队列导致提前 Busy。
            Assert-True ($stub1.WaitEntered($np, 1500)) "挂起网络路径 $np 已占满物理网络线程"
        }
        Assert-Equal $svc1.ActiveNetworkWorkers 4 '4 路挂起 SMB 精确占满 4 条网络物理槽位'

        $q1 = $svc1.Submit('\\smb5\q1', $g1, $true, 'NetQueue')
        $q2 = $svc1.Submit('\\smb6\q2', $g1, $true, 'NetQueue')
        $qOverflow = $svc1.Submit('\\smb7\overflow', $g1, $true, 'NetQueue')
        Assert-Equal $q1.State ([Workbench.Runtime.PathProbeState]::Pending) '队列槽 1 接受排队'
        Assert-Equal $q2.State ([Workbench.Runtime.PathProbeState]::Pending) '队列槽 2 接受排队'
        [void]$pendingIds.Add($q1.RequestId)
        [void]$pendingIds.Add($q2.RequestId)
        Assert-Equal $qOverflow.State ([Workbench.Runtime.PathProbeState]::Busy) '队列满载时返回独立 Busy 状态'
        Assert-Equal $qOverflow.StatusText '探测队列繁忙' 'Busy 状态中文文案正确'
        Assert-True $qOverflow.IsFinal 'Busy 立即终态返回'

        $swLocal = [Diagnostics.Stopwatch]::StartNew()
        $l1 = $svc1.Submit('D:\LocalOk', $g1, $true, 'Local')
        $l2 = $svc1.Submit('D:\LocalMiss', $g1, $true, 'Local')
        [void]$pendingIds.Add($l1.RequestId)
        [void]$pendingIds.Add($l2.RequestId)

        $localDone = New-Object 'System.Collections.Generic.List[Workbench.Runtime.PathProbeResult]'
        $allCollected = New-Object 'System.Collections.Generic.List[Workbench.Runtime.PathProbeResult]'
        while ($localDone.Count -lt 2 -and $swLocal.ElapsedMilliseconds -lt 500) {
            foreach ($r in $svc1.DrainResults()) {
                $allCollected.Add($r)
                if ($r.Tag -eq 'Local') { $localDone.Add($r) }
            }
            if ($localDone.Count -lt 2) { [Threading.Thread]::Sleep(10) }
        }
        $swLocal.Stop()
        Assert-Equal $localDone.Count 2 '4 路挂起 SMB 下本地通道两条路径均成功完成'
        Assert-True ($swLocal.ElapsedMilliseconds -lt 500) "本地通道未被挂起 SMB 阻塞 ($($swLocal.ElapsedMilliseconds) ms)"
        Assert-Equal (($localDone | Where-Object { $_.Path -eq 'D:\LocalOk' } | Select-Object -First 1).State) ([Workbench.Runtime.PathProbeState]::Accessible) '本地存在路径判定 Accessible'
        Assert-Equal (($localDone | Where-Object { $_.Path -eq 'D:\LocalMiss' } | Select-Object -First 1).State) ([Workbench.Runtime.PathProbeState]::Inaccessible) '本地缺失路径判定 Inaccessible'

        $swTo = [Diagnostics.Stopwatch]::StartNew()
        while ($allCollected.Count -lt 8 -and $swTo.ElapsedMilliseconds -lt 1500) {
            foreach ($r in $svc1.DrainResults()) { $allCollected.Add($r) }
            if ($allCollected.Count -lt 8) { [Threading.Thread]::Sleep(15) }
        }
        $seenIds = New-Object 'System.Collections.Generic.HashSet[long]'
        $dupCount = 0
        foreach ($r in $allCollected) {
            if (-not $seenIds.Add($r.RequestId)) { $dupCount++ }
        }
        Assert-Equal $dupCount 0 '所有 Pending RequestId 严格只结算一次'
        Assert-Equal $seenIds.Count $pendingIds.Count '结算集合与已受理 Pending 集合完全一致'
        Assert-Equal (@($allCollected | Where-Object { $_.State -eq [Workbench.Runtime.PathProbeState]::Timeout }).Count) 6 '4 路挂起 + 2 路排队共结算 6 次 Timeout'
        Assert-Equal $svc1.ActiveNetworkWorkers 4 '超时后绝不释放物理槽位也不无限补线程'
        Assert-True (-not $svc1.HasPendingWork) '全部取空后 HasPendingWork 为 false'

        # 释放挂起线程并等待全部退出屏障，确认不会产生二次重复推送
        $stub1.ReleaseAll()
        Assert-True ($stub1.WaitAllIdle(1500)) '释放门闩后所有物理线程均正常返回'
        Assert-Equal $svc1.DrainResults().Count 0 '迟到物理返回不会产生重复结果'

        $svc1.Dispose()
        Assert-True $svc1.IsDisposed 'Dispose 后 IsDisposed 为 True'
    } finally {
        $stub1.ReleaseAll()
        $svc1.Dispose()
        $stub1.Dispose()
    }

    # 进程外硬超时验证：4 条模拟线程无限挂死时 Dispose 不阻塞且进程在 5 秒内正常退出
    $hangScript = @"
`$ErrorActionPreference = 'Stop'
Add-Type -Path '$($runtimeDll.Replace("'", "''"))'
`$code = @'
using System;
using System.Threading;
using Workbench.Runtime;
public static class HangExitStub {
    public static readonly ManualResetEventSlim Gate = new ManualResetEventSlim(false);
    public static int EnteredCount = 0;
    public static bool Probe(string p) { Interlocked.Increment(ref EnteredCount); Gate.Wait(); return true; }
    public static PathProbePoolKind Classify(string p) { return PathProbePoolKind.Network; }
    public static Func<string, bool> CreateProbeFunc() { return new Func<string, bool>(Probe); }
    public static Func<string, PathProbePoolKind> CreateClassifyFunc() { return new Func<string, PathProbePoolKind>(Classify); }
}
'@
Add-Type -TypeDefinition `$code -ReferencedAssemblies @('$($runtimeDll.Replace("'", "''"))', 'System.Core.dll')
`$svc = New-Object Workbench.Runtime.PathProbeService(150, 15000, 1, 4, 4, 4, [HangExitStub]::CreateProbeFunc(), [HangExitStub]::CreateClassifyFunc())
`$g = `$svc.NextGeneration()
1..4 | ForEach-Object { [void]`$svc.Submit("\\hang\`$_", `$g, `$true, 'H') }
`$swWait = [Diagnostics.Stopwatch]::StartNew()
while ([HangExitStub]::EnteredCount -lt 4 -and `$swWait.ElapsedMilliseconds -lt 2000) { [Threading.Thread]::Sleep(5) }
`$swD = [Diagnostics.Stopwatch]::StartNew()
`$svc.Dispose()
`$swD.Stop()
Write-Output ("DISPOSE_MS=" + [Math]::Round(`$swD.Elapsed.TotalMilliseconds, 1))
"@
    $enc = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($hangScript))
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -EncodedCommand $enc"
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $utf8 = New-Object System.Text.UTF8Encoding($false)
    $psi.StandardOutputEncoding = $utf8
    $psi.StandardErrorEncoding = $utf8
    $proc = [System.Diagnostics.Process]::Start($psi)
    try {
        $proc.StandardInput.Close()
        $outTask = $proc.StandardOutput.ReadToEndAsync()
        $errTask = $proc.StandardError.ReadToEndAsync()
        $exitedInTime = $proc.WaitForExit(5000)
        if (-not $exitedInTime) { try { $proc.Kill() } catch { } }
        Assert-True $exitedInTime '进程外硬超时验证：4 路挂死 SMB 下 Dispose 并退出未超过 5000ms'
        if ($exitedInTime) {
            $proc.WaitForExit()
            $out = $outTask.GetAwaiter().GetResult()
            $err = $errTask.GetAwaiter().GetResult()
            Assert-Equal $proc.ExitCode 0 "进程外挂死退出码为 0 (err=$err)"
            $m = [regex]::Match($out, 'DISPOSE_MS=([0-9.]+)')
            Assert-True ($m.Success -and [double]$m.Groups[1].Value -lt 200) "进程外 Dispose 耗时 < 200ms (out=$out)"
        }
    } finally {
        $proc.Dispose()
    }

    # ==================== 测试 2：物理合并 + TTL 命中/真实过期 + 异常恢复 + TryGetCachedAccessibleLocalPath ====================
    $clk2 = New-Object ManualClockStub
    $stub2 = New-Object PathProbeTestStubV2
    $svc2 = New-Object Workbench.Runtime.PathProbeService(1500, 1000, 2, 4, 8, 8, $stub2.CreateProbeFunc(), $stub2.CreateClassifierFunc(), $clk2.CreateFunc())
    try {
        $pMerge = 'E:\MergeCase'
        $stub2.SetPool($pMerge, [Workbench.Runtime.PathProbePoolKind]::Local)
        $stub2.SetResult($pMerge, $true)
        $stub2.Block($pMerge)

        $g2 = $svc2.NextGeneration()
        $m1 = $svc2.Submit($pMerge, $g2, $false, 'T1')
        Assert-True ($stub2.WaitEntered($pMerge, 1000)) '首请求进入物理探测'
        $m2 = $svc2.Submit('e:\mergecase\', $g2, $true, 'T2')
        Assert-Equal $m1.State ([Workbench.Runtime.PathProbeState]::Pending) '首请求 Pending'
        Assert-Equal $m2.State ([Workbench.Runtime.PathProbeState]::Pending) '强刷合并请求 Pending'

        $stub2.Release($pMerge)
        $mergeRes = Wait-UntilResults $svc2 2 1500
        Assert-Equal $mergeRes.Count 2 '合并等待者均收到结果'
        Assert-Equal ($stub2.GetCalls($pMerge)) 1 'in-flight 合并仅触发 1 次物理探测'

        # TTL 未过期命中
        $clk2.Advance(1000)
        $hit = $svc2.Submit($pMerge, $g2, $false, 'Hit')
        Assert-True $hit.FromCache '恰好 TTL 边界仍命中缓存'
        Assert-Equal ($stub2.GetCalls($pMerge)) 1 '缓存命中不触发物理探测'

        $cachedPath = ''
        Assert-True ($svc2.TryGetCachedAccessibleLocalPath($pMerge, [ref]$cachedPath)) 'TryGetCachedAccessibleLocalPath 命中本地可访问路径'

        # TTL 真实过期（非 forceRefresh 重探）
        $clk2.Advance(1)
        $stub2.SetResult($pMerge, $false)
        $expiredReq = $svc2.Submit($pMerge, $g2, $false, 'Expired')
        Assert-Equal $expiredReq.State ([Workbench.Runtime.PathProbeState]::Pending) 'TTL 过期后普通请求重新入队探测'
        $expRes = Wait-UntilResults $svc2 1 1500
        Assert-Equal $expRes[0].State ([Workbench.Runtime.PathProbeState]::Inaccessible) '过期重探返回最新状态'
        Assert-Equal ($stub2.GetCalls($pMerge)) 2 'TTL 过期触发第 2 次物理探测'

        # 异常恢复与工作线程复用
        $pErr = 'E:\ThrowsCase'
        $stub2.SetPool($pErr, [Workbench.Runtime.PathProbePoolKind]::Local)
        $stub2.SetException($pErr, 'injected-io-error')
        $null = $svc2.Submit($pErr, $g2, $true, 'Err')
        $errRes = Wait-UntilResults $svc2 1 1500
        Assert-Equal $errRes[0].State ([Workbench.Runtime.PathProbeState]::Inaccessible) '探测异常返回 Inaccessible'
        Assert-True ($errRes[0].ErrorMessage -match 'injected-io-error') '探测异常保留 ErrorMessage'
        $stub2.SetResult($pErr, $true)
        $null = $svc2.Submit($pErr, $g2, $true, 'Recover')
        $recRes = Wait-UntilResults $svc2 1 1500
        Assert-Equal $recRes[0].State ([Workbench.Runtime.PathProbeState]::Accessible) '异常后工作线程正常复用并恢复探测'

        # 网络路径绝不当作本地安全路径返回
        $pNetOk = '\\nas\ok'
        $stub2.SetPool($pNetOk, [Workbench.Runtime.PathProbePoolKind]::Network)
        $stub2.SetResult($pNetOk, $true)
        $null = $svc2.Submit($pNetOk, $g2, $true, 'NetOk')
        $null = Wait-UntilResults $svc2 1 1500
        $netPathOut = ''
        Assert-True (-not $svc2.TryGetCachedAccessibleLocalPath($pNetOk, [ref]$netPathOut)) '网络路径不会被当作本地安全初始路径返回'
    } finally {
        $stub2.ReleaseAll()
        $svc2.Dispose()
        $stub2.Dispose()
    }

    # ==================== 测试 3（P1-1）：500 轮紧轮询 HasPendingWork 零误报空闲（正常 + 超时） ====================
    $stubStress = New-Object PathProbeTestStubV2
    try {
        Assert-Equal ($stubStress.StressHasPendingNormal(500)) 0 '500 轮正常路径紧轮询 HasPendingWork 误报空闲数为 0'
        Assert-Equal ($stubStress.StressHasPendingTimeout(500)) 0 '500 轮超时路径紧轮询 HasPendingWork 误报空闲数为 0'
    } finally {
        $stubStress.Dispose()
    }

    # ==================== 测试 4（P1-2）：可控时钟 4 种截止边界 + 出队前到期跳过 I/O ====================
    $clk4 = New-Object ManualClockStub
    $stub4 = New-Object PathProbeTestStubV2
    $svc4 = New-Object Workbench.Runtime.PathProbeService(100, 15000, 1, 1, 4, 4, $stub4.CreateProbeFunc(), $stub4.CreateClassifierFunc(), $clk4.CreateFunc())
    try {
        # A: deadline - 1 -> Accessible
        $stub4.SetPool('D:\B1', [Workbench.Runtime.PathProbePoolKind]::Local); $stub4.SetResult('D:\B1', $true); $stub4.Block('D:\B1')
        $g4 = $svc4.NextGeneration()
        $null = $svc4.Submit('D:\B1', $g4, $true, 'Before')
        Assert-True ($stub4.WaitEntered('D:\B1', 1000)) '边界 A 进入探测'
        $clk4.Advance(99)
        $stub4.Release('D:\B1')
        $resA = Wait-UntilResults $svc4 1 1500
        Assert-Equal $resA[0].State ([Workbench.Runtime.PathProbeState]::Accessible) '边界 A（deadline-1）返回 Accessible'

        # B: exact deadline (elapsed == 100) before watchdog scan -> Timeout
        $stub4.SetPool('D:\B2', [Workbench.Runtime.PathProbePoolKind]::Local); $stub4.SetResult('D:\B2', $true); $stub4.Block('D:\B2')
        $null = $svc4.Submit('D:\B2', $g4, $true, 'Exact')
        Assert-True ($stub4.WaitEntered('D:\B2', 1000)) '边界 B 进入探测'
        $clk4.Advance(100)
        $stub4.Release('D:\B2')
        $resB = Wait-UntilResults $svc4 1 1500
        Assert-Equal $resB[0].State ([Workbench.Runtime.PathProbeState]::Timeout) '边界 B（恰好 deadline）返回 Timeout'
        $cB = $null
        Assert-True (-not $svc4.TryGetCachedResult('D:\B2', [ref]$cB)) '边界 B 超时不写入缓存'

        # C: past deadline (+5) before watchdog scan -> Timeout
        $stub4.SetPool('D:\B3', [Workbench.Runtime.PathProbePoolKind]::Local); $stub4.SetResult('D:\B3', $true); $stub4.Block('D:\B3')
        $null = $svc4.Submit('D:\B3', $g4, $true, 'Past')
        Assert-True ($stub4.WaitEntered('D:\B3', 1000)) '边界 C 进入探测'
        $clk4.Advance(105)
        $stub4.Release('D:\B3')
        $resC = Wait-UntilResults $svc4 1 1500
        Assert-Equal $resC[0].State ([Workbench.Runtime.PathProbeState]::Timeout) '边界 C（deadline+5 扫描前）返回 Timeout'

        # D: coalesced waiters with staggered deadlines
        $stub4.SetPool('D:\B4', [Workbench.Runtime.PathProbePoolKind]::Local); $stub4.SetResult('D:\B4', $true); $stub4.Block('D:\B4')
        $w1 = $svc4.Submit('D:\B4', $g4, $true, 'W1')
        Assert-True ($stub4.WaitEntered('D:\B4', 1000)) '边界 D 首等待者进入探测'
        $clk4.Advance(60)
        $w2 = $svc4.Submit('D:\B4', $g4, $true, 'W2')
        $clk4.Advance(50) # W1 elapsed=110 (Timeout), W2 elapsed=50 (Accessible)
        $stub4.Release('D:\B4')
        $resD = Wait-UntilResults $svc4 2 1500
        Assert-Equal (($resD | Where-Object { $_.RequestId -eq $w1.RequestId }).State) ([Workbench.Runtime.PathProbeState]::Timeout) '边界 D 较早等待者结算 Timeout'
        Assert-Equal (($resD | Where-Object { $_.RequestId -eq $w2.RequestId }).State) ([Workbench.Runtime.PathProbeState]::Accessible) '边界 D 较晚等待者结算 Accessible'

        # 出队前到期跳过物理 I/O
        $stub4.SetPool('D:\Blocker', [Workbench.Runtime.PathProbePoolKind]::Local); $stub4.Block('D:\Blocker')
        $stub4.SetPool('D:\QueuedExp', [Workbench.Runtime.PathProbePoolKind]::Local); $stub4.SetResult('D:\QueuedExp', $true)
        $null = $svc4.Submit('D:\Blocker', $g4, $true, 'Blk')
        Assert-True ($stub4.WaitEntered('D:\Blocker', 1000)) '阻塞单本地线程'
        $qExp = $svc4.Submit('D:\QueuedExp', $g4, $true, 'QExp')
        $clk4.Advance(100)
        $stub4.Release('D:\Blocker')
        $resQ = Wait-UntilResults $svc4 2 1500
        Assert-Equal (($resQ | Where-Object { $_.RequestId -eq $qExp.RequestId }).State) ([Workbench.Runtime.PathProbeState]::Timeout) '出队时已过期项目结算 Timeout'
        Assert-Equal ($stub4.GetCalls('D:\QueuedExp')) 0 '出队时已过期项目零物理 I/O'
    } finally {
        $stub4.ReleaseAll()
        $svc4.Dispose()
        $stub4.Dispose()
    }

    # ==================== 测试 5（P1-3）：按路径隔离代次 + Invalidate/Clear + 全超时不回写 ====================
    $clk5 = New-Object ManualClockStub
    $stub5 = New-Object PathProbeTestStubV2
    $svc5 = New-Object Workbench.Runtime.PathProbeService(100, 15000, 2, 4, 8, 8, $stub5.CreateProbeFunc(), $stub5.CreateClassifierFunc(), $clk5.CreateFunc())
    try {
        $pA = '\\srv\a'; $pB = '\\srv\b'; $pNoOld = '\\srv\noold'
        $stub5.SetPool($pA, [Workbench.Runtime.PathProbePoolKind]::Network)
        $stub5.SetPool($pB, [Workbench.Runtime.PathProbePoolKind]::Network)
        $stub5.SetPool($pNoOld, [Workbench.Runtime.PathProbePoolKind]::Network)

        # 有旧缓存：A@1 Accessible -> 强刷 A@2 (挂起) -> 提交 B@3 完成 -> A@2 返回 Inaccessible 必须更新缓存
        $stub5.SetResult($pA, $true)
        $g1 = $svc5.NextGeneration()
        $null = $svc5.Submit($pA, $g1, $true, 'A1')
        $null = Wait-UntilResults $svc5 1 1500

        $stub5.SetResult($pA, $false); $stub5.Block($pA)
        $g2 = $svc5.NextGeneration()
        $null = $svc5.Submit($pA, $g2, $true, 'A2')
        Assert-True ($stub5.WaitEntered($pA, 1000)) 'A@2 进入探测'

        $stub5.SetResult($pB, $true)
        $g3 = $svc5.NextGeneration()
        $null = $svc5.Submit($pB, $g3, $true, 'B3')
        $null = Wait-UntilResults $svc5 1 1500

        $stub5.Release($pA)
        $resA2 = Wait-UntilResults $svc5 1 1500
        Assert-Equal $resA2[0].State ([Workbench.Runtime.PathProbeState]::Inaccessible) 'A@2 返回 Inaccessible'
        $hitA = $svc5.Submit($pA, $g3, $false, 'ACheck')
        Assert-True $hitA.FromCache 'A@2 正常写入缓存（未被 B@3 全局代次阻断）'
        Assert-Equal $hitA.State ([Workbench.Runtime.PathProbeState]::Inaccessible) 'A 缓存已更新为 Inaccessible 而非过时绿色 Accessible@1'

        # 无旧缓存：noold@4 挂起 -> B@5 完成 -> noold@4 完成仍入缓存
        $stub5.SetResult($pNoOld, $true); $stub5.Block($pNoOld)
        $g4 = $svc5.NextGeneration()
        $null = $svc5.Submit($pNoOld, $g4, $true, 'N4')
        Assert-True ($stub5.WaitEntered($pNoOld, 1000)) 'noold@4 进入探测'
        $g5 = $svc5.NextGeneration()
        $null = $svc5.Submit($pB, $g5, $true, 'B5')
        $null = Wait-UntilResults $svc5 1 1500
        $stub5.Release($pNoOld)
        $null = Wait-UntilResults $svc5 1 1500
        $cachedNoOld = $null
        Assert-True ($svc5.TryGetCachedResult($pNoOld, [ref]$cachedNoOld)) '无旧缓存时跨路径推进代次后 A 仍可正常缓存'

        # InvalidateCache 期间在途探测：返回给等待者但不写入缓存
        $pInv = '\\srv\inv'
        $stub5.SetPool($pInv, [Workbench.Runtime.PathProbePoolKind]::Network); $stub5.SetResult($pInv, $true); $stub5.Block($pInv)
        $g6 = $svc5.NextGeneration()
        $null = $svc5.Submit($pInv, $g6, $true, 'Inv6')
        Assert-True ($stub5.WaitEntered($pInv, 1000)) 'inv@6 进入探测'
        $svc5.InvalidateCache($pInv)
        $stub5.Release($pInv)
        $resInv = Wait-UntilResults $svc5 1 1500
        Assert-Equal $resInv[0].State ([Workbench.Runtime.PathProbeState]::Accessible) 'Invalidate 后在途等待者仍收到结果'
        $cachedInv = $null
        Assert-True (-not $svc5.TryGetCachedResult($pInv, [ref]$cachedInv)) 'Invalidate 前启动的探测不回写缓存'

        # ClearCache 期间在途探测：返回给等待者但不写入缓存
        $pClr = '\\srv\clr'
        $stub5.SetPool($pClr, [Workbench.Runtime.PathProbePoolKind]::Network); $stub5.SetResult($pClr, $true); $stub5.Block($pClr)
        $g7 = $svc5.NextGeneration()
        $null = $svc5.Submit($pClr, $g7, $true, 'Clr7')
        Assert-True ($stub5.WaitEntered($pClr, 1000)) 'clr@7 进入探测'
        $svc5.ClearCache()
        $stub5.Release($pClr)
        $resClr = Wait-UntilResults $svc5 1 1500
        Assert-Equal $resClr[0].State ([Workbench.Runtime.PathProbeState]::Accessible) 'ClearCache 后在途等待者仍收到结果'
        $cachedClr = $null
        Assert-True (-not $svc5.TryGetCachedResult($pClr, [ref]$cachedClr)) 'ClearCache 前启动的探测不回写缓存'

        # 全等待者超时（settledRealCount == 0）不推代次也不回写缓存
        $pAllTo = '\\srv\allto'
        $stub5.SetPool($pAllTo, [Workbench.Runtime.PathProbePoolKind]::Network); $stub5.SetResult($pAllTo, $true); $stub5.Block($pAllTo)
        $stub5.PrepareExitSignal($pAllTo)
        $g8 = $svc5.NextGeneration()
        $null = $svc5.Submit($pAllTo, $g8, $true, 'AllTo')
        Assert-True ($stub5.WaitEntered($pAllTo, 1000)) 'allto@8 进入探测'
        $clk5.Advance(100)
        $svc5.CheckTimeouts()
        $toRes = $svc5.DrainResults()
        Assert-Equal $toRes[0].State ([Workbench.Runtime.PathProbeState]::Timeout) 'allto@8 已超时结算'
        $stub5.Release($pAllTo)
        Assert-True ($stub5.WaitExited($pAllTo, 1000)) 'allto@8 物理探测已返回'
        [Threading.Thread]::Sleep(15)
        $cachedAllTo = $null
        Assert-True (-not $svc5.TryGetCachedResult($pAllTo, [ref]$cachedAllTo)) '全超时无人续订时物理返回不回写缓存'
    } finally {
        $stub5.ReleaseAll()
        $svc5.Dispose()
        $stub5.Dispose()
    }

    # ==================== 测试 6（P1-4）：8 轮超时等待者压缩 + 排队空项回收 + 等待者上限 ====================
    $clk6 = New-Object ManualClockStub
    $stub6 = New-Object PathProbeTestStubV2
    $svc6 = New-Object Workbench.Runtime.PathProbeService(50, 15000, 1, 1, 2, 2, $stub6.CreateProbeFunc(), $stub6.CreateClassifierFunc(), $clk6.CreateFunc())
    try {
        $pLong = '\\smb\longhang'
        $stub6.SetPool($pLong, [Workbench.Runtime.PathProbePoolKind]::Network); $stub6.SetResult($pLong, $true); $stub6.Block($pLong)
        $g6 = $svc6.NextGeneration()
        for ($i = 1; $i -le 8; $i++) {
            $null = $svc6.Submit($pLong, $g6, $true, "R$i")
            if ($i -eq 1) { Assert-True ($stub6.WaitEntered($pLong, 1000)) '长挂路径第 1 轮占住唯一网络线程' }
            $clk6.Advance(50)
            $svc6.CheckTimeouts()
            $null = $svc6.DrainResults()
        }
        Assert-True (-not $svc6.HasPendingWork) '8 轮超时后 HasPendingWork 为 false'
        $inFlightField = $svc6.GetType().GetField('_inFlight', [Reflection.BindingFlags]'NonPublic,Instance')
        $inFlightDict = $inFlightField.GetValue($svc6)
        $longProbe = $inFlightDict[$pLong]
        $waitersField = $longProbe.GetType().GetField('Waiters', [Reflection.BindingFlags]'Public,Instance')
        Assert-Equal ($waitersField.GetValue($longProbe).Count) 0 '8 轮超时后历史 Waiters 被压缩清空为 0'

        # 第 9 轮仍合并且物理调用仍为 1
        $r9 = $svc6.Submit($pLong, $g6, $true, 'R9')
        Assert-Equal $r9.State ([Workbench.Runtime.PathProbeState]::Pending) '第 9 轮仍可合并'
        Assert-Equal ($stub6.GetCalls($pLong)) 1 '长挂 9 轮仅发起 1 次物理探测'

        # 等待者上限 64：再加 63 个凑满 64，第 65 个返回 Busy
        for ($k = 2; $k -le [Workbench.Runtime.PathProbeService]::MaxWaitersPerProbe; $k++) {
            $wk = $svc6.Submit($pLong, $g6, $true, "Cap$k")
            if ($wk.State -ne [Workbench.Runtime.PathProbeState]::Pending) {
                Assert-True $false "第 $k 个合并等待者应返回 Pending（实际 $($wk.State)）"
                break
            }
        }
        $capOver = $svc6.Submit($pLong, $g6, $true, 'CapOverflow')
        Assert-Equal $capOver.State ([Workbench.Runtime.PathProbeState]::Busy) '单路径等待者超过 64 上限返回 Busy'

        # 排队空项回收：推进时钟让上述等待者全超时，再填满 2 个排队槽并推进超时，验证队列回收为 0
        $clk6.Advance(50)
        $svc6.CheckTimeouts()
        $null = $svc6.DrainResults()
        $stub6.SetPool('\\smb\qrec1', [Workbench.Runtime.PathProbePoolKind]::Network)
        $stub6.SetPool('\\smb\qrec2', [Workbench.Runtime.PathProbePoolKind]::Network)
        $stub6.SetPool('\\smb\qrec3', [Workbench.Runtime.PathProbePoolKind]::Network)
        $null = $svc6.Submit('\\smb\qrec1', $g6, $true, 'QR1')
        $null = $svc6.Submit('\\smb\qrec2', $g6, $true, 'QR2')
        Assert-Equal $svc6.QueuedNetworkCount 2 '队列已填满 2 项'
        $clk6.Advance(50)
        $svc6.CheckTimeouts()
        $null = $svc6.DrainResults()
        Assert-Equal $svc6.QueuedNetworkCount 0 '全超时排队项被及时回收（Queues=0）'
        Assert-Equal $svc6.ActiveNetworkWorkers 1 '已启动物理挂起槽位仍为 1（绝不释放）'
        $qr3 = $svc6.Submit('\\smb\qrec3', $g6, $true, 'QR3')
        Assert-Equal $qr3.State ([Workbench.Runtime.PathProbeState]::Pending) '回收空项后新请求可立即排队（不误报 Busy）'
    } finally {
        $stub6.ReleaseAll()
        $svc6.Dispose()
        $stub6.Dispose()
    }

    # ==================== 测试 7（P1-5 + P2-2）：慢盘符提供器不阻塞 Submit + 路径规范化 + 销毁后空路径抛异常 ====================
    $stub7 = New-Object PathProbeTestStubV2
    $stub7.SetDriveKind([char]'X', [Workbench.Runtime.PathProbePoolKind]::Local)
    $stub7.SetDriveDelayMs(200)
    $svc7 = New-Object Workbench.Runtime.PathProbeService(1500, 15000, 2, 4, 8, 8, $stub7.CreateProbeFunc(), $null, $null, $stub7.CreateDriveProviderFunc())
    try {
        $swSub = [Diagnostics.Stopwatch]::StartNew()
        $resSlowDrive = $svc7.Submit('X:\SlowDriveCheck', $svc7.NextGeneration(), $false, 'SD')
        $swSub.Stop()
        Assert-True ($swSub.ElapsedMilliseconds -lt 80) "慢盘符提供器下 Submit 不阻塞调用线程 ($($swSub.ElapsedMilliseconds) ms)"
        Assert-Equal $resSlowDrive.Pool ([Workbench.Runtime.PathProbePoolKind]::Network) '未知盘符快照到达前安全走网络池'

        $vBefore = $svc7.DriveSnapshotVersion
        $svc7.RefreshDriveSnapshotAsync([char[]]@([char]'X'))
        $swRef = [Diagnostics.Stopwatch]::StartNew()
        while (($svc7.IsDriveSnapshotRefreshing -or $svc7.DriveSnapshotVersion -eq $vBefore) -and $swRef.ElapsedMilliseconds -lt 2000) {
            [Threading.Thread]::Sleep(15)
        }
        Assert-Equal ($svc7.ClassifyPath('X:\SlowDriveCheck')) ([Workbench.Runtime.PathProbePoolKind]::Local) '后台盘符快照刷新完成后 X: 切换至本地池'
        Assert-True ($svc7.DriveSnapshotVersion -gt $vBefore) '盘符变化推进 DriveSnapshotVersion'

        # 动态空闲盘符与系统盘分类
        $unusedDrive = Get-UnusedDriveLetter
        $svcDefault = New-Object Workbench.Runtime.PathProbeService
        try {
            Assert-Equal ($svcDefault.ClassifyPath('\\fileserver\logs')) ([Workbench.Runtime.PathProbePoolKind]::Network) 'UNC 路径归入网络池'
            Assert-Equal ($svcDefault.ClassifyPath('//fileserver/logs')) ([Workbench.Runtime.PathProbePoolKind]::Network) '正斜杠 UNC 路径归入网络池'
            Assert-Equal ($svcDefault.ClassifyPath("${unusedDrive}:\MissingDrive")) ([Workbench.Runtime.PathProbePoolKind]::Network) "空闲不存在盘符 ${unusedDrive}: 归入网络池"
            $sysRoot = ($env:SystemDrive + '\')
            Assert-Equal ($svcDefault.ClassifyPath($sysRoot)) ([Workbench.Runtime.PathProbePoolKind]::Local) "系统固定盘 $sysRoot 归入本地池"
            Assert-Equal ($svcDefault.ClassifyPath('\\?\C:\Windows')) ([Workbench.Runtime.PathProbePoolKind]::Local) '扩展固定盘 \\?\C:\Windows 归入本地池'
            Assert-Equal ($svcDefault.ClassifyPath('\\?\UNC\srv\share')) ([Workbench.Runtime.PathProbePoolKind]::Network) '扩展 UNC 归入网络池'
            Assert-Equal ($svcDefault.ClassifyPath('C:')) ([Workbench.Runtime.PathProbePoolKind]::Network) '盘符相对路径 C: 安全归入网络池'
        } finally {
            $svcDefault.Dispose()
        }

        # NormalizePathKey 边界
        Assert-True ([Workbench.Runtime.PathProbeService]::NormalizePathKey('C:') -ne [Workbench.Runtime.PathProbeService]::NormalizePathKey('C:\')) 'C: 与 C:\ 保持区分'
        Assert-Equal ([Workbench.Runtime.PathProbeService]::NormalizePathKey('C:\\\')) 'C:\' '重复根斜杠 C:\\\ 规范为 C:\'
        Assert-Equal ([Workbench.Runtime.PathProbeService]::NormalizePathKey('\\?\C:\\')) '\\?\C:\' '扩展根 \\?\C:\\ 规范为 \\?\C:\'
        Assert-True ([Workbench.Runtime.PathProbeService]::NormalizePathKey('\\?\C:') -ne [Workbench.Runtime.PathProbeService]::NormalizePathKey('\\?\C:\')) '\\?\C: 与 \\?\C:\ 保持区分'
        Assert-Equal ([Workbench.Runtime.PathProbeService]::NormalizePathKey('\\?\UNC\srv\share\\')) '\\?\UNC\srv\share' '扩展 UNC 尾斜杠清理正确'
        Assert-True ([Workbench.Runtime.PathProbeService]::NormalizePathKey('C:sub\') -ne [Workbench.Runtime.PathProbeService]::NormalizePathKey('C:\sub')) 'C:sub 与 C:\sub 保持区分'

        # Dispose 后即使空路径/null 也抛 ObjectDisposedException
        $svc7.Dispose()
        foreach ($badPath in @('', $null, '   ', 'C:\AfterDispose')) {
            $threw = $false
            try { $null = $svc7.Submit($badPath, 1, $false, 'D') } catch [ObjectDisposedException] { $threw = $true }
            Assert-True $threw "Dispose 后 Submit('$badPath') 抛 ObjectDisposedException"
        }
    } finally {
        $stub7.ReleaseAll()
        $svc7.Dispose()
        $stub7.Dispose()
    }

    # ==================== 测试 8（P2-1）：SettingsRootRow 只读 StatusText、事件顺序、Path 重置、ApplyResult 校验 ====================
    $statusProp = [Workbench.Runtime.SettingsRootRow].GetProperty('StatusText')
    Assert-True ($null -eq $statusProp.GetSetMethod()) 'SettingsRootRow.StatusText 为只读属性（单一状态源 ProbeState）'

    $row = New-Object Workbench.Runtime.SettingsRootRow('C:\Logs')
    Assert-Equal $row.StatusText '检查中…' 'SettingsRootRow 默认状态文案正确'
    $events = New-Object 'System.Collections.Generic.List[string]'
    $row.add_PropertyChanged([System.ComponentModel.PropertyChangedEventHandler]{
        param($s, $e)
        $events.Add(("{0}|{1}|{2}" -f $e.PropertyName, $s.ProbeState, $s.StatusText))
    })

    $tb = New-Object System.Windows.Controls.TextBlock
    $tb.DataContext = $row
    [void]$tb.SetBinding([System.Windows.Controls.TextBlock]::TextProperty, (New-Object System.Windows.Data.Binding('StatusText')))
    Assert-Equal $tb.Text '检查中…' 'WPF 绑定初始显示检查中…'

    $row.ProbeState = [Workbench.Runtime.PathProbeState]::Accessible
    Assert-Equal $events.Count 2 '状态变化触发精确 2 次事件（ProbeState + StatusText）'
    Assert-Equal $events[0] 'ProbeState|Accessible|可访问' 'ProbeState 事件回调内 StatusText 已同步为可访问'
    Assert-Equal $events[1] 'StatusText|Accessible|可访问' '随后触发 StatusText 事件'
    Assert-Equal $tb.Text '可访问' 'WPF 绑定自动更新为可访问'

    $events.Clear()
    $row.ProbeState = [Workbench.Runtime.PathProbeState]::Accessible
    Assert-Equal $events.Count 0 '赋相同状态无冗余事件'

    # ApplyResult 校验
    $wrongPath = New-Object Workbench.Runtime.PathProbeResult(1, 1, '', 'D:\Other', 'D:\Other', [Workbench.Runtime.PathProbeState]::Inaccessible, [Workbench.Runtime.PathProbePoolKind]::Local, $false, $true, 1.0, '')
    Assert-True (-not $row.ApplyResult($wrongPath)) 'ApplyResult 拒绝错行路径'
    Assert-Equal $row.ProbeState ([Workbench.Runtime.PathProbeState]::Accessible) '错行结果不修改状态'
    $wrongGen = New-Object Workbench.Runtime.PathProbeResult(1, 2, '', 'c:\logs\', 'c:\logs', [Workbench.Runtime.PathProbeState]::Timeout, [Workbench.Runtime.PathProbePoolKind]::Local, $false, $true, 1.0, '')
    Assert-True (-not $row.ApplyResult($wrongGen, 2)) 'ApplyResult 拒绝不匹配代次'
    Assert-Equal $row.ProbeState ([Workbench.Runtime.PathProbeState]::Accessible) '旧代次结果不修改状态'
    Assert-True ($row.ApplyResult($wrongGen, 1)) 'ApplyResult 接受规范化匹配路径与代次'
    Assert-Equal $tb.Text '超时' 'ApplyResult 生效并自动更新 WPF 绑定'

    # 改 Path 重置为 Pending
    $events.Clear()
    $row.Path = 'D:\NewLogs'
    Assert-Equal $row.ProbeState ([Workbench.Runtime.PathProbeState]::Pending) '更换 Path 后状态重置为 Pending'
    Assert-Equal $tb.Text '检查中…' '更换 Path 后 WPF 绑定自动回到检查中…'
    Assert-Equal $events.Count 3 '更换 Path 精确触发 Path/ProbeState/StatusText'
    Assert-True ($events[0].StartsWith('Path|')) '首个事件为 Path'
    Assert-True ($events[1].StartsWith('ProbeState|Pending|')) '次事件为 ProbeState=Pending'
    Assert-True ($events[2].StartsWith('StatusText|Pending|')) '末事件为 StatusText=检查中…'

    # 真实设置页模板与 DispatcherTimer，网络探测全部由 C# 桩承接。
    $appDir = Join-Path $Repo 'app'
    . (Join-Path $appDir 'TaskStore.ps1')
    . (Join-Path $appDir 'wpf\WpfResources.ps1')
    Initialize-WbAppResources (Join-Path $appDir 'wpf')
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $appDir 'WorkbenchWpf.ps1'), [ref]$null, [ref]$null)
    $names = @('Ensure-WbRuntimeLibraryLoaded','Sync-SettingsRootRows','Update-SettingsProbeSummary','Update-SettingsPlanHint','Test-SettingsCallbackReady','Receive-SettingsProbes','Start-SettingsProbes','Set-SettingsFolderInitialPath','Stop-WbLaunchAndProbeServices')
    $names += 'Open-SettingsRoot','Start-SettingsFolder'
    foreach ($node in $ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in $names }, $false)) {
        . ([scriptblock]::Create($node.Extent.Text))
    }
    function Set-DynamicForeground($Control,$Key) { $Control.Foreground = Get-WbResource $Key }
    function Write-AppLog($Text) { $failures.Add($Text) }
    $page = [Windows.Markup.XamlReader]::Parse([IO.File]::ReadAllText((Join-Path $appDir 'wpf\PageSettings.xaml'), [Text.Encoding]::UTF8))
    $script:Ui = @{}
    foreach ($key in 'SettingsRootGrid','SettingsPlanHint','SettingsTest') { $script:Ui[$key] = $page.FindName($key) }
    $grid = $script:Ui.SettingsRootGrid
    $cell = $grid.Columns[1].CellTemplate.LoadContent()
    $cell.DataContext = [Workbench.Runtime.SettingsRootRow]::new('D:\test')
    $colors = @{ Pending='TextMuted'; Accessible='Green'; Inaccessible='Orange'; Timeout='Orange'; Busy='Orange' }
    foreach ($key in $colors.Keys) {
        $cell.DataContext.ProbeState = $key
        $cell.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
        Assert-Equal $cell.Children[0].Fill.Color (Get-WbResource ('Brush.' + $colors[$key])).Color "设置页 $key 圆点实色"
    }
    $script:Window = [Windows.Window]::new()
    $script:PagesLoaded = @{ Settings=$true }
    $script:State = New-WbState
    $local = 'D:\test'
    $unc = '\\server\test'
    $script:State.settings.logRoots = @($local,$unc)
    $script:State.settings.planRoot = $unc
    $fake = [PathProbeTestStubV2]::new()
    $fake.SetResult($local,$true)
    $fake.SetResult($unc,$true)
    $fake.Block($unc)
    $script:PathProbeService = [Workbench.Runtime.PathProbeService]::new(3000,15000,1,1,4,4,$fake.CreateProbeFunc(),$fake.CreateClassifierFunc())
    try {
        Receive-SettingsProbes
        Start-SettingsProbes -OnlyIfExpired
        $source = $grid.ItemsSource
        $grid.SelectedIndex = 1
        $picked = $grid.SelectedItem
        Assert-True ($picked.StatusText -eq '检查中…' -and $script:PathProbeTimer.IsEnabled -and $fake.WaitEntered($unc,1000)) '挂起的网络目录保留待检查状态'
        $script:State.settings.planRoot = '  //server/test/  '
        $fake.Release($unc)
        $deadline = [datetime]::UtcNow.AddSeconds(3)
        while ($script:PathProbeTimer.IsEnabled -and [datetime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 10
            $grid.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
        }
        Assert-True (!$script:PathProbeTimer.IsEnabled -and $picked.StatusText -eq '可访问' -and $script:Ui.SettingsTest.Text -like '*均可访问' -and $script:Ui.SettingsPlanHint.Text -like '目录可以访问*') '计时器回填日志与计划目录后停表'
        Assert-True ([object]::ReferenceEquals($source,$grid.ItemsSource) -and [object]::ReferenceEquals($picked,$grid.SelectedItem)) '探测回填保持集合与选中项引用'
        $dialog = @{ SelectedPath='' }
        Set-SettingsFolderInitialPath $dialog $unc
        Set-SettingsFolderInitialPath $dialog 'D:\unknown'
        Assert-Equal $dialog.SelectedPath '' '网络路径与未命中缓存不预填'
        Set-SettingsFolderInitialPath $dialog $local
        Assert-Equal $dialog.SelectedPath $local '已缓存本地路径预填'
        $script:State.settings.planRoot = $unc
        $script:PathProbeTimer.Start()
        Start-SettingsProbes
        Assert-True (!$script:PathProbeTimer.IsEnabled) '全命中缓存时立即停表'
        function Wait-SettingsProbeDrain {
            $deadline = [datetime]::UtcNow.AddSeconds(3)
            while ($script:PathProbeTimer.IsEnabled -and [datetime]::UtcNow -lt $deadline) {
                Start-Sleep -Milliseconds 5
                Receive-SettingsProbes
            }
        }
        $fake.SetResult($local,$false)
        $fake.SetResult($unc,$false)
        [void]$script:PathProbeService.Submit('  D:/test/  ',$script:SettingsProbeGen,$true,'LogRoot')
        $script:PathProbeTimer.Start()
        Wait-SettingsProbeDrain
        Assert-Equal $source[0].StatusText '无法访问' '带空白和不同分隔符的回传按规范化键找到原行'
        Start-SettingsProbes -ForceRefresh
        Wait-SettingsProbeDrain
        $fake.SetResult($local,$true)
        $fake.SetResult($unc,$true)
        Start-SettingsProbes
        Assert-True ($source[0].StatusText -eq '无法访问' -and $script:Ui.SettingsPlanHint.Text -like '无法访问*') '15 秒内普通刷新保留不可访问缓存'
        Start-SettingsProbes -ForceRefresh
        Wait-SettingsProbeDrain
        Assert-True ($source[0].StatusText -eq '可访问' -and $script:Ui.SettingsPlanHint.Text -like '目录可以访问*') '手动刷新绕过日志和计划目录的负缓存'
        $fake.Block($unc)
        $script:PathProbeService.ClearCache()
        Start-SettingsProbes
        Assert-True ($fake.WaitEntered($unc,1000)) '关闭前挂起网络线程'
        $watch = [Diagnostics.Stopwatch]::StartNew()
        Stop-WbLaunchAndProbeServices
        Assert-True ($watch.ElapsedMilliseconds -lt 500 -and $script:PathProbeService.IsDisposed -and !$script:PathProbeTimer.IsEnabled) '关闭服务不等待挂起 SMB'
    } finally { $fake.ReleaseAll(); Stop-WbLaunchAndProbeServices; $fake.Dispose() }

    Add-Type -TypeDefinition @'
using System;
using System.Threading;
using System.Diagnostics;
public sealed class FolderStartStub {
    public readonly ManualResetEventSlim Gate = new ManualResetEventSlim(true);
    public readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);
    public volatile ProcessStartInfo Last;
    public volatile bool StaBackground;
    public volatile bool Fail;
    public Func<ProcessStartInfo, Process> Create() { return Start; }
    private Process Start(ProcessStartInfo psi) {
        Last = psi;
        StaBackground = Thread.CurrentThread.IsBackground && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;
        Entered.Set();
        Gate.Wait(10000);
        if (Fail) throw new InvalidOperationException("stub failure");
        return null;
    }
}
'@
    $shellStub = [FolderStartStub]::new()
    $script:SettingsFolderLauncher = [Workbench.Runtime.ShellFolderLauncher]::new($shellStub.Create())
    $shell = $script:SettingsFolderLauncher
    $script:StateDir = [IO.Path]::Combine([IO.Path]::GetTempPath(), 'wb folder ' + [guid]::NewGuid().ToString('N'))
    function Wait-FolderTimer {
        $deadline = [datetime]::UtcNow.AddSeconds(3)
        while ($script:SettingsFolderTimer.IsEnabled -and [datetime]::UtcNow -lt $deadline) {
            Start-Sleep -Milliseconds 10
            $grid.Dispatcher.Invoke([Action]{}, [Windows.Threading.DispatcherPriority]::ApplicationIdle)
        }
        Assert-True (!$script:SettingsFolderTimer.IsEnabled) '目录启动回传后停表'
    }
    try {
        [void]$shell.TryOpen($script:StateDir,$false)
        $deadline = [datetime]::UtcNow.AddSeconds(3)
        do { $messages = $shell.DrainErrors(); Start-Sleep -Milliseconds 5 } until (!$shell.HasPendingWork -or [datetime]::UtcNow -gt $deadline)
        Assert-True ($messages.Count -eq 1 -and $messages[0] -like '*无法访问*' -and !$shellStub.Last) '缺失目录回报错误且不启动'
        $u = @{ SettingsOpenData = [Windows.Controls.Button]::new() }
        $click = $ast.Find({ param($n) $n -is [Management.Automation.Language.InvokeMemberExpressionAst] -and $n.Expression.Extent.Text -eq '$u.SettingsOpenData' -and $n.Member.Value -eq 'Add_Click' }, $true)
        . ([scriptblock]::Create($click.Extent.Text))
        $u.SettingsOpenData.RaiseEvent([Windows.RoutedEventArgs]::new([Windows.Controls.Button]::ClickEvent))
        Wait-FolderTimer
        Assert-True ([IO.Directory]::Exists($script:StateDir) -and $shellStub.StaBackground -and $shellStub.Last.UseShellExecute -and $shellStub.Last.FileName -eq 'explorer.exe') 'SettingsOpenData 后台 STA 建目录并启动'
        $picked.Path = $script:StateDir + '\'
        $shellStub.Last = $null
        Open-SettingsRoot
        Wait-FolderTimer
        Assert-Equal $shellStub.Last.Arguments ('"' + $script:StateDir + '"') '含空格目录去尾斜杠并加引号'
        $picked.Path = [IO.Path]::GetPathRoot($env:SystemRoot)
        Open-SettingsRoot
        Wait-FolderTimer
        Assert-Equal $shellStub.Last.Arguments $picked.Path '盘根保留反斜杠且无需引号'
        $shellStub.Fail = $true
        [void]$shell.TryOpen($picked.Path,$false)
        $deadline = [datetime]::UtcNow.AddSeconds(3)
        do { $messages = $shell.DrainErrors(); Start-Sleep -Milliseconds 5 } until (!$shell.HasPendingWork -or [datetime]::UtcNow -gt $deadline)
        Assert-True ($messages.Count -eq 1 -and $messages[0] -like '*stub failure*') '启动异常进入结果队列，线程可继续处理请求'
        $shellStub.Fail = $false
        $shellStub.Entered.Reset()
        $shellStub.Gate.Reset()
        [void]$shell.TryOpen($picked.Path,$false)
        Assert-True ($shellStub.Entered.Wait(1000)) '启动桩已阻塞'
        $queued = 0
        for ($i=0; $i -lt 16; $i++) { if ($shell.TryOpen($picked.Path,$false)) { $queued++ } }
        Assert-True ($queued -eq 16 -and !$shell.TryOpen($picked.Path,$false)) '目录队列满后立即拒绝'
        $watch.Restart()
        $shell.Dispose()
        Assert-True ($watch.ElapsedMilliseconds -lt 500 -and !$shell.HasPendingWork) 'Dispose 不等待阻塞的 explorer'
    } finally {
        $shellStub.Gate.Set()
        Stop-WbLaunchAndProbeServices
        if ([IO.Directory]::Exists($script:StateDir)) { [IO.Directory]::Delete($script:StateDir) }
    }
} catch {
    $failures.Add("EXCEPTION: $($_.Exception.Message) | $($_.ScriptStackTrace)")
}

if ($failures.Count -gt 0) {
    foreach ($f in $failures) { Write-Error $f }
    exit 1
}
Write-Output ("path-probe tests passed ({0} assertions)" -f $passCount)
