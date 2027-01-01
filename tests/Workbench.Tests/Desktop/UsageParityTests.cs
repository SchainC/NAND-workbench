using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Core.Usage.Storage;
using Workbench.Desktop.Features.Usage;
using Workbench.Desktop.Shell;
using Xunit;

namespace Workbench.Tests.Desktop;

[Trait("Category", "UI")]
public sealed class UsageParityTests
{
    [Fact]
    public void ClaudeSettingsWaitForSavedValuesAndCommitEachChangedRootOnce()
    {
        StaRunner.Run(() =>
        {
            string stateDir = StaRunner.NewTempStateDir();
            using var store = new DelayedSettingsStore();
            store.Inner.Settings = new UsageSettingsData
                { Root = "旧目录", AutoTrae = false, RefreshOnVisible = false };
            var scanner = new M4ClaudeScanner();
            using var view = CreateView(store, scanner, new M4TraeCredentials(), new M4TraeSync(), stateDir);
            var host = new Window { Content = view, Width = 950, Height = 590, ShowInTaskbar = false };
            try
            {
                host.Show();
                WaitUntil(() => store.SettingsReadStarted);
                Click(view, "UsageSettings");
                TextBox root = Find<TextBox>(view, "RootPath");
                CheckBox auto = Find<CheckBox>(view, "AutoTrae");
                Assert.False(root.IsEnabled);
                Assert.False(auto.IsEnabled);
                Click(view, "UsageSettingsSave");
                Assert.Equal("旧目录", store.Inner.Settings.Root);
                Assert.False(store.Inner.Settings.AutoTrae);
                Assert.Equal(0, store.SaveCalls);

                store.AllowRead();
                WaitUntil(() => root.IsEnabled);
                Assert.Equal("旧目录", root.Text);
                Assert.False(auto.IsChecked);

                root.Text = "  新目录一  ";
                var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(root), 0, Key.Enter)
                {
                    RoutedEvent = Keyboard.KeyDownEvent
                };
                root.RaiseEvent(enter);
                Assert.True(enter.Handled);
                Assert.Equal("新目录一", store.Inner.Settings.Root);
                WaitUntil(() => scanner.Scans == 1);
                Assert.Equal("新目录一", scanner.LastRoot);

                root.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                Assert.Equal(1, store.SaveCalls);

                root.Text = "新目录二";
                root.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                WaitUntil(() => scanner.Scans == 2);
                Assert.Equal("新目录二", store.Inner.Settings.Root);
                Assert.Equal("新目录二", scanner.LastRoot);

                root.Text = "新目录三";
                Click(view, "UsageSettingsClose");
                WaitUntil(() => scanner.Scans == 3);
                Click(view, "UsageSettings");
                Assert.Equal("新目录三", root.Text);
                Assert.Equal("新目录三", scanner.LastRoot);
                Assert.Equal(3, store.SaveCalls);
                Assert.False(store.Inner.Settings.AutoTrae);
            }
            finally
            {
                store.AllowRead();
                host.Close();
                if (Directory.Exists(stateDir)) Directory.Delete(stateDir, recursive: true);
            }
        });
    }

    [Fact]
    public void SearchClearRestoresUnfilteredFirstPage()
    {
        StaRunner.Run(() =>
        {
            var store = new M4UsageStore();
            using var view = CreateView(store, new M4ClaudeScanner(), new M4TraeCredentials(),
                new M4TraeSync(), StaRunner.NewTempStateDir());
            view.SetPageVisible(true);
            WaitUntil(() => view.HasLoadedOnce && !view.IsQueryLoading);

            TextBox search = Find<TextBox>(view, "UsageSearch");
            Button clear = Find<Button>(view, "UsageSearchClear");
            Assert.Equal(Visibility.Collapsed, clear.Visibility);
            search.Text = "claude-a";
            WaitUntil(() => !view.IsQueryLoading);
            Assert.All(view.ViewModel.DetailRows, row => Assert.Equal("claude-a", row.Model));
            Assert.Equal(Visibility.Visible, clear.Visibility);

            Click(view, "UsagePageNext");
            WaitUntil(() => !view.IsQueryLoading);
            Assert.Equal(2, store.Queries.Last().Page);

            Click(view, "UsageSearchClear");
            WaitUntil(() => !view.IsQueryLoading);
            Assert.Empty(search.Text);
            Assert.Equal(Visibility.Collapsed, clear.Visibility);
            UsageQueryRequest query = store.Queries.Last();
            Assert.True(string.IsNullOrEmpty(query.Search));
            Assert.Equal(1, query.Page);
            Assert.Contains(view.ViewModel.DetailRows, row => row.Model == "claude-b");
        });
    }

    [Fact]
    public void AutomaticTraeSkipsUnreadableAndDisabledSettingsThenChecksOnNextTick()
    {
        StaRunner.Run(() =>
        {
            string stateDir = StaRunner.NewTempStateDir();
            string usageDir = Path.Combine(stateDir, "usage");
            Directory.CreateDirectory(usageDir);
            string settingsPath = Path.Combine(usageDir, "settings.json");
            var store = new UsageStore();
            var credentials = new M4TraeCredentials();
            credentials.SaveCredentials(Path.Combine(usageDir, "usage.db"), "usage@example.test", "fixture");
            var sync = new M4TraeSync();
            try
            {
                File.WriteAllText(settingsPath, "{", new UTF8Encoding(false));
                using var automatic = new UsageTraeAutoCheck(store, credentials, sync, stateDir,
                    StaRunner.Dispatcher, interval: TimeSpan.FromMilliseconds(40));
                automatic.Start();
                StaRunner.Pump(150);
                Assert.Empty(sync.Calls);

                using (var locked = new FileStream(settingsPath, FileMode.Open, FileAccess.Write, FileShare.None))
                {
                    WriteLockedSettings(locked, enabled: true);
                    StaRunner.Pump(150);
                    Assert.Empty(sync.Calls);
                    WriteLockedSettings(locked, enabled: false);
                }

                StaRunner.Pump(150);
                Assert.Empty(sync.Calls);
                store.SaveSettings(settingsPath, new UsageSettingsData { AutoTrae = true });

                WaitUntil(() => sync.Calls.Count >= 1);
                Assert.All(sync.Calls, call => Assert.True(call.IsAutomatic && call.IsApi));
                automatic.Dispose();
                int count = sync.Calls.Count;
                StaRunner.Pump(150);
                Assert.Equal(count, sync.Calls.Count);
            }
            finally
            {
                Directory.Delete(stateDir, recursive: true);
            }
        });
    }

    [Fact]
    public void ManualTraeWaitsForAutomaticAndPublishesNewerResult()
    {
        StaRunner.Run(() =>
        {
            string stateDir = StaRunner.NewTempStateDir();
            var store = new M4UsageStore { Settings = new UsageSettingsData { AutoTrae = true, RefreshOnVisible = false } };
            var credentials = new M4TraeCredentials();
            credentials.SaveCredentials(Path.Combine(stateDir, "usage", "usage.db"), "usage@example.test", "fixture");
            var pending = new TaskCompletionSource<TraeSyncResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sync = new M4TraeSync
            {
                Run = call => call.IsAutomatic
                    ? pending.Task
                    : Task.FromResult(new TraeSyncResult { Downloaded = false, RowCount = 13 })
            };
            using var automatic = new UsageTraeAutoCheck(store, credentials, sync, stateDir, StaRunner.Dispatcher);
            using var view = CreateView(store, new M4ClaudeScanner(), credentials, sync, stateDir, automatic);
            view.SetPageVisible(true);
            Find<RadioButton>(view, "UsageAppTrae").IsChecked = true;
            WaitUntil(() => view.HasLoadedOnce && !view.IsQueryLoading);
            automatic.Start();
            WaitUntil(() => sync.Calls.Count == 1);

            view.TriggerManualRefresh();
            Assert.Single(sync.Calls);
            pending.SetResult(new TraeSyncResult { Downloaded = true, RowCount = 3 });

            WaitUntil(() => sync.Calls.Count == 2 && !view.IsQueryLoading);
            Assert.True(sync.Calls[0].IsAutomatic);
            Assert.False(sync.Calls[1].IsAutomatic);
            Assert.Equal("13", Find<TextBlock>(view, "TraeRows").Text);
            Assert.Equal("TRAE 用量已检查，数据无变化。", Find<TextBlock>(view, "UsageStatus").Text);
        });
    }

    [Fact]
    public void FailedAutomaticApiCheckCanRetryThroughTheSameRoute()
    {
        StaRunner.Run(() =>
        {
            string stateDir = StaRunner.NewTempStateDir();
            var store = new M4UsageStore { Settings = new UsageSettingsData { AutoTrae = true, RefreshOnVisible = false } };
            var credentials = new M4TraeCredentials();
            credentials.SaveCredentials(Path.Combine(stateDir, "usage", "usage.db"), "usage@example.test", "fixture");
            var sync = new M4TraeSync
            {
                Run = call => call.IsAutomatic
                    ? Task.FromException<TraeSyncResult>(new IOException("simulated offline"))
                    : Task.FromResult(new TraeSyncResult { Downloaded = true })
            };
            using var automatic = new UsageTraeAutoCheck(store, credentials, sync, stateDir, StaRunner.Dispatcher);
            using var view = CreateView(store, new M4ClaudeScanner(), credentials, sync, stateDir, automatic);
            view.SetPageVisible(true);
            Find<RadioButton>(view, "UsageAppTrae").IsChecked = true;
            WaitUntil(() => view.HasLoadedOnce && !view.IsQueryLoading);

            automatic.Start();
            WaitUntil(() => Find<TextBlock>(view, "UsageStatus").Text == "无法完成 TRAE 同步，请检查网络后重试。");
            view.TriggerManualRefresh();
            Assert.Equal("重试", Find<Button>(view, "TraeNext").Content);
            Click(view, "TraeNext");

            WaitUntil(() => sync.Calls.Count == 2 && !view.IsQueryLoading);
            Assert.All(sync.Calls, call => Assert.True(call.IsApi));
            Assert.False(sync.Calls[1].IsAutomatic);
            Assert.Equal("TRAE 用量已同步。", Find<TextBlock>(view, "UsageStatus").Text);
        });
    }

    private static void WriteLockedSettings(FileStream stream, bool enabled)
    {
        byte[] data = Encoding.UTF8.GetBytes(enabled ? """{"AutoTrae":true}""" : """{"AutoTrae":false}""");
        stream.SetLength(0);
        stream.Write(data);
        stream.Flush();
    }

    private static UsageView CreateView(IUsageStore store, M4ClaudeScanner scanner, M4TraeCredentials credentials,
        M4TraeSync sync, string stateDir, UsageTraeAutoCheck? automatic = null)
    {
        ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
        return new UsageView(store, scanner, credentials, sync, new M4UsagePresentation(), stateDir,
            new M4UsageDialogs(), isAutomatedRun: true, traeAutoCheck: automatic);
    }

    private static void WaitUntil(Func<bool> complete)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!complete())
        {
            Assert.True(DateTime.UtcNow < deadline, "Usage operation did not finish within 10 seconds.");
            StaRunner.Pump(15);
        }
    }

    private static T Find<T>(FrameworkElement view, string name) where T : FrameworkElement =>
        Assert.IsType<T>(view.FindName(name));

    private static void Click(FrameworkElement view, string name) =>
        Find<Button>(view, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private sealed class DelayedSettingsStore : IUsageStore, IDisposable
    {
        private readonly ManualResetEventSlim _allowRead = new(false);
        private int _reads;
        internal M4UsageStore Inner { get; } = new();
        internal bool SettingsReadStarted => Volatile.Read(ref _reads) > 0;
        internal int SaveCalls { get; private set; }
        internal void AllowRead() => _allowRead.Set();

        public UsageSettingsData LoadSettings(string settingsPath)
        {
            Interlocked.Increment(ref _reads);
            Assert.True(_allowRead.Wait(TimeSpan.FromSeconds(15)));
            return Inner.LoadSettings(settingsPath);
        }

        public void SaveSettings(string settingsPath, UsageSettingsData settings)
        {
            SaveCalls++;
            Inner.SaveSettings(settingsPath, settings);
        }

        public void InitializeDb(string dbPath) => Inner.InitializeDb(dbPath);
        public void SaveClaudeScan(string dbPath, IReadOnlyList<UsageEventRecord> rows, IReadOnlyDictionary<string, UsageCursorState> cursors) =>
            Inner.SaveClaudeScan(dbPath, rows, cursors);
        public Dictionary<string, UsageCursorState> GetCursors(string dbPath) => Inner.GetCursors(dbPath);
        public Dictionary<string, UsagePricingEntry> LoadPricing(string? pricingPath = null) => Inner.LoadPricing(pricingPath);
        public UsageViewData GetClaudeView(string dbPath, UsageQueryRequest query, DateTimeOffset now) => Inner.GetClaudeView(dbPath, query, now);
        public void SaveTraeSnapshot(string dbPath, TraeQuotaSnapshot snapshot) => Inner.SaveTraeSnapshot(dbPath, snapshot);
        public TraeQuotaSnapshot? GetLatestTraeSnapshot(string dbPath) => Inner.GetLatestTraeSnapshot(dbPath);
        public TraeReportPayload? GetTraeReport(string dbPath) => Inner.GetTraeReport(dbPath);
        public void SaveTraeReport(string dbPath, TraeReportPayload report, bool skipSnapshot = false) => Inner.SaveTraeReport(dbPath, report, skipSnapshot);
        public UsageViewData GetTraeView(string dbPath, UsageQueryRequest query, DateTimeOffset now) => Inner.GetTraeView(dbPath, query, now);
        public TraeReportPayload ReadTraeWorkbook(string xlsxPath) => Inner.ReadTraeWorkbook(xlsxPath);
        public void Dispose() => _allowRead.Dispose();
    }
}
