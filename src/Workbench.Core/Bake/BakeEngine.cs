using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Workbench.Core.Contracts;

namespace Workbench.Core.Bake
{
    public sealed class BakeEngine : IBakeEngine
    {
        private const double BoltzmannEvPerK = 8.617333262145e-5;
        private const string PresetsResourceSuffix = "BakePresets.json";

        private readonly List<BakePreset> _presets;

        private sealed class BakePresetsDocument
        {
            [JsonPropertyName("presets")]
            public List<BakePreset>? Presets { get; set; }
        }

        public BakeEngine()
        {
            _presets = LoadEmbeddedPresets();
        }

        public IReadOnlyList<BakePreset> GetPresets()
        {
            return _presets.AsReadOnly();
        }

        public BakePreset? FindPreset(int tempC, string condition)
        {
            return _presets.FirstOrDefault(p =>
                p.TempC == tempC &&
                string.Equals(p.Condition, condition, StringComparison.Ordinal));
        }

        public DateTimeOffset CalculateDue(DateTimeOffset putIn, int minutes)
        {
            return putIn.AddMinutes(minutes);
        }

        public double ParseNumber(string text, string fieldName)
        {
            string trimmed = (text ?? string.Empty).Trim();
            if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                double.IsNaN(value) ||
                double.IsInfinity(value))
            {
                throw new FormatException(fieldName + "请输入有效数字（小数用点）。");
            }

            return value;
        }

        public double ToMinutes(double duration, string unit)
        {
            double factor = unit switch
            {
                "分钟" => 1.0,
                "小时" => 60.0,
                "天" => 1440.0,
                "年" => 525600.0,
                _ => throw new ArgumentException("请选择时间单位。", nameof(unit))
            };

            if (double.IsNaN(duration) || double.IsInfinity(duration) || duration <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(duration), "条件时长必须大于零。");
            }

            double result = duration * factor;
            if (double.IsNaN(result) || double.IsInfinity(result) || result <= 0.0)
            {
                throw new OverflowException("换算结果超出可计算范围，请检查温度、时长和活化能。");
            }

            return result;
        }

        public double CalculateEquivalentMinutes(double minutes, double fromTempC, double toTempC, double ea)
        {
            if (double.IsNaN(minutes) || double.IsInfinity(minutes) || minutes <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(minutes), "条件时长必须大于零。");
            }

            double fromK = fromTempC + 273.15;
            double toK = toTempC + 273.15;
            if (double.IsNaN(fromK) || double.IsInfinity(fromK) ||
                double.IsNaN(toK) || double.IsInfinity(toK) ||
                fromK <= 0.0 || toK <= 0.0)
            {
                throw new ArgumentOutOfRangeException(
                    fromK <= 0.0 || double.IsNaN(fromK) || double.IsInfinity(fromK) ? nameof(fromTempC) : nameof(toTempC),
                    "温度必须高于 -273.15 °C。");
            }

            if (double.IsNaN(ea) || double.IsInfinity(ea) || ea <= 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(ea), "活化能 Ea 必须大于零。");
            }

            double equivalent = minutes * Math.Exp((ea / BoltzmannEvPerK) * (1.0 / toK - 1.0 / fromK));
            if (equivalent <= 0.0 || double.IsNaN(equivalent) || double.IsInfinity(equivalent))
            {
                throw new OverflowException("换算结果超出可计算范围，请检查温度、时长和活化能。");
            }

            return equivalent;
        }

        public BakeStageResult CalculateStage(BakeConditionSpec target, BakeConditionSpec? previous, double bakeTempC, double ea)
        {
            if (target == null)
            {
                throw new ArgumentNullException(nameof(target));
            }

            double total = CalculateEquivalentMinutes(ToMinutes(target.Duration, target.Unit), target.TempC, bakeTempC, ea);
            double credited = previous != null
                ? CalculateEquivalentMinutes(ToMinutes(previous.Duration, previous.Unit), previous.TempC, bakeTempC, ea)
                : 0.0;

            double remaining = total - credited;
            // Clamp tiny floating-point residuals when equivalent conditions cancel out.
            if (remaining <= (Math.Max(total, credited) * 1e-12))
            {
                remaining = 0.0;
            }

            int rounded;
            if (remaining <= 0.0)
            {
                rounded = 0;
            }
            else
            {
                double ceil = Math.Ceiling(remaining);
                if (ceil > int.MaxValue || double.IsInfinity(ceil) || double.IsNaN(ceil))
                {
                    throw new OverflowException("换算结果超出可计算范围，请检查温度、时长和活化能。");
                }

                rounded = (int)ceil;
            }

            return new BakeStageResult
            {
                TotalMinutes = total,
                CreditedMinutes = credited,
                RemainingMinutes = remaining,
                RoundedMinutes = rounded
            };
        }

        public BakeDurationParseResult ParseDuration(string hoursText, string minutesText)
        {
            bool okH = int.TryParse((hoursText ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int h);
            bool okM = int.TryParse((minutesText ?? string.Empty).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int m);
            if (!okH || !okM)
            {
                return new BakeDurationParseResult
                {
                    Ok = false,
                    Minutes = 0,
                    Error = "小时和分钟必须为整数"
                };
            }

            if (h < 0 || m < 0 || m > 59)
            {
                return new BakeDurationParseResult
                {
                    Ok = false,
                    Minutes = 0,
                    Error = "分钟范围 0–59，小时不能为负"
                };
            }

            long total = (long)h * 60L + m;
            if (total <= 0)
            {
                return new BakeDurationParseResult
                {
                    Ok = false,
                    Minutes = 0,
                    Error = "烘烤时长必须大于零"
                };
            }

            if (total > int.MaxValue)
            {
                return new BakeDurationParseResult
                {
                    Ok = false,
                    Minutes = 0,
                    Error = "烘烤时长超出可表示范围"
                };
            }

            return new BakeDurationParseResult
            {
                Ok = true,
                Minutes = (int)total,
                Error = null
            };
        }

        private static List<BakePreset> LoadEmbeddedPresets()
        {
            Assembly assembly = typeof(BakeEngine).Assembly;
            string? resourceName = assembly
                .GetManifestResourceNames()
                .FirstOrDefault(name => name.EndsWith(PresetsResourceSuffix, StringComparison.OrdinalIgnoreCase));

            if (string.IsNullOrEmpty(resourceName))
            {
                throw new InvalidOperationException("找不到内嵌资源 BakePresets.json。");
            }

            using Stream? stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null)
            {
                throw new InvalidOperationException("无法读取内嵌资源：" + resourceName);
            }

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string json = reader.ReadToEnd();
            BakePresetsDocument? doc = JsonSerializer.Deserialize<BakePresetsDocument>(json);
            if (doc?.Presets == null || doc.Presets.Count == 0)
            {
                throw new InvalidOperationException("预设文件缺少 presets：" + resourceName);
            }

            return doc.Presets;
        }
    }
}
