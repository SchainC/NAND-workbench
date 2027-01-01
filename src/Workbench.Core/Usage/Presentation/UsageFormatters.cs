using System;
using System.Globalization;
using Workbench.Core.Contracts;

namespace Workbench.Core.Usage.Presentation
{
    internal static class UsageFormatters
    {
        public static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

        public static bool IsTraeApp(string? app) =>
            string.Equals(app, UsageAppNames.Trae, StringComparison.OrdinalIgnoreCase);

        public static string NormalizeApp(string? app)
        {
            if (string.Equals(app, UsageAppNames.Claude, StringComparison.OrdinalIgnoreCase))
            {
                return UsageAppNames.Claude;
            }
            if (string.Equals(app, UsageAppNames.Trae, StringComparison.OrdinalIgnoreCase))
            {
                return UsageAppNames.Trae;
            }
            return UsageAppNames.All;
        }

        public static string NormalizeRange(string? range)
        {
            if (string.Equals(range, UsageRangeNames.Days7, StringComparison.OrdinalIgnoreCase))
            {
                return UsageRangeNames.Days7;
            }
            if (string.Equals(range, UsageRangeNames.Days30, StringComparison.OrdinalIgnoreCase))
            {
                return UsageRangeNames.Days30;
            }
            if (string.Equals(range, UsageRangeNames.Heatmap, StringComparison.OrdinalIgnoreCase))
            {
                return UsageRangeNames.Heatmap;
            }
            return UsageRangeNames.Today;
        }

        public static string NormalizeMetricKey(string? metricKey)
        {
            if (string.Equals(metricKey, UsageMetricKeys.Cost, StringComparison.OrdinalIgnoreCase))
            {
                return UsageMetricKeys.Cost;
            }
            if (string.Equals(metricKey, UsageMetricKeys.Requests, StringComparison.OrdinalIgnoreCase))
            {
                return UsageMetricKeys.Requests;
            }
            if (string.Equals(metricKey, UsageMetricKeys.HitRate, StringComparison.OrdinalIgnoreCase))
            {
                return UsageMetricKeys.HitRate;
            }
            return UsageMetricKeys.Tokens;
        }

        public static string FormatNumber(long? value)
        {
            if (!value.HasValue)
            {
                return "—";
            }
            return value.Value.ToString("N0", CultureInfo.CurrentCulture);
        }

        public static string FormatDoubleNumber(double? value)
        {
            if (!value.HasValue || double.IsNaN(value.Value) || double.IsInfinity(value.Value))
            {
                return "—";
            }
            return value.Value.ToString("N0", CultureInfo.CurrentCulture);
        }

        public static string FormatCompact(double? value)
        {
            if (!value.HasValue)
            {
                return "—";
            }
            double number = value.Value;
            if (double.IsNaN(number) || double.IsInfinity(number))
            {
                return "—";
            }
            double abs = Math.Abs(number);
            if (abs >= 100000000.0)
            {
                return (number / 100000000.0).ToString("0.##", CultureInfo.InvariantCulture) + "亿";
            }
            if (abs >= 10000.0)
            {
                return (number / 10000.0).ToString("0.##", CultureInfo.InvariantCulture) + "万";
            }
            return number.ToString("N0", CultureInfo.CurrentCulture);
        }

        public static string FormatBillable(decimal? value)
        {
            if (!value.HasValue)
            {
                return "—";
            }
            return value.Value.ToString("#,0.#", CultureInfo.CurrentCulture);
        }

        public static string FormatQuotaNumber(decimal? value)
        {
            if (!value.HasValue)
            {
                return "—";
            }
            return value.Value.ToString("0.############################", CultureInfo.CurrentCulture);
        }

        public static string FormatCost(decimal? costUsd)
        {
            if (!costUsd.HasValue)
            {
                return "—";
            }
            return "$" + costUsd.Value.ToString("N4", CultureInfo.InvariantCulture);
        }

        public static string FormatCostShort(decimal? costUsd)
        {
            if (!costUsd.HasValue)
            {
                return "—";
            }
            return "$" + costUsd.Value.ToString("N2", CultureInfo.InvariantCulture);
        }

        public static string FormatHitRate(decimal? hitRate)
        {
            if (!hitRate.HasValue)
            {
                return "—";
            }
            return hitRate.Value.ToString("0.0", CultureInfo.InvariantCulture) + "%";
        }

        public static string GetMetricField(string? app, string? metricKey)
        {
            bool isTrae = IsTraeApp(app);
            return NormalizeMetricKey(metricKey) switch
            {
                UsageMetricKeys.Cost => isTrae ? "Records" : "CostUsd",
                UsageMetricKeys.Requests => "RequestCount",
                UsageMetricKeys.HitRate => isTrae ? "CacheReadTokens" : "CacheHitRate",
                _ => "TotalTokens"
            };
        }

        public static string GetMetricLabel(string? app, string? metricKey)
        {
            bool isTrae = IsTraeApp(app);
            return NormalizeMetricKey(metricKey) switch
            {
                UsageMetricKeys.Cost => isTrae ? "记录数" : "成本 USD",
                UsageMetricKeys.Requests => isTrae ? "模型调用次数" : "请求数",
                UsageMetricKeys.HitRate => isTrae ? "读取缓存 Token" : "缓存命中率",
                _ => isTrae ? "实际 Token" : "Token 总量"
            };
        }

        public static double? GetSeriesMetricValue(UsageSeriesPoint point, string field)
        {
            double? raw = field switch
            {
                "CostUsd" => point.CostUsd.HasValue ? (double)point.CostUsd.Value : null,
                "Records" => point.Records.HasValue ? (double)point.Records.Value : null,
                "RequestCount" => point.RequestCount.HasValue ? (double)point.RequestCount.Value : null,
                "CacheReadTokens" => point.CacheReadTokens.HasValue ? (double)point.CacheReadTokens.Value : null,
                "CacheHitRate" => point.CacheHitRate.HasValue ? (double)point.CacheHitRate.Value : null,
                _ => point.TotalTokens.HasValue ? (double)point.TotalTokens.Value : null
            };
            if (!raw.HasValue || double.IsNaN(raw.Value) || double.IsInfinity(raw.Value))
            {
                return null;
            }
            return raw.Value;
        }

        public static string FormatMetricTooltip(string? app, string? metricKey, double? value)
        {
            if (!value.HasValue || double.IsNaN(value.Value) || double.IsInfinity(value.Value))
            {
                return "—";
            }
            bool isTrae = IsTraeApp(app);
            return NormalizeMetricKey(metricKey) switch
            {
                UsageMetricKeys.Cost => isTrae
                    ? FormatDoubleNumber(value)
                    : "$" + value.Value.ToString("N4", CultureInfo.InvariantCulture),
                UsageMetricKeys.Requests => FormatDoubleNumber(value),
                UsageMetricKeys.HitRate => isTrae
                    ? FormatDoubleNumber(value)
                    : value.Value.ToString("0.0", CultureInfo.InvariantCulture) + "%",
                _ => FormatDoubleNumber(value)
            };
        }

        public static string FormatMetricAxis(string? app, string? metricKey, double? value)
        {
            if (!value.HasValue || double.IsNaN(value.Value) || double.IsInfinity(value.Value))
            {
                return "—";
            }
            double number = value.Value;
            bool isTrae = IsTraeApp(app);
            switch (NormalizeMetricKey(metricKey))
            {
                case UsageMetricKeys.Cost:
                    if (isTrae)
                    {
                        return FormatCompact(number);
                    }
                    double abs = Math.Abs(number);
                    if (abs >= 10000.0)
                    {
                        return "$" + FormatCompact(number);
                    }
                    if (abs >= 1000.0)
                    {
                        return "$" + number.ToString("0.#", CultureInfo.InvariantCulture);
                    }
                    return "$" + number.ToString("0.##", CultureInfo.InvariantCulture);
                case UsageMetricKeys.HitRate:
                    if (isTrae)
                    {
                        return FormatCompact(number);
                    }
                    return number.ToString("0.#", CultureInfo.InvariantCulture) + "%";
                default:
                    return FormatCompact(number);
            }
        }

        public static string GetTraeStepText(string? step)
        {
            string key = (step ?? string.Empty).Trim().ToUpperInvariant();
            return key switch
            {
                "APILOGIN" => "正在登录 TRAE 企业版接口（免浏览器）…",
                "APIFETCH" => "正在拉取近 30 天用量明细…",
                "OPEN" => "正在打开专用浏览器窗口…",
                "LOGIN" => "请在刚打开的专用窗口中登录 TRAE 企业版。",
                "NAVIGATE" => "请在专用窗口进入「个人用量 → 用量管理」。",
                "PAGE" => "正在识别个人用量页面，请等待页面加载…",
                "SELECT" => "正在读取套餐额度并选择近 30 天…",
                "EXPORT" => "官网正在生成近 30 天的明细，可能需要几分钟。",
                "DOWNLOAD" => "正在下载并核对官方明细…",
                "SAVE" => "正在更新本地数据…",
                _ => "正在检查 TRAE 登录状态…"
            };
        }

        public static string GetRangeLabel(string range) =>
            NormalizeRange(range) switch
            {
                UsageRangeNames.Days7 => "近 7 天",
                UsageRangeNames.Days30 => "近 30 天",
                UsageRangeNames.Heatmap => "热力图",
                _ => "当天"
            };

        public static (string TimeText, string TimeFull) FormatRowTimestamp(string? timestampUtc, bool isTrae, DateTimeOffset now)
        {
            string raw = timestampUtc ?? string.Empty;
            if (string.IsNullOrWhiteSpace(raw))
            {
                return (raw, raw);
            }
            if (!DateTimeOffset.TryParse(
                raw,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTimeOffset parsedUtc))
            {
                return (raw, raw);
            }

            TimeSpan offset = isTrae ? BeijingOffset : now.Offset;
            DateTimeOffset target = parsedUtc.ToOffset(offset);
            DateTimeOffset nowTarget = now.ToOffset(offset);
            string full = target.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            string compact;
            if (target.Date == nowTarget.Date)
            {
                compact = target.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            }
            else if (target.Year == nowTarget.Year)
            {
                compact = target.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
            }
            else
            {
                compact = target.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            }
            return (compact, full);
        }

        public static bool TryParseDecimal(string? text, out decimal result)
        {
            result = 0m;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }
            string trimmed = text.Trim();
            if (decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out result))
            {
                return true;
            }
            return decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.CurrentCulture, out result);
        }

        public static string ValueOrDash(string? value) =>
            string.IsNullOrWhiteSpace(value) ? "—" : value;
    }
}
