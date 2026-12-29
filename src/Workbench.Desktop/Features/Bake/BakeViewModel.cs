using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Bake
{
    public sealed class BakeCalculationInput
    {
        public string Mode { get; set; } = "Stage";
        public string Sample { get; set; } = string.Empty;
        public DateTime? PutDate { get; set; }
        public string PutTimeText { get; set; } = string.Empty;
        public string StageTempText { get; set; } = "125";
        public string EaText { get; set; } = "1.0";
        public string TargetTempText { get; set; } = "40";
        public string TargetDurationText { get; set; } = "1";
        public string TargetUnit { get; set; } = "年";
        public bool PrevOn { get; set; }
        public string PrevTempText { get; set; } = "125";
        public string PrevDurationText { get; set; } = string.Empty;
        public string PrevUnit { get; set; } = "小时";
        public string FixedTempText { get; set; } = "125°C";
        public string CustomTempText { get; set; } = "125";
        public string FixedConditionText { get; set; } = string.Empty;
        public string HoursText { get; set; } = "0";
        public string MinutesText { get; set; } = "0";
    }

    public sealed class BakeCalculationResult
    {
        public TaskBakeModel Bake { get; set; } = new TaskBakeModel();
        public DateTimeOffset Due { get; set; }
        public string Label { get; set; } = string.Empty;
        public string PreviewText { get; set; } = string.Empty;
        public string DetailsText { get; set; } = string.Empty;
        public bool IsOffHours { get; set; }
    }

    public sealed class BakeViewModel
    {
        private static readonly string[] Weekdays = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

        public BakeViewModel(ITaskStateCoordinator coordinator, IBakeEngine engine)
        {
            Coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            Engine = engine ?? throw new ArgumentNullException(nameof(engine));
        }

        public ITaskStateCoordinator Coordinator { get; }
        public IBakeEngine Engine { get; }
        public string Mode { get; set; } = "Stage";
        public string? SavedTaskId { get; set; }
        public TaskModel? CurrentTask { get; set; }
        public TaskBakeModel? LastBake { get; set; }
        public DateTimeOffset? LastDue { get; set; }
        public string? LastLabel { get; set; }
        public string? LastError { get; set; }

        public static string WeekdayCn(DateTimeOffset due) => Weekdays[(int)due.DayOfWeek];

        public static string FormatDuration(double minutes)
        {
            long totalSeconds = (long)Math.Round(minutes * 60.0, MidpointRounding.AwayFromZero);
            if (totalSeconds < 60) return totalSeconds.ToString(CultureInfo.InvariantCulture) + " 秒";
            long m = totalSeconds / 60;
            long sec = totalSeconds % 60;
            if (m < 60) return sec > 0
                ? m.ToString(CultureInfo.InvariantCulture) + " 分钟 " + sec.ToString(CultureInfo.InvariantCulture) + " 秒"
                : m.ToString(CultureInfo.InvariantCulture) + " 分钟";
            long h = m / 60;
            long mm = m % 60;
            if (h >= 24)
            {
                long d = h / 24;
                long hh = h % 24;
                return hh > 0
                    ? d.ToString(CultureInfo.InvariantCulture) + " 天 " + hh.ToString(CultureInfo.InvariantCulture) + " 小时"
                    : d.ToString(CultureInfo.InvariantCulture) + " 天";
            }
            return mm > 0
                ? h.ToString(CultureInfo.InvariantCulture) + " 小时 " + mm.ToString(CultureInfo.InvariantCulture) + " 分钟"
                : h.ToString(CultureInfo.InvariantCulture) + " 小时";
        }

        public static DateTimeOffset ParsePutDateTime(DateTime? date, string? timeText)
        {
            if (!date.HasValue) throw new FormatException("请选择日期。");
            Match m = Regex.Match((timeText ?? string.Empty).Trim(), @"^([01]?\d|2[0-3]):([0-5]\d)$");
            if (!m.Success) throw new FormatException("时间请使用 24 小时制 HH:mm。");
            int hour = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            int minute = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            DateTime local = DateTime.SpecifyKind(date.Value.Date.AddHours(hour).AddMinutes(minute), DateTimeKind.Local);
            return new DateTimeOffset(local);
        }

        public BakeCalculationResult Calculate(BakeCalculationInput input)
        {
            if (input == null) throw new ArgumentNullException(nameof(input));
            DateTimeOffset put = ParsePutDateTime(input.PutDate, input.PutTimeText);
            string sample = (input.Sample ?? string.Empty).Trim();
            string label;
            int minutes;
            TaskBakeModel bake;

            if (string.Equals(input.Mode, "Fixed", StringComparison.OrdinalIgnoreCase))
            {
                double tempValue;
                string tempSel = input.FixedTempText ?? string.Empty;
                if (tempSel == "自定义")
                {
                    tempValue = Engine.ParseNumber(input.CustomTempText, "烘烤温度");
                }
                else
                {
                    string digits = tempSel.Replace("°C", string.Empty);
                    if (!double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out tempValue))
                        throw new FormatException("请选择有效烘烤温度。");
                }

                bool custom = input.FixedConditionText == "自定义时长" || tempSel == "自定义";
                string condText = input.FixedConditionText ?? string.Empty;
                if (custom)
                {
                    BakeDurationParseResult dur = Engine.ParseDuration(input.HoursText, input.MinutesText);
                    if (!dur.Ok) throw new FormatException(dur.Error ?? "烘烤时长无效。");
                    minutes = dur.Minutes;
                    label = "自定义时长";
                }
                else
                {
                    BakePreset? preset = Engine.FindPreset((int)tempValue, condText);
                    if (preset == null) throw new FormatException("请选择有效预设。");
                    minutes = preset.Minutes;
                    label = "表值 " + preset.Label + "（" + preset.DecimalHours + " h）";
                }

                bake = new TaskBakeModel
                {
                    Mode = "Fixed",
                    Sample = sample,
                    PutIn = put.ToString("o"),
                    TempC = tempValue,
                    Condition = condText,
                    Minutes = minutes
                };
            }
            else
            {
                double temp = Engine.ParseNumber(input.StageTempText, "本次烘烤温度");
                double ea = Engine.ParseNumber(input.EaText, "活化能 Ea");
                var target = new BakeConditionSpec
                {
                    TempC = Engine.ParseNumber(input.TargetTempText, "目标温度"),
                    Duration = Engine.ParseNumber(input.TargetDurationText, "目标时长"),
                    Unit = input.TargetUnit ?? string.Empty
                };
                BakeConditionSpec? previous = input.PrevOn
                    ? new BakeConditionSpec
                    {
                        TempC = Engine.ParseNumber(input.PrevTempText, "上次温度"),
                        Duration = Engine.ParseNumber(input.PrevDurationText, "上次时长"),
                        Unit = input.PrevUnit ?? string.Empty
                    }
                    : null;

                BakeStageResult calc = Engine.CalculateStage(target, previous, temp, ea);
                label = "按 " + temp.ToString("g", CultureInfo.InvariantCulture) +
                        " °C 折算：目标 " + calc.TotalMinutes.ToString("0.###", CultureInfo.InvariantCulture) +
                        " 分钟，已完成 " + calc.CreditedMinutes.ToString("0.###", CultureInfo.InvariantCulture) + " 分钟";
                if (calc.RemainingMinutes <= 0)
                    throw new InvalidOperationException("累计目标已达到，无须再 Bake。");

                double rounded = Math.Ceiling(calc.RemainingMinutes);
                if (rounded > int.MaxValue)
                    throw new InvalidOperationException("剩余时长超出提醒范围。");
                minutes = (int)rounded;

                var prevDict = previous == null
                    ? null
                    : new Dictionary<string, object?>
                    {
                        ["tempC"] = previous.TempC,
                        ["duration"] = previous.Duration,
                        ["unit"] = previous.Unit
                    };
                var stageDict = new Dictionary<string, object?>
                {
                    ["target"] = new Dictionary<string, object?>
                    {
                        ["tempC"] = target.TempC,
                        ["duration"] = target.Duration,
                        ["unit"] = target.Unit
                    },
                    ["previous"] = prevDict,
                    ["ea"] = ea
                };

                bake = new TaskBakeModel
                {
                    Mode = "Stage",
                    Sample = sample,
                    PutIn = put.ToString("o"),
                    TempC = temp,
                    Condition = "累计条件换算",
                    Minutes = minutes,
                    Ea = ea,
                    ExtensionData = new Dictionary<string, JsonElement>
                    {
                        ["stage"] = JsonSerializer.SerializeToElement(stageDict)
                    }
                };
            }

            DateTimeOffset due = Engine.CalculateDue(put, minutes);
            bool offHours = due.DayOfWeek == DayOfWeek.Saturday || due.DayOfWeek == DayOfWeek.Sunday ||
                            due.TimeOfDay >= TimeSpan.FromHours(21) || due.TimeOfDay < TimeSpan.FromMinutes(510);

            LastBake = bake.Clone();
            LastDue = due;
            LastLabel = label;
            LastError = null;

            return new BakeCalculationResult
            {
                Bake = bake,
                Due = due,
                Label = label,
                PreviewText = due.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + "（" + WeekdayCn(due) + "）",
                DetailsText = "本次需烘烤 " + FormatDuration(minutes) + "\r\n" + label,
                IsOffHours = offHours
            };
        }
    }
}
