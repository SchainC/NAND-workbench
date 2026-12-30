using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Workbench.Core.Contracts;
using Workbench.Core.Runtime;
using Xunit;

namespace Workbench.Tests.Core.M2
{
    [Trait("Category", "Core")]
    public sealed class PathProbeAndLauncherTests : IDisposable
    {
        private readonly string _runDir;

        public PathProbeAndLauncherTests()
        {
            _runDir = Path.Combine(Path.GetTempPath(), "wb-m2-rt-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_runDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_runDir))
            {
                try { Directory.Delete(_runDir, recursive: true); } catch { }
            }
        }

        private static List<PathProbeResult> WaitForResults(PathProbeService service, int expectedCount, int timeoutMs = 4000)
        {
            var all = new List<PathProbeResult>();
            var sw = Stopwatch.StartNew();
            while (all.Count < expectedCount && sw.ElapsedMilliseconds < timeoutMs)
            {
                service.CheckTimeouts();
                var batch = service.DrainResults();
                if (batch.Count > 0)
                {
                    all.AddRange(batch);
                }
                else
                {
                    Thread.Sleep(10);
                }
            }

            return all;
        }

        [Fact]
        public void PathProbe_DualPoolIsolation_LocalSucceedsWhileAllFourNetworkWorkersHang()
        {
            using var hangGate = new ManualResetEventSlim(false);
            using var netStarted = new CountdownEvent(4);

            using var service = new PathProbeService(
                timeoutMs: 5000,
                ttlMs: 15000,
                localWorkers: 2,
                networkWorkers: 4,
                localQueueLimit: 16,
                networkQueueLimit: 16,
                probeFunc: p =>
                {
                    if (p.StartsWith(@"\\hung\", StringComparison.OrdinalIgnoreCase))
                    {
                        netStarted.Signal();
                        hangGate.Wait(TimeSpan.FromSeconds(5));
                        return false;
                    }

                    return p.Equals(@"C:\fast-local", StringComparison.OrdinalIgnoreCase);
                },
                classifier: p => p.StartsWith(@"\\", StringComparison.Ordinal)
                    ? PathProbePoolKind.Network
                    : PathProbePoolKind.Local);

            try
            {
                long gen = service.NextGeneration();
                for (int i = 0; i < 4; i++)
                {
                    var submit = service.Submit($@"\\hung\share{i}", gen, forceRefresh: true, tag: "net");
                    Assert.Equal(PathProbeState.Pending, submit.State);
                    Assert.Equal(PathProbePoolKind.Network, submit.Pool);
                }

                Assert.True(netStarted.Wait(TimeSpan.FromSeconds(3)));
                Assert.Equal(4, service.ActiveNetworkWorkers);

                var sw = Stopwatch.StartNew();
                var localSubmit = service.Submit(@"C:\fast-local", gen, forceRefresh: true, tag: "local");
                Assert.Equal(PathProbePoolKind.Local, localSubmit.Pool);

                var localResults = WaitForResults(service, 1, timeoutMs: 2000);
                sw.Stop();

                Assert.Single(localResults);
                Assert.Equal(PathProbeState.Accessible, localResults[0].State);
                Assert.Equal(PathProbePoolKind.Local, localResults[0].Pool);
                Assert.True(sw.ElapsedMilliseconds < 1500);
            }
            finally
            {
                hangGate.Set();
            }
        }

        [Fact]
        public void PathProbe_InFlightDedupAndSingleTimeoutSettlementWithoutReleasingBusyWorker()
        {
            long clock = 0;
            using var hangGate = new ManualResetEventSlim(false);
            using var started = new ManualResetEventSlim(false);
            int physicalCalls = 0;

            using var service = new PathProbeService(
                timeoutMs: 100,
                ttlMs: 15000,
                localWorkers: 1,
                networkWorkers: 1,
                localQueueLimit: 8,
                networkQueueLimit: 8,
                probeFunc: p =>
                {
                    Interlocked.Increment(ref physicalCalls);
                    started.Set();
                    hangGate.Wait(TimeSpan.FromSeconds(5));
                    return true;
                },
                classifier: _ => PathProbePoolKind.Network,
                clockMs: () => Interlocked.Read(ref clock));

            try
            {
                long gen = service.NextGeneration();
                var r1 = service.Submit(@"\\slow\a", gen, forceRefresh: false, tag: "w1");
                var r2 = service.Submit(@"\\slow\a\", gen, forceRefresh: false, tag: "w2");
                Assert.Equal(PathProbeState.Pending, r1.State);
                Assert.Equal(PathProbeState.Pending, r2.State);
                Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
                Assert.Equal(1, Volatile.Read(ref physicalCalls));

                // Advance fake clock past timeout and settle once.
                Interlocked.Exchange(ref clock, 150);
                service.CheckTimeouts();
                service.CheckTimeouts();
                var timeouts = service.DrainResults();

                Assert.Equal(2, timeouts.Count);
                Assert.All(timeouts, r => Assert.Equal(PathProbeState.Timeout, r.State));
                // Busy worker quota is NOT prematurely released.
                Assert.Equal(1, service.ActiveNetworkWorkers);

                // Release hung call -> no duplicate settlement and no cache pollution from timed-out probe.
                hangGate.Set();
                Thread.Sleep(80);
                Assert.Empty(service.DrainResults());
                Assert.False(service.TryGetCachedResult(@"\\slow\a", out _));
            }
            finally
            {
                hangGate.Set();
            }
        }

        [Fact]
        public void PathProbe_QueueFullReturnsBusyAndTtlCacheForceRefreshWork()
        {
            long clock = 100;
            using var gate = new ManualResetEventSlim(false);
            using var started = new ManualResetEventSlim(false);
            int calls = 0;

            using var service = new PathProbeService(
                timeoutMs: 5000,
                ttlMs: 1000,
                localWorkers: 1,
                networkWorkers: 1,
                localQueueLimit: 1,
                networkQueueLimit: 1,
                probeFunc: p =>
                {
                    int n = Interlocked.Increment(ref calls);
                    if (p == @"\\q\1")
                    {
                        started.Set();
                        gate.Wait(TimeSpan.FromSeconds(5));
                    }

                    return n > 0;
                },
                classifier: _ => PathProbePoolKind.Network,
                clockMs: () => Interlocked.Read(ref clock));

            try
            {
                long g = service.NextGeneration();
                Assert.Equal(PathProbeState.Pending, service.Submit(@"\\q\1", g, true, "t1").State);
                Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
                Assert.Equal(PathProbeState.Pending, service.Submit(@"\\q\2", g, true, "t2").State);
                PathProbeResult busy = service.Submit(@"\\q\3", g, true, "t3");
                Assert.Equal(PathProbeState.Busy, busy.State);
                Assert.True(busy.IsFinal);
                Assert.Equal(PathProbeText.Busy, busy.StatusText);

                gate.Set();
                Assert.Equal(2, WaitForResults(service, 2).Count);

                // Cache hit within TTL.
                PathProbeResult cached = service.Submit(@"\\q\2", g, forceRefresh: false, tag: "hit");
                Assert.True(cached.FromCache);
                Assert.Equal(PathProbeState.Accessible, cached.State);
                Assert.False(service.IsCacheExpired(@"\\q\2"));

                // Force refresh bypasses cache.
                Assert.Equal(PathProbeState.Pending, service.Submit(@"\\q\2", service.NextGeneration(), forceRefresh: true, tag: "force").State);
                Assert.Single(WaitForResults(service, 1));

                // TTL expiry.
                Interlocked.Exchange(ref clock, 1200);
                Assert.True(service.IsCacheExpired(@"\\q\2"));
            }
            finally
            {
                gate.Set();
            }
        }

        [Fact]
        public void PathProbe_LateResultDoesNotOverwriteNewerCacheAndAppliesToSettingsRootRow()
        {
            long clock = 0;
            using var slowStarted = new ManualResetEventSlim(false);
            using var releaseSlow = new ManualResetEventSlim(false);
            int attempt = 0;

            using var service = new PathProbeService(
                timeoutMs: 5000,
                ttlMs: 10000,
                localWorkers: 2,
                networkWorkers: 2,
                localQueueLimit: 8,
                networkQueueLimit: 8,
                probeFunc: _ =>
                {
                    int n = Interlocked.Increment(ref attempt);
                    if (n == 1)
                    {
                        slowStarted.Set();
                        releaseSlow.Wait(TimeSpan.FromSeconds(5));
                        return false; // stale inaccessible
                    }

                    return true; // fresh accessible
                },
                classifier: _ => PathProbePoolKind.Local,
                clockMs: () => Interlocked.Read(ref clock));

            try
            {
                long g1 = service.NextGeneration();
                service.Submit(@"C:\target", g1, forceRefresh: true, tag: "old");
                Assert.True(slowStarted.Wait(TimeSpan.FromSeconds(2)));

                // Invalidate so the late g1 result cannot overwrite cache after completion.
                service.InvalidateCache(@"C:\target");
                releaseSlow.Set();
                var oldRes = WaitForResults(service, 1);
                Assert.Single(oldRes);
                Assert.Equal(PathProbeState.Inaccessible, oldRes[0].State);
                Assert.False(service.TryGetCachedResult(@"C:\target", out _));

                // New generation writes fresh accessible entry.
                long g2 = service.NextGeneration();
                service.Submit(@"C:\target\", g2, forceRefresh: true, tag: "new");
                var newRes = WaitForResults(service, 1);
                Assert.Single(newRes);
                Assert.Equal(PathProbeState.Accessible, newRes[0].State);

                Assert.True(service.TryGetCachedAccessibleLocalPath(@"C:\target", out string cachedPath));
                Assert.Equal(@"C:\target", cachedPath);

                var row = new SettingsRootRow(@"C:\target\");
                Assert.False(row.ApplyResult(oldRes[0], expectedGeneration: g2));
                Assert.Equal(PathProbeState.Pending, row.ProbeState);
                Assert.True(row.ApplyResult(newRes[0], expectedGeneration: g2));
                Assert.Equal(PathProbeState.Accessible, row.ProbeState);
                Assert.Equal(PathProbeText.Accessible, row.StatusText);

                // Changing path resets row back to Pending.
                row.Path = @"D:\other";
                Assert.Equal(PathProbeState.Pending, row.ProbeState);
            }
            finally
            {
                releaseSlow.Set();
            }
        }

        [Fact]
        public void ShellFolderLauncher_HandlesDriveRootSubdirQuotingMissingDirNullProcessAndDispose()
        {
            var captured = new List<ProcessStartInfo>();
            using var launcher = new ShellFolderLauncher(psi =>
            {
                captured.Add(psi);
                return null;
            });

            string subDir = Path.Combine(_runDir, "sub folder");
            Directory.CreateDirectory(subDir);
            string driveRoot = Path.GetPathRoot(subDir)!;
            string missingDir = Path.Combine(_runDir, "does-not-exist");

            Assert.True(launcher.TryOpen(driveRoot, create: false));
            Assert.True(launcher.TryOpen(subDir + @"\", create: false));
            Assert.True(launcher.TryOpen(missingDir, create: false));

            var sw = Stopwatch.StartNew();
            var errors = new List<string>();
            while ((captured.Count < 2 || errors.Count == 0) && sw.ElapsedMilliseconds < 3000)
            {
                errors.AddRange(launcher.DrainErrors());
                if (captured.Count < 2 || errors.Count == 0)
                {
                    Thread.Sleep(15);
                }
            }
            errors.AddRange(launcher.DrainErrors());

            Assert.Equal(2, captured.Count);
            Assert.Equal("explorer.exe", captured[0].FileName);
            Assert.Equal(driveRoot, captured[0].Arguments);
            Assert.Equal("\"" + subDir.TrimEnd('\\', '/') + "\"", captured[1].Arguments);
            Assert.Single(errors);
            Assert.Contains("目录不存在", errors[0]);

            launcher.Dispose();
            launcher.Dispose(); // idempotent
            Assert.False(launcher.TryOpen(subDir, create: false));
        }
    }
}
