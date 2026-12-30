using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Workbench.Core.Contracts;
using Workbench.Core.Usage.Presentation;
using Xunit;

namespace Workbench.Tests.Core.M4
{
    [Trait("Category", "Core")]
    public sealed class UsagePresentationTests
    {
        private readonly UsagePresentationEngine _engine = new UsagePresentationEngine();

        [Fact]
        public void Formatters_HandleNullsNaNInfinityAndCompactUnits()
        {
            Assert.Equal("—", _engine.FormatNumber(null));
            Assert.Equal(1234567L.ToString("N0", CultureInfo.CurrentCulture), _engine.FormatNumber(1234567L));

            Assert.Equal("—", _engine.FormatCompact(null));
            Assert.Equal("—", _engine.FormatCompact(double.NaN));
            Assert.Equal("—", _engine.FormatCompact(double.PositiveInfinity));
            Assert.Equal("—", _engine.FormatCompact(double.NegativeInfinity));
            Assert.Equal(9999d.ToString("N0", CultureInfo.CurrentCulture), _engine.FormatCompact(9999));
            Assert.Equal("1万", _engine.FormatCompact(10000));
            Assert.Equal("1.23万", _engine.FormatCompact(12340));
            Assert.Equal("-2.5万", _engine.FormatCompact(-25000));
            Assert.Equal("1亿", _engine.FormatCompact(100000000));
            Assert.Equal("1.56亿", _engine.FormatCompact(156000000));

            Assert.Equal("—", _engine.FormatBillable(null));
            Assert.Equal(1234.56m.ToString("#,0.#", CultureInfo.CurrentCulture), _engine.FormatBillable(1234.56m));

            Assert.Equal("—", _engine.FormatQuotaNumber(null));
            Assert.Equal(100.5m.ToString("0.############################", CultureInfo.CurrentCulture), _engine.FormatQuotaNumber(100.5000m));
            Assert.Equal("100", _engine.FormatQuotaNumber(100.00m));

            Assert.Equal("—", _engine.FormatCost(null));
            Assert.Equal("$1,234.5678", _engine.FormatCost(1234.5678m));

            Assert.Equal("—", _engine.FormatCostShort(null));
            Assert.Equal("$1,234.57", _engine.FormatCostShort(1234.5678m));

            Assert.Equal("—", _engine.FormatHitRate(null));
            Assert.Equal("85.4%", _engine.FormatHitRate(85.44m));
        }

        [Fact]
        public void MetricMapping_DistinguishesClaudeAndTrae()
        {
            Assert.Equal("TotalTokens", _engine.GetMetricField(UsageAppNames.Claude, UsageMetricKeys.Tokens));
            Assert.Equal("CostUsd", _engine.GetMetricField(UsageAppNames.Claude, UsageMetricKeys.Cost));
            Assert.Equal("RequestCount", _engine.GetMetricField(UsageAppNames.Claude, UsageMetricKeys.Requests));
            Assert.Equal("CacheHitRate", _engine.GetMetricField(UsageAppNames.Claude, UsageMetricKeys.HitRate));

            Assert.Equal("TotalTokens", _engine.GetMetricField(UsageAppNames.Trae, UsageMetricKeys.Tokens));
            Assert.Equal("Records", _engine.GetMetricField(UsageAppNames.Trae, UsageMetricKeys.Cost));
            Assert.Equal("RequestCount", _engine.GetMetricField(UsageAppNames.Trae, UsageMetricKeys.Requests));
            Assert.Equal("CacheReadTokens", _engine.GetMetricField(UsageAppNames.Trae, UsageMetricKeys.HitRate));

            Assert.Equal("Token 总量", _engine.GetMetricLabel(UsageAppNames.Claude, UsageMetricKeys.Tokens));
            Assert.Equal("成本 USD", _engine.GetMetricLabel(UsageAppNames.Claude, UsageMetricKeys.Cost));
            Assert.Equal("请求数", _engine.GetMetricLabel(UsageAppNames.Claude, UsageMetricKeys.Requests));
            Assert.Equal("缓存命中率", _engine.GetMetricLabel(UsageAppNames.Claude, UsageMetricKeys.HitRate));

            Assert.Equal("实际 Token", _engine.GetMetricLabel(UsageAppNames.Trae, UsageMetricKeys.Tokens));
            Assert.Equal("记录数", _engine.GetMetricLabel(UsageAppNames.Trae, UsageMetricKeys.Cost));
            Assert.Equal("模型调用次数", _engine.GetMetricLabel(UsageAppNames.Trae, UsageMetricKeys.Requests));
            Assert.Equal("读取缓存 Token", _engine.GetMetricLabel(UsageAppNames.Trae, UsageMetricKeys.HitRate));
        }

        [Theory]
        [InlineData("ApiLogin", "正在登录 TRAE 企业版接口（免浏览器）…")]
        [InlineData("ApiFetch", "正在拉取近 30 天用量明细…")]
        [InlineData("Open", "正在打开专用浏览器窗口…")]
        [InlineData("Login", "请在刚打开的专用窗口中登录 TRAE 企业版。")]
        [InlineData("Navigate", "请在专用窗口进入「个人用量 → 用量管理」。")]
        [InlineData("Page", "正在识别个人用量页面，请等待页面加载…")]
        [InlineData("Select", "正在读取套餐额度并选择近 30 天…")]
        [InlineData("Export", "官网正在生成近 30 天的明细，可能需要几分钟。")]
        [InlineData("Download", "正在下载并核对官方明细…")]
        [InlineData("Save", "正在更新本地数据…")]
        [InlineData("apilogin", "正在登录 TRAE 企业版接口（免浏览器）…")]
        [InlineData("UnknownStep", "正在检查 TRAE 登录状态…")]
        [InlineData("", "正在检查 TRAE 登录状态…")]
        public void GetTraeStepText_MatchesLegacyStrings(string step, string expected)
        {
            Assert.Equal(expected, _engine.GetTraeStepText(step));
        }

        [Fact]
        public void ComputeTotalPages_HandlesZeroNegativeAndRounding()
        {
            Assert.Equal(1, _engine.ComputeTotalPages(0, 20));
            Assert.Equal(1, _engine.ComputeTotalPages(-5, 20));
            Assert.Equal(1, _engine.ComputeTotalPages(20, 20));
            Assert.Equal(2, _engine.ComputeTotalPages(21, 20));
            Assert.Equal(5, _engine.ComputeTotalPages(5, 0));
        }

        [Fact]
        public void BuildPresentation_FormatsClaudeKpisQuotaChartModelsDetailsAndPagination()
        {
            var now = new DateTimeOffset(2026, 6, 15, 14, 30, 0, TimeSpan.FromHours(8));
            var rawModel = new UsageModelStats
            {
                Model = "claude-sonnet-4",
                RequestCount = 12,
                Records = 12,
                InputTokens = 10000,
                OutputTokens = 2000,
                CacheWriteTokens = 3000,
                CacheReadTokens = 5000,
                CostUsd = 1.2345m,
                CacheHitRate = 27.8m
            };
            var rawRowToday = new UsageDetailRow
            {
                Id = "req-1",
                TimestampUtc = "2026-06-15T04:15:30Z", // 12:15:30 +08:00
                Model = "claude-sonnet-4",
                InputTokens = 1000,
                OutputTokens = 500,
                CacheWriteTokens = 200,
                CacheReadTokens = 300,
                CostUsd = 0.0125m,
                CacheHitRate = 20.0m,
                RequestCount = 1,
                StopReason = "end_turn"
            };
            var rawRowOldYear = new UsageDetailRow
            {
                Id = "req-2",
                TimestampUtc = "2025-12-31T10:00:00Z", // 18:00:00 +08:00
                Model = "claude-sonnet-4",
                CostUsd = null
            };
            var data = new UsageViewData
            {
                IsTrae = false,
                Range = UsageRangeNames.Today,
                TotalRows = 45,
                Page = 2,
                PageSize = 20,
                ModelOptions = new List<string> { "claude-sonnet-4", " " },
                Summary = new UsageSummaryMetrics
                {
                    CostUsd = 12.3456m,
                    RequestCount = 12,
                    Records = 12,
                    InputTokens = 10000,
                    OutputTokens = 2000,
                    CacheWriteTokens = 3000,
                    CacheReadTokens = 5000,
                    CacheHitRate = 27.8m,
                    UnpricedCount = 0
                },
                Series = new List<UsageSeriesPoint>
                {
                    new UsageSeriesPoint { Label = "09:00", TotalTokens = 0, CostUsd = 0m, RequestCount = 0 },
                    new UsageSeriesPoint { Label = "10:00", TotalTokens = 10000, CostUsd = 1.5m, RequestCount = 2 },
                    new UsageSeriesPoint { Label = "11:00", TotalTokens = null, CostUsd = null, RequestCount = 3, OutsideRange = true }
                },
                Models = new List<UsageModelStats> { rawModel },
                Rows = new List<UsageDetailRow> { rawRowToday, rawRowOldYear }
            };
            var query = new UsageQueryRequest
            {
                Range = UsageRangeNames.Today,
                App = UsageAppNames.All,
                Model = "claude-sonnet-4",
                Page = 2,
                PageSize = 20
            };

            UsagePresentationSnapshot snap = _engine.BuildPresentation(
                data,
                quota: null,
                query,
                UsageMetricKeys.Tokens,
                syncAt: null,
                statusText: "",
                busy: false,
                traeState: "",
                now);

            Assert.Equal("当天", snap.RangeLabel);
            Assert.Equal("claude-sonnet-4", snap.ModelLabel);
            Assert.Equal("Token 总量 · 按小时", snap.ChartTitle);
            Assert.True(snap.ShowChart);
            Assert.False(snap.ShowHeatmap);
            Assert.Equal(4, snap.KpiCards.Count);
            Assert.Equal("2万", snap.KpiCards[0].PrimaryValue);
            Assert.True(snap.KpiCards[0].IsSelected);
            Assert.Equal("$12.35", snap.KpiCards[1].PrimaryValue);
            Assert.Equal("$12.3456", snap.KpiCards[1].SecondaryText);
            Assert.Equal("12", snap.KpiCards[2].PrimaryValue);
            Assert.Equal("27.8%", snap.KpiCards[3].PrimaryValue);

            Assert.Equal("1万", snap.SubInputText);
            Assert.Equal("2,000", snap.SubOutputText);
            Assert.Equal("3,000", snap.SubCacheWriteText);
            Assert.Equal("5,000", snap.SubCacheReadText);

            Assert.True(snap.QuotaBanner.IsVisible);
            Assert.False(snap.QuotaBanner.HasQuota);
            Assert.Equal("同步或手工录入后显示", snap.QuotaBanner.SummaryText);
            Assert.Equal("Neutral", snap.QuotaBanner.Tone);
            Assert.Equal(0.0, snap.QuotaBanner.ProgressRatio);

            Assert.Equal(3, snap.ChartBars.Count);
            Assert.Equal(0.0, snap.ChartBars[0].HeightRatio);
            Assert.Equal(1.0, snap.ChartBars[1].HeightRatio);
            Assert.True(snap.ChartBars[2].IsUnknown);
            Assert.True(snap.ChartBars[2].OutsideRange);
            Assert.Equal(3, snap.ChartYAxisLabels.Count);
            Assert.Equal("0", snap.ChartYAxisLabels[0]);
            Assert.Equal("5,000", snap.ChartYAxisLabels[1]);
            Assert.Equal("1万", snap.ChartYAxisLabels[2]);

            Assert.Single(snap.ModelRows);
            Assert.Same(rawModel, snap.ModelRows[0].RawStats);
            Assert.Equal(20000L, snap.ModelRows[0].SortTotalTokens);
            Assert.Equal(1.2345m, snap.ModelRows[0].SortCost);

            Assert.Equal(2, snap.DetailRows.Count);
            Assert.Same(rawRowToday, snap.DetailRows[0].RawRow);
            Assert.Equal("12:15:30", snap.DetailRows[0].TimeText);
            Assert.Equal("2026-06-15 12:15:30", snap.DetailRows[0].TimeFull);
            Assert.Equal(2000L, snap.DetailRows[0].SortTotalTokens);
            Assert.Equal(0.0125m, snap.DetailRows[0].SortCost);
            Assert.Equal("2025-12-31 18:00", snap.DetailRows[1].TimeText);
            Assert.Equal("未定价", snap.DetailRows[1].CostText);

            Assert.Single(snap.ModelOptions);
            Assert.Equal("立即同步", snap.SyncLabelText);
            Assert.Equal("已更新", snap.StatusText);
            Assert.Equal(2, snap.Page);
            Assert.Equal(3, snap.TotalPages);
            Assert.Equal("共 45 条记录", snap.PageSummaryText);
        }

        [Fact]
        public void BuildPresentation_HandlesQuotaClampingTonesSyncLabelsAndClaudeHiddenBanner()
        {
            var now = new DateTimeOffset(2026, 6, 15, 14, 30, 0, TimeSpan.FromHours(8));
            var data = new UsageViewData
            {
                IsTrae = true,
                Range = UsageRangeNames.Days30,
                ExportedUtc = "2026-06-15T05:00:00Z",
                Summary = new UsageSummaryMetrics
                {
                    Records = 5,
                    RequestCount = 8,
                    TotalTokens = 10000,
                    BillableTokens = 5000m,
                    CacheReadTokens = 1200
                }
            };

            var overQuota = new TraeQuotaSnapshot
            {
                Total = "100",
                Used = "120",
                Unit = "USD",
                Source = "official_import",
                ResetText = "7月1日重置"
            };
            var warnQuota = new TraeQuotaSnapshot { Total = "100", Used = "80", Unit = "次", Source = "manual" };
            var okQuota = new TraeQuotaSnapshot { Total = "100", Used = "30", Unit = "次", Source = "manual" };

            UsagePresentationSnapshot over = _engine.BuildPresentation(
                data, overQuota, new UsageQueryRequest { Range = UsageRangeNames.Days30, App = UsageAppNames.Trae },
                UsageMetricKeys.Cost, now.AddSeconds(-30), "OK", false, "Connected", now);
            Assert.Equal("近 30 天", over.RangeLabel);
            Assert.Equal("全部模型", over.ModelLabel);
            Assert.Equal("记录数 · 按天", over.ChartTitle);
            Assert.True(over.QuotaBanner.IsVisible);
            Assert.True(over.QuotaBanner.HasQuota);
            Assert.Equal(1.0, over.QuotaBanner.ProgressRatio);
            Assert.Equal("Danger", over.QuotaBanner.Tone);
            Assert.Equal("7月1日重置", over.QuotaBanner.ResetText);
            Assert.Equal("120 / 100 USD", over.QuotaBanner.SummaryText);
            Assert.Equal("官方导入 · 7月1日重置", over.QuotaBanner.DetailText);
            Assert.Equal("刚刚同步", over.SyncLabelText);

            UsagePresentationSnapshot warn = _engine.BuildPresentation(
                data, warnQuota, new UsageQueryRequest { Range = UsageRangeNames.Days7, App = UsageAppNames.Trae },
                UsageMetricKeys.Tokens, now.AddMinutes(-12), "OK", false, "Connected", now);
            Assert.Equal("近 7 天", warn.RangeLabel);
            Assert.Equal(0.8, warn.QuotaBanner.ProgressRatio, 6);
            Assert.Equal("Warning", warn.QuotaBanner.Tone);
            Assert.Equal("12 分钟前同步", warn.SyncLabelText);

            UsagePresentationSnapshot ok = _engine.BuildPresentation(
                data, okQuota, new UsageQueryRequest { Range = UsageRangeNames.Days30, App = UsageAppNames.Trae },
                UsageMetricKeys.Tokens, now.AddHours(-5), "OK", false, "Connected", now);
            Assert.Equal("Normal", ok.QuotaBanner.Tone);
            Assert.Equal("5 小时前同步", ok.SyncLabelText);

            UsagePresentationSnapshot daysAgo = _engine.BuildPresentation(
                data, okQuota, new UsageQueryRequest { Range = UsageRangeNames.Days30, App = UsageAppNames.Trae },
                UsageMetricKeys.Tokens, now.AddDays(-3), "OK", false, "Connected", now);
            Assert.Equal("3 天前同步", daysAgo.SyncLabelText);

            UsagePresentationSnapshot loginNeeded = _engine.BuildPresentation(
                null, null, new UsageQueryRequest { App = UsageAppNames.Trae },
                UsageMetricKeys.Tokens, null, "", false, "Login", now);
            Assert.Equal("重新登录", loginNeeded.SyncLabelText);
            Assert.False(loginNeeded.QuotaBanner.IsVisible);
            Assert.Equal("同步或手工录入后显示", loginNeeded.QuotaBanner.SummaryText);

            UsagePresentationSnapshot claude = _engine.BuildPresentation(
                null, okQuota, new UsageQueryRequest { App = UsageAppNames.Claude },
                UsageMetricKeys.Tokens, null, "", true, "", now);
            Assert.False(claude.QuotaBanner.IsVisible);
            Assert.Equal("同步中…", claude.SyncLabelText);
            Assert.Equal("查询中…", claude.StatusText);
            Assert.Equal("…", claude.KpiCards[0].PrimaryValue);
        }

        [Fact]
        public void BuildPresentation_HitRateChartUsesZoomedDomainAndCrossYearAxisLabels()
        {
            var data = new UsageViewData
            {
                IsTrae = false,
                Range = UsageRangeNames.Days7,
                Summary = new UsageSummaryMetrics { RequestCount = 4, CacheHitRate = 95m, CostUsd = 1m, UnpricedCount = 1 },
                Series = new List<UsageSeriesPoint>
                {
                    new UsageSeriesPoint { Label = "2025-12-30", CacheHitRate = 92.5m, RequestCount = 2 },
                    new UsageSeriesPoint { Label = "2026-01-02", CacheHitRate = 97.5m, RequestCount = 2 }
                }
            };
            UsagePresentationSnapshot snap = _engine.BuildPresentation(
                data,
                quota: null,
                new UsageQueryRequest { Range = UsageRangeNames.Days7, App = UsageAppNames.Claude },
                UsageMetricKeys.HitRate,
                syncAt: null,
                statusText: "ok",
                busy: false,
                traeState: "",
                DateTimeOffset.UtcNow);

            Assert.Equal("—", snap.KpiCards[1].PrimaryValue);
            Assert.Equal("含 1 条未定价", snap.KpiCards[1].SecondaryText);
            Assert.Equal(new[] { "85%", "92.5%", "100%" }, snap.ChartYAxisLabels);
            Assert.Equal("25-12-30", snap.ChartBars[0].AxisLabel);
            Assert.Equal("26-01-02", snap.ChartBars[1].AxisLabel);
            Assert.Equal(0.5, snap.ChartBars[0].HeightRatio, 6);
            Assert.Equal(12.5 / 15.0, snap.ChartBars[1].HeightRatio, 6);
        }

        [Fact]
        public void BuildHeatmap_Computes371CellsQuartilesMonthClampSelectionAndFlags()
        {
            var first = new DateTime(2025, 1, 1);
            var series = new List<UsageSeriesPoint>();
            for (int i = 0; i < 370; i++)
            {
                DateTime date = first.AddDays(i);
                long? tokens = i switch
                {
                    0 => 0L,
                    1 => 10L,
                    2 => 20L,
                    3 => 30L,
                    4 => 40L,
                    5 => 50L,
                    6 => 60L,
                    7 => 70L,
                    8 => 80L,
                    9 => null, // Unknown when RequestCount > 0
                    _ => 0L
                };
                series.Add(new UsageSeriesPoint
                {
                    Label = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    TotalTokens = tokens,
                    RequestCount = i == 9 ? 2L : (tokens > 0 ? 1L : 0L),
                    CostUsd = tokens.HasValue ? tokens.Value * 0.001m : null,
                    CacheHitRate = tokens > 0 ? 50.0m : null,
                    OutsideRange = i == 10
                });
            }

            var data = new UsageViewData
            {
                IsTrae = false,
                Range = UsageRangeNames.Heatmap,
                Series = series
            };

            // Pass Shift-extended selection in reverse order (end before start).
            UsageHeatmapViewModelData hm = _engine.BuildHeatmap(
                data,
                UsageAppNames.Claude,
                UsageMetricKeys.Tokens,
                selectionStart: first.AddDays(4),
                selectionEnd: first.AddDays(2),
                busy: false);

            Assert.True(hm.IsVisible);
            Assert.Equal("用量热力图 · Token 总量", hm.Title);
            Assert.Equal(first, hm.FirstDate);
            Assert.Equal(371, hm.Cells.Count);
            Assert.True(hm.HasUnknown);
            Assert.True(hm.ShowClearButton);
            Assert.Equal("已选 2025-01-03 至 2025-01-05 · 90 Token · 3 次请求", hm.SelectionLabel);

            // Layout geometry checks.
            Assert.Equal(0, hm.Cells[0].Row);
            Assert.Equal(0, hm.Cells[0].Column);
            Assert.Equal(6, hm.Cells[6].Row);
            Assert.Equal(0, hm.Cells[6].Column);
            Assert.Equal(0, hm.Cells[7].Row);
            Assert.Equal(1, hm.Cells[7].Column);
            Assert.False(hm.Cells[370].IsVisible);
            Assert.False(hm.Cells[370].IsEnabled);

            // Quartiles over [10,20,30,40,50,60,70,80]: lastIndex=7 -> cutoffs [20, 40, 60]
            Assert.Equal(0.0, hm.Cells[0].Intensity);
            Assert.Equal(0.28, hm.Cells[1].Intensity);
            Assert.Equal(0.48, hm.Cells[2].Intensity);
            Assert.Equal(0.48, hm.Cells[3].Intensity);
            Assert.Equal(0.72, hm.Cells[4].Intensity);
            Assert.Equal(0.72, hm.Cells[5].Intensity);
            Assert.Equal(1.0, hm.Cells[6].Intensity);
            Assert.Equal(1.0, hm.Cells[8].Intensity);

            // Selection range (inclusive indices 2..4).
            Assert.False(hm.Cells[1].IsSelected);
            Assert.True(hm.Cells[2].IsSelected);
            Assert.True(hm.Cells[3].IsSelected);
            Assert.True(hm.Cells[4].IsSelected);
            Assert.False(hm.Cells[5].IsSelected);

            // Unknown and OutsideRange flags.
            Assert.True(hm.Cells[9].IsUnknown);
            Assert.False(hm.Cells[10].IsEnabled);
            Assert.Contains("2025-01-02", hm.Cells[1].Tooltip);
            Assert.Equal(hm.Cells[1].Tooltip, hm.Cells[1].AutomationName);

            // Month labels clamped at column 50 with ColumnSpan = 3.
            Assert.True(hm.MonthLabels.Count >= 12);
            Assert.All(hm.MonthLabels, label =>
            {
                Assert.InRange(label.Column, 0, 50);
                Assert.Equal(3, label.ColumnSpan);
            });
            Assert.Equal(50, hm.MonthLabels.Last().Column);
        }

        [Fact]
        public void BuildHeatmap_HandlesTraeDefaultSelectionAndOutsideRangeTooltip()
        {
            var data = new UsageViewData
            {
                IsTrae = true,
                Range = UsageRangeNames.Heatmap,
                ExportedUtc = "2026-06-15T00:00:00Z",
                Series = new List<UsageSeriesPoint>
                {
                    new UsageSeriesPoint { Label = "2026-05-01", OutsideRange = true },
                    new UsageSeriesPoint
                    {
                        Label = "2026-05-02",
                        Records = 3,
                        RequestCount = 5,
                        TotalTokens = 1000,
                        BillableTokens = 500m,
                        CacheReadTokens = 200
                    }
                }
            };

            UsageHeatmapViewModelData hm = _engine.BuildHeatmap(
                data, UsageAppNames.Trae, UsageMetricKeys.Tokens, null, null, false);
            Assert.True(hm.IsVisible);
            Assert.Equal("仅显示近 30 天导出范围", hm.SelectionLabel);
            Assert.False(hm.ShowClearButton);
            Assert.False(hm.Cells[0].IsEnabled);
            Assert.Equal("2026-05-01 · 不在近 30 天导出范围", hm.Cells[0].Tooltip);
            Assert.Contains("计费 Token 500", hm.Cells[1].Tooltip);

            UsagePresentationSnapshot snap = _engine.BuildPresentation(
                data, null, new UsageQueryRequest { Range = UsageRangeNames.Heatmap, App = UsageAppNames.Trae },
                UsageMetricKeys.Tokens, null, "", false, "Connected", DateTimeOffset.UtcNow);
            Assert.Equal("热力图", snap.RangeLabel);
            Assert.False(snap.ShowChart);
            Assert.True(snap.ShowHeatmap);
            Assert.Equal("用量热力图 · 实际 Token", snap.ChartTitle);
            Assert.Empty(snap.ChartBars);
            Assert.Empty(snap.ChartYAxisLabels);

            UsageHeatmapViewModelData emptyTrae = _engine.BuildHeatmap(
                new UsageViewData { IsTrae = true, Range = UsageRangeNames.Heatmap },
                UsageAppNames.Trae, UsageMetricKeys.Tokens, null, null, false);
            Assert.False(emptyTrae.IsVisible);
            Assert.Equal("TRAE 暂无逐日用量数据，可查看套餐额度", emptyTrae.EmptyText);
        }

        [Fact]
        public void BuildRowDetailSections_FormatsClaudeAndTraeRows()
        {
            var claudeRow = new UsageDetailRow
            {
                Id = "msg-123",
                TimestampUtc = "2026-06-15T10:00:00Z",
                Model = "claude-opus-4",
                InputTokens = 100,
                OutputTokens = 200,
                CacheWriteTokens = 50,
                CacheReadTokens = 300,
                CacheHitRate = 66.7m,
                CostUsd = null,
                StopReason = "end_turn"
            };
            IReadOnlyList<UsageDetailSectionData> claudeSections = _engine.BuildRowDetailSections(claudeRow, isTrae: false);
            Assert.Equal(4, claudeSections.Count);
            Assert.Equal("基本信息", claudeSections[0].Title);
            Assert.Contains("数据来源：Claude Code 本地统计", claudeSections[0].Lines);
            Assert.Contains("记录 ID：msg-123", claudeSections[0].Lines);
            Assert.Contains("结束原因：end_turn", claudeSections[0].Lines);
            Assert.Contains("缓存命中率：66.7%", claudeSections[1].Lines);
            Assert.Equal("成本 (USD)", claudeSections[2].Title);
            Assert.Contains("合计：未定价", claudeSections[2].Lines);
            Assert.Equal("性能", claudeSections[3].Title);

            var traeRow = new UsageDetailRow
            {
                Id = "sess-99",
                TimestampUtc = "2026-06-15T10:00:00Z",
                Model = "gpt-5",
                Source = "IDE",
                Client = "TRAE",
                InputTokens = 1000,
                OutputTokens = 500,
                CacheWriteTokens = 0,
                CacheReadTokens = 200,
                TotalTokens = 1700,
                BillableTokens = 850m,
                OfficialTokens = 1600,
                Records = 2,
                RequestCount = 4
            };
            IReadOnlyList<UsageDetailSectionData> traeSections = _engine.BuildRowDetailSections(traeRow, isTrae: true);
            Assert.Equal(4, traeSections.Count);
            Assert.Contains("数据来源：TRAE 官方导出", traeSections[0].Lines);
            Assert.Contains("Session ID：sess-99", traeSections[0].Lines);
            Assert.Contains("实际 Token：1,700", traeSections[1].Lines);
            Assert.Equal("TRAE 计费估算与官网对照", traeSections[2].Title);
            Assert.Contains("计费 Token（实际 ÷ 2）：850", traeSections[2].Lines);
            Assert.Contains("官网 Token 消耗：1,600", traeSections[2].Lines);
            Assert.Equal("性能", traeSections[3].Title);

            Assert.Throws<ArgumentNullException>(() => _engine.BuildRowDetailSections(null!, isTrae: false));
        }
    }
}
