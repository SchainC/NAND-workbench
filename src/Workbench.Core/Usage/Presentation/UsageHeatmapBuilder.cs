using System;
using System.Collections.Generic;
using System.Globalization;
using Workbench.Core.Contracts;

namespace Workbench.Core.Usage.Presentation
{
    internal static class UsageHeatmapBuilder
    {
        public const int WeekCount = 53;
        public const int DaysPerWeek = 7;
        public const int CellCount = WeekCount * DaysPerWeek;
        public const int MaxMonthLabelColumn = 50;
        public const int MonthLabelColumnSpan = 3;

        public static UsageHeatmapViewModelData Build(
            UsageViewData? data,
            string? app,
            string? metricKey,
            DateTime? selectionStart,
            DateTime? selectionEnd,
            bool busy)
        {
            string normalizedApp = UsageFormatters.NormalizeApp(app);
            string normalizedMetric = UsageFormatters.NormalizeMetricKey(metricKey);
            string field = UsageFormatters.GetMetricField(normalizedApp, normalizedMetric);
            string metricLabel = UsageFormatters.GetMetricLabel(normalizedApp, normalizedMetric);
            string title = "用量热力图 · " + metricLabel;

            bool isTraeApp = UsageFormatters.IsTraeApp(normalizedApp);
            bool isTraeData = data != null && data.IsTrae;
            bool hasExportedUtc = data != null && !string.IsNullOrWhiteSpace(data.ExportedUtc);
            List<UsageSeriesPoint>? series = data?.Series;

            bool isEmpty = data == null
                || (isTraeApp && !hasExportedUtc)
                || !string.Equals(data.Range, UsageRangeNames.Heatmap, StringComparison.OrdinalIgnoreCase)
                || series == null
                || series.Count == 0;

            if (isEmpty || !DateTime.TryParseExact(
                series![0].Label,
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out DateTime firstDate))
            {
                return new UsageHeatmapViewModelData
                {
                    Title = title,
                    IsVisible = false,
                    EmptyText = isTraeApp
                        ? "TRAE 暂无逐日用量数据，可查看套餐额度"
                        : (busy ? "正在读取逐日用量…" : "暂无逐日用量数据"),
                    SelectionLabel = isTraeApp ? "仅显示近 30 天导出范围" : "选择一天，或按住 Shift 点击选区间",
                    ShowClearButton = false
                };
            }

            (DateTime? start, DateTime? end) = NormalizeSelection(selectionStart, selectionEnd);
            bool hasSelection = start.HasValue && end.HasValue;

            var monthLabels = BuildMonthLabels(firstDate, series.Count);
            double[] cutoffs = ComputeQuartileCutoffs(series, field);
            var cells = new List<UsageHeatmapCellItem>(CellCount);
            bool hasUnknown = false;

            for (int index = 0; index < CellCount; index++)
            {
                DateTime cellDate = firstDate.AddDays(index);
                int row = index % DaysPerWeek;
                int column = index / DaysPerWeek;

                if (index >= series.Count)
                {
                    cells.Add(new UsageHeatmapCellItem
                    {
                        Index = index,
                        Row = row,
                        Column = column,
                        Date = cellDate,
                        Intensity = 0.0,
                        IsVisible = false,
                        IsEnabled = false
                    });
                    continue;
                }

                UsageSeriesPoint point = series[index];
                double? value = UsageFormatters.GetSeriesMetricValue(point, field);
                double intensity = ComputeIntensity(value, cutoffs);
                bool isUnknown = !value.HasValue && (point.RequestCount ?? 0L) > 0L;
                hasUnknown = hasUnknown || isUnknown;
                bool isSelected = hasSelection && cellDate >= start!.Value && cellDate <= end!.Value;
                string detail = BuildCellTooltip(point, isTraeData);

                cells.Add(new UsageHeatmapCellItem
                {
                    Index = index,
                    Row = row,
                    Column = column,
                    Date = cellDate,
                    Intensity = intensity,
                    IsVisible = true,
                    IsEnabled = !point.OutsideRange,
                    IsUnknown = isUnknown,
                    IsSelected = isSelected,
                    Tooltip = detail,
                    AutomationName = detail
                });
            }

            string selectionLabel = BuildSelectionLabel(series, isTraeData, start, end);
            return new UsageHeatmapViewModelData
            {
                Title = title,
                IsVisible = true,
                EmptyText = string.Empty,
                HasUnknown = hasUnknown,
                FirstDate = firstDate,
                MonthLabels = monthLabels,
                Cells = cells,
                SelectionLabel = selectionLabel,
                ShowClearButton = hasSelection
            };
        }

        private static (DateTime? Start, DateTime? End) NormalizeSelection(DateTime? selectionStart, DateTime? selectionEnd)
        {
            if (!selectionStart.HasValue && !selectionEnd.HasValue)
            {
                return (null, null);
            }
            if (selectionStart.HasValue && !selectionEnd.HasValue)
            {
                DateTime single = selectionStart.Value.Date;
                return (single, single);
            }
            if (!selectionStart.HasValue && selectionEnd.HasValue)
            {
                DateTime single = selectionEnd.Value.Date;
                return (single, single);
            }
            DateTime a = selectionStart!.Value.Date;
            DateTime b = selectionEnd!.Value.Date;
            return a <= b ? (a, b) : (b, a);
        }

        private static List<UsageHeatmapMonthLabel> BuildMonthLabels(DateTime firstDate, int seriesCount)
        {
            var labels = new List<UsageHeatmapMonthLabel>();
            DateTime lastDate = firstDate.AddDays(seriesCount - 1);
            for (DateTime month = firstDate; month <= lastDate; month = month.AddDays(1 - month.Day).AddMonths(1))
            {
                int column = (int)Math.Floor((month - firstDate).TotalDays / DaysPerWeek);
                labels.Add(new UsageHeatmapMonthLabel
                {
                    Text = month.Month.ToString(CultureInfo.InvariantCulture) + "月",
                    Column = Math.Min(MaxMonthLabelColumn, Math.Max(0, column)),
                    ColumnSpan = MonthLabelColumnSpan
                });
            }
            return labels;
        }

        private static double[] ComputeQuartileCutoffs(IReadOnlyList<UsageSeriesPoint> series, string field)
        {
            var positive = new List<double>();
            for (int i = 0; i < series.Count; i++)
            {
                double? value = UsageFormatters.GetSeriesMetricValue(series[i], field);
                if (value.HasValue && value.Value > 0.0)
                {
                    positive.Add(value.Value);
                }
            }
            if (positive.Count == 0)
            {
                return Array.Empty<double>();
            }
            positive.Sort();
            int lastIndex = positive.Count - 1;
            return new[]
            {
                positive[(int)Math.Floor(lastIndex * 0.25)],
                positive[(int)Math.Floor(lastIndex * 0.5)],
                positive[(int)Math.Floor(lastIndex * 0.75)]
            };
        }

        private static double ComputeIntensity(double? value, double[] cutoffs)
        {
            if (!value.HasValue || value.Value <= 0.0 || cutoffs.Length < 3)
            {
                return 0.0;
            }
            double number = value.Value;
            if (number >= cutoffs[2])
            {
                return 1.0;
            }
            if (number >= cutoffs[1])
            {
                return 0.72;
            }
            if (number >= cutoffs[0])
            {
                return 0.48;
            }
            return 0.28;
        }

        private static string BuildCellTooltip(UsageSeriesPoint point, bool isTraeData)
        {
            if (isTraeData)
            {
                if (point.OutsideRange)
                {
                    return point.Label + " · 不在近 30 天导出范围";
                }
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "{0} · {1} 条 · {2} 次模型调用 · 实际 Token {3} · 计费 Token {4} · 读取缓存 {5}",
                    point.Label,
                    UsageFormatters.FormatNumber(point.Records),
                    UsageFormatters.FormatNumber(point.RequestCount),
                    UsageFormatters.FormatNumber(point.TotalTokens),
                    UsageFormatters.FormatBillable(point.BillableTokens),
                    UsageFormatters.FormatNumber(point.CacheReadTokens));
            }

            string rateText = point.CacheHitRate.HasValue
                ? UsageFormatters.FormatHitRate(point.CacheHitRate)
                : "—";
            return string.Format(
                CultureInfo.InvariantCulture,
                "{0}  ·  {1} 次请求  ·  {2} Token  ·  成本 {3}  ·  命中率 {4}",
                point.Label,
                UsageFormatters.FormatNumber(point.RequestCount),
                UsageFormatters.FormatNumber(point.TotalTokens),
                UsageFormatters.FormatCost(point.CostUsd),
                rateText);
        }

        private static string BuildSelectionLabel(
            IReadOnlyList<UsageSeriesPoint> series,
            bool isTraeData,
            DateTime? start,
            DateTime? end)
        {
            if (!start.HasValue || !end.HasValue)
            {
                return isTraeData ? "仅显示近 30 天导出范围" : "选择一天，或按住 Shift 点击选区间";
            }

            DateTime rangeStart = start.Value;
            DateTime rangeEnd = end.Value;
            string label = rangeStart == rangeEnd
                ? "已选 " + rangeStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : "已选 " + rangeStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                  + " 至 " + rangeEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            double sumTokens = 0.0;
            long sumRequests = 0L;
            for (int i = 0; i < series.Count; i++)
            {
                UsageSeriesPoint point = series[i];
                if (!DateTime.TryParseExact(
                    point.Label,
                    "yyyy-MM-dd",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out DateTime pointDate))
                {
                    continue;
                }
                if (pointDate < rangeStart || pointDate > rangeEnd)
                {
                    continue;
                }
                if (point.TotalTokens.HasValue)
                {
                    sumTokens += point.TotalTokens.Value;
                }
                if (point.RequestCount.HasValue)
                {
                    sumRequests += point.RequestCount.Value;
                }
            }

            return label + " · " + UsageFormatters.FormatCompact(sumTokens)
                + " Token · " + UsageFormatters.FormatNumber(sumRequests) + " 次请求";
        }
    }
}
