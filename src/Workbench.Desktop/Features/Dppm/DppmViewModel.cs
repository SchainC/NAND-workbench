using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Dppm
{
    public sealed class DppmCalculatorSnapshot
    {
        public string EstimateText { get; init; } = string.Empty;
        public string IntervalsText { get; init; } = string.Empty;
        public string VerdictsText { get; init; } = string.Empty;
        public string RateText { get; init; } = "—";
        public string DppmText { get; init; } = "—";
        public string UpperOneText { get; init; } = "—";
        public string? RateToolTip { get; init; }
        public string? DppmToolTip { get; init; }
        public string? UpperToolTip { get; init; }
        public string UpperConfidenceText { get; init; } = string.Empty;
        public string ModelWarningText { get; init; } = string.Empty;
        public string BatchErrorText { get; init; } = string.Empty;
        public string PillTag { get; init; } = "None";
        public string PillText { get; init; } = "—";
        public bool CanAddToBatch { get; init; }
        public DppmBatchResult? Result { get; init; }
    }

    public sealed class DppmSamplingSnapshot
    {
        public string SampleText { get; init; } = "—";
        public string SampleCountText { get; init; } = "—";
        public string SampleTargetText { get; init; } = "—";
        public string SampleInfoText { get; init; } = string.Empty;
        public string SampleErrorText { get; init; } = string.Empty;
        public bool ShowZeroPrompt { get; init; } = true;
    }

    public sealed class DppmViewModel
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private readonly IDppmEngine _engine;

        public DppmViewModel(IDppmEngine engine)
        {
            _engine = engine ?? throw new ArgumentNullException(nameof(engine));
            Rows = new ObservableCollection<DppmBatchRow>();
            Path = string.Empty;
            Dirty = false;
            Confidence = 0.95m;
            ConfidenceText = "95";
            ConfidenceError = string.Empty;
            FileStatusText = "尚未选定保存文件";
        }

        public ObservableCollection<DppmBatchRow> Rows { get; }
        public string Path { get; private set; }
        public bool Dirty { get; private set; }
        public decimal? Confidence { get; private set; }
        public string ConfidenceText { get; private set; }
        public string ConfidenceError { get; private set; }
        public DppmSummaryResult? Summary { get; private set; }
        public string FileStatusText { get; private set; }
        public bool FillingExample { get; set; }
        public event Action<bool>? DirtyChanged;

        public int SelectedCount
        {
            get
            {
                int count = 0;
                foreach (DppmBatchRow row in Rows)
                {
                    if (row.Selected) count++;
                }
                return count;
            }
        }

        public static string ComposeFileStatusText(string? path, bool dirty)
        {
            string text = !string.IsNullOrEmpty(path) ? path : "尚未选定保存文件";
            return dirty ? text + " · 未保存" : text;
        }

        public void SetDirty(bool dirty)
        {
            Dirty = dirty;
            FileStatusText = ComposeFileStatusText(Path, dirty);
            DirtyChanged?.Invoke(dirty);
        }

        public void SetBoundPath(string path, bool dirty)
        {
            Path = path ?? string.Empty;
            SetDirty(dirty);
        }

        public DppmCalculatorSnapshot CalculateBatchSnapshot(string? totalText, string? defectiveText, string? targetText, string? confidenceText)
        {
            string total = totalText ?? string.Empty;
            string defective = defectiveText ?? string.Empty;
            string target = targetText ?? string.Empty;
            try
            {
                decimal confidence = _engine.ParseConfidencePercent(confidenceText);
                if (total.Trim().Length == 0 && defective.Trim().Length == 0 && target.Trim().Length == 0)
                {
                    return new DppmCalculatorSnapshot { EstimateText = "填写检验总数和不良件数。" };
                }

                string? trimmedTotal = total.Trim();
                string? trimmedDefective = defective.Trim();
                if (trimmedTotal.Length == 0) throw new InvalidOperationException("请填写检验总数。");
                if (trimmedDefective.Length == 0) throw new InvalidOperationException("请填写不良件数。");

                string? targetArg = target.Trim().Length == 0 ? null : target.Trim();
                DppmBatchResult result = _engine.CalculateBatch(trimmedTotal, trimmedDefective, confidence, targetArg, false);

                string rate = string.Format(Inv, "{0:0.0000%}", result.Rate);
                string point = string.Format(Inv, "{0:N2}", result.Dppm);
                string one = string.Format(Inv, "{0:N1}", result.UpperOne);
                string upperConfidence = string.Format(Inv, "({0:0.####%} 置信度)", confidence);
                string estimate = string.Format(Inv, "不良率 {0}    DPPM 点估计 {1}", rate, point);
                string intervals = string.Format(Inv, "双侧区间 {0:F2}–{1:F2}    单侧上限 {2} DPPM",
                    result.Lower ?? 0.0, result.Upper ?? 0.0, one);
                string verdicts = targetArg == null
                    ? "未填目标，不作达标判定。"
                    : string.Format(Inv, "按点估计：{0}    按单侧上限：{1}", result.PointVerdict, result.ConfidenceVerdict);

                string modelWarning = result.ExceedsMillionWarning || (result.Upper ?? 0.0) > 1000000.0 || result.UpperOne > 1000000.0
                    ? "超过 1,000,000 DPPM 的上限来自泊松模型，未截断。"
                    : string.Empty;

                string pillTag = "None";
                string pillText = "—";
                if (result.PointVerdict == "未达标")
                {
                    pillTag = "Fail";
                    pillText = "超标";
                }
                else if (result.ConfidenceVerdict == "有把握达标")
                {
                    pillTag = "Pass";
                    pillText = "合格";
                }
                else if (result.ConfidenceVerdict != null)
                {
                    pillTag = "Warn";
                    pillText = result.ConfidenceVerdict;
                }

                return new DppmCalculatorSnapshot
                {
                    EstimateText = estimate,
                    IntervalsText = intervals,
                    VerdictsText = verdicts,
                    RateText = rate,
                    DppmText = point,
                    UpperOneText = one,
                    RateToolTip = string.Format(Inv, "{0:0.####################%}", result.Rate),
                    DppmToolTip = result.Dppm.ToString("R", Inv),
                    UpperToolTip = result.UpperOne.ToString("R", Inv),
                    UpperConfidenceText = upperConfidence,
                    ModelWarningText = modelWarning,
                    PillTag = pillTag,
                    PillText = pillText,
                    CanAddToBatch = true,
                    Result = result
                };
            }
            catch (Exception ex)
            {
                return new DppmCalculatorSnapshot
                {
                    BatchErrorText = ex.Message
                };
            }
        }

        public DppmSamplingSnapshot CalculateSamplingSnapshot(string? targetText, string? confidenceText)
        {
            string target = targetText ?? string.Empty;
            string trimmed = target.Trim();
            bool hasTarget = trimmed.Length > 0;
            try
            {
                decimal confidence = _engine.ParseConfidencePercent(confidenceText);
                if (!hasTarget)
                {
                    return new DppmSamplingSnapshot
                    {
                        SampleText = "请填写抽样目标",
                        SampleInfoText = "填写目标 DPPM 后计算零不良抽样数。",
                        SampleTargetText = "—",
                        ShowZeroPrompt = true
                    };
                }

                long count = _engine.CalculateZeroDefectSample(trimmed, confidence);
                return new DppmSamplingSnapshot
                {
                    SampleText = string.Format(Inv, "最少 {0:N0} 件", count),
                    SampleCountText = string.Format(Inv, "≥ {0:N0} 件", count),
                    SampleTargetText = trimmed,
                    SampleInfoText = "在此样本量中观察到 0 件不良时，单侧上限不高于目标。",
                    ShowZeroPrompt = false
                };
            }
            catch (Exception ex)
            {
                return new DppmSamplingSnapshot
                {
                    SampleText = "—",
                    SampleCountText = "—",
                    SampleTargetText = hasTarget ? trimmed : "—",
                    SampleErrorText = ex.Message,
                    ShowZeroPrompt = !hasTarget
                };
            }
        }

        public int? GetActivePreset(string? confidenceText)
        {
            if (string.IsNullOrWhiteSpace(confidenceText)) return null;
            try
            {
                decimal value = _engine.ParseDecimal(confidenceText.Trim().TrimEnd('%'), "置信水平");
                if (value == 60m || value == 90m || value == 95m || value == 99m) return (int)value;
                return null;
            }
            catch
            {
                return null;
            }
        }

        public bool UpdateRecordConfidence(string? confidenceText)
        {
            string text = confidenceText ?? string.Empty;
            if (string.Equals(ConfidenceText, text, StringComparison.Ordinal)) return false;
            ConfidenceText = text;
            ConfidenceError = string.Empty;
            try
            {
                Confidence = _engine.ParseConfidencePercent(text);
            }
            catch (Exception ex)
            {
                Confidence = null;
                ConfidenceError = ex.Message;
            }

            EvaluateAllRows();
            RecomputeSummary();
            SetDirty(true);
            return true;
        }

        public void ApplyLoadedConfidence(decimal ratio)
        {
            Confidence = ratio;
            ConfidenceText = FormatPercentConfidence(ratio);
            ConfidenceError = string.Empty;
            EvaluateAllRows();
            RecomputeSummary();
        }

        public void EvaluateAllRows()
        {
            foreach (DppmBatchRow row in Rows)
            {
                _engine.EvaluateRow(row, Confidence);
            }
        }

        public void RecomputeSummary()
        {
            if (ConfidenceError.Length > 0)
            {
                Summary = null;
                return;
            }
            Summary = _engine.Summarize(Rows, Confidence ?? 0.95m);
        }

        public DppmBatchRow? AddCurrentBatch(string totalText, string defectiveText, string targetText, out string error)
        {
            error = string.Empty;
            UpdateRecordConfidence(ConfidenceText);
            if (ConfidenceError.Length > 0)
            {
                error = "请先修正下方的全表置信水平。";
                return null;
            }

            var row = new DppmBatchRow
            {
                Date = string.Empty,
                Lot = string.Empty,
                Product = string.Empty,
                Total = (totalText ?? string.Empty).Trim(),
                Defective = (defectiveText ?? string.Empty).Trim(),
                Target = (targetText ?? string.Empty).Trim(),
                Selected = false
            };
            _engine.EvaluateRow(row, Confidence);
            if (!string.IsNullOrEmpty(row.Error))
            {
                error = row.Error;
                return null;
            }

            Rows.Add(row);
            SetDirty(true);
            RecomputeSummary();
            return row;
        }

        public void EvaluateRow(DppmBatchRow row)
        {
            _engine.EvaluateRow(row, Confidence);
        }

        public void SetSelectedAll(bool selected)
        {
            foreach (DppmBatchRow row in Rows)
            {
                row.Selected = selected;
            }
        }

        public void ReplaceRows(IEnumerable<DppmBatchRow> newRows)
        {
            Rows.Clear();
            foreach (DppmBatchRow row in newRows)
            {
                Rows.Add(row);
            }
        }

        public static bool IsXlsxPath(string? path) =>
            string.Equals(System.IO.Path.GetExtension(path ?? string.Empty), ".xlsx", StringComparison.OrdinalIgnoreCase);

        public static string FormatPercentConfidence(decimal ratio) =>
            (ratio * 100m).ToString("0.##########################", Inv);
    }
}
