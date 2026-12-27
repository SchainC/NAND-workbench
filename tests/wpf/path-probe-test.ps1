# PathProbeService 与 SettingsRootRow 纯 C# 双池探测与 INPC 回归测试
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

# 纯 C# 测试桩：避免在 C# 后台工作线程中直接调用 PowerShell ScriptBlock（PS 5.1 后台线程无 Runspace）。
if (-not ('PathProbeTestStub' -as [type])) {
    $stubCode = @'
using System;
using System.Collections.Concurrent;
using System.Threading;
using Workbench.Runtime;

public sealed class PathProbeTestStub : IDisposable
{
    private readonly ConcurrentDictionary<string, bool> _results = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PathProbePoolKind> _pools = new ConcurrentDictionary<string, PathProbePoolKind>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ManualResetEventSlim> _gates = new ConcurrentDictionary<string, ManualResetEventSlim>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ManualResetEventSlim> _entered = new ConcurrentDictionary<string, ManualResetEventSlim>(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _calls = new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase);

    public void SetPool(string path, PathProbePoolKind pool) { _pools[path] = pool; }
    public void SetResult(string path, bool exists) { _results[path] = exists; }

    public void Block(string path)
    {
        _entered.GetOrAdd(path, _ => new ManualResetEventSlim(false)).Reset();
        _gates.GetOrAdd(path, _ => new ManualResetEventSlim(false)).Reset();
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

    public bool Probe(string path)
    {
        _calls.AddOrUpdate(path, 1, (_, old) => old + 1);
        ManualResetEventSlim entered;
        if (_entered.TryGetValue(path, out entered)) { entered.Set(); }
        ManualResetEventSlim gate;
        if (_gates.TryGetValue(path, out gate)) { gate.Wait(); }
        bool exists;
        return _results.TryGetValue(path, out exists) && exists;
    }

    public Func<string, bool> CreateProbeFunc() { return new Func<string, bool>(Probe); }
    public Func<string, PathProbePoolKind> CreateClassifierFunc() { return new Func<string, PathProbePoolKind>(Classify); }

    public void Dispose()
    {
        ReleaseAll();
        foreach (ManualResetEventSlim g in _gates.Values) { try { g.Dispose(); } catch { } }
        foreach (ManualResetEventSlim e in _entered.Values) { try { e.Dispose(); } catch { } }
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
        $batch = $Svc.DrainResults()
        foreach ($item in $batch) { $acc.Add($item) }
        if ($acc.Count -lt $ExpectedCount) { [Threading.Thread]::Sleep(15) }
    }
    $extra = $Svc.DrainResults()
    foreach ($item in $extra) { $acc.Add($item) }
    return ,$acc
}

try {
    # ==================== 测试 1：4 路挂起 SMB 占满网络池，不堵本地池 + 满载 Busy 与 Timeout 分离 + 退出不挂死 ====================
    $stub1 = New-Object PathProbeTestStub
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
        foreach ($np in $netHangPaths) {
            $init = $svc1.Submit($np, $g1, $true, 'NetHang')
            Assert-Equal $init.State ([Workbench.Runtime.PathProbeState]::Pending) "挂起网络路径 $np 初始返回 Pending"
        }
        foreach ($np in $netHangPaths) {
            Assert-True ($stub1.WaitEntered($np, 1000)) "挂起网络路径 $np 已占满物理网络线程"
        }
        Assert-Equal $svc1.ActiveNetworkWorkers 4 '4 路挂起 SMB 精确占满 4 条网络物理槽位'

        # 再塞入 2 条进入有界队列（容量=2）+ 第 7 条超限必须立刻返回 Busy（与 Timeout 分离）
        $q1 = $svc1.Submit('\\smb5\q1', $g1, $true, 'NetQueue')
        $q2 = $svc1.Submit('\\smb6\q2', $g1, $true, 'NetQueue')
        $qOverflow = $svc1.Submit('\\smb7\overflow', $g1, $true, 'NetQueue')
        Assert-Equal $q1.State ([Workbench.Runtime.PathProbeState]::Pending) '队列槽 1 接受排队'
        Assert-Equal $q2.State ([Workbench.Runtime.PathProbeState]::Pending) '队列槽 2 接受排队'
        Assert-Equal $qOverflow.State ([Workbench.Runtime.PathProbeState]::Busy) '队列满载时返回独立 Busy 状态（不与 Timeout 混淆）'
        Assert-Equal $qOverflow.StatusText '探测队列繁忙' 'Busy 状态对应中文文案正确'
        Assert-True $qOverflow.IsFinal 'Busy 立即终态返回'

        # 在 4 条网络线程全部挂起 + 网络队列满载时，立刻探测 2 条本地路径，必须毫秒级返回！
        $swLocal = [Diagnostics.Stopwatch]::StartNew()
        $l1 = $svc1.Submit('D:\LocalOk', $g1, $true, 'Local')
        $l2 = $svc1.Submit('D:\LocalMiss', $g1, $true, 'Local')
        Assert-Equal $l1.State ([Workbench.Runtime.PathProbeState]::Pending) '本地路径 1 异步入本地池'
        Assert-Equal $l2.State ([Workbench.Runtime.PathProbeState]::Pending) '本地路径 2 异步入本地池'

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
        Assert-True ($swLocal.ElapsedMilliseconds -lt 500) "本地通道未被挂起 SMB 阻塞 (耗时 $($swLocal.ElapsedMilliseconds) ms)"
        $okRes = $localDone | Where-Object { $_.Path -eq 'D:\LocalOk' } | Select-Object -First 1
        $missRes = $localDone | Where-Object { $_.Path -eq 'D:\LocalMiss' } | Select-Object -First 1
        Assert-Equal $okRes.State ([Workbench.Runtime.PathProbeState]::Accessible) '本地存在路径判定 Accessible'
        Assert-Equal $missRes.State ([Workbench.Runtime.PathProbeState]::Inaccessible) '本地缺失路径判定 Inaccessible'

        # 等待 4 路挂起 + 2 路排队全部到达 150ms 超时
        $swTo = [Diagnostics.Stopwatch]::StartNew()
        while ($allCollected.Count -lt 8 -and $swTo.ElapsedMilliseconds -lt 1500) {
            foreach ($r in $svc1.DrainResults()) { $allCollected.Add($r) }
            if ($allCollected.Count -lt 8) { [Threading.Thread]::Sleep(20) }
        }
        $timeouts = @($allCollected | Where-Object { $_.State -eq [Workbench.Runtime.PathProbeState]::Timeout })
        Assert-Equal $timeouts.Count 6 '4 路挂起 + 2 路排队共精确结算 6 次 Timeout'
        Assert-Equal $svc1.ActiveNetworkWorkers 4 '超时后绝不释放物理槽位也不无限补新线程（仍精确为 4）'
        Assert-True (-not $svc1.HasPendingWork) '全部结算并取空后 HasPendingWork 归零（UI 定时器可停止）'

        # 再次等待 120ms 确认不会二次重复结算
        [Threading.Thread]::Sleep(120)
        Assert-Equal $svc1.DrainResults().Count 0 '每个超时请求仅结算一次，无重复推送'

        # 在 4 条网络线程仍然物理挂死的状态下，调用 Dispose() 必须立即返回零卡死！
        $swDisp = [Diagnostics.Stopwatch]::StartNew()
        $svc1.Dispose()
        $swDisp.Stop()
        Assert-True ($swDisp.ElapsedMilliseconds -lt 200) "4 路 SMB 物理挂死状态下 Dispose() 不阻塞退出 (耗时 $($swDisp.ElapsedMilliseconds) ms)"
        Assert-True $svc1.IsDisposed 'Dispose 后 IsDisposed 为 True'
    } finally {
        $stub1.ReleaseAll()
        $svc1.Dispose()
        $stub1.Dispose()
    }

    # ==================== 测试 2：in-flight 物理合并（含强刷不破合并）+ TTL 缓存 + TryGetCachedAccessibleLocalPath ====================
    $stub2 = New-Object PathProbeTestStub
    $svc2 = New-Object Workbench.Runtime.PathProbeService(1500, 15000, 2, 4, 8, 8, $stub2.CreateProbeFunc(), $stub2.CreateClassifierFunc())
    try {
        $pMerge = 'E:\MergeCase'
        $stub2.SetPool($pMerge, [Workbench.Runtime.PathProbePoolKind]::Local)
        $stub2.SetResult($pMerge, $true)
        $stub2.Block($pMerge)

        $g2 = $svc2.NextGeneration()
        $m1 = $svc2.Submit($pMerge, $g2, $false, 'T1')
        Assert-True ($stub2.WaitEntered($pMerge, 1000)) '首请求已进入物理探测'
        # 在途期间即使以不同大小写/尾斜杠且 forceRefresh=true 再发请求，必须合并到同一次物理调用
        $m2 = $svc2.Submit('e:\mergecase\', $g2, $true, 'T2')
        Assert-Equal $m1.State ([Workbench.Runtime.PathProbeState]::Pending) '首请求 Pending'
        Assert-Equal $m2.State ([Workbench.Runtime.PathProbeState]::Pending) '合并请求 Pending'

        $stub2.Release($pMerge)
        $mergeRes = Wait-UntilResults $svc2 2 1500
        Assert-Equal $mergeRes.Count 2 '合并的两个等待者均收到结果'
        Assert-Equal ($stub2.GetCalls($pMerge)) 1 'in-flight 合并生效：含 forceRefresh 仍仅触发 1 次物理探测'
        Assert-Equal $mergeRes[0].State ([Workbench.Runtime.PathProbeState]::Accessible) '等待者 1 获 Accessible'
        Assert-Equal $mergeRes[1].State ([Workbench.Runtime.PathProbeState]::Accessible) '等待者 2 获 Accessible'

        # 命中 TTL 缓存（不增加物理调用）
        $cachedHit = $svc2.Submit($pMerge, $g2, $false, 'T3')
        Assert-True $cachedHit.FromCache '未过期命中 TTL 缓存'
        Assert-True $cachedHit.IsFinal '命中缓存直接返回终态'
        Assert-Equal ($stub2.GetCalls($pMerge)) 1 '命中缓存未触发额外物理探测'

        # TryGetCachedAccessibleLocalPath 仅放行已知可访问本地路径
        $cachedPath = ''
        Assert-True ($svc2.TryGetCachedAccessibleLocalPath($pMerge, [ref]$cachedPath)) 'TryGetCachedAccessibleLocalPath 命中已缓存本地可访问路径'
        Assert-Equal $cachedPath $pMerge '返回路径一致'

        # 网络路径哪怕可访问，也不应由 TryGetCachedAccessibleLocalPath 放行给浏览对话框初始路径
        $pNetOk = '\\nas\ok'
        $stub2.SetPool($pNetOk, [Workbench.Runtime.PathProbePoolKind]::Network)
        $stub2.SetResult($pNetOk, $true)
        $null = $svc2.Submit($pNetOk, $g2, $true, 'NetOk')
        $netDone = Wait-UntilResults $svc2 1 1500
        Assert-Equal $netDone[0].State ([Workbench.Runtime.PathProbeState]::Accessible) '网络路径可访问探测成功'
        $netCachedPath = ''
        Assert-True (-not $svc2.TryGetCachedAccessibleLocalPath($pNetOk, [ref]$netCachedPath)) '网络路径不会被当作本地安全初始路径返回'

        # forceRefresh=true 绕过 TTL 触发第 2 次物理探测
        $stub2.SetResult($pMerge, $false)
        $forced = $svc2.Submit($pMerge, $g2, $true, 'T4')
        Assert-Equal $forced.State ([Workbench.Runtime.PathProbeState]::Pending) 'forceRefresh 绕过 TTL 发起新探测'
        $forcedRes = Wait-UntilResults $svc2 1 1500
        Assert-Equal $forcedRes[0].State ([Workbench.Runtime.PathProbeState]::Inaccessible) '强刷获得最新状态 Inaccessible'
        Assert-Equal ($stub2.GetCalls($pMerge)) 2 '强刷触发第 2 次物理探测'
        $missCachedPath = ''
        Assert-True (-not $svc2.TryGetCachedAccessibleLocalPath($pMerge, [ref]$missCachedPath)) '不可访问路径不再命中 TryGetCachedAccessibleLocalPath'
    } finally {
        $stub2.ReleaseAll()
        $svc2.Dispose()
        $stub2.Dispose()
    }

    # ==================== 测试 3：Generation 迟到旧结果不覆写新代次缓存 + 取消关闭/托盘恢复后继续可用 ====================
    $stub3 = New-Object PathProbeTestStub
    $svc3 = New-Object Workbench.Runtime.PathProbeService(100, 15000, 2, 4, 8, 8, $stub3.CreateProbeFunc(), $stub3.CreateClassifierFunc())
    try {
        $pLate = '\\smb\late'
        $stub3.SetPool($pLate, [Workbench.Runtime.PathProbePoolKind]::Network)
        $stub3.SetResult($pLate, $false)
        $stub3.Block($pLate)

        $genOld = $svc3.NextGeneration()
        $null = $svc3.Submit($pLate, $genOld, $true, 'OldGen')
        Assert-True ($stub3.WaitEntered($pLate, 1000)) '旧代次进入物理挂起'
        $lateTo = Wait-UntilResults $svc3 1 1000
        Assert-Equal $lateTo[0].State ([Workbench.Runtime.PathProbeState]::Timeout) '旧代次超时结算'

        # 推进到更新代次（模拟刷新/取消关闭后重新访问）
        $genNew = $svc3.NextGeneration()
        # 此时释放迟到的旧代次物理探测，其结果不应污染新代次缓存
        $stub3.Release($pLate)
        [Threading.Thread]::Sleep(120)
        $cachedAfterLate = $null
        Assert-True (-not $svc3.TryGetCachedResult($pLate, [ref]$cachedAfterLate)) '迟到旧代次物理返回不会写入并污染新代次缓存'

        # 模拟取消关闭 / 托盘恢复后（未 Dispose）继续发起新代次探测完全可用
        $stub3.SetResult($pLate, $true)
        $null = $svc3.Submit($pLate, $genNew, $true, 'AfterResume')
        $resumed = Wait-UntilResults $svc3 1 1500
        Assert-Equal $resumed[0].State ([Workbench.Runtime.PathProbeState]::Accessible) '托盘恢复/取消关闭后服务持续可用并返回最新结果'
        Assert-Equal $resumed[0].Generation $genNew '返回结果携带最新代次'
    } finally {
        $stub3.ReleaseAll()
        $svc3.Dispose()
        $stub3.Dispose()
    }

    # ==================== 测试 4：默认路径分类器（UNC / 不存在盘符归网络，系统固定盘归本地） ====================
    $svcDefault = New-Object Workbench.Runtime.PathProbeService
    try {
        Assert-Equal ($svcDefault.ClassifyPath('\\fileserver\logs')) ([Workbench.Runtime.PathProbePoolKind]::Network) 'UNC 路径归入网络池'
        Assert-Equal ($svcDefault.ClassifyPath('//fileserver/logs')) ([Workbench.Runtime.PathProbePoolKind]::Network) '正斜杠 UNC 路径归入网络池'
        Assert-Equal ($svcDefault.ClassifyPath('Q:\DefinitelyMissingDrive')) ([Workbench.Runtime.PathProbePoolKind]::Network) '不存在的盘符不按盘符盲判本地，安全归入网络池'
        $sysRoot = ($env:SystemDrive + '\')
        Assert-Equal ($svcDefault.ClassifyPath($sysRoot)) ([Workbench.Runtime.PathProbePoolKind]::Local) "系统固定盘 $sysRoot 归入本地池"
    } finally {
        $svcDefault.Dispose()
    }

    # ==================== 测试 5：SettingsRootRow INPC 通知与 WPF 绑定自动更新 ====================
    $row = New-Object Workbench.Runtime.SettingsRootRow('C:\Logs')
    Assert-Equal $row.StatusText '检查中…' 'SettingsRootRow 默认状态文案为检查中…'
    $changedProps = New-Object 'System.Collections.Generic.List[string]'
    $row.add_PropertyChanged([System.ComponentModel.PropertyChangedEventHandler]{
        param($s, $e)
        $changedProps.Add([string]$e.PropertyName)
    })

    $tb = New-Object System.Windows.Controls.TextBlock
    $tb.DataContext = $row
    $binding = New-Object System.Windows.Data.Binding('StatusText')
    [void]$tb.SetBinding([System.Windows.Controls.TextBlock]::TextProperty, $binding)
    Assert-Equal $tb.Text '检查中…' 'WPF 绑定初始同步显示检查中…'

    $row.ProbeState = [Workbench.Runtime.PathProbeState]::Accessible
    Assert-Equal $tb.Text '可访问' '修改 ProbeState 后 WPF 绑定自动更新为可访问（无需手工 UpdateTarget）'
    Assert-True ($changedProps -contains 'StatusText') '触发了 StatusText PropertyChanged'

    $countBeforeSame = $changedProps.Count
    $row.ProbeState = [Workbench.Runtime.PathProbeState]::Accessible
    Assert-Equal $changedProps.Count $countBeforeSame '赋相同状态不触发冗余 PropertyChanged'

    $row.ProbeState = [Workbench.Runtime.PathProbeState]::Busy
    Assert-Equal $tb.Text '探测队列繁忙' 'Busy 状态自动同步到 WPF 绑定'
    $row.ProbeState = [Workbench.Runtime.PathProbeState]::Timeout
    Assert-Equal $tb.Text '超时' 'Timeout 状态自动同步到 WPF 绑定'
} catch {
    $failures.Add("EXCEPTION: $($_.Exception.Message) | $($_.ScriptStackTrace)")
}

if ($failures.Count -gt 0) {
    foreach ($f in $failures) { Write-Error $f }
    exit 1
}
Write-Output ("path-probe tests passed ({0} assertions)" -f $passCount)
