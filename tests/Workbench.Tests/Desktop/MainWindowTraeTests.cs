using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Desktop.Features.Usage;
using Workbench.Desktop.Shell;
using Xunit;

namespace Workbench.Tests.Desktop;

[Trait("Category", "UI")]
public sealed class MainWindowTraeTests
{
    [Fact]
    public void OverviewCanCheckTraeWithoutLoadingUsageAndExitCancelsTheSharedCheck()
    {
        StaRunner.Run(() =>
        {
            string dir = StaRunner.NewTempStateDir();
            var credentials = new M4TraeCredentials();
            credentials.SaveCredentials(Path.Combine(dir, "usage", "usage.db"), "test@example.test", "fake");
            var store = new M4UsageStore { Settings = new UsageSettingsData { AutoTrae = true, RefreshOnVisible = false } };
            var scanner = new M4ClaudeScanner();
            var pending = new TaskCompletionSource<TraeSyncResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = new TaskCompletionSource<M4TraeSync.Call>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sync = new M4TraeSync
            {
                Run = call =>
                {
                    running.TrySetResult(call);
                    return pending.Task;
                }
            };
            using var services = new WorkbenchServices(
                new FakePreferencesStore(stateDir: dir), new FakeLinkStore(dir, seedSamples: false),
                new FakeLinkUrlValidator(), new FakeLinkLauncher(), new FakeLinkLayoutPlanner(), new FakeTaskRowSync(),
                taskCoordinator: M2TestFactories.CreateRealCoordinator(), usageStore: store, claudeUsageScanner: scanner,
                traeCredentialStore: credentials, traeSyncService: sync, usagePresentationEngine: new M4UsagePresentation());
            var window = new MainWindow(services) { NoTray = true };
            try
            {
                window.Show();
                StaRunner.PumpLayout();
                Assert.Empty(sync.Calls);
                // Shells without App skip production startup. Start the same scheduler with a short delay.
                window.TraeAutoCheck.Start(TimeSpan.FromMilliseconds(10));
                window.HideToTray();
                WaitUntil(() => running.Task.IsCompleted);
                Assert.Equal(WorkbenchPageId.Overview, window.CurrentPageId);
                Assert.True(window.UiTimerPaused);
                Assert.False(window.PageCache.ContainsKey(WorkbenchPageId.Usage));
                Assert.Empty(store.Queries);
                Assert.Equal(0, scanner.Scans);
                var first = Assert.Single(sync.Calls);
                Assert.True(first.IsApi && first.IsAutomatic && !first.IsInteractive);

                window.RestoreFromTray();
                window.NavigateTo(WorkbenchPageId.Usage);
                var page = Assert.IsType<UsageView>(window.ActivePageView);
                WaitUntil(() => page.HasLoadedOnce && !page.IsQueryLoading);
                Assert.True(window.TryHandleShortcut(Key.F5, ModifierKeys.None));
                window.NavigateTo(WorkbenchPageId.Overview);
                StaRunner.PumpLayout();
                Assert.Single(sync.Calls);
                Assert.False(first.Cancellation.IsCancellationRequested);
            }
            finally
            {
                window.ForceClose();
                pending.TrySetCanceled();
                StaRunner.PumpLayout();
            }
            Assert.False(window.HasActiveBackgroundTimers);
            Assert.True(Assert.Single(sync.Calls).Cancellation.IsCancellationRequested);
        });
    }

    private static void WaitUntil(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition() && elapsed.Elapsed < TimeSpan.FromSeconds(5)) StaRunner.Pump(15);
        Assert.True(condition());
    }
}
