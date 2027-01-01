using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Workbench.Core.Contracts;
using Workbench.Core.Usage.Presentation;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Features.Usage;
using Workbench.Desktop.Shell;
using Xunit;

namespace Workbench.Tests.Desktop;

[Trait("Category", "UI")]
public sealed class UsageUiReviewFixesTests
{
    [Fact]
    public void FetchPageAndApply_QueryErrorClearsAfterRecovery_AndExternalStatusIsPreserved()
    {
        string stateDir = StaRunner.NewTempStateDir();
        StaRunner.Run(() =>
        {
            try
            {
                var store = new ControllableUsageStore { ThrowOnQuery = true };
                var vm = new UsageViewModel(store, new M4ClaudeScanner(), new UsagePresentationEngine(), stateDir, automated: true);
                vm.Query.App = UsageAppNames.Claude;

                UsagePageLoadResult failed = Fetch(vm);
                Assert.Equal("无法读取本地用量数据。", failed.ErrorStatus);
                vm.ApplyPageResult(failed);
                Assert.Equal("无法读取本地用量数据。", vm.Status);
                Assert.Equal("无法读取本地用量数据。", vm.Snapshot.StatusText);

                store.ThrowOnQuery = false;
                UsagePageLoadResult recovered = Fetch(vm);
                Assert.Null(recovered.ErrorStatus);
                vm.ApplyPageResult(recovered);
                Assert.Equal(string.Empty, vm.Status);
                Assert.Equal("已更新", vm.Snapshot.StatusText);

                // Init error ("无法打开本地用量数据。") also clears after recovery.
                var initStore = new ControllableUsageStore { ThrowOnInitialize = true };
                var initVm = new UsageViewModel(initStore, new M4ClaudeScanner(), new UsagePresentationEngine(), stateDir, automated: true);
                initVm.Query.App = UsageAppNames.Claude;

                UsagePageLoadResult initFailed = Fetch(initVm);
                Assert.Equal("无法打开本地用量数据。", initFailed.ErrorStatus);
                initVm.ApplyPageResult(initFailed);
                Assert.Equal("无法打开本地用量数据。", initVm.Status);

                initStore.ThrowOnInitialize = false;
                UsagePageLoadResult initRecovered = Fetch(initVm);
                Assert.Null(initRecovered.ErrorStatus);
                initVm.ApplyPageResult(initRecovered);
                Assert.Equal(string.Empty, initVm.Status);
                Assert.Equal("已更新", initVm.Snapshot.StatusText);

                // External normal status written during a failing query must not be overwritten.
                store.ThrowOnQuery = true;
                store.OnQuery = _ => vm.Status = "正在扫描 Claude Code 会话…";
                UsagePageLoadResult externalDuringFail = Fetch(vm);
                vm.ApplyPageResult(externalDuringFail);
                Assert.Equal("正在扫描 Claude Code 会话…", vm.Status);
                Assert.Equal("正在扫描 Claude Code 会话…", vm.Snapshot.StatusText);

                // Query fails again with only stale query error present -> error stays visible.
                store.OnQuery = null;
                store.ThrowOnQuery = true;
                vm.Status = string.Empty;
                UsagePageLoadResult failAgain = Fetch(vm);
                vm.ApplyPageResult(failAgain);
                Assert.Equal("无法读取本地用量数据。", vm.Status);

                // Query succeeds while external sync updates Status mid-flight -> keep external status.
                store.ThrowOnQuery = false;
                store.OnQuery = _ => vm.Status = "Claude 用量已同步。";
                UsagePageLoadResult externalDuringRecover = Fetch(vm);
                Assert.Null(externalDuringRecover.ErrorStatus);
                vm.ApplyPageResult(externalDuringRecover);
                Assert.Equal("Claude 用量已同步。", vm.Status);
                Assert.Equal("Claude 用量已同步。", vm.Snapshot.StatusText);

                // Pre-existing external status before a successful query is preserved too.
                store.OnQuery = null;
                vm.Status = "TRAE 用量已同步。";
                UsagePageLoadResult externalBefore = Fetch(vm);
                vm.ApplyPageResult(externalBefore);
                Assert.Equal("TRAE 用量已同步。", vm.Status);
            }
            finally
            {
                DeleteDirectorySafe(stateDir);
            }
        });
    }

    [Theory]
    [InlineData("2026/12/16 重置")]
    [InlineData("2026/12/16")]
    [InlineData("2026-12-16 重置")]
    [InlineData("2026-12-16重置")]
    [InlineData("30 天后重置")]
    [InlineData("15日重置")]
    [InlineData("月底重置")]
    [InlineData("")]
    public void CalibrationDialog_AcceptsOfficialDateAndDigitLeadingDescriptions(string resetText)
    {
        StaRunner.Run(() =>
        {
            ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            var window = new DialogUsageCalibrationWindow
            {
                UnitText = "元",
                TotalText = "100",
                UsedText = "20",
                ResetTextValue = resetText
            };
            try
            {
                Assert.True(window.TryConfirm(), window.ErrorText);
                Assert.True(window.Confirmed);
                Assert.NotNull(window.Result);
                Assert.Equal(resetText, window.Result!.ResetText);
                Assert.Equal("manual", window.Result.Source);
            }
            finally
            {
                try { window.Close(); } catch (InvalidOperationException) { }
            }
        });
    }

    [Theory]
    [InlineData("2026-99-99")]
    [InlineData("2026/02/30")]
    [InlineData("2026/13/01 重置")]
    [InlineData("2026/13/01重置")]
    [InlineData("2026-19-99")]
    [InlineData("2026-02-30 重置")]
    public void CalibrationDialog_RejectsInvalidCalendarDatesEvenWithSuffix(string resetText)
    {
        StaRunner.Run(() =>
        {
            ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            var window = new DialogUsageCalibrationWindow
            {
                UnitText = "元",
                TotalText = "100",
                UsedText = "20",
                ResetTextValue = resetText
            };
            try
            {
                Assert.False(window.TryConfirm());
                Assert.False(window.Confirmed);
                Assert.Null(window.Result);
                Assert.NotEmpty(window.ErrorText);
            }
            finally
            {
                try { window.Close(); } catch (InvalidOperationException) { }
            }
        });
    }

    [Fact]
    public void CalibrationDialog_PrefilledOfficialSnapshotCanBeSavedUnchanged()
    {
        StaRunner.Run(() =>
        {
            ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            var existing = new TraeQuotaSnapshot
            {
                Unit = "元",
                Total = "100",
                Used = "12.5",
                PeriodStart = "2026/11/16",
                PeriodEnd = "2026/12/15",
                ResetText = "2026/12/16 重置",
                Source = "official_import"
            };
            var window = new DialogUsageCalibrationWindow(existing);
            try
            {
                Assert.Equal("2026/12/16 重置", window.ResetTextValue);
                Assert.True(window.TryConfirm(), window.ErrorText);
                Assert.Equal("2026/12/16 重置", window.Result!.ResetText);
            }
            finally
            {
                try { window.Close(); } catch (InvalidOperationException) { }
            }
        });
    }

    [Fact]
    public void SetSelection_SecondClickSameDayClearsSelection_AndShiftExtendStillWorks()
    {
        var store = new ControllableUsageStore();
        var vm = new UsageViewModel(store, new M4ClaudeScanner(), new UsagePresentationEngine(),
            StaRunner.NewTempStateDir(), automated: true);
        var day = new DateTime(2026, 12, 10, 15, 30, 0);

        vm.Query.Page = 5;
        vm.ModelPage = 3;
        vm.SetSelection(day, false);
        Assert.Equal(day.Date, vm.Query.SelectionStart);
        Assert.Equal(day.Date, vm.Query.SelectionEnd);
        Assert.Equal(1, vm.Query.Page);
        Assert.Equal(1, vm.ModelPage);

        // Second click on the same calendar day (different time-of-day) without Shift clears selection.
        vm.Query.Page = 4;
        vm.ModelPage = 2;
        vm.SetSelection(day.AddHours(5), false);
        Assert.Null(vm.Query.SelectionStart);
        Assert.Null(vm.Query.SelectionEnd);
        Assert.Equal(1, vm.Query.Page);
        Assert.Equal(1, vm.ModelPage);

        // Shift+click does not toggle off even when only one day is selected.
        vm.SetSelection(day, false);
        vm.SetSelection(day, true);
        Assert.Equal(day.Date, vm.Query.SelectionStart);
        Assert.Equal(day.Date, vm.Query.SelectionEnd);

        // Extend forward and backward keeps anchor and range.
        vm.SetSelection(day.AddDays(3), true);
        Assert.Equal(day.Date, vm.Query.SelectionStart);
        Assert.Equal(day.Date.AddDays(3), vm.Query.SelectionEnd);
        vm.SetSelection(day.AddDays(3), true);
        Assert.Equal(day.Date, vm.Query.SelectionStart);
        Assert.Equal(day.Date.AddDays(3), vm.Query.SelectionEnd);
        vm.SetSelection(day.AddDays(-2), true);
        Assert.Equal(day.Date.AddDays(-2), vm.Query.SelectionStart);
        Assert.Equal(day.Date, vm.Query.SelectionEnd);

        // Clicking one endpoint of a multi-day range without Shift selects that single day first, then toggles off.
        vm.SetSelection(day.Date.AddDays(-2), false);
        Assert.Equal(day.Date.AddDays(-2), vm.Query.SelectionStart);
        Assert.Equal(day.Date.AddDays(-2), vm.Query.SelectionEnd);
        vm.SetSelection(day.Date.AddDays(-2), false);
        Assert.Null(vm.Query.SelectionStart);
        Assert.Null(vm.Query.SelectionEnd);

        // Clearing via null also resets pages and anchor.
        vm.SetSelection(day.AddDays(7), false);
        vm.Query.Page = 2;
        vm.SetSelection(null, false);
        Assert.Null(vm.Query.SelectionStart);
        Assert.Null(vm.Query.SelectionEnd);
        Assert.Equal(1, vm.Query.Page);
        vm.SetSelection(day.AddDays(9), true);
        Assert.Equal(day.AddDays(9).Date, vm.Query.SelectionStart);
        Assert.Equal(day.AddDays(9).Date, vm.Query.SelectionEnd);
    }

    [Fact]
    public void UsageChartRenderer_AlignsMaxAtTopMinAtBottom_AndHidesDuplicateLabels()
    {
        StaRunner.Run(() =>
        {
            ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            var axis = new Grid();
            var plot = new UniformGrid { Rows = 1 };
            var labels = new UniformGrid { Rows = 1 };
            var renderer = new UsageChartRenderer(axis, plot, labels);
            var engine = new UsagePresentationEngine();

            // 1. Normal data: labels contract is [min, mid, max] -> renderer maps bottom/mid/top.
            var normalData = new UsageViewData
            {
                IsTrae = false,
                Range = UsageRangeNames.Today,
                Summary = new UsageSummaryMetrics { RequestCount = 2, TotalTokens = 10000 },
                Series = new List<UsageSeriesPoint>
                {
                    new() { Label = "09:00", TotalTokens = 0, RequestCount = 1 },
                    new() { Label = "10:00", TotalTokens = 10000, RequestCount = 1 }
                }
            };
            UsagePresentationSnapshot normal = engine.BuildPresentation(
                normalData, null, new UsageQueryRequest { Range = UsageRangeNames.Today, App = UsageAppNames.Claude },
                UsageMetricKeys.Tokens, null, "", false, "", DateTimeOffset.Now);
            Assert.Equal(new[] { "0", "5,000", "1万" }, normal.ChartYAxisLabels);

            renderer.Render(normal);
            Assert.Equal(3, axis.Children.Count);
            TextBlock bottom = Assert.IsType<TextBlock>(axis.Children[0]);
            TextBlock middle = Assert.IsType<TextBlock>(axis.Children[1]);
            TextBlock top = Assert.IsType<TextBlock>(axis.Children[2]);
            Assert.Equal(VerticalAlignment.Bottom, bottom.VerticalAlignment);
            Assert.Equal("0", bottom.Text);
            Assert.Equal(Visibility.Visible, bottom.Visibility);
            Assert.Equal(VerticalAlignment.Center, middle.VerticalAlignment);
            Assert.Equal("5,000", middle.Text);
            Assert.Equal(Visibility.Visible, middle.Visibility);
            Assert.Equal(VerticalAlignment.Top, top.VerticalAlignment);
            Assert.Equal("1万", top.Text);
            Assert.Equal(Visibility.Visible, top.Visibility);
            Assert.Equal("1万", VisibleAxisLabels(axis).Single(item => item.Alignment == VerticalAlignment.Top).Text);
            Assert.Equal("0", VisibleAxisLabels(axis).Single(item => item.Alignment == VerticalAlignment.Bottom).Text);

            // 2. All-zero series: only bottom "0" is shown, no duplicated middle/top labels.
            var allZeroData = new UsageViewData
            {
                IsTrae = false,
                Range = UsageRangeNames.Today,
                Summary = new UsageSummaryMetrics { RequestCount = 2, TotalTokens = 0 },
                Series = new List<UsageSeriesPoint>
                {
                    new() { Label = "09:00", TotalTokens = 0, RequestCount = 1 },
                    new() { Label = "10:00", TotalTokens = 0, RequestCount = 1 }
                }
            };
            UsagePresentationSnapshot allZero = engine.BuildPresentation(
                allZeroData, null, new UsageQueryRequest { Range = UsageRangeNames.Today, App = UsageAppNames.Claude },
                UsageMetricKeys.Tokens, null, "", false, "", DateTimeOffset.Now);
            Assert.Equal("0", allZero.ChartYAxisLabels[0]);
            renderer.Render(allZero);
            Assert.Equal(3, axis.Children.Count);
            AssertSingleBottomZero(axis);

            // All-null values also count as allZero and show only bottom "0".
            var allNullData = new UsageViewData
            {
                IsTrae = false,
                Range = UsageRangeNames.Today,
                Series = new List<UsageSeriesPoint>
                {
                    new() { Label = "09:00", TotalTokens = null, RequestCount = 0 }
                }
            };
            UsagePresentationSnapshot allNull = engine.BuildPresentation(
                allNullData, null, new UsageQueryRequest { Range = UsageRangeNames.Today, App = UsageAppNames.Claude },
                UsageMetricKeys.Tokens, null, "", false, "", DateTimeOffset.Now);
            renderer.Render(allNull);
            AssertSingleBottomZero(axis);

            // 3. Non-zero domain whose middle tick rounds to the top tick: middle is hidden.
            // maxVal = 1 (non-zero, allZero = false) -> domain [0, 1] -> ticks [0, 0.5, 1] -> N0 -> ["0", "1", "1"].
            var unitTokenData = new UsageViewData
            {
                IsTrae = false,
                Range = UsageRangeNames.Days7,
                Summary = new UsageSummaryMetrics { RequestCount = 1, TotalTokens = 1 },
                Series = new List<UsageSeriesPoint>
                {
                    new() { Label = "2026-12-01", TotalTokens = 1, RequestCount = 1 }
                }
            };
            UsagePresentationSnapshot unitTokens = engine.BuildPresentation(
                unitTokenData, null, new UsageQueryRequest { Range = UsageRangeNames.Days7, App = UsageAppNames.Claude },
                UsageMetricKeys.Tokens, null, "", false, "", DateTimeOffset.Now);
            Assert.Equal(new[] { "0", "", "1" }, unitTokens.ChartYAxisLabels);
            AssertNoDuplicateVisibleLabels(axis, unitTokens);

            // Non-zero domain whose middle tick rounds to the bottom tick via direct snapshot.
            AssertNoDuplicateVisibleLabels(axis, MakeSnapshot("0", "0", "5"));

            // Raw un-deduped duplicate labels passed directly to the renderer are also deduplicated.
            AssertNoDuplicateVisibleLabels(axis, MakeSnapshot("0", "0", "1"));
            AssertNoDuplicateVisibleLabels(axis, MakeSnapshot("0", "1", "1"));
            AssertNoDuplicateVisibleLabels(axis, MakeSnapshot("5", "5", "10"));
            AssertNoDuplicateVisibleLabels(axis, MakeSnapshot("0", "5", "5"));

            var allZeroText = MakeSnapshot("0", "0", "0");
            renderer.Render(allZeroText);
            AssertSingleBottomZero(axis);
        });
    }

    private static UsagePresentationSnapshot MakeSnapshot(string bottom, string middle, string top) => new()
    {
        ChartYAxisLabels = new List<string> { bottom, middle, top },
        ChartBars = new List<UsageChartBarItem>()
    };

    private static void AssertNoDuplicateVisibleLabels(Grid axis, UsagePresentationSnapshot snapshot)
    {
        var renderer = new UsageChartRenderer(axis, new UniformGrid { Rows = 1 }, new UniformGrid { Rows = 1 });
        renderer.Render(snapshot);
        Assert.Equal(3, axis.Children.Count);
        List<(string Text, VerticalAlignment Alignment)> visible = VisibleAxisLabels(axis);
        Assert.NotEmpty(visible);
        Assert.Equal(visible.Count, visible.Select(item => item.Text).Distinct(StringComparer.Ordinal).Count());
        // Top-most visible label must sit above or equal to every other visible label's value ordering:
        // bottom-most label corresponds to index 0, top-most to index 2.
        if (visible.Count == 3)
        {
            Assert.Equal(snapshot.ChartYAxisLabels[0], visible.Single(i => i.Alignment == VerticalAlignment.Bottom).Text);
            Assert.Equal(snapshot.ChartYAxisLabels[1], visible.Single(i => i.Alignment == VerticalAlignment.Center).Text);
            Assert.Equal(snapshot.ChartYAxisLabels[2], visible.Single(i => i.Alignment == VerticalAlignment.Top).Text);
        }
    }

    private static List<(string Text, VerticalAlignment Alignment)> VisibleAxisLabels(Grid axis) =>
        axis.Children.OfType<TextBlock>()
            .Where(label => label.Visibility == Visibility.Visible && !string.IsNullOrEmpty(label.Text))
            .Select(label => (Text: label.Text, Alignment: label.VerticalAlignment))
            .ToList();

    private static void AssertSingleBottomZero(Grid axis)
    {
        List<(string Text, VerticalAlignment Alignment)> visible = VisibleAxisLabels(axis);
        (string Text, VerticalAlignment Alignment) only = Assert.Single(visible);
        Assert.Equal("0", only.Text);
        Assert.Equal(VerticalAlignment.Bottom, only.Alignment);
    }

    private static UsagePageLoadResult Fetch(UsageViewModel vm) =>
        vm.FetchPageAsync(vm.SnapshotQuery(), vm.MetricKey, vm.SyncAt, vm.Status,
            busy: false, traeState: "Idle", loadSettings: false, settingsVersion: 0, cancellationToken: CancellationToken.None)
            .GetAwaiter().GetResult();

    private static void DeleteDirectorySafe(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp state directory.
        }
    }

    private sealed class ControllableUsageStore : IUsageStore
    {
        private readonly UsageSettingsData _settings = new() { RefreshOnVisible = false, AutoTrae = false };

        public bool ThrowOnInitialize { get; set; }
        public bool ThrowOnQuery { get; set; }
        public Action<UsageQueryRequest>? OnQuery { get; set; }

        public void InitializeDb(string dbPath)
        {
            if (ThrowOnInitialize) throw new InvalidOperationException("Simulated init failure.");
        }

        public UsageViewData GetClaudeView(string dbPath, UsageQueryRequest query, DateTimeOffset now)
        {
            OnQuery?.Invoke(query);
            if (ThrowOnQuery) throw new InvalidOperationException("Simulated query failure.");
            return new UsageViewData
            {
                IsTrae = false,
                Range = query.Range,
                Page = query.Page,
                PageSize = query.PageSize,
                TotalRows = 0,
                Summary = new UsageSummaryMetrics { RequestCount = 0 },
                Series = new List<UsageSeriesPoint> { new() { Label = "2026-12-01", TotalTokens = 0, RequestCount = 0 } }
            };
        }

        public UsageViewData GetTraeView(string dbPath, UsageQueryRequest query, DateTimeOffset now)
        {
            OnQuery?.Invoke(query);
            if (ThrowOnQuery) throw new InvalidOperationException("Simulated query failure.");
            return new UsageViewData
            {
                IsTrae = true,
                Range = query.Range,
                Page = query.Page,
                PageSize = query.PageSize,
                TotalRows = 0,
                Summary = new UsageSummaryMetrics { Records = 0 },
                Series = new List<UsageSeriesPoint>()
            };
        }

        public void SaveClaudeScan(string dbPath, IReadOnlyList<UsageEventRecord> rows,
            IReadOnlyDictionary<string, UsageCursorState> cursors) { }
        public Dictionary<string, UsageCursorState> GetCursors(string dbPath) => new();
        public Dictionary<string, UsagePricingEntry> LoadPricing(string? pricingPath = null) => new();
        public void SaveTraeSnapshot(string dbPath, TraeQuotaSnapshot snapshot) { }
        public TraeQuotaSnapshot? GetLatestTraeSnapshot(string dbPath) => null;
        public TraeReportPayload? GetTraeReport(string dbPath) => null;
        public void SaveTraeReport(string dbPath, TraeReportPayload report, bool skipSnapshot = false) { }
        public TraeReportPayload ReadTraeWorkbook(string xlsxPath) => new();
        public UsageSettingsData LoadSettings(string settingsPath) => _settings;
        public void SaveSettings(string settingsPath, UsageSettingsData settings) { }
    }
}
