using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Nand
{
    internal sealed class NandResultSummaryView
    {
        public string Eta { get; init; } = "—";
        public string EtaSub { get; init; } = string.Empty;
        public string EtaSubToolTip { get; init; } = string.Empty;
        public string Die { get; init; } = "—";
        public string Flow { get; init; } = string.Empty;
        public string Observed { get; init; } = "—";
        public string ObservedSub { get; init; } = string.Empty;
        public string Total { get; init; } = "—";
        public string TotalSub { get; init; } = string.Empty;
        public string Last { get; init; } = "—";
        public string LastSub { get; init; } = string.Empty;
    }

    internal static class NandDetailFormatter
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static (NandSessionRow Row, bool HasEta) BuildSessionRow(
            int index,
            NandSegmentItem seg,
            NandChainResult? result,
            string testComputer)
        {
            string name = SafeFileName(seg.SessionPath);
            string die = !string.IsNullOrEmpty(seg.Die) ? seg.Die! : "—";
            string plan = !string.IsNullOrEmpty(seg.ScriptName) ? seg.ScriptName! : "—";
            string status = "待计算";
            string eta = "—";
            bool hasEta = false;

            if (!string.IsNullOrEmpty(seg.HeaderError))
            {
                status = "识别失败：文件缺失或不可读";
            }

            if (result != null && !string.IsNullOrEmpty(result.Error))
            {
                status = "计算失败：" + result.Error;
            }
            else if (result?.Timing != null)
            {
                NandTimingResult t = result.Timing;
                die = t.Die;
                plan = t.Plan.Name;
                status = t.Complete && t.Eta.HasValue ? "预计结束" : NandViewModel.GetPlanStatusText(t);
                if (t.Eta.HasValue)
                {
                    eta = NandViewModel.FormatTime(t.Eta, true);
                    hasEta = true;
                }
            }

            var row = new NandSessionRow
            {
                Index = index,
                FileName = name,
                TestComputer = testComputer,
                Die = die,
                Script = plan,
                Status = status,
                Eta = eta,
                Segment = seg,
                ChainId = seg.ChainId
            };
            return (row, hasEta);
        }

        public static NandResultSummaryView BuildResultSummary(NandTimingResult? timing)
        {
            if (timing == null)
            {
                return new NandResultSummaryView();
            }

            bool provisional = NandViewModel.IsProvisional(timing);
            string total = "—";
            string totalSub = "待完整 ETA";
            if (timing.Eta.HasValue && timing.FirstEventTime.HasValue)
            {
                total = NandViewModel.FormatDuration((timing.Eta.Value - timing.FirstEventTime.Value).TotalSeconds);
                totalSub = "起 " + timing.FirstEventTime.Value.ToString("MM-dd HH:mm", Inv);
            }

            return new NandResultSummaryView
            {
                Eta = timing.Eta.HasValue
                    ? NandViewModel.FormatTime(timing.Eta)
                    : (provisional ? "待数据补齐" : "暂无法估算"),
                EtaSub = timing.Eta.HasValue
                    ? "剩余 " + NandViewModel.FormatDuration(timing.KnownSeconds + timing.ExternalWaitSeconds)
                    : (provisional
                        ? "已知剩余 " + NandViewModel.FormatDuration(timing.ProvisionalSeconds)
                        : (timing.Unknown.Count > 0 ? "缺少估算依据" : "暂无 ETA")),
                EtaSubToolTip = provisional
                    ? $"另有 {timing.Unknown.Count} 项待估，详见诊断"
                    : NandViewModel.GetPlanStatusText(timing),
                Die = "Die " + timing.Die,
                Flow = timing.FlowName,
                Observed = NandViewModel.FormatDuration(timing.ObservedSeconds),
                ObservedSub = "首末跨度 " + NandViewModel.FormatDuration(timing.WallSeconds),
                Total = total,
                TotalSub = totalSub,
                Last = timing.LastEventTime.HasValue ? timing.LastEventTime.Value.ToString("MM-dd HH:mm:ss", Inv) : "—",
                LastSub = timing.LatestSessionName
            };
        }

        public static List<NandStageRow> BuildStageRows(NandTimingResult timing, Dictionary<string, double> minutes)
        {
            var rows = new List<NandStageRow>(timing.Stages.Count);
            foreach (NandStageTiming st in timing.Stages)
            {
                string kindText = st.Kind == "Cycle" ? "循环" : "单次";
                string doneText = string.Empty;
                if (st.Kind == "Cycle")
                {
                    string progressText = st.Segments == 0
                        ? "0"
                        : (st.Progress.HasValue ? st.Progress.Value.ToString(Inv) : string.Empty);
                    doneText = $"{progressText}/{((int)st.Duplication).ToString(Inv)}";
                }
                else if (st.Progress.HasValue && st.ProgressMax.HasValue)
                {
                    string p = st.Progress.Value.ToString(Inv);
                    string pm = st.ProgressMax.Value.ToString(Inv);
                    doneText = st.ProgressUnit == "%" ? p + "%" : $"{p}/{pm} {st.ProgressUnit}";
                }

                string obsText = "—";
                if (st.ObservedFirst.HasValue)
                {
                    string end = st.ObservedLast.HasValue
                        ? (st.ObservedFirst.Value.Date == st.ObservedLast.Value.Date
                            ? st.ObservedLast.Value.ToString("HH:mm:ss", Inv)
                            : NandViewModel.FormatTime(st.ObservedLast, true))
                        : "—";
                    obsText = NandViewModel.FormatTime(st.ObservedFirst, true) + " ~ " + end;
                }

                string estText = minutes.TryGetValue(st.Key, out double m) && st.Status == "UserEstimate"
                    ? m.ToString(Inv)
                    : string.Empty;
                bool canEstimate = st.Kind == "Once" && (st.Status == "Unknown" || st.Status == "UserEstimate");

                rows.Add(new NandStageRow
                {
                    Index = st.Index,
                    Stage = st.Key + "  (" + st.Folder + ")",
                    Kind = kindText,
                    Progress = doneText,
                    ObservedRange = obsText,
                    Observed = NandViewModel.CompactDuration(st.ObservedSeconds),
                    Remaining = NandViewModel.CompactDuration(st.RemainingSeconds),
                    StatusCode = st.Status,
                    StatusText = NandViewModel.GetStageStatusText(st.Status),
                    EstimateText = estText,
                    Minutes = minutes,
                    EstimateReadOnly = !canEstimate,
                    StageKey = st.Key,
                    StageInfo = st
                });
            }

            return rows;
        }

        public static (string Text, string DetailState) FormatDetailText(NandTimingResult timing, NandStageTiming? selectedStage)
        {
            var sb = new StringBuilder();
            if (selectedStage != null)
            {
                sb.AppendLine($"阶段 {selectedStage.Index}：{selectedStage.Key}（{selectedStage.Folder}）  ——  {NandViewModel.GetStageStatusText(selectedStage.Status)}");
                if (selectedStage.Matched == "folder")
                    sb.AppendLine("匹配方式：日志中没有该步骤键，按唯一的 folder 名称匹配");
                if (selectedStage.Kind == "Cycle")
                {
                    if (selectedStage.Segments == 0)
                    {
                        sb.AppendLine($"循环阶段：duplication = {((int)selectedStage.Duplication).ToString(Inv)} 次/Block，delay = {selectedStage.DelayMs.ToString(Inv)} ms，JSON 计划使用 {selectedStage.N} 个 Block");
                        sb.AppendLine($"本阶段尚未开始：目标 {((int)selectedStage.Duplication).ToString(Inv)} 次/Block，剩余时间按 JSON 中的 Block 数估算");
                    }
                    else
                    {
                        sb.AppendLine($"循环阶段：duplication = {((int)selectedStage.Duplication).ToString(Inv)} 次/Block，delay = {selectedStage.DelayMs.ToString(Inv)} ms，日志中观测到 {selectedStage.N} 个 Block");
                        sb.AppendLine($"本阶段已完成：{selectedStage.Progress} 次 / 目标 {((int)selectedStage.Duplication).ToString(Inv)} 次（各 Block 进度 {selectedStage.Progress} ~ {selectedStage.ProgressMax}）");
                    }
                    if (selectedStage.Evidence != null)
                    {
                        NandCycleEvidence ev = selectedStage.Evidence;
                        sb.AppendLine($"测速检查点：cycle {ev.FromCycle} @ {NandViewModel.FormatTime(ev.FromTime, true)} → cycle {ev.ToCycle} @ {NandViewModel.FormatTime(ev.ToTime, true)}，共 {ev.DeltaCycles} 轮、{((int)ev.DeltaSeconds).ToString(Inv)} 秒");
                    }
                    if (selectedStage.RateSeconds.HasValue)
                    {
                        sb.AppendLine($"速率：每 Block 每轮 {selectedStage.RateSeconds.Value.ToString("N3", Inv)} 秒（{selectedStage.RateSource}）");
                        sb.AppendLine($"剩余 = 剩余轮数 × (Block 数 × 速率 + delay) = {NandViewModel.FormatDuration(selectedStage.RemainingSeconds)}");
                    }
                }
                if (selectedStage.Kind == "Once" && selectedStage.Progress.HasValue && selectedStage.ProgressMax.HasValue)
                {
                    if (selectedStage.ProgressUnit == "%") sb.AppendLine($"本轮进度 {selectedStage.Progress}%");
                    else sb.AppendLine($"已观测 {selectedStage.Progress}/{selectedStage.ProgressMax} {selectedStage.ProgressUnit}");
                }
                if (selectedStage.WorkTotal > 0 && selectedStage.Prefix != "pagerd")
                {
                    string scope = $"计划 {selectedStage.BlockCount} 个 Block，共 {selectedStage.GroupCount} 组";
                    if (selectedStage.PageCount > 0) scope += $"，每个 Block 选 {selectedStage.PageCount} 页";
                    if (selectedStage.WorkUnit == "页组") scope += "，每 3 页计一个检查点";
                    if (selectedStage.Kind == "Once") scope += $"，工作量 {selectedStage.WorkTotal} {selectedStage.WorkUnit}";
                    sb.AppendLine(scope);
                }
                if (selectedStage.ObservedFirst.HasValue)
                    sb.AppendLine($"已观测：{NandViewModel.FormatTime(selectedStage.ObservedFirst, true)} ~ {NandViewModel.FormatTime(selectedStage.ObservedLast, true)}，计 {NandViewModel.FormatDuration(selectedStage.ObservedSeconds)}");
                if (selectedStage.Status == "Estimated" && selectedStage.Kind == "Once")
                    sb.AppendLine($"依据：{selectedStage.RateSource}，剩余 {NandViewModel.FormatDuration(selectedStage.RemainingSeconds)}");
                if (selectedStage.Status == "UserEstimate")
                    sb.AppendLine($"用户填写的剩余时间  {NandViewModel.FormatDuration(selectedStage.RemainingSeconds)}");
                if (!string.IsNullOrEmpty(selectedStage.Note)) sb.AppendLine("说明：" + selectedStage.Note);
            }

            string historyText = timing.PreviousSegments.Count > 0 ? $"，另有 {timing.PreviousSegments.Count} 个旧段作参考" : string.Empty;
            sb.AppendLine($"时间基准：{timing.LatestSessionName} 的最后记录 {NandViewModel.FormatTime(timing.LastEventTime, true)}；{NandViewModel.GetPlanStatusText(timing)}");
            sb.AppendLine($"--- 当前结果：流程 {timing.FlowName}，Die {timing.Die}，项目 {timing.Plan.Name}，当前脚本 session {timing.Chain.Count} 个{historyText}，当前脚本有效观测 {NandViewModel.FormatDuration(timing.ObservedSeconds)}（首末跨度 {NandViewModel.FormatDuration(timing.WallSeconds)}）");
            if (timing.Eta.HasValue && timing.FirstEventTime.HasValue)
                sb.AppendLine($"总时长：首条记录 {NandViewModel.FormatTime(timing.FirstEventTime, true)} → 预计结束 {NandViewModel.FormatTime(timing.Eta, true)}，计 {NandViewModel.FormatDuration((timing.Eta.Value - timing.FirstEventTime.Value).TotalSeconds)}");
            else if (NandViewModel.IsProvisional(timing))
            {
                sb.AppendLine("已知阶段预计还需 " + NandViewModel.FormatDuration(timing.ProvisionalSeconds));
                sb.AppendLine("待估阶段 " + string.Join("、", timing.Unknown));
            }
            foreach (NandGapInfo gp in timing.Gaps)
            {
                if (gp.Seconds > 1800)
                    sb.AppendLine($"空档：{gp.From} → {gp.To} 之间 {NandViewModel.FormatDuration(gp.Seconds)} 未计入机台耗时");
            }
            if (timing.ExternalWaitSeconds > 0)
                sb.AppendLine($"已计入用户填写的计划外等待 {NandViewModel.FormatDuration(timing.ExternalWaitSeconds)}，不计入机台观测");
            foreach (string d in timing.Diagnostics) sb.AppendLine("提示：" + d);
            if (!string.IsNullOrEmpty(timing.Evidence)) sb.AppendLine("完成依据：" + timing.Evidence);

            bool needsConfirm = timing.Status == "NeedsConfirm" || timing.Stages.Any(s => s.Status == "NeedsConfirm");
            return (sb.ToString().TrimEnd(), needsConfirm ? "Warning" : "Normal");
        }

        internal static string SafeFileName(string path)
        {
            try { return Path.GetFileName(path); } catch { return path; }
        }
    }
}
