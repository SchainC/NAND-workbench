using System;
using System.Collections.Generic;
using System.Globalization;
using Workbench.Core.Contracts;

namespace Workbench.Core.Usage.Presentation
{
    public sealed class UsagePresentationEngine : IUsagePresentationEngine
    {
        public string FormatNumber(long? value) => UsageFormatters.FormatNumber(value);

        public string FormatCompact(double? value) => UsageFormatters.FormatCompact(value);

        public string FormatBillable(decimal? value) => UsageFormatters.FormatBillable(value);

        public string FormatQuotaNumber(decimal? value) => UsageFormatters.FormatQuotaNumber(value);

        public string FormatCost(decimal? costUsd) => UsageFormatters.FormatCost(costUsd);

        public string FormatCostShort(decimal? costUsd) => UsageFormatters.FormatCostShort(costUsd);

        public string FormatHitRate(decimal? hitRate) => UsageFormatters.FormatHitRate(hitRate);

        public string GetMetricField(string app, string metricKey) => UsageFormatters.GetMetricField(app, metricKey);

        public string GetMetricLabel(string app, string metricKey) => UsageFormatters.GetMetricLabel(app, metricKey);

        public string GetTraeStepText(string step) => UsageFormatters.GetTraeStepText(step);

        public int ComputeTotalPages(int totalRows, int pageSize)
        {
            int safePageSize = Math.Max(1, pageSize);
            int safeTotalRows = Math.Max(0, totalRows);
            return Math.Max(1, (int)Math.Ceiling(safeTotalRows / (double)safePageSize));
        }

        public UsagePresentationSnapshot BuildPresentation(
            UsageViewData? data,
            TraeQuotaSnapshot? quota,
            UsageQueryRequest query,
            string metricKey,
            DateTimeOffset? syncAt,
            string statusText,
            bool busy,
            string traeState,
            DateTimeOffset now)
        {
            UsageQueryRequest safeQuery = query ?? new UsageQueryRequest();
            string range = UsageFormatters.NormalizeRange(safeQuery.Range);
            string app = UsageFormatters.NormalizeApp(safeQuery.App);
            string normalizedMetric = UsageFormatters.NormalizeMetricKey(metricKey);
            bool isTraeApp = UsageFormatters.IsTraeApp(app);
            bool isClaudeApp = string.Equals(app, UsageAppNames.Claude, StringComparison.OrdinalIgnoreCase);
            bool dataIsTrae = data != null && data.IsTrae;
            bool unknownTrae = isTraeApp && !(dataIsTrae && !string.IsNullOrWhiteSpace(data?.ExportedUtc));
            bool isHeatmap = string.Equals(range, UsageRangeNames.Heatmap, StringComparison.OrdinalIgnoreCase);

            string rangeLabel = UsageFormatters.GetRangeLabel(range);
            string modelLabel = string.IsNullOrWhiteSpace(safeQuery.Model) ? "全部模型" : safeQuery.Model;
            string metricLabel = UsageFormatters.GetMetricLabel(app, normalizedMetric);

            UsageSummaryMetrics? summary = data?.Summary;
            bool isLoading = busy && summary == null;
            bool zeroKnown = false;
            if (!unknownTrae && summary != null)
            {
                zeroKnown = isTraeApp
                    ? summary.Records == 0 && (!summary.RequestCount.HasValue || summary.RequestCount.Value == 0)
                    : summary.RequestCount.HasValue && summary.RequestCount.Value == 0;
            }
            string? placeholder = isLoading
                ? "…"
                : ((zeroKnown || unknownTrae || summary == null) ? "—" : null);

            List<UsageKpiCardData> kpiCards = BuildKpiCards(data, summary, isTraeApp, normalizedMetric, placeholder);
            (string subInput, string subOutput, string subWrite, string subRead) =
                BuildSubTokenTexts(data, summary, isLoading, placeholder != null);
            UsageQuotaBannerData quotaBanner = BuildQuotaBanner(quota, isClaudeApp, unknownTrae);

            UsageHeatmapViewModelData heatmap;
            List<UsageChartBarItem> chartBars;
            List<string> chartYAxisLabels;
            string chartTitle;
            string chartEmptyText;

            if (isHeatmap)
            {
                heatmap = UsageHeatmapBuilder.Build(
                    data,
                    app,
                    normalizedMetric,
                    safeQuery.SelectionStart,
                    safeQuery.SelectionEnd,
                    busy);
                chartBars = new List<UsageChartBarItem>();
                chartYAxisLabels = new List<string>();
                chartTitle = heatmap.Title;
                chartEmptyText = heatmap.IsVisible ? string.Empty : heatmap.EmptyText;
            }
            else
            {
                heatmap = new UsageHeatmapViewModelData
                {
                    Title = "用量热力图 · " + metricLabel,
                    IsVisible = false
                };
                string granularity = dataIsTrae
                    ? "按天"
                    : (string.Equals(range, UsageRangeNames.Today, StringComparison.OrdinalIgnoreCase) ? "按小时" : "按天");
                chartTitle = metricLabel + " · " + granularity;
                (chartBars, chartYAxisLabels) = BuildTrendChart(data, app, isTraeApp, dataIsTrae, normalizedMetric, metricLabel);
                chartEmptyText = chartBars.Count == 0 ? "暂无趋势数据" : string.Empty;
            }

            List<UsageFormattedModelRow> modelRows = BuildModelRows(data, dataIsTrae);
            List<UsageFormattedDetailRow> detailRows = BuildDetailRows(data, dataIsTrae, now);
            List<string> modelOptions = BuildModelOptions(data);

            int totalRows = data != null ? Math.Max(0, data.TotalRows) : 0;
            int pageSize = safeQuery.PageSize > 0
                ? safeQuery.PageSize
                : (data != null && data.PageSize > 0 ? data.PageSize : 20);
            int totalPages = ComputeTotalPages(totalRows, pageSize);
            int requestedPage = safeQuery.Page > 0
                ? safeQuery.Page
                : (data != null && data.Page > 0 ? data.Page : 1);
            int page = Math.Max(1, Math.Min(totalPages, requestedPage));

            string effectiveStatus = !string.IsNullOrEmpty(statusText)
                ? statusText
                : (busy ? "查询中…" : "已更新");

            return new UsagePresentationSnapshot
            {
                Range = range,
                App = app,
                MetricKey = normalizedMetric,
                RangeLabel = rangeLabel,
                ModelLabel = modelLabel,
                ChartTitle = chartTitle,
                ChartEmptyText = chartEmptyText,
                ShowChart = !isHeatmap,
                ShowHeatmap = isHeatmap,
                KpiCards = kpiCards,
                SubInputText = subInput,
                SubOutputText = subOutput,
                SubCacheWriteText = subWrite,
                SubCacheReadText = subRead,
                QuotaBanner = quotaBanner,
                ChartBars = chartBars,
                ChartYAxisLabels = chartYAxisLabels,
                Heatmap = heatmap,
                ModelRows = modelRows,
                DetailRows = detailRows,
                ModelOptions = modelOptions,
                TotalRows = totalRows,
                Page = page,
                TotalPages = totalPages,
                PageSize = pageSize,
                PageSummaryText = "共 " + totalRows.ToString(CultureInfo.InvariantCulture) + " 条记录",
                SyncLabelText = BuildSyncLabelText(data, isTraeApp, syncAt, busy, traeState, now),
                StatusText = effectiveStatus
            };
        }

        public UsageHeatmapViewModelData BuildHeatmap(
            UsageViewData? data,
            string app,
            string metricKey,
            DateTime? selectionStart,
            DateTime? selectionEnd,
            bool busy) =>
            UsageHeatmapBuilder.Build(data, app, metricKey, selectionStart, selectionEnd, busy);

        public IReadOnlyList<UsageDetailSectionData> BuildRowDetailSections(UsageDetailRow row, bool isTrae)
        {
            if (row == null)
            {
                throw new ArgumentNullException(nameof(row));
            }

            var sections = new List<UsageDetailSectionData>(4);

            var basicLines = new List<string>
            {
                "时间：" + UsageFormatters.ValueOrDash(row.TimestampUtc),
                "模型：" + UsageFormatters.ValueOrDash(row.Model),
                "数据来源：" + (isTrae ? "TRAE 官方导出" : "Claude Code 本地统计")
            };
            if (isTrae)
            {
                basicLines.Add("消耗来源：" + UsageFormatters.ValueOrDash(row.Source));
                basicLines.Add("客户端：" + UsageFormatters.ValueOrDash(row.Client));
                basicLines.Add("Session ID：" + UsageFormatters.ValueOrDash(row.Id));
            }
            else
            {
                basicLines.Add("记录 ID：" + UsageFormatters.ValueOrDash(row.Id));
                if (!string.IsNullOrWhiteSpace(row.StopReason))
                {
                    basicLines.Add("结束原因：" + row.StopReason);
                }
            }
            sections.Add(new UsageDetailSectionData { Title = "基本信息", Lines = basicLines });

            var tokenLines = new List<string>
            {
                (isTrae ? "输入：" : "新增输入：") + FormatNumber(row.InputTokens),
                "输出：" + FormatNumber(row.OutputTokens),
                (isTrae ? "缓存写入/命中：" : "缓存写入：") + FormatNumber(row.CacheWriteTokens),
                (isTrae ? "读取缓存：" : "缓存命中：") + FormatNumber(row.CacheReadTokens)
            };
            if (isTrae)
            {
                if (row.TotalTokens.HasValue)
                {
                    tokenLines.Add("实际 Token：" + FormatNumber(row.TotalTokens));
                }
            }
            else
            {
                tokenLines.Add("缓存命中率：" + FormatHitRate(row.CacheHitRate));
            }
            sections.Add(new UsageDetailSectionData { Title = "Tokens 用量", Lines = tokenLines });

            if (isTrae)
            {
                sections.Add(new UsageDetailSectionData
                {
                    Title = "TRAE 计费估算与官网对照",
                    Lines = new List<string>
                    {
                        "记录数：" + FormatNumber(row.Records),
                        "模型调用次数：" + FormatNumber(row.RequestCount),
                        "计费 Token（实际 ÷ 2）：" + FormatBillable(row.BillableTokens),
                        "官网 Token 消耗：" + FormatNumber(row.OfficialTokens)
                    }
                });
            }
            else
            {
                sections.Add(new UsageDetailSectionData
                {
                    Title = "成本 (USD)",
                    Lines = new List<string>
                    {
                        "合计：" + (row.CostUsd.HasValue ? FormatCost(row.CostUsd) : "未定价")
                    }
                });
            }

            sections.Add(new UsageDetailSectionData
            {
                Title = "性能",
                Lines = new List<string> { "耗时 / 首字：本地统计不含耗时与首字时间" }
            });

            return sections;
        }

        private static List<UsageKpiCardData> BuildKpiCards(
            UsageViewData? data,
            UsageSummaryMetrics? summary,
            bool isTraeApp,
            string normalizedMetric,
            string? placeholder)
        {
            string tokensLabel = isTraeApp ? "实际 Token" : "Token 总量";
            string costLabel = isTraeApp ? "用量记录" : "总成本 · USD";
            string requestsLabel = isTraeApp ? "模型调用次数" : "总请求数";
            string hitRateLabel = isTraeApp ? "读取缓存 Token" : "缓存命中率";

            string tokensPrimary = placeholder ?? "—";
            string tokensSecondary = string.Empty;
            string costPrimary = placeholder ?? "—";
            string costSecondary = string.Empty;
            string requestsPrimary = placeholder ?? "—";
            string hitRatePrimary = placeholder ?? "—";
            string hitRateSecondary = string.Empty;

            if (placeholder == null && summary != null)
            {
                if (isTraeApp)
                {
                    costPrimary = UsageFormatters.FormatNumber(summary.Records);
                    requestsPrimary = UsageFormatters.FormatNumber(summary.RequestCount);
                    if (summary.TotalTokens.HasValue)
                    {
                        tokensPrimary = UsageFormatters.FormatCompact(summary.TotalTokens.Value);
                    }
                    if (summary.BillableTokens.HasValue)
                    {
                        tokensSecondary = "计费 Token（实际 ÷ 2） " + UsageFormatters.FormatBillable(summary.BillableTokens);
                    }
                    if (summary.CacheReadTokens.HasValue)
                    {
                        hitRatePrimary = UsageFormatters.FormatCompact(summary.CacheReadTokens.Value);
                        hitRateSecondary = UsageFormatters.FormatNumber(summary.CacheReadTokens.Value);
                    }
                }
                else
                {
                    if (summary.CostUsd.HasValue && summary.UnpricedCount <= 0)
                    {
                        costPrimary = UsageFormatters.FormatCostShort(summary.CostUsd);
                        costSecondary = UsageFormatters.FormatCost(summary.CostUsd);
                    }
                    else if (summary.UnpricedCount > 0)
                    {
                        costSecondary = "含 " + summary.UnpricedCount.ToString(CultureInfo.InvariantCulture) + " 条未定价";
                    }

                    requestsPrimary = UsageFormatters.FormatNumber(summary.RequestCount);

                    long? resolvedTokens = ResolveClaudeSummaryTotalTokens(data, summary);
                    if (resolvedTokens.HasValue)
                    {
                        tokensPrimary = UsageFormatters.FormatCompact(resolvedTokens.Value);
                        tokensSecondary = UsageFormatters.FormatNumber(resolvedTokens.Value);
                    }

                    hitRatePrimary = UsageFormatters.FormatHitRate(summary.CacheHitRate);
                }
            }

            return new List<UsageKpiCardData>(4)
            {
                new UsageKpiCardData
                {
                    MetricKey = UsageMetricKeys.Tokens,
                    Label = tokensLabel,
                    PrimaryValue = tokensPrimary,
                    SecondaryText = tokensSecondary,
                    IsSelected = string.Equals(normalizedMetric, UsageMetricKeys.Tokens, StringComparison.OrdinalIgnoreCase),
                    IsVisible = true
                },
                new UsageKpiCardData
                {
                    MetricKey = UsageMetricKeys.Cost,
                    Label = costLabel,
                    PrimaryValue = costPrimary,
                    SecondaryText = costSecondary,
                    IsSelected = string.Equals(normalizedMetric, UsageMetricKeys.Cost, StringComparison.OrdinalIgnoreCase),
                    IsVisible = true
                },
                new UsageKpiCardData
                {
                    MetricKey = UsageMetricKeys.Requests,
                    Label = requestsLabel,
                    PrimaryValue = requestsPrimary,
                    SecondaryText = string.Empty,
                    IsSelected = string.Equals(normalizedMetric, UsageMetricKeys.Requests, StringComparison.OrdinalIgnoreCase),
                    IsVisible = true
                },
                new UsageKpiCardData
                {
                    MetricKey = UsageMetricKeys.HitRate,
                    Label = hitRateLabel,
                    PrimaryValue = hitRatePrimary,
                    SecondaryText = hitRateSecondary,
                    IsSelected = string.Equals(normalizedMetric, UsageMetricKeys.HitRate, StringComparison.OrdinalIgnoreCase),
                    IsVisible = true
                }
            };
        }

        private static long? ResolveClaudeSummaryTotalTokens(UsageViewData? data, UsageSummaryMetrics summary)
        {
            if (summary.TotalTokens.HasValue)
            {
                return summary.TotalTokens.Value;
            }
            if (data?.Models == null || data.Models.Count == 0)
            {
                return null;
            }
            long sum = 0L;
            bool seen = false;
            for (int i = 0; i < data.Models.Count; i++)
            {
                UsageModelStats model = data.Models[i];
                if (model.InputTokens.HasValue) { sum += model.InputTokens.Value; seen = true; }
                if (model.OutputTokens.HasValue) { sum += model.OutputTokens.Value; seen = true; }
                if (model.CacheWriteTokens.HasValue) { sum += model.CacheWriteTokens.Value; seen = true; }
                if (model.CacheReadTokens.HasValue) { sum += model.CacheReadTokens.Value; seen = true; }
            }
            return seen ? sum : null;
        }

        private static (string Input, string Output, string CacheWrite, string CacheRead) BuildSubTokenTexts(
            UsageViewData? data,
            UsageSummaryMetrics? summary,
            bool isLoading,
            bool usePlaceholder)
        {
            bool hasSummaryPart = summary != null && (
                summary.InputTokens.HasValue
                || summary.OutputTokens.HasValue
                || summary.CacheWriteTokens.HasValue
                || summary.CacheReadTokens.HasValue);

            long? input = null;
            long? output = null;
            long? cacheWrite = null;
            long? cacheRead = null;

            if (hasSummaryPart && summary != null)
            {
                input = summary.InputTokens;
                output = summary.OutputTokens;
                cacheWrite = summary.CacheWriteTokens;
                cacheRead = summary.CacheReadTokens;
            }
            else if (data?.Models != null && data.Models.Count > 0)
            {
                long sumIn = 0L, sumOut = 0L, sumWrite = 0L, sumRead = 0L;
                bool hasIn = false, hasOut = false, hasWrite = false, hasRead = false;
                for (int i = 0; i < data.Models.Count; i++)
                {
                    UsageModelStats m = data.Models[i];
                    if (m.InputTokens.HasValue) { sumIn += m.InputTokens.Value; hasIn = true; }
                    if (m.OutputTokens.HasValue) { sumOut += m.OutputTokens.Value; hasOut = true; }
                    if (m.CacheWriteTokens.HasValue) { sumWrite += m.CacheWriteTokens.Value; hasWrite = true; }
                    if (m.CacheReadTokens.HasValue) { sumRead += m.CacheReadTokens.Value; hasRead = true; }
                }
                input = hasIn ? sumIn : null;
                output = hasOut ? sumOut : null;
                cacheWrite = hasWrite ? sumWrite : null;
                cacheRead = hasRead ? sumRead : null;
            }

            string FormatPart(long? val)
            {
                if (usePlaceholder || !val.HasValue)
                {
                    return isLoading ? "…" : "—";
                }
                return UsageFormatters.FormatCompact(val.Value);
            }

            return (FormatPart(input), FormatPart(output), FormatPart(cacheWrite), FormatPart(cacheRead));
        }

        private static UsageQuotaBannerData BuildQuotaBanner(
            TraeQuotaSnapshot? quota,
            bool isClaudeApp,
            bool unknownTrae)
        {
            bool isVisible = !isClaudeApp && !(unknownTrae && quota == null);
            bool hasQuota = quota != null
                && UsageFormatters.TryParseDecimal(quota.Total, out decimal total)
                && UsageFormatters.TryParseDecimal(quota.Used, out decimal used);

            if (!hasQuota)
            {
                return new UsageQuotaBannerData
                {
                    IsVisible = isVisible,
                    HasQuota = false,
                    SummaryText = "同步或手工录入后显示",
                    DetailText = "额度未记录",
                    ProgressRatio = 0.0,
                    ResetText = string.Empty,
                    Tone = "Neutral"
                };
            }

            UsageFormatters.TryParseDecimal(quota!.Total, out decimal parsedTotal);
            UsageFormatters.TryParseDecimal(quota.Used, out decimal parsedUsed);

            string unit = string.IsNullOrWhiteSpace(quota.Unit) ? "额度" : quota.Unit;
            string summaryText = UsageFormatters.FormatQuotaNumber(parsedUsed)
                + " / " + UsageFormatters.FormatQuotaNumber(parsedTotal)
                + " " + unit;
            string sourceLabel = (quota.Source ?? string.Empty).Trim() switch
            {
                "manual" => "手工记录",
                "official_import" => "官方导入",
                "手工记录" => "手工记录",
                "官方导入" => "官方导入",
                "" => "手工记录",
                string other => "来源：" + other
            };
            string resetText = quota.ResetText ?? string.Empty;
            string detailText = string.IsNullOrWhiteSpace(resetText)
                ? sourceLabel
                : sourceLabel + " · " + resetText;

            double ratio = 0.0;
            if (parsedTotal > 0m)
            {
                ratio = Math.Clamp((double)(parsedUsed / parsedTotal), 0.0, 1.0);
                if (double.IsNaN(ratio) || double.IsInfinity(ratio))
                {
                    ratio = 0.0;
                }
            }

            string tone = ratio >= 0.9 ? "Danger" : (ratio >= 0.75 ? "Warning" : "Normal");
            return new UsageQuotaBannerData
            {
                IsVisible = isVisible,
                HasQuota = true,
                SummaryText = summaryText,
                DetailText = detailText,
                ProgressRatio = ratio,
                ResetText = resetText,
                Tone = tone
            };
        }

        private static (List<UsageChartBarItem> Bars, List<string> YAxisLabels) BuildTrendChart(
            UsageViewData? data,
            string app,
            bool isTraeApp,
            bool dataIsTrae,
            string normalizedMetric,
            string metricLabel)
        {
            bool dataMatchesApp = data != null && (isTraeApp == dataIsTrae);
            List<UsageSeriesPoint>? series = dataMatchesApp ? data!.Series : null;
            if (series == null || series.Count == 0)
            {
                return (new List<UsageChartBarItem>(), new List<string>());
            }

            string field = UsageFormatters.GetMetricField(app, normalizedMetric);
            var values = new double?[series.Count];
            var numeric = new List<double>();
            for (int i = 0; i < series.Count; i++)
            {
                double? value = UsageFormatters.GetSeriesMetricValue(series[i], field);
                values[i] = value;
                if (value.HasValue)
                {
                    numeric.Add(value.Value);
                }
            }

            double domainMin = 0.0;
            double domainMax = 1.0;
            bool allZero = false;
            if (normalizedMetric == UsageMetricKeys.HitRate && !dataIsTrae && numeric.Count > 0)
            {
                double minValue = double.MaxValue;
                for (int i = 0; i < numeric.Count; i++)
                {
                    if (numeric[i] < minValue)
                    {
                        minValue = numeric[i];
                    }
                }
                minValue = Math.Clamp(minValue, 0.0, 100.0);
                double padded = minValue - Math.Max((100.0 - minValue) / 2.0, 2.0);
                double floor = Math.Floor(padded / 5.0) * 5.0;
                if (floor < 50.0)
                {
                    floor = 0.0;
                }
                domainMin = floor;
                domainMax = 100.0;
            }
            else if (numeric.Count > 0)
            {
                double maxVal = double.MinValue;
                for (int i = 0; i < numeric.Count; i++)
                {
                    if (numeric[i] > maxVal)
                    {
                        maxVal = numeric[i];
                    }
                }
                if (maxVal <= 0.0)
                {
                    domainMax = 1.0;
                    allZero = true;
                }
                else
                {
                    domainMax = maxVal;
                }
            }
            else
            {
                allZero = true;
            }

            var tickTexts = new string[3];
            for (int tick = 0; tick <= 2; tick++)
            {
                double tickValue = domainMin + (domainMax - domainMin) * (tick / 2.0);
                tickTexts[tick] = UsageFormatters.FormatMetricAxis(app, normalizedMetric, tickValue);
            }

            var yAxisLabels = new List<string>(3)
            {
                tickTexts[0],
                !allZero && tickTexts[1] != tickTexts[0] && tickTexts[1] != tickTexts[2]
                    ? tickTexts[1]
                    : string.Empty,
                allZero ? string.Empty : tickTexts[2]
            };

            bool spansMultipleYears = false;
            if (DateTime.TryParseExact(
                    series[0].Label,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out DateTime firstDate)
                && DateTime.TryParseExact(
                    series[series.Count - 1].Label,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out DateTime lastDate)
                && firstDate.Year != lastDate.Year)
            {
                spansMultipleYears = true;
            }

            var bars = new List<UsageChartBarItem>(series.Count);
            double span = domainMax - domainMin;
            for (int i = 0; i < series.Count; i++)
            {
                UsageSeriesPoint point = series[i];
                double? value = values[i];
                double heightRatio = 0.0;
                if (value.HasValue && span > 0.0)
                {
                    heightRatio = Math.Clamp((value.Value - domainMin) / span, 0.0, 1.0);
                }

                string tooltipValue = UsageFormatters.FormatMetricTooltip(app, normalizedMetric, value);
                string tooltip = point.Label + "\n" + metricLabel + ": " + tooltipValue;
                string axisLabel = point.Label;
                if (DateTime.TryParseExact(
                    axisLabel,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out DateTime pointDate))
                {
                    axisLabel = spansMultipleYears
                        ? pointDate.ToString("yy-MM-dd", CultureInfo.InvariantCulture)
                        : pointDate.ToString("MM-dd", CultureInfo.InvariantCulture);
                }

                bars.Add(new UsageChartBarItem
                {
                    Label = point.Label,
                    Value = value,
                    HeightRatio = heightRatio,
                    IsUnknown = !value.HasValue && (point.RequestCount ?? 0L) > 0L,
                    OutsideRange = point.OutsideRange,
                    Tooltip = tooltip,
                    AxisLabel = axisLabel
                });
            }

            return (bars, yAxisLabels);
        }

        private static List<UsageFormattedModelRow> BuildModelRows(UsageViewData? data, bool dataIsTrae)
        {
            var result = new List<UsageFormattedModelRow>();
            if (data?.Models == null)
            {
                return result;
            }

            for (int i = 0; i < data.Models.Count; i++)
            {
                UsageModelStats model = data.Models[i];
                if (model == null)
                {
                    continue;
                }

                long? totalTokens = ResolveRowTotalTokens(
                    dataIsTrae,
                    model.TotalTokens,
                    model.InputTokens,
                    model.OutputTokens,
                    model.CacheWriteTokens,
                    model.CacheReadTokens);

                result.Add(new UsageFormattedModelRow
                {
                    Model = model.Model ?? string.Empty,
                    RequestCountText = model.RequestCount.HasValue ? UsageFormatters.FormatCompact(model.RequestCount.Value) : "—",
                    RecordsText = UsageFormatters.FormatCompact(model.Records),
                    TotalTokensText = totalTokens.HasValue ? UsageFormatters.FormatCompact(totalTokens.Value) : "—",
                    BillableTokensText = UsageFormatters.FormatBillable(model.BillableTokens),
                    InputText = model.InputTokens.HasValue ? UsageFormatters.FormatCompact(model.InputTokens.Value) : "—",
                    OutputText = model.OutputTokens.HasValue ? UsageFormatters.FormatCompact(model.OutputTokens.Value) : "—",
                    CacheWriteText = model.CacheWriteTokens.HasValue ? UsageFormatters.FormatCompact(model.CacheWriteTokens.Value) : "—",
                    CacheReadText = model.CacheReadTokens.HasValue ? UsageFormatters.FormatCompact(model.CacheReadTokens.Value) : "—",
                    CostText = model.CostUsd.HasValue ? UsageFormatters.FormatCost(model.CostUsd) : "未定价",
                    CacheHitRateText = UsageFormatters.FormatHitRate(model.CacheHitRate),
                    SortTotalTokens = totalTokens ?? 0L,
                    SortCost = model.CostUsd ?? 0m,
                    RawStats = model
                });
            }

            return result;
        }

        private static List<UsageFormattedDetailRow> BuildDetailRows(UsageViewData? data, bool dataIsTrae, DateTimeOffset now)
        {
            var result = new List<UsageFormattedDetailRow>();
            if (data?.Rows == null)
            {
                return result;
            }

            for (int i = 0; i < data.Rows.Count; i++)
            {
                UsageDetailRow row = data.Rows[i];
                if (row == null)
                {
                    continue;
                }

                (string timeText, string timeFull) = UsageFormatters.FormatRowTimestamp(row.TimestampUtc, dataIsTrae, now);
                long? totalTokens = ResolveRowTotalTokens(
                    dataIsTrae,
                    row.TotalTokens,
                    row.InputTokens,
                    row.OutputTokens,
                    row.CacheWriteTokens,
                    row.CacheReadTokens);

                result.Add(new UsageFormattedDetailRow
                {
                    Id = row.Id ?? string.Empty,
                    TimeText = timeText,
                    TimeFull = timeFull,
                    TimestampUtc = row.TimestampUtc ?? string.Empty,
                    Model = row.Model ?? string.Empty,
                    Client = row.Client ?? string.Empty,
                    Source = row.Source ?? string.Empty,
                    InputText = row.InputTokens.HasValue ? UsageFormatters.FormatCompact(row.InputTokens.Value) : "—",
                    OutputText = row.OutputTokens.HasValue ? UsageFormatters.FormatCompact(row.OutputTokens.Value) : "—",
                    CacheWriteText = row.CacheWriteTokens.HasValue ? UsageFormatters.FormatCompact(row.CacheWriteTokens.Value) : "—",
                    CacheReadText = row.CacheReadTokens.HasValue ? UsageFormatters.FormatCompact(row.CacheReadTokens.Value) : "—",
                    TotalTokensText = totalTokens.HasValue ? UsageFormatters.FormatCompact(totalTokens.Value) : "—",
                    BillableTokensText = UsageFormatters.FormatBillable(row.BillableTokens),
                    CostText = row.CostUsd.HasValue ? UsageFormatters.FormatCost(row.CostUsd) : "未定价",
                    CacheHitRateText = UsageFormatters.FormatHitRate(row.CacheHitRate),
                    RequestCountText = row.RequestCount.HasValue ? UsageFormatters.FormatCompact(row.RequestCount.Value) : "—",
                    StopReason = row.StopReason ?? string.Empty,
                    SortTotalTokens = totalTokens ?? 0L,
                    SortCost = row.CostUsd ?? 0m,
                    RawRow = row
                });
            }

            return result;
        }

        private static long? ResolveRowTotalTokens(
            bool dataIsTrae,
            long? totalTokens,
            long? inputTokens,
            long? outputTokens,
            long? cacheWriteTokens,
            long? cacheReadTokens)
        {
            if (dataIsTrae)
            {
                return totalTokens;
            }
            if (inputTokens.HasValue || outputTokens.HasValue || cacheWriteTokens.HasValue || cacheReadTokens.HasValue)
            {
                return (inputTokens ?? 0L)
                    + (outputTokens ?? 0L)
                    + (cacheWriteTokens ?? 0L)
                    + (cacheReadTokens ?? 0L);
            }
            return totalTokens;
        }

        private static List<string> BuildModelOptions(UsageViewData? data)
        {
            var options = new List<string>();
            if (data?.ModelOptions == null)
            {
                return options;
            }
            for (int i = 0; i < data.ModelOptions.Count; i++)
            {
                string opt = data.ModelOptions[i];
                if (!string.IsNullOrWhiteSpace(opt))
                {
                    options.Add(opt);
                }
            }
            return options;
        }

        private static string BuildSyncLabelText(
            UsageViewData? data,
            bool isTraeApp,
            DateTimeOffset? syncAt,
            bool busy,
            string? traeState,
            DateTimeOffset now)
        {
            string text = "立即同步";
            if (busy)
            {
                text = "同步中…";
            }
            else if (syncAt.HasValue)
            {
                double minutes = Math.Max(0.0, Math.Floor((now - syncAt.Value).TotalMinutes));
                if (minutes < 1.0)
                {
                    text = "刚刚同步";
                }
                else if (minutes < 60.0)
                {
                    text = ((int)minutes).ToString(CultureInfo.InvariantCulture) + " 分钟前同步";
                }
                else
                {
                    double hours = Math.Floor(minutes / 60.0);
                    if (hours < 24.0)
                    {
                        text = ((int)hours).ToString(CultureInfo.InvariantCulture) + " 小时前同步";
                    }
                    else
                    {
                        text = ((int)Math.Floor(hours / 24.0)).ToString(CultureInfo.InvariantCulture) + " 天前同步";
                    }
                }
            }

            if (isTraeApp)
            {
                string state = !string.IsNullOrWhiteSpace(traeState)
                    ? traeState.Trim()
                    : (data != null && !string.IsNullOrWhiteSpace(data.ExportedUtc) ? "Saved" : "New");
                string? action = state.ToUpperInvariant() switch
                {
                    "NEW" => "连接 TRAE",
                    "LOGIN" => "重新登录",
                    "RUNNING" => "查看进度",
                    "FAILED" => "查看原因",
                    _ => null
                };
                if (action != null)
                {
                    text = action;
                }
            }

            return text;
        }
    }
}
