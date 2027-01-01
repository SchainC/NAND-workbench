using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Nand
{
    public sealed class NandSegmentItem
    {
        public string SessionPath { get; set; } = string.Empty;
        public string Relation { get; set; } = "Continue";
        public string Json { get; set; } = string.Empty;
        public string ChainId { get; set; } = string.Empty;
        public string? Die { get; set; }
        public string? ScriptName { get; set; }
        public string? HeaderError { get; set; }
    }

    public sealed class NandSessionRow
    {
        public int Index { get; set; }
        public string FileName { get; set; } = string.Empty;
        public string TestComputer { get; set; } = string.Empty;
        public string Die { get; set; } = "—";
        public string Script { get; set; } = "—";
        public string Status { get; set; } = "待计算";
        public string Eta { get; set; } = "—";
        public NandSegmentItem Segment { get; set; } = new NandSegmentItem();
        public string ChainId { get; set; } = string.Empty;
    }

    public sealed class NandStageRow
    {
        public int Index { get; set; }
        public string Stage { get; set; } = string.Empty;
        public string Kind { get; set; } = string.Empty;
        public string Progress { get; set; } = string.Empty;
        public string ObservedRange { get; set; } = string.Empty;
        public string Observed { get; set; } = string.Empty;
        public string Remaining { get; set; } = string.Empty;
        public string StatusCode { get; set; } = string.Empty;
        public string StatusText { get; set; } = string.Empty;
        public string EstimateText { get; set; } = string.Empty;
        public Dictionary<string, double> Minutes { get; set; } = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        public bool EstimateReadOnly { get; set; }
        public string StageKey { get; set; } = string.Empty;
        public NandStageTiming? StageInfo { get; set; }
    }

    public sealed class NandViewModel
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public NandViewModel()
        {
            Segments = new List<NandSegmentItem>();
            Results = new List<NandChainResult>();
            Estimates = new Dictionary<string, NandChainEstimates>(StringComparer.Ordinal);
            SessionRows = new ObservableCollection<NandSessionRow>();
            StageRows = new ObservableCollection<NandStageRow>();
        }

        public List<NandSegmentItem> Segments { get; }
        public List<NandChainResult> Results { get; }
        public Dictionary<string, NandChainEstimates> Estimates { get; }
        public ObservableCollection<NandSessionRow> SessionRows { get; }
        public ObservableCollection<NandStageRow> StageRows { get; }
        public NandTimingResult? Timing { get; set; }
        public string? SelectedChain { get; set; }
        public bool ManualJson { get; set; }

        public static string GetStageStatusText(string? status) => status switch
        {
            "Done" => "已完成",
            "Estimated" => "估算中",
            "UserEstimate" => "按填写时长",
            "ObservedOnly" => "仅观测",
            "Unknown" => "未知",
            "NeedsConfirm" => "待确认",
            "NotStarted" => "未开始",
            _ => status ?? string.Empty
        };

        public static string FormatDuration(double? seconds)
        {
            if (!seconds.HasValue) return "—";
            long s = (long)Math.Round(seconds.Value);
            if (s < 60) return s.ToString(Inv) + " 秒";
            long m = (long)Math.Floor(s / 60.0);
            long sec = s % 60;
            if (m < 60) return sec > 0 ? $"{m.ToString(Inv)} 分钟 {sec.ToString(Inv)} 秒" : m.ToString(Inv) + " 分钟";
            long h = (long)Math.Floor(m / 60.0);
            long mm = m % 60;
            if (h >= 24)
            {
                long d = (long)Math.Floor(h / 24.0);
                long hh = h % 24;
                return hh > 0 ? $"{d.ToString(Inv)} 天 {hh.ToString(Inv)} 小时" : d.ToString(Inv) + " 天";
            }
            return mm > 0 ? $"{h.ToString(Inv)} 小时 {mm.ToString(Inv)} 分钟" : h.ToString(Inv) + " 小时";
        }

        public static string FormatTime(DateTime? time, bool includeSeconds = false)
        {
            if (!time.HasValue) return "—";
            return time.Value.ToString(includeSeconds ? "MM-dd HH:mm:ss" : "MM-dd HH:mm", Inv);
        }

        public static string CompactDuration(double? seconds) =>
            FormatDuration(seconds).Replace(" ", string.Empty).Replace("分钟", "分");

        public static bool IsProvisional(NandTimingResult? t) =>
            t != null && t.Status == "Partial" && t.ProvisionalEta.HasValue;

        public static string GetPlanStatusText(NandTimingResult t)
        {
            if (t == null) return string.Empty;
            switch (t.Status)
            {
                case "Done":
                    return $"已完成：全部 {t.Stages.Count} 个步骤均有记录且循环量达标（最后记录 {FormatTime(t.LastEventTime, true)}）";
                case "LikelyDone":
                    return $"疑似完成：全部步骤均已执行、循环量达标，仅最后一步没有完成标记（最后记录 {FormatTime(t.LastEventTime, true)}）";
                case "Estimated":
                    return $"预计结束 {FormatTime(t.Eta)}（从日志最后记录起还需 {FormatDuration(t.KnownSeconds + t.ExternalWaitSeconds)}）";
                case "Partial":
                    if (IsProvisional(t))
                        return $"暂不生成截止时间：缺少未知阶段 {string.Join("、", t.Unknown)}；自动拉取补齐后自动写入并计入统计";
                    return $"暂不能估算整场结束时间：已知部分还需 {FormatDuration(t.KnownSeconds)}，另有未知项 {string.Join("、", t.Unknown)}";
                default:
                    return $"暂不能估算：未知项 {string.Join("、", t.Unknown)}";
            }
        }

        public static string GetNandKey(NandTimingResult t) =>
            $"{t.Die}|{t.Plan.Sha256}|{(t.Chain.Count > 0 ? t.Chain[0].Session.Path : string.Empty)}";

        public NandChainResult? GetResultForChain(string? chainId)
        {
            if (string.IsNullOrEmpty(chainId)) return null;
            foreach (NandChainResult r in Results)
            {
                if (string.Equals(r.ChainId, chainId, StringComparison.Ordinal)) return r;
            }
            return null;
        }

        public List<NandTimingResult> GetBindableTimings()
        {
            var list = new List<NandTimingResult>();
            foreach (NandChainResult r in Results)
            {
                if (r.Timing != null && r.Timing.Complete && r.Timing.Eta.HasValue) list.Add(r.Timing);
            }
            return list;
        }

        public static TaskModel? FindBoundTask(IEnumerable<TaskModel> tasks, string key)
        {
            if (tasks == null) return null;
            TaskModel? match = null;
            foreach (TaskModel t in tasks)
            {
                if (t == null || t.Kind != TaskKind.NandEta || t.Binding == null) continue;
                NandBindingData data = NandBindingData.FromModel(t.Binding);
                if (data.Segments.Count == 0) continue;
                NandBindingSegment firstActive = data.Segments[0];
                foreach (NandBindingSegment seg in data.Segments)
                {
                    if (seg.Relation == "NewSegment") firstActive = seg;
                }
                string k = $"{data.Die ?? string.Empty}|{data.PlanHash ?? string.Empty}|{firstActive.SessionPath}";
                if (!string.Equals(k, key, StringComparison.OrdinalIgnoreCase)) continue;
                if (t.Archived != true && !t.Done) return t;
                if (match == null || (match.Archived == true && t.Archived != true)) match = t;
            }
            return match;
        }

        public static NandBindingData BuildBinding(NandTimingResult t)
        {
            if (t == null) throw new ArgumentNullException(nameof(t));
            var segs = new List<NandBindingSegment>();
            var all = new List<NandSegmentSnapshot>();
            all.AddRange(t.PreviousSegments);
            all.AddRange(t.Chain);
            foreach (NandSegmentSnapshot s in all)
            {
                string json = s.Plan != null ? s.Plan.Path : (segs.Count == 0 && s.BasePlan != null ? s.BasePlan.Path : string.Empty);
                segs.Add(new NandBindingSegment
                {
                    SessionPath = s.Session.Path,
                    Relation = string.IsNullOrEmpty(s.Relation) ? "Continue" : s.Relation,
                    Json = json
                });
            }

            bool provisional = IsProvisional(t);
            string? dueIso = t.Eta.HasValue ? ToIso(t.Eta.Value) : null;
            string scriptText = t.Chain.Count > 0 && !string.IsNullOrEmpty(t.Chain[0].Session.Script)
                ? t.Chain[0].Session.Script!
                : t.Plan.Path;

            return new NandBindingData
            {
                Die = t.Die,
                Script = scriptText,
                PlanPath = t.Plan.Path,
                PlanHash = t.Plan.Sha256,
                FirstSessionPath = t.Chain.Count > 0 ? t.Chain[0].Session.Path : null,
                Segments = segs,
                LastEventTime = t.LastEventTime.HasValue ? t.LastEventTime.Value.ToString("o", Inv) : null,
                Eta = !provisional ? dueIso : null,
                EtaKind = provisional ? "provisional" : "final",
                ProvisionalEta = null,
                UnknownStages = new List<string>(t.Unknown),
                KnownSeconds = t.KnownSeconds,
                ExternalWaitSeconds = t.ExternalWaitSeconds,
                TimingVersion = t.TimingVersion,
                Pending = null,
                PendingSession = null,
                CompletionDetectedAt = t.Status == "Done" && t.LastEventTime.HasValue
                    ? t.LastEventTime.Value.ToString("o", Inv)
                    : null
            };
        }

        public static TaskModel CreateTaskFromTiming(NandTimingResult t, string title, bool autoSync, string notes)
        {
            string? dueIso = t.Eta.HasValue ? ToIso(t.Eta.Value) : null;
            if (dueIso == null && !IsProvisional(t))
                throw new InvalidOperationException("当前结果没有可用于待办的截止时间。");

            return new TaskModel
            {
                Id = Guid.NewGuid().ToString("N"),
                Title = title ?? string.Empty,
                Due = dueIso,
                Kind = TaskKind.NandEta,
                Binding = BuildBinding(t).ToModel(),
                AutoSync = autoSync,
                Notes = notes ?? string.Empty,
                Status = TaskStatusNames.InProgress,
                Done = false,
                Created = DateTimeOffset.Now.ToString("o", Inv)
            };
        }

        public static TaskModel UpdateTaskFromTiming(TaskModel task, NandTimingResult timing)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            TaskModel replacement = task.Clone();
            string currentKind = !string.IsNullOrEmpty(task.Binding?.EtaKind) ? task.Binding!.EtaKind! : "final";
            if (IsProvisional(timing) && currentKind == "final") return replacement;

            string? dueIso = timing.Eta.HasValue ? ToIso(timing.Eta.Value) : null;
            if (dueIso == null && !IsProvisional(timing))
                throw new InvalidOperationException("当前结果没有可用于待办的截止时间。");

            replacement.Due = dueIso;
            replacement.Binding = BuildBinding(timing).ToModel();
            replacement.LastAutoUpdate = DateTimeOffset.Now.ToString("o", Inv);
            return replacement;
        }

        public List<NandChainWorkItem> BuildWorkItems(string json, double externalMinutes, string? planRoot, bool manualJson)
        {
            var groups = new Dictionary<string, List<NandChainSegmentSpec>>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (NandSegmentItem s in Segments)
            {
                if (string.IsNullOrEmpty(s.ChainId)) s.ChainId = Guid.NewGuid().ToString("N");
                if (!groups.TryGetValue(s.ChainId, out List<NandChainSegmentSpec>? list))
                {
                    list = new List<NandChainSegmentSpec>();
                    groups[s.ChainId] = list;
                    order.Add(s.ChainId);
                }
                list.Add(new NandChainSegmentSpec
                {
                    SessionPath = s.SessionPath,
                    Relation = s.Relation,
                    JsonPath = s.Json,
                    ChainId = s.ChainId
                });
            }

            var items = new List<NandChainWorkItem>();
            foreach (string id in order)
            {
                items.Add(new NandChainWorkItem
                {
                    ChainId = id,
                    Segments = groups[id],
                    SelectedJsonPath = json,
                    PlanRoot = planRoot,
                    ManualJson = manualJson,
                    ExternalWaitMinutes = externalMinutes,
                    Estimates = Estimates.TryGetValue(id, out NandChainEstimates? entry) ? entry.Clone() : null
                });
            }
            return items;
        }

        public static string ToIso(DateTime dt) =>
            new DateTimeOffset(dt).ToString("o", Inv);
    }
}
