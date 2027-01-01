using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Features.Usage;
using Workbench.Desktop.Features.UsedBlocks;
using Workbench.Desktop.Shell;
using Xunit;

namespace Workbench.Tests.Desktop;

[Trait("Category", "UI")]
public sealed class M4UsageTests
{
    [Fact]
    public void InitialLoadQueriesTodayWithoutScanningOrBuildingHeatmap()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            Assert.Equal(0, page.Store.TotalCalls);
            Assert.Empty(page.Store.Queries);

            page.LoadInitial();

            Assert.Equal(UsageAppNames.All, page.Store.Queries.Single().App);
            Assert.Equal(UsageRangeNames.Today, page.Store.Queries.Single().Range);
            Assert.Equal(1, page.Store.InitializeDbCalls);
            Assert.Equal(1, page.Store.LoadSettingsCalls);
            Assert.Equal(0, page.Scanner.Scans);
            Assert.Empty(page.Sync.Calls);
            Assert.Equal(0, page.Presentation.HeatmapBuilds);
            Assert.Empty(page.Get<Grid>("UsageHeatmapDays").Children);
            Assert.Equal("同步或手工录入后显示", page.Get<TextBlock>("UsageQuotaSummary").Text);
            Assert.Equal(Visibility.Collapsed, page.Get<UniformGrid>("UsageMetricMore").Visibility);

            page.Get<ToggleButton>("UsageMetricMoreToggle").IsChecked = true;
            Assert.Equal(Visibility.Visible, page.Get<UniformGrid>("UsageMetricMore").Visibility);
            Assert.Equal("12", page.Get<TextBlock>("UsageSubInput").Text);
        });
    }

    [Fact]
    public void ConstructorMakesZeroStoreCallsAndSpawnsZeroThreads()
    {
        StaRunner.Run(() =>
        {
            ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            using (var warmup = new Page())
            {
                Assert.Equal(0, warmup.Store.TotalCalls);
            }
            StaRunner.Pump(30);
            GC.Collect();
            StaRunner.Pump(30);

            int threadsBefore = Process.GetCurrentProcess().Threads.Count;
            var stores = new List<M4UsageStore>();
            var views = new List<UsageView>();
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    var store = new M4UsageStore();
                    stores.Add(store);
                    views.Add(new UsageView(store, new M4ClaudeScanner(), new M4TraeCredentials(),
                        new M4TraeSync(), new M4UsagePresentation(), StaRunner.NewTempStateDir(),
                        new M4UsageDialogs(), isAutomatedRun: true));
                }

                int threadsAfter = Process.GetCurrentProcess().Threads.Count;
                Assert.True(threadsAfter <= threadsBefore,
                    $"UsageView ctor spawned threads: before={threadsBefore}, after={threadsAfter}");
                Assert.All(stores, store =>
                {
                    Assert.Equal(0, store.TotalCalls);
                    Assert.Equal(0, store.InitializeDbCalls);
                    Assert.Equal(0, store.LoadSettingsCalls);
                    Assert.Empty(store.Queries);
                });
            }
            finally
            {
                foreach (UsageView view in views) view.Dispose();
            }
        });
    }

    [Fact]
    public void HeatmapReuses371ButtonsAndThemePreservesGridSource()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            page.LoadInitial();
            DataGrid grid = page.Get<DataGrid>("UsageGrid");
            object rows = grid.ItemsSource;
            page.Click("UsageRangeHeatmap");
            PumpUntil(() => page.Get<Grid>("UsageHeatmapDays").Children.Count == 371 && !page.View.IsQueryLoading);
            Grid heatmap = page.Get<Grid>("UsageHeatmapDays");
            Assert.Equal(371, heatmap.Children.Count);
            Assert.Equal(53, heatmap.ColumnDefinitions.Count);
            Assert.Equal(7, heatmap.RowDefinitions.Count);
            Assert.Single(page.Get<Grid>("UsageHeatmapMonths").Children);
            Button first = Assert.IsType<Button>(heatmap.Children[0]);
            Assert.Equal(Visibility.Visible, page.Get<TextBlock>("UsageHeatmapUnknown").Visibility);

            int qBefore = page.Store.Queries.Count;
            RaiseClick(first);
            PumpUntil(() => page.Store.Queries.Count > qBefore && !page.View.IsQueryLoading);
            Assert.Equal(M4UsagePresentation.HeatmapStart, page.Store.Queries.Last().SelectionStart);
            Assert.Equal(M4UsagePresentation.HeatmapStart, page.Store.Queries.Last().SelectionEnd);
            var select = typeof(UsageView).GetMethod("SelectHeatmapDay", BindingFlags.NonPublic | BindingFlags.Instance)!;
            DateTime earlier = M4UsagePresentation.HeatmapStart.AddDays(12);
            qBefore = page.Store.Queries.Count;
            select.Invoke(page.View, new object[] { earlier, true });
            PumpUntil(() => page.Store.Queries.Count > qBefore && !page.View.IsQueryLoading);
            Assert.Equal(M4UsagePresentation.HeatmapStart, page.Store.Queries.Last().SelectionStart);
            Assert.Equal(earlier, page.Store.Queries.Last().SelectionEnd);
            qBefore = page.Store.Queries.Count;
            page.Click("UsageHeatmapClear");
            PumpUntil(() => page.Store.Queries.Count > qBefore && !page.View.IsQueryLoading);
            Assert.Null(page.Store.Queries.Last().SelectionStart);
            Assert.Null(page.Store.Queries.Last().SelectionEnd);

            page.Get<RadioButton>("UsageAppTrae").IsChecked = true;
            PumpUntil(() => !first.IsEnabled && !page.View.IsQueryLoading);
            Assert.Same(first, heatmap.Children[0]);
            Assert.False(first.IsEnabled);
            Assert.True(ToolTipService.GetShowOnDisabled(first));
            Assert.Contains("近 30 天", Assert.IsType<string>(first.ToolTip));
            int queryCount = page.Store.Queries.Count;
            Color light = Assert.IsType<SolidColorBrush>(page.View.Background).Color;
            Color unknown = Assert.IsType<SolidColorBrush>(page.Get<TextBlock>("UsageHeatmapUnknown").Foreground).Color;
            page.View.ApplyTheme(WorkbenchTheme.Dark);
            Assert.NotEqual(light, Assert.IsType<SolidColorBrush>(page.View.Background).Color);
            Assert.NotEqual(unknown, Assert.IsType<SolidColorBrush>(page.Get<TextBlock>("UsageHeatmapUnknown").Foreground).Color);
            Assert.Same(rows, grid.ItemsSource);
            Assert.Same(first, heatmap.Children[0]);
            page.View.ApplyTheme(WorkbenchTheme.Light);
            Assert.Equal(light, Assert.IsType<SolidColorBrush>(page.View.Background).Color);
            Assert.Same(rows, grid.ItemsSource);
            Assert.Same(first, heatmap.Children[0]);
            Assert.Equal(queryCount, page.Store.Queries.Count);

            qBefore = page.Store.Queries.Count;
            page.Click("UsageRangeToday");
            PumpUntil(() => page.Store.Queries.Count > qBefore && !page.View.IsQueryLoading);
            qBefore = page.Store.Queries.Count;
            page.Click("UsageRangeHeatmap");
            PumpUntil(() => page.Store.Queries.Count > qBefore && !page.View.IsQueryLoading);
            Assert.Same(first, heatmap.Children[0]);
            Assert.Equal(371, heatmap.Children.Count);
        });
    }

    [Fact]
    public void ChartUsesPresentationForAllMetricsInClaudeAndTrae()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            page.LoadInitial();
            foreach (string app in new[] { "claude", "trae" })
            {
                page.Get<RadioButton>(app == "claude" ? "UsageAppClaude" : "UsageAppTrae").IsChecked = true;
                PumpUntil(() => page.Store.Queries.LastOrDefault()?.App == app && !page.View.IsQueryLoading);
                foreach ((string control, string metric) in new[]
                {
                    ("UsageKpiTokens", "tokens"), ("UsageKpiCost", "cost"), ("UsageKpiRequests", "requests"), ("UsageKpiCache", "hitRate")
                })
                {
                    page.Get<RadioButton>(control).IsChecked = true;
                    Assert.Equal(3, page.Get<Grid>("UsageChartAxis").Children.Count);
                    var bar = Assert.IsType<Grid>(Assert.Single(page.Get<UniformGrid>("UsageChartPlot").Children));
                    Assert.Equal($"{app}/{metric} 12-01", bar.ToolTip);
                    Assert.Equal(metric == "hitRate" ? 29 : 87, Assert.IsType<Border>(bar.Children[0]).Height);
                    Assert.Equal($"{app}/{metric}", page.Get<TextBlock>("UsageChartTitle").Text);
                }
            }
            Assert.Empty(page.Get<Grid>("UsageHeatmapDays").Children);
        });
    }

    [Fact]
    public void FilterColumnsAndDetailUseStableSourcesAndOnePageScroller()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            Window host = page.Show();
            page.LoadInitial();
            DataGrid grid = page.Get<DataGrid>("UsageGrid");
            ScrollViewer scroll = page.Get<ScrollViewer>("UsageBody");
            Assert.Equal(ScrollBarVisibility.Disabled, ScrollViewer.GetVerticalScrollBarVisibility(grid));
            Assert.Equal(20, grid.Items.Count);
            Assert.Equal("46", page.Get<TextBlock>("UsageTabRowsCount").Text);
            Assert.Equal("2", page.Get<TextBlock>("UsageTabModelsCount").Text);

            var columns = page.Get<StackPanel>("UsageColumnOptions").Children.OfType<CheckBox>().ToArray();
            Assert.Equal(8, columns.Length);
            CheckBox cacheWrite = Assert.Single(columns, item => Equals(item.Tag, "CacheWrite"));
            CheckBox hitRate = Assert.Single(columns, item => Equals(item.Tag, "CacheHitRate"));
            Assert.False(cacheWrite.IsChecked);
            Assert.False(hitRate.IsChecked);
            var write = Assert.Single(grid.Columns.OfType<DataGridTextColumn>(),
                column => (column.Binding as System.Windows.Data.Binding)?.Path.Path == "CacheWriteText");
            Assert.Equal(Visibility.Collapsed, write.Visibility);
            cacheWrite.IsChecked = true;
            Assert.Equal(Visibility.Visible, write.Visibility);
            page.Click("UsageColumnsReset");
            Assert.Equal(Visibility.Collapsed, write.Visibility);

            scroll.ScrollToEnd();
            StaRunner.PumpLayout();
            Assert.True(scroll.VerticalOffset > 0);
            Assert.Equal(Visibility.Visible, page.Get<Button>("UsageScrollTop").Visibility);
            page.Click("UsagePageNext");
            PumpUntil(() => page.Store.Queries.LastOrDefault()?.Page == 2 && !page.View.IsQueryLoading);
            StaRunner.PumpLayout();
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal(2, page.Store.Queries.Last().Page);
            Assert.Equal("2", page.Get<TextBox>("UsagePageInput").Text);
            Assert.Equal("/ 3", page.Get<TextBlock>("UsagePageTotalPages").Text);

            scroll.ScrollToEnd();
            StaRunner.PumpLayout();
            page.Click("UsageScrollTop");
            StaRunner.PumpLayout();
            Assert.Equal(0, scroll.VerticalOffset);
            Assert.Equal(Visibility.Collapsed, page.Get<Button>("UsageScrollTop").Visibility);

            grid.SelectedIndex = 0;
            Assert.Equal(Visibility.Visible, page.Get<Grid>("UsageDetailOverlay").Visibility);
            Assert.Contains(page.Get<StackPanel>("UsageDetailFields").Children.OfType<TextBlock>(), item => item.Text == "明细分项");
            PressEscape(page.View, host);
            Assert.Equal(Visibility.Collapsed, page.Get<Grid>("UsageDetailOverlay").Visibility);
            Assert.Null(grid.SelectedItem);

            object detailSource = grid.ItemsSource;
            page.Get<RadioButton>("UsageTabModels").IsChecked = true;
            Assert.Same(page.View.ViewModel.ModelRows, grid.ItemsSource);
            Assert.Equal(2, grid.Items.Count);
            page.Get<RadioButton>("UsageTabRows").IsChecked = true;
            Assert.Same(detailSource, grid.ItemsSource);

            page.Click("UsageModel");
            var model = Assert.Single(page.Get<StackPanel>("UsageModelOptions").Children.OfType<Button>(),
                item => Equals(item.Tag, "claude-a"));
            RaiseClick(model);
            PumpUntil(() => page.Store.Queries.LastOrDefault()?.Model == "claude-a" && !page.View.IsQueryLoading);
            Assert.Equal("claude-a", page.Store.Queries.Last().Model);
            Assert.Equal(1, page.Store.Queries.Last().Page);
            page.Get<TextBox>("UsageSearch").Text = "  claude-a  ";
            PumpUntil(() => page.Store.Queries.LastOrDefault()?.Search == "claude-a" && !page.View.IsQueryLoading);
            Assert.Equal("claude-a", page.Store.Queries.Last().Search);
        });
    }

    [Fact]
    public void SettingsNeverPersistPasswordAndReuseAndClearSavedCredentials()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            Window host = page.Show();
            page.LoadInitial();
            const string secret = "test-password-do-not-display";
            page.Click("UsageSettings");
            page.Get<TextBox>("RootPath").Text = @"C:\Claude Projects";
            page.Get<CheckBox>("RefreshOnVisible").IsChecked = true;
            page.Get<CheckBox>("AutoTrae").IsChecked = true;
            page.Click("UsageSettingsSave");
            Assert.Equal(@"C:\Claude Projects", page.Store.Settings.Root);
            Assert.True(page.Store.Settings.RefreshOnVisible);
            Assert.True(page.Store.Settings.AutoTrae);

            var password = page.Get<PasswordBox>("TraeSettingsPassword");
            page.Get<TextBox>("TraeSettingsEmail").Text = "person@example.test";
            password.Password = secret;
            page.Click("TraeSettingsSaveCred");
            Assert.Empty(password.Password);
            Assert.Equal("已保存登录凭据", page.Get<TextBlock>("TraeSettingsCredStatus").Text);
            string db = Path.Combine(page.StateDir, "usage", "usage.db");
            Assert.Equal(secret, page.Credentials.LoadCredentials(db)?.Password);
            string json = File.ReadAllText(page.Store.SettingsPath!, Encoding.UTF8);
            Assert.DoesNotContain(secret, json);
            Assert.DoesNotContain("person@example.test", json);
            Assert.Empty(page.Get<TextBlock>("TraeSettingsCredError").Text);

            page.Click("TraeSettingsSaveSync");
            var api = Assert.Single(page.Sync.Calls);
            Assert.True(api.IsApi);
            Assert.Null(api.Email);
            Assert.Null(api.Password);
            Assert.Equal(1, page.Credentials.Saves);
            Assert.Equal(Visibility.Collapsed, page.Get<Grid>("UsageSettingsOverlay").Visibility);
            Assert.Equal(Visibility.Visible, page.Get<Grid>("TraeOverlay").Visibility);
            PressEscape(page.View, host);
            Assert.Equal(Visibility.Collapsed, page.Get<Grid>("TraeOverlay").Visibility);
            Assert.True(page.Get<Grid>("UsageMain").IsEnabled);

            page.Click("UsageSettings");
            page.Click("TraeSettingsClearCred");
            Assert.Null(page.Credentials.LoadCredentials(db));
            Assert.Equal("未保存凭据", page.Get<TextBlock>("TraeSettingsCredStatus").Text);
            password.Password = "unsaved";
            PressEscape(page.View, host);
            Assert.Empty(password.Password);
            Assert.Equal(Visibility.Collapsed, page.Get<Grid>("UsageSettingsOverlay").Visibility);
        });
    }

    [Fact]
    public void GuideRoutesLoginOfficialRetryAndDone()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            page.LoadInitial();
            page.Click("TraeHelp");
            Assert.Equal("连接 TRAE 企业版", page.Get<TextBlock>("TraeTitle").Text);
            Assert.Equal(4, page.Get<StackPanel>("TraeSteps").Children.Count);
            page.Sync.Run = _ => Task.FromResult(new TraeSyncResult { NeedsLogin = true });
            page.Click("TraeNext");
            Assert.Equal("查看登录步骤", page.Get<Button>("TraeNext").Content);
            Assert.True(page.Sync.Calls[0].IsInteractive);
            Assert.False(page.Sync.Calls[0].IsApi);
            page.Click("TraeNext");
            Assert.Equal(Visibility.Visible, page.Get<StackPanel>("TraeDirectLogin").Visibility);

            page.Sync.Run = _ => Task.FromException<TraeSyncResult>(new InvalidOperationException("默认 HTTPS secret-from-service"));
            page.Click("TraeNext");
            Assert.Equal("查看官方用量", page.Get<Button>("TraeNext").Content);
            Assert.DoesNotContain("secret-from-service", page.Get<TextBlock>("TraeHint").Text);
            page.Click("TraeNext");
            Assert.Equal(Visibility.Collapsed, page.Get<Grid>("TraeOverlay").Visibility);

            page.Click("TraeHelp");
            page.Sync.Run = _ => Task.FromException<TraeSyncResult>(new IOException("raw transport error"));
            page.Click("TraeNext");
            Assert.Equal("重试", page.Get<Button>("TraeNext").Content);
            page.Sync.Run = _ => Task.FromResult(new TraeSyncResult { Downloaded = true, RowCount = 4, TotalTokens = 42 });
            page.Get<CheckBox>("TraeAuto").IsChecked = true;
            RaiseClick(page.Get<CheckBox>("TraeAuto"));
            Assert.True(page.Store.Settings.AutoTrae);
            page.Click("TraeNext");
            Assert.True(page.Sync.Calls.Last().IsInteractive);
            Assert.Equal("TRAE 用量同步完成", page.Get<TextBlock>("TraeTitle").Text);
            Assert.Equal("4", page.Get<TextBlock>("TraeRows").Text);
            page.Get<RadioButton>("UsageTabModels").IsChecked = true;
            page.Click("TraeNext");
            PumpUntil(() => page.Store.Queries.LastOrDefault()?.App == UsageAppNames.Trae &&
                page.Store.Queries.LastOrDefault()?.Range == UsageRangeNames.Days30 && !page.View.IsQueryLoading);
            Assert.Equal(Visibility.Collapsed, page.Get<Grid>("TraeOverlay").Visibility);
            Assert.Equal(UsageAppNames.Trae, page.Store.Queries.Last().App);
            Assert.Equal(UsageRangeNames.Days30, page.Store.Queries.Last().Range);
            Assert.True(page.Get<RadioButton>("UsageTabRows").IsChecked);
        });
    }

    [Fact]
    public void GuideRunningCanReopenCancelAndDisposeOnlyWhenHostCloses()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            Window host = page.Show();
            page.LoadInitial();
            page.Sync.Run = call =>
            {
                var pending = new TaskCompletionSource<TraeSyncResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                call.Cancellation.Register(() => pending.TrySetCanceled(call.Cancellation));
                return pending.Task;
            };
            page.Click("TraeHelp");
            page.Click("TraeNext");
            var original = Assert.Single(page.Sync.Calls);
            Assert.Equal("正在同步 TRAE 用量", page.Get<TextBlock>("TraeTitle").Text);
            Assert.Equal(5, page.Get<StackPanel>("TraeSteps").Children.Count);
            original.Progress!.Report("Navigate");
            PumpUntil(() => page.Get<TextBlock>("TraeHint").Text == "步骤 Navigate");
            Assert.Equal(Visibility.Visible, page.Get<DockPanel>("TraeAddress").Visibility);
            Assert.Equal("https", new Uri(page.Get<TextBox>("TraeUrl").Text).Scheme);

            PressEscape(page.View, host);
            Assert.False(original.Cancellation.IsCancellationRequested);
            Assert.Equal(Visibility.Collapsed, page.Get<Grid>("TraeOverlay").Visibility);
            page.Click("TraeHelp");
            page.Click("TraeReopen");
            PumpUntil(() => page.Sync.Calls.Count == 2);
            Assert.True(original.Cancellation.IsCancellationRequested);
            var reopened = page.Sync.Calls[1];
            page.Click("TraeCancel");
            PumpUntil(() => page.Get<TextBlock>("UsageStatus").Text == "已取消 TRAE 同步。");
            Assert.True(reopened.Cancellation.IsCancellationRequested);
            Assert.Equal(Visibility.Collapsed, page.Get<Grid>("TraeOverlay").Visibility);

            page.Click("TraeHelp");
            page.Click("TraeNext");
            var final = page.Sync.Calls[2];
            host.Content = null;
            StaRunner.PumpLayout();
            Assert.False(final.Cancellation.IsCancellationRequested);
            host.Close();
            Assert.True(final.Cancellation.IsCancellationRequested);
        });
    }

    [Fact]
    public void VisibilityRefreshSettingsAndAutomaticTraeAreHonored()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page(automated: false, settings: new UsageSettingsData
                { Root = "projects-fixture", RefreshOnVisible = true, AutoTrae = true });
            page.Credentials.SaveCredentials(Path.Combine(page.StateDir, "usage", "usage.db"), "person@example.test", "secret");
            Assert.Empty(page.Sync.Calls);
            page.View.SetPageVisible(true);
            PumpUntil(() => page.Store.ScanSaves == 1 && page.Sync.Calls.Count == 1 && !page.View.IsQueryLoading);
            Assert.Equal("projects-fixture", page.Scanner.LastRoot);
            var call = Assert.Single(page.Sync.Calls);
            Assert.True(call.IsAutomatic);
            Assert.True(call.IsApi);
            Assert.Equal(Visibility.Collapsed, page.Get<Grid>("TraeOverlay").Visibility);
            page.View.SetPageVisible(true);
            Assert.Single(page.Sync.Calls);

            page.Click("UsageSettings");
            page.Get<CheckBox>("RefreshOnVisible").IsChecked = false;
            page.Get<CheckBox>("AutoTrae").IsChecked = false;
            page.Click("UsageSettingsSave");
            page.Click("UsageSettingsClose");
            page.View.SetPageVisible(false);
            page.View.SetPageVisible(true);
            Assert.Equal(1, page.Scanner.Scans);
            Assert.Single(page.Sync.Calls);
        });
    }

    [Fact]
    public void BrowserAutomaticallyChecksSavedProfileAndAcceptsAnUnchangedReport()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page(automated: false, settings: new UsageSettingsData
                { RefreshOnVisible = false, AutoTrae = true });
            Directory.CreateDirectory(Path.Combine(page.StateDir, "usage", "trae-browser-profile"));
            page.Sync.Run = _ => Task.FromResult(new TraeSyncResult { Downloaded = false });
            page.View.SetPageVisible(true);
            PumpUntil(() => page.Sync.Calls.Count == 1 &&
                page.Get<TextBlock>("UsageStatus").Text == "TRAE 用量已检查，数据无变化。" && !page.View.IsQueryLoading);
            var check = Assert.Single(page.Sync.Calls);
            Assert.True(check.IsAutomatic);
            Assert.False(check.IsApi);
            Assert.False(check.IsInteractive);
            Assert.Equal("TRAE 用量已检查，数据无变化。", page.Get<TextBlock>("UsageStatus").Text);
            Assert.Equal(Visibility.Collapsed, page.Get<Grid>("TraeOverlay").Visibility);
        });
    }

    [Fact]
    public void GuideDirectLoginClearsPasswordAfterSavingAndHidesServiceErrors()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            const string secret = "secret-guide-test";
            page.Sync.Run = _ => Task.FromException<TraeSyncResult>(new InvalidOperationException("登录失败 " + secret));
            page.Click("TraeHelp");
            page.Click("TraeGuideApiSync");
            Assert.Empty(page.Sync.Calls);
            Assert.Contains("请输入", page.Get<TextBlock>("TraeGuideCredError").Text);

            var password = page.Get<PasswordBox>("TraeGuidePassword");
            page.Get<TextBox>("TraeGuideEmail").Text = "person@example.test";
            password.Password = secret;
            page.Click("TraeGuideApiSync");
            var call = Assert.Single(page.Sync.Calls);
            Assert.True(call.IsApi);
            Assert.Null(call.Password);
            Assert.Equal(1, page.Credentials.Saves);
            Assert.Empty(password.Password);
            Assert.DoesNotContain(secret, page.Get<TextBlock>("TraeHint").Text);
            Assert.DoesNotContain(secret, page.Get<TextBlock>("UsageStatus").Text);
            page.Click("TraeNext");
            page.Click("TraeGuideApiSync");
            Assert.Equal(2, page.Sync.Calls.Count);
            Assert.Equal(1, page.Credentials.Saves);
        });
    }

    [Fact]
    public void CalibrationPersistsManualSnapshotAndDialogValidatesInputsAndTheme()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            Window host = page.Show();
            page.LoadInitial();
            page.Dialogs.NextQuota = new TraeQuotaSnapshot { Unit = "次数", Used = "5", Total = "12", Source = "manual" };
            page.Click("UsageCalibrate");
            PumpUntil(() => page.Get<TextBlock>("UsageQuotaSummary").Text == "5 / 12" && !page.View.IsQueryLoading);
            Assert.Same(page.Dialogs.NextQuota, page.Store.Quota);
            Assert.Same(host, page.Dialogs.Owner);
            Assert.Equal("5 / 12", page.Get<TextBlock>("UsageQuotaSummary").Text);
            page.Dialogs.NextQuota = null;
            page.Click("UsageCalibrate");
            Assert.Same(page.Store.Quota, page.Dialogs.Current);

            var window = new DialogUsageCalibrationWindow { UnitText = "次数", TotalText = "12.5", UsedText = "13" };
            Assert.Equal(WindowStyle.None, window.WindowStyle);
            Assert.False(window.AllowsTransparency);
            Assert.Null(window.DialogPanel.Effect);
            Color light = Assert.IsType<SolidColorBrush>(window.DialogPanel.Background).Color;
            window.ApplyTheme(WorkbenchTheme.Dark);
            Assert.NotEqual(light, Assert.IsType<SolidColorBrush>(window.DialogPanel.Background).Color);
            window.ApplyTheme(WorkbenchTheme.Light);
            Assert.Equal(light, Assert.IsType<SolidColorBrush>(window.DialogPanel.Background).Color);

            Assert.False(window.TryConfirm());
            window.UsedText = "7.25";
            window.UnitText = "";
            Assert.False(window.TryConfirm());
            window.UnitText = "次数";
            window.PeriodStartText = "2026-12-29";
            window.PeriodEndText = "2026-12-01";
            Assert.False(window.TryConfirm());
            window.PeriodEndText = "2026-12-31";
            window.ResetDateText = "2026-19-99";
            Assert.False(window.TryConfirm());
            window.ResetDateText = "2027-01-01";
            Assert.True(window.TryConfirm());
            var quota = Assert.IsType<TraeQuotaSnapshot>(window.Result);
            Assert.Equal("manual", quota.Source);
            Assert.Equal("12.5", quota.Total);
            Assert.Equal("7.25", quota.Used);
            Assert.Equal("2027-01-01", quota.ResetText);
        });
    }

    private static void PressEscape(UsageView view, Window host)
    {
        var source = PresentationSource.FromVisual(host) ?? throw new InvalidOperationException("Host has no presentation source.");
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        view.RaiseEvent(args);
        Assert.True(args.Handled);
    }

    private static void RaiseClick(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void PumpUntil(Func<bool> condition)
    {
        var timer = Stopwatch.StartNew();
        while (!condition() && timer.Elapsed < TimeSpan.FromSeconds(5))
            StaRunner.Pump(10);
        Assert.True(condition(), "The expected WPF state did not arrive.");
    }

    private sealed class Page : IDisposable
    {
        internal string StateDir { get; } = StaRunner.NewTempStateDir();
        internal M4UsageStore Store { get; } = new();
        internal M4ClaudeScanner Scanner { get; } = new();
        internal M4TraeCredentials Credentials { get; } = new();
        internal M4TraeSync Sync { get; } = new();
        internal M4UsagePresentation Presentation { get; } = new();
        internal M4UsageDialogs Dialogs { get; } = new();
        internal UsageView View { get; }
        private Window? _host;

        internal Page(bool automated = true, UsageSettingsData? settings = null)
        {
            ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            if (settings != null) Store.Settings = settings;
            View = new UsageView(Store, Scanner, Credentials, Sync, Presentation, StateDir, Dialogs, automated);
        }

        internal T Get<T>(string name) where T : class => Assert.IsType<T>(View.FindName(name));

        internal void Click(string name) => RaiseClick(Get<Button>(name));

        internal Window Show()
        {
            _host = new Window { Content = View, Width = 950, Height = 590, ShowInTaskbar = false };
            _host.Show();
            StaRunner.PumpLayout();
            return _host;
        }

        internal void LoadInitial()
        {
            if (!View.HasLoadedOnce) View.SetPageVisible(true);
            PumpUntil(() => View.HasLoadedOnce && !View.IsQueryLoading);
            StaRunner.PumpLayout();
        }

        public void Dispose()
        {
            try { _host?.Close(); } catch (InvalidOperationException) { }
            View.Dispose();
            if (Directory.Exists(StateDir)) Directory.Delete(StateDir, recursive: true);
        }
    }

    [Fact]
    public void MainWindow_M4_UsageAndUsedBlocks_RealCoreWiring_ThemeZeroRebuild_AndClosedDisposal()
    {
        StaRunner.Run(() =>
        {
            string tempStateDir = StaRunner.NewTempStateDir();
            MainWindow? win = null;
            try
            {
                ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                using WorkbenchServices services = WorkbenchServices.CreateDefault(tempStateDir);
                Assert.IsType<Workbench.Core.UsedBlocks.UsedBlocksService>(services.UsedBlocksService);
                Assert.IsType<Workbench.Core.Usage.Storage.UsageStore>(services.UsageStore);
                Assert.IsType<Workbench.Core.Usage.Storage.ClaudeUsageScanner>(services.ClaudeUsageScanner);
                Assert.IsType<Workbench.Core.Usage.Sync.TraeCredentialStore>(services.TraeCredentialStore);
                Assert.IsType<Workbench.Core.Usage.Sync.TraeSyncService>(services.TraeSyncService);
                Assert.IsType<Workbench.Core.Usage.Presentation.UsagePresentationEngine>(services.UsagePresentationEngine);

                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();

                Assert.True(win.TryHandleShortcut(Key.D4, ModifierKeys.Control));
                var usageView = Assert.IsType<UsageView>(win.ActivePageView);
                var usageHeatmapDays = Assert.IsType<Grid>(usageView.FindName("UsageHeatmapDays"));
                Assert.Empty(usageHeatmapDays.Children);
                var usageGrid = Assert.IsType<DataGrid>(usageView.FindName("UsageGrid"));
                object? usageItemsBefore = usageGrid.ItemsSource;
                Assert.NotNull(usageItemsBefore);
                PumpUntil(() => usageView.HasLoadedOnce && !usageView.IsQueryLoading);
                Assert.Empty(usageHeatmapDays.Children);

                Assert.True(win.TryHandleShortcut(Key.D7, ModifierKeys.Control));
                var ubView = Assert.IsType<UsedBlocksView>(win.ActivePageView);
                var ubDataGrid = Assert.IsType<DataGrid>(ubView.FindName("UsedBlocksDataGrid"));
                object? ubItemsBefore = ubDataGrid.ItemsSource;
                Assert.NotNull(ubItemsBefore);

                win.ApplyTheme(WorkbenchTheme.Dark, persist: false);
                StaRunner.PumpLayout();
                win.ApplyTheme(WorkbenchTheme.Light, persist: false);
                StaRunner.PumpLayout();

                Assert.True(ReferenceEquals(usageItemsBefore, usageGrid.ItemsSource));
                Assert.True(ReferenceEquals(ubItemsBefore, ubDataGrid.ItemsSource));

                int refreshBefore = win.RefreshCount;
                Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                Assert.Equal(refreshBefore + 1, win.RefreshCount);

                win.ForceClose();
                win = null;
                StaRunner.Pump(30);

                Assert.True(ubView.IsDisposed);
            }
            finally
            {
                try { win?.ForceClose(); } catch (InvalidOperationException) { }
                ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                try
                {
                    if (Directory.Exists(tempStateDir))
                        Directory.Delete(tempStateDir, recursive: true);
                }
                catch { }
            }
        });
    }

    [Fact]
    public void SaveClaudeScanAndStoreQueriesRunOffUiThread()
    {
        StaRunner.Run(() =>
        {
            int uiThreadId = Environment.CurrentManagedThreadId;
            using var page = new Page();
            page.LoadInitial();

            Assert.True(page.Store.LastQueryThreadId != 0 && page.Store.LastQueryThreadId != uiThreadId,
                "Store queries should run off the UI thread.");

            page.Click("UsageSync");
            PumpUntil(() => page.Store.ScanSaves == 1);
            StaRunner.Pump(30);

            Assert.Equal(1, page.Store.ScanSaves);
            Assert.True(page.Store.LastSaveClaudeScanThreadId != 0 &&
                page.Store.LastSaveClaudeScanThreadId != uiThreadId,
                $"SaveClaudeScan ran on UI thread {uiThreadId} (save thread {page.Store.LastSaveClaudeScanThreadId}).");
        });
    }

    [Fact]
    public void WarmSetPageVisibleRevisitEmitsZeroResetsAndZeroStoreQueries()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            page.LoadInitial();
            Assert.Equal(20, page.View.ViewModel.DetailRows.Count);

            int resets = 0;
            int collectionEvents = 0;
            NotifyCollectionChangedEventHandler handler = (_, e) =>
            {
                collectionEvents++;
                if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
            };
            page.View.ViewModel.DetailRows.CollectionChanged += handler;
            try
            {
                int callsBefore = page.Store.TotalCalls;
                int queriesBefore = page.Store.Queries.Count;

                for (int i = 0; i < 5; i++)
                {
                    page.View.SetPageVisible(false);
                    page.View.SetPageVisible(true);
                    StaRunner.Pump(5);
                }
                StaRunner.Pump(30);
                StaRunner.PumpLayout();

                Assert.Equal(0, resets);
                Assert.Equal(0, collectionEvents);
                Assert.Equal(queriesBefore, page.Store.Queries.Count);
                Assert.Equal(callsBefore, page.Store.TotalCalls);
                Assert.Equal(20, page.View.ViewModel.DetailRows.Count);
            }
            finally
            {
                page.View.ViewModel.DetailRows.CollectionChanged -= handler;
            }
        });
    }

    [Fact]
    public void UnchangedPassiveRefreshSkipsReplaceAll()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            page.LoadInitial();

            int resets = 0;
            int collectionEvents = 0;
            NotifyCollectionChangedEventHandler handler = (_, e) =>
            {
                collectionEvents++;
                if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
            };
            page.View.ViewModel.DetailRows.CollectionChanged += handler;
            try
            {
                int qBefore = page.Store.Queries.Count;
                page.View.RefreshPage();
                PumpUntil(() => page.Store.Queries.Count > qBefore && !page.View.IsQueryLoading);

                Assert.Equal(1, page.Store.Queries.Count - qBefore);
                Assert.Equal(0, resets);
                Assert.Equal(0, collectionEvents);
                Assert.Equal(20, page.View.ViewModel.DetailRows.Count);
            }
            finally
            {
                page.View.ViewModel.DetailRows.CollectionChanged -= handler;
            }
        });
    }

    [Fact]
    public void LatestWinsAsyncLoadKeepsNewestSelection()
    {
        StaRunner.Run(() =>
        {
            using var page = new Page();
            page.LoadInitial();
            var started = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            try
            {
                page.Store.BeforeQuery = q =>
                {
                    if (q.Search == "claude-a")
                    {
                        started.Set();
                        release.Wait(TimeSpan.FromSeconds(5));
                    }
                };

                page.Get<TextBox>("UsageSearch").Text = "claude-a";
                PumpUntil(() => started.IsSet);
                page.Get<TextBox>("UsageSearch").Text = "claude-b";
                release.Set();

                PumpUntil(() => page.Store.Queries.LastOrDefault()?.Search == "claude-b" && !page.View.IsQueryLoading);
                StaRunner.Pump(50);

                Assert.Equal("claude-b", page.Store.Queries.Last().Search);
                Assert.NotEmpty(page.View.ViewModel.DetailRows);
                Assert.All(page.View.ViewModel.DetailRows, row => Assert.Equal("claude-b", row.Model));
            }
            finally
            {
                release.Set();
                page.Store.BeforeQuery = null;
            }
        });
    }

    [Fact]
    public void MainWindowF5OnUsageTriggersManualSyncWhilePassiveRefreshIsReadOnly()
    {
        StaRunner.Run(() =>
        {
            string stateDir = StaRunner.NewTempStateDir();
            var store = new M4UsageStore
            {
                Settings = new UsageSettingsData { Root = "projects-fixture", RefreshOnVisible = false, AutoTrae = false }
            };
            var scanner = new M4ClaudeScanner();
            var credentials = new M4TraeCredentials();
            var traeSync = new M4TraeSync();
            using WorkbenchServices services = new WorkbenchServices(
                new FakePreferencesStore(stateDir: stateDir),
                new FakeLinkStore(stateDir, seedSamples: false),
                new FakeLinkUrlValidator(),
                new FakeLinkLauncher(),
                new FakeLinkLayoutPlanner(),
                new Workbench.Core.TaskGrid.TaskRowSync(),
                taskCoordinator: M2TestFactories.CreateRealCoordinator(),
                usageStore: store,
                claudeUsageScanner: scanner,
                traeCredentialStore: credentials,
                traeSyncService: traeSync,
                usagePresentationEngine: new M4UsagePresentation(),
                usageDialogs: new M4UsageDialogs());

            MainWindow? win = null;
            try
            {
                ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                win.SyncTimer.Stop();
                win.UiTimer.Stop();
                win.NavigateTo(WorkbenchPageId.Usage);
                var usage = Assert.IsType<UsageView>(win.ActivePageView);
                Assert.IsAssignableFrom<IShellManualRefreshable>(usage);
                PumpUntil(() => usage.HasLoadedOnce && !usage.IsQueryLoading);

                string db = Path.Combine(win.SyncStateDir, "usage", "usage.db");
                credentials.SaveCredentials(db, "person@example.test", "secret-pw");

                // App == All: passive RefreshPage never syncs; F5 scans Claude and syncs TRAE manually.
                Assert.Equal(UsageAppNames.All, store.Queries.Last().App);
                int scans = scanner.Scans;
                int traeCalls = traeSync.Calls.Count;
                int queries = store.Queries.Count;
                usage.RefreshPage();
                PumpUntil(() => store.Queries.Count > queries && !usage.IsQueryLoading);
                StaRunner.Pump(20);
                Assert.Equal(scans, scanner.Scans);
                Assert.Equal(traeCalls, traeSync.Calls.Count);

                Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                PumpUntil(() => scanner.Scans > scans && traeSync.Calls.Count > traeCalls);
                StaRunner.Pump(30);
                Assert.Equal(scans + 1, scanner.Scans);
                Assert.Equal(traeCalls + 1, traeSync.Calls.Count);
                Assert.False(traeSync.Calls.Last().IsAutomatic);
                RaiseClick(Assert.IsType<Button>(usage.FindName("TraeClose")));

                // App == Claude: F5 scans Claude only, never manual TRAE sync.
                Assert.IsType<RadioButton>(usage.FindName("UsageAppClaude")).IsChecked = true;
                PumpUntil(() => store.Queries.LastOrDefault()?.App == UsageAppNames.Claude && !usage.IsQueryLoading);
                scans = scanner.Scans;
                traeCalls = traeSync.Calls.Count;
                Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                PumpUntil(() => scanner.Scans > scans);
                StaRunner.Pump(50);
                Assert.Equal(scans + 1, scanner.Scans);
                Assert.Equal(traeCalls, traeSync.Calls.Count);

                // App == Trae: F5 manual TRAE sync only, never Claude scan; passive RefreshPage read-only.
                Assert.IsType<RadioButton>(usage.FindName("UsageAppTrae")).IsChecked = true;
                PumpUntil(() => store.Queries.LastOrDefault()?.App == UsageAppNames.Trae && !usage.IsQueryLoading);
                scans = scanner.Scans;
                traeCalls = traeSync.Calls.Count;
                queries = store.Queries.Count;
                usage.RefreshPage();
                PumpUntil(() => store.Queries.Count > queries && !usage.IsQueryLoading);
                Assert.Equal(traeCalls, traeSync.Calls.Count);
                Assert.Equal(scans, scanner.Scans);

                Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                PumpUntil(() => traeSync.Calls.Count > traeCalls);
                StaRunner.Pump(30);
                Assert.Equal(scans, scanner.Scans);
                Assert.Equal(traeCalls + 1, traeSync.Calls.Count);
                Assert.False(traeSync.Calls.Last().IsAutomatic);
            }
            finally
            {
                try { win?.ForceClose(); } catch (InvalidOperationException) { }
                StaRunner.Pump(30);
                ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                try { if (Directory.Exists(stateDir)) Directory.Delete(stateDir, recursive: true); } catch { }
            }
        });
    }
}
