using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;

namespace Workbench.Core.Nand
{
    public sealed class NandTimingEngine : INandTimingEngine
    {
        public const int CurrentTimingVersion = 3;

        private static readonly Dictionary<string, string> FlowNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PE"] = "PE Cycle",
            ["WBRD"] = "WBRD",
            ["SPRD"] = "SPRD",
            ["HTDR"] = "HTDR / RTDR",
            ["CrossTemp"] = "Cross Temp",
            ["Generic"] = "通用脚本"
        };

        private static readonly Regex WbrdRegex = new Regex("WBRD", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex SprdRegex = new Regex("SPRD", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex CrossTempRegex = new Regex(@"cross[\s_-]*temp|\d+C?W\s*-?\d+C?R", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex PeRegex = new Regex(@"\bPE\b|PECycle", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex HtdrRegex = new Regex("HTDR|RTDR|Bake", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex StepModeRegex = new Regex(@"(?:^|[_ -])(?:rr)?(on|off)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        private static readonly HashSet<string> CyclePrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "program", "erase", "read"
        };

        private static readonly HashSet<string> OnceEstimablePrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "vtdistribution", "vt", "readmargin", "program", "read"
        };

        private readonly INandPlanParser _planParser;
        private readonly INandSessionParser _sessionParser;

        public NandTimingEngine()
            : this(new NandPlanParser(), new NandSessionParser())
        {
        }

        public NandTimingEngine(INandPlanParser planParser, INandSessionParser sessionParser)
        {
            _planParser = planParser ?? throw new ArgumentNullException(nameof(planParser));
            _sessionParser = sessionParser ?? throw new ArgumentNullException(nameof(sessionParser));
        }

        private sealed class MeasuredRate
        {
            public double UnitRate { get; init; }
            public long SampleUnits { get; init; }
            public string Key { get; init; } = string.Empty;
        }

        private sealed class PagerdMeasuredRate
        {
            public double UnitRate { get; init; }
            public double WorkAmount { get; init; }
            public string Key { get; init; } = string.Empty;
            public bool FromDuration { get; init; }
            public long Dup { get; init; }
            public long Pages { get; init; }
        }

        private sealed class StageRecordInfo
        {
            public NandSegmentInput Segment { get; init; } = null!;
            public DateTime First { get; init; }
            public DateTime Last { get; init; }
            public string How { get; init; } = string.Empty;
            public double? Rate { get; set; }
            public NandCycleEvidence? Evidence { get; set; }
            public long N { get; set; }
            public double LastProgress { get; init; }
            public int ProgressCheckpoints { get; init; }
            public double ProgressRate { get; init; }
            public CycleProgressData? CycleProgress { get; set; }
            public HashSet<long> Points { get; init; } = new HashSet<long>();
            public string? FirstPoint { get; init; }
            public string? LastPoint { get; init; }
            public string? Issue { get; init; }
        }

        private sealed class MutableStage
        {
            public int Index { get; init; }
            public string Key { get; init; } = string.Empty;
            public string Folder { get; init; } = string.Empty;
            public string Kind { get; init; } = "Once";
            public string Prefix { get; init; } = string.Empty;
            public string WorkKey { get; init; } = string.Empty;
            public string PagerdKey { get; init; } = string.Empty;
            public long WorkTotal { get; init; }
            public double WorkDone { get; set; }
            public string WorkUnit { get; init; } = string.Empty;
            public bool TrackPages { get; init; }
            public long SampleUnits { get; set; }
            public double? UnitRate { get; set; }
            public double? MeasuredUnitRate { get; set; }
            public long Factor { get; init; } = 1L;
            public long PageCount { get; init; }
            public long BlockCount { get; init; }
            public string ProgressUnit { get; init; } = string.Empty;
            public double? FixedSeconds { get; init; }
            public bool DoneOnRecord { get; init; }
            public double Duplication { get; init; } = 1.0;
            public int? GroupCount { get; init; }
            public double DelayMs { get; init; }
            public long? N { get; set; }
            public DateTime? ObservedFirst { get; set; }
            public DateTime? ObservedLast { get; set; }
            public double ObservedSeconds { get; set; }
            public double? Progress { get; set; }
            public double? ProgressMax { get; set; }
            public double? RateSeconds { get; set; }
            public string? RateSource { get; set; }
            public double? RemainingSeconds { get; set; }
            public NandCycleEvidence? Evidence { get; set; }
            public string Status { get; set; } = "NotStarted";
            public string? Note { get; set; }
            public string? Matched { get; set; }
            public int Segments { get; set; }

            public NandStageTiming ToImmutable() => new NandStageTiming
            {
                Index = Index,
                Key = Key,
                Folder = Folder,
                Kind = Kind,
                Prefix = Prefix,
                WorkKey = WorkKey,
                PagerdKey = PagerdKey,
                WorkTotal = WorkTotal,
                WorkDone = WorkDone,
                WorkUnit = WorkUnit,
                TrackPages = TrackPages,
                SampleUnits = SampleUnits,
                UnitRate = UnitRate,
                MeasuredUnitRate = MeasuredUnitRate,
                Factor = Factor,
                PageCount = PageCount,
                BlockCount = BlockCount,
                ProgressUnit = ProgressUnit,
                FixedSeconds = FixedSeconds,
                DoneOnRecord = DoneOnRecord,
                Duplication = Duplication,
                GroupCount = GroupCount,
                DelayMs = DelayMs,
                N = N,
                ObservedFirst = ObservedFirst,
                ObservedLast = ObservedLast,
                ObservedSeconds = ObservedSeconds,
                Progress = Progress,
                ProgressMax = ProgressMax,
                RateSeconds = RateSeconds,
                RateSource = RateSource,
                RemainingSeconds = RemainingSeconds,
                Evidence = Evidence,
                Status = Status,
                Note = Note,
                Matched = Matched,
                Segments = Segments
            };
        }

        public string GetFlowCode(string text)
        {
            text ??= string.Empty;
            if (WbrdRegex.IsMatch(text)) return "WBRD";
            if (SprdRegex.IsMatch(text)) return "SPRD";
            if (CrossTempRegex.IsMatch(text)) return "CrossTemp";
            if (PeRegex.IsMatch(text)) return "PE";
            if (HtdrRegex.IsMatch(text)) return "HTDR";
            return "Generic";
        }

        public string GetFlowName(string flowCode)
        {
            if (flowCode != null && FlowNames.TryGetValue(flowCode, out string? name))
            {
                return name;
            }

            return FlowNames["Generic"];
        }

        public string FormatDuration(double? seconds)
        {
            if (!seconds.HasValue)
            {
                return "—";
            }

            long s = (long)Math.Round(seconds.Value);
            if (s < 60)
            {
                return $"{s} 秒";
            }

            long m = s / 60;
            long sec = s % 60;
            if (m < 60)
            {
                return sec > 0 ? $"{m} 分钟 {sec} 秒" : $"{m} 分钟";
            }

            long h = m / 60;
            long mm = m % 60;
            if (h >= 24)
            {
                long d = h / 24;
                long hh = h % 24;
                return hh > 0 ? $"{d} 天 {hh} 小时" : $"{d} 天";
            }

            return mm > 0 ? $"{h} 小时 {mm} 分钟" : $"{h} 小时";
        }

        public string FormatTime(DateTime? time, bool includeSeconds = false)
        {
            if (!time.HasValue)
            {
                return "—";
            }

            return time.Value.ToString(includeSeconds ? "MM-dd HH:mm:ss" : "MM-dd HH:mm", CultureInfo.InvariantCulture);
        }

        public NandTimingResult CalculateTiming(
            NandPlanModel plan,
            IReadOnlyList<NandSegmentInput> segments,
            DateTime now,
            IReadOnlyDictionary<string, double>? estimates = null,
            string? flowCode = null,
            double externalWaitMinutes = 0.0,
            string externalWaitLabel = "计划等待") =>
            CalculateTiming(plan, segments, now, estimates, flowCode, externalWaitMinutes, externalWaitLabel, CancellationToken.None);

        public NandTimingResult CalculateTiming(
            NandPlanModel plan,
            IReadOnlyList<NandSegmentInput> segments,
            DateTime now,
            IReadOnlyDictionary<string, double>? estimates,
            string? flowCode,
            double externalWaitMinutes,
            string externalWaitLabel,
            CancellationToken cancellationToken)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (segments == null || segments.Count == 0)
            {
                throw new InvalidOperationException("没有 session");
            }

            cancellationToken.ThrowIfCancellationRequested();

            foreach (NandSegmentInput seg in segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(seg.PlanError))
                {
                    throw new InvalidOperationException(seg.PlanError);
                }
            }

            var diagnostics = new List<string>();

            // Split chain at the last NewSegment marker.
            int boundary = 0;
            for (int i = 0; i < segments.Count; i++)
            {
                if (string.Equals(segments[i].Relation, "NewSegment", StringComparison.Ordinal))
                {
                    boundary = i;
                }
            }

            var chain = new List<NandSegmentInput>(segments.Count - boundary);
            for (int i = boundary; i < segments.Count; i++)
            {
                chain.Add(segments[i]);
            }

            var previous = new List<NandSegmentInput>(boundary);
            if (boundary > 0)
            {
                for (int i = 0; i < boundary; i++)
                {
                    previous.Add(segments[i]);
                }

                diagnostics.Add($"前段 {previous.Count} 个 session 属于旧脚本，不扣减本段目标");
            }

            NandPlanModel activePlan = chain[0].Plan ?? plan;
            foreach (NandSegmentInput seg in chain)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (seg.Plan != null && !string.Equals(seg.Plan.Sha256, activePlan.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    diagnostics.Add($"续跑段 {seg.Session.Name} 使用的 JSON 与前段不同，请确认是否应为「新脚本段」");
                }
            }

            var dies = new List<string>();
            var dieSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool hasMissingDie = false;
            foreach (NandSegmentInput seg in segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? d = seg.Session.Die;
                if (string.IsNullOrEmpty(d))
                {
                    hasMissingDie = true;
                }
                else if (dieSet.Add(d))
                {
                    dies.Add(d);
                }
            }

            if (dies.Count > 1)
            {
                throw new InvalidOperationException($"不同 Die（{string.Join("、", dies)}）的 Block/cycle 不能合并，请按 Die 分别计算");
            }

            string die = dies.Count > 0 ? dies[0] : "—";

            // Old segments only contribute measured rates for Done stages when Die matches across all segments.
            IReadOnlyList<NandStageTiming> history = Array.Empty<NandStageTiming>();
            var parseDiagnostics = new List<string>();
            bool parseTrusted = true;
            if (previous.Count > 0 && dies.Count == 1 && !hasMissingDie)
            {
                NandPlanModel? oldPlan = previous[0].Plan ?? previous[0].BasePlan;
                if (oldPlan != null)
                {
                    NandTimingResult oldTiming = CalculateTiming(
                        oldPlan,
                        previous,
                        now,
                        estimates: null,
                        flowCode: null,
                        externalWaitMinutes: 0.0,
                        externalWaitLabel: "计划等待",
                        cancellationToken: cancellationToken);
                    history = oldTiming.Stages;
                    if (!oldTiming.ParseTrusted)
                    {
                        parseTrusted = false;
                        foreach (string d in oldTiming.ParseDiagnostics)
                        {
                            if (parseDiagnostics.Count < 20)
                            {
                                parseDiagnostics.Add(d);
                            }
                        }
                    }
                }
            }

            string flow = !string.IsNullOrEmpty(flowCode)
                ? flowCode
                : GetFlowCode(
                    Path.GetFileName(activePlan.Path) + " " +
                    activePlan.Title + " " +
                    string.Join(" ", activePlan.Steps.Select(s => s.Folder)));

            // Pass 1: parse each segment in the active chain and extract per-stage metrics.
            var indexes = new List<SessionParseIndex>(chain.Count);
            var blockMaps = new Dictionary<string, NandAddressRanges>(StringComparer.OrdinalIgnoreCase);
            foreach (NandSegmentInput seg in chain)
            {
                cancellationToken.ThrowIfCancellationRequested();
                SessionParseIndex index = NandSessionRecordParser.GetSessionRecords(seg.Session, activePlan, blockMaps, cancellationToken);
                if (index.Remapped)
                {
                    diagnostics.Add($"{seg.Session.Name} 使用了不同的 Block 地址，已按多个 MP 步骤一致的实际地址和计划组宽核对");
                }

                indexes.Add(index);
                if (!index.Trusted)
                {
                    parseTrusted = false;
                    foreach (string d in index.Diagnostics)
                    {
                        if (parseDiagnostics.Count < 20)
                        {
                            parseDiagnostics.Add($"{seg.Session.Name}：{d}");
                        }
                    }
                }
            }

            var allInfos = new List<List<StageRecordInfo>>(activePlan.Steps.Count);
            var stageList = new List<MutableStage>(activePlan.Steps.Count);

            foreach (NandPlanStep step in activePlan.Steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                double delayS = step.DelayMs / 1000.0;
                var infos = new List<StageRecordInfo>();

                for (int segIndex = 0; segIndex < chain.Count; segIndex++)
                {
                    NandSegmentInput seg = chain[segIndex];
                    SessionParseIndex index = indexes[segIndex];
                    if (!index.Records.TryGetValue(step.Key, out StepRecordData? record))
                    {
                        continue;
                    }

                    var info = new StageRecordInfo
                    {
                        Segment = seg,
                        First = record.First,
                        Last = record.Last,
                        How = record.How,
                        N = step.GroupCount ?? 0,
                        LastProgress = record.LastProgress,
                        ProgressCheckpoints = record.ProgressCheckpoints,
                        ProgressRate = record.ProgressRate,
                        Points = record.Points,
                        FirstPoint = record.FirstPoint,
                        LastPoint = record.LastPoint,
                        Issue = record.Issue
                    };

                    if (string.Equals(step.Kind, "Cycle", StringComparison.Ordinal))
                    {
                        CycleProgressData cp = index.Cycles.TryGetValue(step.Key, out CycleProgressData? foundCycle)
                            ? foundCycle
                            : new CycleProgressData();
                        info.CycleProgress = cp;
                        info.N = cp.Order.Count;

                        if (cp.Order.Count >= 1)
                        {
                            int minCount = int.MaxValue;
                            foreach (string b in cp.Order)
                            {
                                int cnt = cp.Blocks[b].Count;
                                if (cnt < minCount) minCount = cnt;
                            }

                            int k = minCount - 1;
                            if (k >= 1)
                            {
                                var checkpoints = new Dictionary<string, CycleCheckpointPoint>(StringComparer.OrdinalIgnoreCase);
                                bool needDeepScan = false;
                                foreach (string b in cp.Order)
                                {
                                    CycleBlockData bl = cp.Blocks[b];
                                    if (bl.Count == minCount)
                                    {
                                        checkpoints[b] = new CycleCheckpointPoint { Cycle = bl.LastC, TimeText = bl.LastTime };
                                    }
                                    else if (bl.Count == minCount + 1)
                                    {
                                        checkpoints[b] = new CycleCheckpointPoint { Cycle = bl.PrevC, TimeText = bl.PrevTime };
                                    }
                                    else
                                    {
                                        needDeepScan = true;
                                        break;
                                    }
                                }

                                if (needDeepScan)
                                {
                                    checkpoints = NandSessionRecordParser.GetCycleCheckpoint(seg.Session.Text, record.Name, cp, k, cancellationToken);
                                }

                                if (checkpoints != null)
                                {
                                    string? t0 = null;
                                    string? tk = null;
                                    long? dc = null;
                                    long c0 = 0;
                                    long ck = 0;

                                    foreach (string b in cp.Order)
                                    {
                                        CycleBlockData bl = cp.Blocks[b];
                                        CycleCheckpointPoint point = checkpoints[b];
                                        if (t0 == null || string.CompareOrdinal(bl.FirstTime, t0) > 0) t0 = bl.FirstTime;
                                        if (tk == null || string.CompareOrdinal(point.TimeText, tk) > 0) tk = point.TimeText;
                                        long d = point.Cycle - bl.FirstC;
                                        if (!dc.HasValue || d < dc.Value)
                                        {
                                            dc = d;
                                            c0 = bl.FirstC;
                                            ck = point.Cycle;
                                        }
                                    }

                                    if (dc.HasValue && dc.Value > 0 && t0 != null && tk != null)
                                    {
                                        DateTime time0 = NandSessionRecordParser.ParseLogTime(t0);
                                        DateTime timeK = NandSessionRecordParser.ParseLogTime(tk);
                                        double dt = (timeK - time0).TotalSeconds;
                                        double rate = (dt - dc.Value * delayS) / (dc.Value * cp.Order.Count);
                                        if (rate > 0.0)
                                        {
                                            info.Rate = rate;
                                            info.Evidence = new NandCycleEvidence
                                            {
                                                FromCycle = c0,
                                                FromTime = time0,
                                                ToCycle = ck,
                                                ToTime = timeK,
                                                DeltaSeconds = dt,
                                                DeltaCycles = dc.Value
                                            };
                                        }
                                    }
                                }
                            }
                        }
                    }

                    infos.Add(info);
                }

                allInfos.Add(infos);

                long? plannedN = step.GroupCount;
                if (step.Physical && step.BlockCount > 0)
                {
                    plannedN = step.BlockCount;
                }

                string workKey = !string.IsNullOrEmpty(step.WorkKey)
                    ? step.WorkKey + "|" + GetStepMode(step.Folder)
                    : string.Empty;

                string pagerdKey = !string.IsNullOrEmpty(step.PagerdKey)
                    ? step.PagerdKey + "|" + GetStepMode(step.Folder)
                    : string.Empty;

                string progressUnit = string.Equals(step.WorkUnit, "页（按组）", StringComparison.Ordinal)
                    ? "组"
                    : (string.Equals(step.WorkUnit, "页", StringComparison.Ordinal) && !step.TrackPages ? "块" : step.WorkUnit);

                stageList.Add(new MutableStage
                {
                    Index = step.Index,
                    Key = step.Key,
                    Folder = step.Folder,
                    Kind = step.Kind,
                    Prefix = step.Prefix,
                    WorkKey = workKey,
                    PagerdKey = pagerdKey,
                    WorkTotal = step.WorkTotal,
                    WorkDone = 0.0,
                    WorkUnit = step.WorkUnit,
                    TrackPages = step.TrackPages,
                    Factor = step.Factor,
                    PageCount = step.PageCount,
                    BlockCount = step.BlockCount,
                    ProgressUnit = progressUnit,
                    FixedSeconds = step.FixedSeconds,
                    DoneOnRecord = step.DoneOnRecord,
                    Duplication = step.Duplication,
                    GroupCount = step.GroupCount,
                    DelayMs = step.DelayMs,
                    N = plannedN
                });
            }

            // Pass 2: determine stage status and remaining time using only measured same-Die rates.
            var rates = new Dictionary<string, MeasuredRate>(StringComparer.OrdinalIgnoreCase);
            var pagerdRates = new Dictionary<string, PagerdMeasuredRate>(StringComparer.OrdinalIgnoreCase);
            foreach (NandStageTiming source in history)
            {
                if (string.Equals(source.Status, "Done", StringComparison.Ordinal))
                {
                    AddMeasuredRate(rates, source.WorkKey, source.UnitRate, source.SampleUnits, source.Key, source.TrackPages, source.Status);
                    AddPagerdRate(pagerdRates, source.Prefix, source.PagerdKey, source.Status, source.MeasuredUnitRate, source.ObservedSeconds, source.Duplication, source.PageCount, source.Key);
                }
            }

            for (int i = 0; i < stageList.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (i > 0)
                {
                    MutableStage prev = stageList[i - 1];
                    AddMeasuredRate(rates, prev.WorkKey, prev.UnitRate, prev.SampleUnits, prev.Key, prev.TrackPages, prev.Status);
                    AddPagerdRate(pagerdRates, prev.Prefix, prev.PagerdKey, prev.Status, prev.MeasuredUnitRate, prev.ObservedSeconds, prev.Duplication, prev.PageCount, prev.Key);
                }

                MutableStage st = stageList[i];
                List<StageRecordInfo> infos = allInfos[i];
                bool stepCycleAllowed = IsCycleStepAllowed(st.Kind, st.Prefix);
                string? issue = activePlan.Steps[i].WorkIssue;
                foreach (StageRecordInfo inf in infos)
                {
                    if (string.IsNullOrEmpty(issue) && !string.IsNullOrEmpty(inf.Issue))
                    {
                        issue = inf.Issue;
                    }
                }

                if (!string.IsNullOrEmpty(issue))
                {
                    st.Status = "NeedsConfirm";
                    st.Note = issue;
                    if (diagnostics.Count < 20)
                    {
                        diagnostics.Add($"阶段 {st.Key} 需核对：{issue}");
                    }

                    if (infos.Count == 0)
                    {
                        continue;
                    }
                }

                if (infos.Count == 0)
                {
                    if (st.FixedSeconds.HasValue)
                    {
                        st.RemainingSeconds = st.FixedSeconds.Value;
                        st.Status = "Estimated";
                        st.RateSource = "JSON 等待时长";
                        continue;
                    }

                    if (st.DoneOnRecord)
                    {
                        st.RemainingSeconds = 0.0;
                        st.Status = "Estimated";
                        st.RateSource = "loop 控制步骤";
                        continue;
                    }

                    if (string.Equals(st.Kind, "Once", StringComparison.Ordinal))
                    {
                        ApplyOnceEstimate(st, rates, estimates, pagerdRates);
                    }
                    else
                    {
                        if (stepCycleAllowed)
                        {
                            ApplyCycleFallback(st, rates);
                            if (st.RateSeconds.HasValue && st.RateSeconds.Value > 0.0 && st.N.HasValue)
                            {
                                st.RemainingSeconds = st.Duplication * (st.N.Value * st.RateSeconds.Value + st.DelayMs / 1000.0);
                                st.Status = "Estimated";
                            }
                            else
                            {
                                st.Status = "Unknown";
                                st.Note = "尚未开始，暂无可借用的实测速率";
                            }
                        }
                        else
                        {
                            st.Status = "Unknown";
                            st.Note = $"尚未开始；步骤前缀 {st.Prefix} 不属于 program/erase/read，不做循环估算";
                        }
                    }

                    continue;
                }

                st.Segments = infos.Count;
                st.ObservedFirst = infos[0].First;
                st.ObservedLast = infos[infos.Count - 1].Last;
                foreach (StageRecordInfo inf in infos)
                {
                    st.ObservedSeconds += (inf.Last - inf.First).TotalSeconds;
                }

                st.Matched = infos[0].How;
                if (!string.IsNullOrEmpty(issue))
                {
                    continue;
                }

                bool laterStarted = false;
                for (int j = i + 1; j < stageList.Count; j++)
                {
                    if (allInfos[j].Count > 0)
                    {
                        laterStarted = true;
                        break;
                    }
                }

                if (string.Equals(st.Kind, "Cycle", StringComparison.Ordinal))
                {
                    var startB = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    var maxB = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    bool reset = false;
                    StageRecordInfo? latest = null;
                    long? prevMax = null;

                    foreach (StageRecordInfo inf in infos)
                    {
                        CycleProgressData cp = inf.CycleProgress!;
                        if (prevMax.HasValue && cp.SegMax.HasValue && cp.SegMax.Value < prevMax.Value)
                        {
                            reset = true;
                        }

                        if (cp.SegMax.HasValue) prevMax = cp.SegMax.Value;
                        if (inf.Rate.HasValue) latest = inf;
                        if (!st.N.HasValue || st.N.Value <= 0) st.N = inf.N;

                        foreach (string b in cp.Order)
                        {
                            CycleBlockData bl = cp.Blocks[b];
                            if (!startB.ContainsKey(b))
                            {
                                long s0 = bl.MinC - 1;
                                if (s0 < 0) s0 = 0;
                                startB[b] = s0;
                            }

                            if (!maxB.TryGetValue(b, out long currentMax) || bl.MaxC > currentMax)
                            {
                                maxB[b] = bl.MaxC;
                            }
                        }

                        if (cp.OutOfOrder)
                        {
                            diagnostics.Add($"阶段 {st.Key} 在 {inf.Segment.Session.Name} 中出现回退的 cycle 号，请核对日志");
                        }
                    }

                    long? doneMin = null;
                    long? doneMax = null;
                    foreach (KeyValuePair<string, long> kvp in startB)
                    {
                        long d = maxB[kvp.Key] - kvp.Value;
                        if (!doneMin.HasValue || d < doneMin.Value) doneMin = d;
                        if (!doneMax.HasValue || d > doneMax.Value) doneMax = d;
                    }

                    st.Progress = doneMin;
                    st.ProgressMax = doneMax;

                    if (latest != null)
                    {
                        st.RateSeconds = latest.Rate;
                        st.RateSource = $"本阶段实测（{latest.Segment.Session.Name}）";
                        st.Evidence = latest.Evidence;
                        if (st.N.HasValue && latest.N == st.N.Value && st.RateSeconds.HasValue)
                        {
                            st.UnitRate = st.RateSeconds.Value / st.Factor;
                        }
                    }

                    double remaining = doneMin.HasValue ? st.Duplication - doneMin.Value : st.Duplication;

                    // If a later stage has started and every planned group covered 0..duplication-1, treat as complete 0-based cycle.
                    if (laterStarted && remaining == 1.0 && infos.Count == 1 && st.GroupCount.HasValue && st.N.HasValue && startB.Count == st.N.Value)
                    {
                        bool zeroBased = true;
                        CycleProgressData cp0 = infos[0].CycleProgress!;
                        foreach (string b in cp0.Order)
                        {
                            CycleBlockData bl = cp0.Blocks[b];
                            if (bl.MinC != 0 || bl.MaxC != (long)st.Duplication - 1 || bl.Count != (long)st.Duplication)
                            {
                                zeroBased = false;
                                break;
                            }
                        }

                        if (zeroBased)
                        {
                            remaining = 0.0;
                            st.Progress = st.Duplication;
                            st.ProgressMax = st.Duplication;
                        }
                    }

                    if (st.GroupCount.HasValue && st.N.HasValue && startB.Count < st.N.Value && remaining <= 0.0)
                    {
                        st.Status = "NeedsConfirm";
                        st.Note = "日志没有覆盖全部计划 Block，无法确认循环完成";
                    }
                    else if (reset)
                    {
                        st.Status = "NeedsConfirm";
                        st.Note = $"续跑段中的 cycle 低于前段进度（当前 {prevMax}），可能是重跑或计数归零，未合并";
                    }
                    else if (remaining <= 0.0)
                    {
                        st.Status = "Done";
                        st.RemainingSeconds = 0.0;
                        st.Note = $"每个 Block 均已完成本阶段 {(int)st.Duplication} 次循环";
                    }
                    else if (!stepCycleAllowed)
                    {
                        st.Status = "ObservedOnly";
                        st.Note = $"步骤前缀 {st.Prefix} 不属于 program/erase/read，仅显示日志观测";
                    }
                    else
                    {
                        if (!st.RateSeconds.HasValue)
                        {
                            ApplyCycleFallback(st, rates);
                        }

                        if (st.RateSeconds.HasValue && st.N.HasValue)
                        {
                            st.RemainingSeconds = remaining * (st.N.Value * st.RateSeconds.Value + st.DelayMs / 1000.0);
                            st.Status = "Estimated";
                            if (latest == null)
                            {
                                st.Note = "本段检查点不足，未单独测速";
                            }
                        }
                        else
                        {
                            st.Status = "Unknown";
                            st.Note = "暂无可用于测速的检查点";
                        }
                    }
                }
                else
                {
                    if (string.Equals(st.Prefix, "pagerd", StringComparison.Ordinal))
                    {
                        StageRecordInfo inf = infos[infos.Count - 1];
                        if (inf.ProgressCheckpoints > 0)
                        {
                            st.Progress = inf.LastProgress;
                            st.ProgressMax = 100.0;
                            st.WorkDone = inf.LastProgress;
                            if (inf.ProgressRate > 0.0)
                            {
                                st.UnitRate = inf.ProgressRate;
                                st.MeasuredUnitRate = inf.ProgressRate;
                                st.RateSource = $"根据本轮 pagerd 的 {inf.ProgressCheckpoints} 个进度检查点拟合";
                            }
                        }

                        if (laterStarted || st.Progress == 100.0)
                        {
                            st.Status = "Done";
                            st.RemainingSeconds = 0.0;
                        }
                        else
                        {
                            ApplyOnceEstimate(st, rates, estimates, pagerdRates);
                        }
                    }
                    else if (st.WorkTotal > 0)
                    {
                        ApplyWorkProgress(st, infos);
                        if (st.WorkDone == st.WorkTotal)
                        {
                            st.Status = "Done";
                            st.RemainingSeconds = 0.0;
                            st.Note = string.Equals(st.ProgressUnit, "组", StringComparison.Ordinal)
                                ? $"已覆盖 JSON 全部 {st.ProgressMax} 个计划组"
                                : $"已覆盖 JSON 全部 {st.WorkTotal} {st.WorkUnit}";
                        }
                        else if (laterStarted)
                        {
                            st.Status = "Done";
                            st.RemainingSeconds = 0.0;
                            st.UnitRate = null;
                            st.Note = "已进入后续步骤，本阶段记录不全，不作为测速依据";
                        }
                        else
                        {
                            ApplyOnceEstimate(st, rates, estimates, pagerdRates);
                        }
                    }
                    else if (st.DoneOnRecord || laterStarted)
                    {
                        st.Status = "Done";
                        st.RemainingSeconds = 0.0;
                    }
                    else if (st.FixedSeconds.HasValue)
                    {
                        st.RemainingSeconds = Math.Max(0.0, st.FixedSeconds.Value - st.ObservedSeconds);
                        st.Status = "Estimated";
                        st.RateSource = "JSON 等待时长";
                    }
                    else if (OnceEstimablePrefixes.Contains(st.Prefix))
                    {
                        ApplyOnceEstimate(st, rates, estimates, pagerdRates);
                    }
                    else
                    {
                        st.Status = "ObservedOnly";
                        st.Note = "末尾单次阶段没有完成标记，剩余时间未知";
                    }
                }
            }

            if (!parseTrusted)
            {
                diagnostics.AddRange(parseDiagnostics);
                foreach (MutableStage st in stageList)
                {
                    st.Status = "NeedsConfirm";
                    st.RemainingSeconds = null;
                    st.Note = "日志关键字段无效；修复日志后重新计算";
                }
            }

            double known = 0.0;
            var unknownStages = new List<MutableStage>();
            bool allDone = true;
            foreach (MutableStage st in stageList)
            {
                if (string.Equals(st.Status, "Done", StringComparison.Ordinal))
                {
                    continue;
                }

                allDone = false;
                if (st.RemainingSeconds.HasValue &&
                    (string.Equals(st.Status, "Estimated", StringComparison.Ordinal) ||
                     string.Equals(st.Status, "UserEstimate", StringComparison.Ordinal)))
                {
                    known += st.RemainingSeconds.Value;
                }
                else
                {
                    unknownStages.Add(st);
                }
            }

            double observed = 0.0;
            var gaps = new List<NandGapInfo>();
            MutableStage? prevStarted = null;
            foreach (MutableStage st in stageList)
            {
                if (st.Segments <= 0)
                {
                    continue;
                }

                observed += st.ObservedSeconds;
                if (prevStarted != null && st.ObservedFirst.HasValue && prevStarted.ObservedLast.HasValue)
                {
                    double gap = (st.ObservedFirst.Value - prevStarted.ObservedLast.Value).TotalSeconds;
                    if (gap > 60.0)
                    {
                        gaps.Add(new NandGapInfo { From = prevStarted.Key, To = st.Key, Seconds = gap });
                    }
                }

                prevStarted = st;
            }

            double external = 0.0;
            if (externalWaitMinutes > 0.0 && !allDone)
            {
                external = externalWaitMinutes * 60.0;
                diagnostics.Add($"已计入用户填写的「{externalWaitLabel}」{externalWaitMinutes} 分钟，不计入机台观测");
            }

            NandSegmentInput lastChainSeg = chain[chain.Count - 1];
            DateTime? lastEvent = lastChainSeg.Session.LastEventTime;
            double wall = 0.0;
            if (chain[0].Session.FirstEventTime.HasValue && lastEvent.HasValue)
            {
                wall = (lastEvent.Value - chain[0].Session.FirstEventTime!.Value).TotalSeconds;
            }

            DateTime? firstEvent = null;
            foreach (NandSegmentInput seg in segments)
            {
                if (seg.Session.FirstEventTime.HasValue)
                {
                    firstEvent = seg.Session.FirstEventTime.Value;
                    break;
                }
            }

            foreach (NandSegmentInput seg in chain)
            {
                if (seg.Session.PartialLines > 0)
                {
                    diagnostics.Add($"{seg.Session.Name}：末尾有 1 条记录不完整，已忽略");
                }
            }

            diagnostics.AddRange(activePlan.Diagnostics);

            string status = "Unknown";
            DateTime? eta = null;
            bool complete = false;
            string? evidence = null;

            bool likelyDone = false;
            if (!allDone && stageList.Count > 0)
            {
                MutableStage lastSt = stageList[stageList.Count - 1];
                bool othersDone = true;
                for (int i = 0; i < stageList.Count - 1; i++)
                {
                    if (!string.Equals(stageList[i].Status, "Done", StringComparison.Ordinal))
                    {
                        othersDone = false;
                        break;
                    }
                }

                if (string.Equals(lastSt.Status, "ObservedOnly", StringComparison.Ordinal) && othersDone)
                {
                    likelyDone = true;
                }
            }

            if (allDone)
            {
                status = "Done";
                eta = lastEvent;
                complete = true;
                evidence = $"全部 {stageList.Count} 个步骤均有记录，循环阶段的进度均达到 duplication";
            }
            else if (likelyDone)
            {
                status = "LikelyDone";
                eta = lastEvent;
                evidence = "全部步骤均已执行、循环阶段均达标，仅最后一步没有完成标记";
            }
            else if (unknownStages.Count == 0 && lastEvent.HasValue)
            {
                status = "Estimated";
                eta = lastEvent.Value.AddSeconds(known + external);
                complete = true;
            }
            else if (known > 0.0)
            {
                status = "Partial";
            }

            List<string> unknownKeys = unknownStages.Select(u => u.Key).ToList();
            DateTime? provisionalEta = null;
            double? provisionalSeconds = null;
            if (string.Equals(status, "Partial", StringComparison.Ordinal) && known > 0.0 && lastEvent.HasValue)
            {
                provisionalSeconds = known + external;
                provisionalEta = lastEvent.Value.AddSeconds(provisionalSeconds.Value);
                diagnostics.Add($"临时时间仅包含已知阶段，未包含未知阶段：{string.Join("、", unknownKeys)}");
                if (provisionalEta.Value < now)
                {
                    diagnostics.Add("最早可能结束时间已过，但仍有未知阶段；请等待后续日志或确认测试是否仍在运行");
                }
            }

            if (eta.HasValue && eta.Value < now && string.Equals(status, "Estimated", StringComparison.Ordinal))
            {
                diagnostics.Add("预计结束时间已过，但日志没有完成证据；请确认测试是否仍在运行或日志是否延迟写入");
            }

            double? hours = lastEvent.HasValue ? Math.Round((now - lastEvent.Value).TotalHours, 2) : null;

            return new NandTimingResult
            {
                TimingVersion = CurrentTimingVersion,
                Flow = flow,
                FlowName = GetFlowName(flow),
                CycleEstimateAllowed = activePlan.Steps.Any(s => IsCycleStepAllowed(s.Kind, s.Prefix)),
                Die = die,
                Plan = activePlan.ToSnapshot(),
                Chain = chain.Select(ToSegmentSnapshot).ToList(),
                PreviousSegments = previous.Select(ToSegmentSnapshot).ToList(),
                Stages = stageList.Select(s => s.ToImmutable()).ToList(),
                Status = status,
                Complete = complete,
                Eta = eta,
                Evidence = evidence,
                ProvisionalEta = provisionalEta,
                ProvisionalSeconds = provisionalSeconds,
                ProvisionalUnknown = unknownKeys,
                KnownSeconds = known,
                RemainingSeconds = (complete || known > 0.0) ? known : null,
                ObservedSeconds = observed,
                WallSeconds = wall,
                Gaps = gaps,
                ExternalWaitSeconds = external,
                ExternalWaitLabel = externalWaitLabel,
                FirstEventTime = firstEvent,
                LastEventTime = lastEvent,
                LatestSessionName = lastChainSeg.Session.Name,
                HoursSinceLastEvent = hours,
                Unknown = unknownKeys,
                Diagnostics = diagnostics,
                ParseTrusted = parseTrusted,
                ParseDiagnostics = parseDiagnostics
            };
        }

        public async Task<List<NandChainResult>> CalculateChainsAsync(
            IReadOnlyList<NandChainWorkItem> chains,
            DateTime now,
            CancellationToken cancellationToken = default)
        {
            if (chains == null) throw new ArgumentNullException(nameof(chains));

            var results = new NandChainResult[chains.Count];
            using var gate = new SemaphoreSlim(4, 4);
            var tasks = new List<Task>(chains.Count);

            for (int i = 0; i < chains.Count; i++)
            {
                int index = i;
                NandChainWorkItem item = chains[i];
                tasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        results[index] = ComputeSingleChain(item, now, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        results[index] = new NandChainResult
                        {
                            ChainId = item.ChainId,
                            Error = ex.Message
                        };
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return results.ToList();
        }

        private NandChainResult ComputeSingleChain(NandChainWorkItem item, DateTime now, CancellationToken cancellationToken)
        {
            if (item.Segments == null || item.Segments.Count == 0)
            {
                return new NandChainResult
                {
                    ChainId = item.ChainId,
                    Error = "没有 session"
                };
            }

            var planCache = new Dictionary<string, NandPlanModel>(StringComparer.OrdinalIgnoreCase);
            NandPlanModel LoadPlan(string path)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string key = Path.GetFullPath(path);
                if (!planCache.TryGetValue(key, out NandPlanModel? cached))
                {
                    cached = _planParser.ParsePlan(path);
                    cancellationToken.ThrowIfCancellationRequested();
                    planCache[key] = cached;
                }
                return cached;
            }

            NandPlanModel? selectedPlan = null;
            if (!string.IsNullOrWhiteSpace(item.SelectedJsonPath) && File.Exists(item.SelectedJsonPath))
            {
                try
                {
                    selectedPlan = LoadPlan(item.SelectedJsonPath);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    selectedPlan = null;
                }
            }

            var segmentInputs = new List<NandSegmentInput>(item.Segments.Count);
            NandPlanModel? prevBasePlan = null;
            foreach (NandChainSegmentSpec spec in item.Segments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relation = string.IsNullOrEmpty(spec.Relation) ? "Continue" : spec.Relation;
                string sessionPath = spec.SessionPath ?? string.Empty;
                NandSessionData? session = null;
                try
                {
                    session = _sessionParser is NandSessionParser concreteParser
                        ? concreteParser.ReadSession(sessionPath, cancellationToken)
                        : _sessionParser.ReadSession(sessionPath);

                    NandPlanModel? resolved = null;
                    string? planError = null;

                    if (!string.IsNullOrWhiteSpace(spec.JsonPath) && File.Exists(spec.JsonPath))
                    {
                        resolved = LoadPlan(spec.JsonPath);
                    }
                    if (resolved == null && item.ManualJson && selectedPlan != null)
                    {
                        resolved = selectedPlan;
                    }
                    if (resolved == null)
                    {
                        string? foundPath = _sessionParser.FindSessionPlanPath(session.ToHeader(), selectedPlan?.Path, item.PlanRoot);
                        if (!string.IsNullOrEmpty(foundPath))
                        {
                            resolved = LoadPlan(foundPath);
                        }
                    }
                    if (resolved == null && !string.IsNullOrEmpty(session.Script))
                    {
                        string scriptName = Path.GetFileName(session.Script) ?? string.Empty;
                        if (selectedPlan != null && string.Equals(scriptName, selectedPlan.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            resolved = selectedPlan;
                        }
                        else
                        {
                            planError = $"{session.Name} 缺少对应脚本 JSON：{scriptName}";
                        }
                    }
                    if (resolved == null && string.IsNullOrEmpty(planError) && selectedPlan != null)
                    {
                        resolved = selectedPlan;
                    }
                    if (string.Equals(relation, "NewSegment", StringComparison.Ordinal) && resolved == null)
                    {
                        planError = $"{session.Name} 缺少本段 JSON，请指定后重新计算。";
                    }
                    if (resolved == null)
                    {
                        throw new InvalidOperationException(
                            !string.IsNullOrEmpty(planError) ? planError : $"{session.Name} 未找到对应测试 JSON。");
                    }

                    if (prevBasePlan != null &&
                        !string.Equals(resolved.Sha256, prevBasePlan.Sha256, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(relation, "Continue", StringComparison.Ordinal))
                    {
                        relation = "NewSegment";
                    }

                    segmentInputs.Add(new NandSegmentInput
                    {
                        Session = session,
                        Relation = relation,
                        Plan = string.Equals(relation, "NewSegment", StringComparison.Ordinal) ? resolved : null,
                        BasePlan = resolved,
                        PlanError = null
                    });
                    prevBasePlan = resolved;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    NandSessionData fallbackSession = session ?? new NandSessionData
                    {
                        Path = sessionPath,
                        Name = Path.GetFileName(sessionPath)
                    };
                    segmentInputs.Add(new NandSegmentInput
                    {
                        Session = fallbackSession,
                        Relation = relation,
                        Plan = null,
                        BasePlan = null,
                        PlanError = ex.Message
                    });
                }
            }

            var failed = segmentInputs.Where(s => s.BasePlan == null || !string.IsNullOrEmpty(s.PlanError)).ToList();
            if (failed.Count > 0)
            {
                string details = string.Join("；", failed.Select(s => s.PlanError).Where(m => !string.IsNullOrEmpty(m)));
                bool anyPlanResolved = selectedPlan != null || segmentInputs.Any(s => s.BasePlan != null);
                string message;
                if (!string.IsNullOrEmpty(details))
                {
                    message = anyPlanResolved ? details : "未找到对应的测试 JSON；" + details;
                }
                else
                {
                    message = "未找到对应的测试 JSON";
                }

                return new NandChainResult
                {
                    ChainId = item.ChainId,
                    Error = message,
                    MainPlan = selectedPlan?.ToSnapshot()
                };
            }

            int boundary = 0;
            for (int i = 0; i < segmentInputs.Count; i++)
            {
                if (string.Equals(segmentInputs[i].Relation, "NewSegment", StringComparison.Ordinal))
                {
                    boundary = i;
                }
            }

            NandPlanModel mainPlan = segmentInputs[boundary].BasePlan!;
            IReadOnlyDictionary<string, double>? estimates = null;
            if (item.Estimates != null &&
                string.Equals(item.Estimates.PlanHash, segmentInputs[segmentInputs.Count - 1].BasePlan!.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                estimates = item.Estimates.Minutes;
            }

            try
            {
                NandTimingResult timing = CalculateTiming(
                    mainPlan,
                    segmentInputs,
                    now,
                    estimates: estimates,
                    flowCode: null,
                    externalWaitMinutes: item.ExternalWaitMinutes,
                    externalWaitLabel: "计划等待",
                    cancellationToken: cancellationToken);

                return new NandChainResult
                {
                    ChainId = item.ChainId,
                    Timing = timing,
                    MainPlan = mainPlan.ToSnapshot()
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new NandChainResult
                {
                    ChainId = item.ChainId,
                    Error = ex.Message,
                    MainPlan = mainPlan.ToSnapshot()
                };
            }
        }

        private static bool IsCycleStepAllowed(string kind, string prefix) =>
            string.Equals(kind, "Cycle", StringComparison.Ordinal) && CyclePrefixes.Contains(prefix);

        private static string GetStepMode(string folder)
        {
            Match m = StepModeRegex.Match(folder ?? string.Empty);
            return m.Success ? m.Groups[1].Value.ToUpperInvariant() : string.Empty;
        }

        private static void ApplyWorkProgress(MutableStage stage, List<StageRecordInfo> infos)
        {
            var seen = new HashSet<long>();
            foreach (StageRecordInfo inf in infos)
            {
                seen.UnionWith(inf.Points);
                if (inf.Points.Count < 2 || inf.FirstPoint == null || inf.LastPoint == null)
                {
                    continue;
                }

                double span = (NandSessionRecordParser.ParseLogTime(inf.LastPoint) - NandSessionRecordParser.ParseLogTime(inf.FirstPoint)).TotalSeconds;
                if (span <= 0.0)
                {
                    continue;
                }

                stage.SampleUnits = (long)(inf.Points.Count - 1) * stage.Factor;
                stage.UnitRate = span / stage.SampleUnits;
                stage.RateSource = $"本阶段实测（{inf.Segment.Session.Name}）";
            }

            stage.Progress = seen.Count;
            stage.ProgressMax = stage.WorkTotal / stage.Factor;
            stage.WorkDone = (double)seen.Count * stage.Factor;
        }

        private static void AddMeasuredRate(
            Dictionary<string, MeasuredRate> rates,
            string workKey,
            double? unitRate,
            long sampleUnits,
            string key,
            bool trackPages,
            string status)
        {
            if (string.IsNullOrEmpty(workKey) ||
                !unitRate.HasValue || unitRate.Value <= 0.0 ||
                (!string.Equals(status, "Done", StringComparison.Ordinal) &&
                 !string.Equals(status, "Estimated", StringComparison.Ordinal)))
            {
                return;
            }

            if (trackPages && rates.TryGetValue(workKey, out MeasuredRate? prior))
            {
                long n = prior.SampleUnits + sampleUnits;
                rates[workKey] = new MeasuredRate
                {
                    UnitRate = (prior.UnitRate * prior.SampleUnits + unitRate.Value * sampleUnits) / n,
                    SampleUnits = n,
                    Key = $"{key} 等可比阶段"
                };
            }
            else
            {
                rates[workKey] = new MeasuredRate
                {
                    UnitRate = unitRate.Value,
                    SampleUnits = sampleUnits,
                    Key = key
                };
            }
        }

        // pagerd 折算的工作量单位：读次数 × 选页数（未指定选页数时只按读次数）。PagerdKey 已约束两侧选页有无一致。
        private static double GetPagerdWorkAmount(double duplication, long pageCount)
        {
            double dup = duplication > 0.0 ? duplication : 1.0;
            double pagesFactor = pageCount > 0 ? pageCount : 1.0;
            return dup * pagesFactor;
        }

        // 仅把实测得到（非借用、非手填）的 pagerd 速率写入折算表，禁止估算值继续接力放大误差。
        private static void AddPagerdRate(
            Dictionary<string, PagerdMeasuredRate> table,
            string prefix,
            string pagerdKey,
            string status,
            double? measuredUnitRate,
            double observedSeconds,
            double duplication,
            long pageCount,
            string key)
        {
            if (!string.Equals(prefix, "pagerd", StringComparison.Ordinal) ||
                string.IsNullOrEmpty(pagerdKey) ||
                (!string.Equals(status, "Done", StringComparison.Ordinal) &&
                 !string.Equals(status, "Estimated", StringComparison.Ordinal)))
            {
                return;
            }

            double? rate = measuredUnitRate;
            bool fromDuration = false;
            if ((!rate.HasValue || rate.Value <= 0.0) &&
                string.Equals(status, "Done", StringComparison.Ordinal) &&
                observedSeconds > 0.0)
            {
                // 百分比检查点不足（例如只打了一个进度点）但整轮已结束时，用实测耗时推算平均每百分点耗时。
                rate = observedSeconds / 100.0;
                fromDuration = true;
            }

            if (rate.HasValue && rate.Value > 0.0)
            {
                table[pagerdKey] = new PagerdMeasuredRate
                {
                    UnitRate = rate.Value,
                    WorkAmount = GetPagerdWorkAmount(duplication, pageCount),
                    Key = key,
                    FromDuration = fromDuration,
                    Dup = (long)Math.Round(duplication),
                    Pages = pageCount > 0 ? pageCount : 0
                };
            }
        }

        private static void ApplyOnceEstimate(
            MutableStage stage,
            Dictionary<string, MeasuredRate> rates,
            IReadOnlyDictionary<string, double>? estimates,
            Dictionary<string, PagerdMeasuredRate>? pagerdRates = null)
        {
            double left = stage.WorkTotal - stage.WorkDone;
            double? rate = stage.UnitRate;

            if ((!rate.HasValue || rate.Value <= 0.0) &&
                estimates != null &&
                estimates.TryGetValue(stage.Key, out double userMinutes) &&
                userMinutes > 0.0)
            {
                stage.RemainingSeconds = userMinutes * 60.0;
                stage.Status = "UserEstimate";
                stage.RateSource = "用户填写的剩余分钟数";
                return;
            }

            if ((!rate.HasValue || rate.Value <= 0.0) &&
                !string.IsNullOrEmpty(stage.WorkKey) &&
                rates.TryGetValue(stage.WorkKey, out MeasuredRate? source))
            {
                rate = source.UnitRate;
                stage.RateSource = string.Equals(stage.Prefix, "pagerd", StringComparison.Ordinal)
                    ? $"粗估，使用同 Die 同配置 {source.Key} 的百分点耗时"
                    : $"同 Die {source.Key} 实测，按本阶段工作量折算";
            }

            if ((!rate.HasValue || rate.Value <= 0.0) &&
                string.Equals(stage.Prefix, "pagerd", StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(stage.PagerdKey) &&
                pagerdRates != null &&
                pagerdRates.TryGetValue(stage.PagerdKey, out PagerdMeasuredRate? pagerdSource))
            {
                double srcWork = pagerdSource.WorkAmount;
                double tgtWork = GetPagerdWorkAmount(stage.Duplication, stage.PageCount);
                if (srcWork > 0.0 && tgtWork > 0.0)
                {
                    double scale = tgtWork / srcWork;
                    rate = pagerdSource.UnitRate * scale;
                    string basis = pagerdSource.FromDuration
                        ? $"同 Die pagerd {pagerdSource.Key} 实测整轮耗时"
                        : $"同 Die pagerd {pagerdSource.Key} 实测百分比速率";
                    if (Math.Abs(scale - 1.0) > 0.0000001)
                    {
                        long targetDup = (long)Math.Round(stage.Duplication);
                        string ratioText = (pagerdSource.Pages > 0 && stage.PageCount > 0 && pagerdSource.Pages != stage.PageCount)
                            ? $"读次数 {pagerdSource.Dup.ToString(CultureInfo.InvariantCulture)} → {targetDup.ToString(CultureInfo.InvariantCulture)}、选页 {pagerdSource.Pages.ToString(CultureInfo.InvariantCulture)} → {stage.PageCount.ToString(CultureInfo.InvariantCulture)} 页"
                            : $"读次数 {pagerdSource.Dup.ToString(CultureInfo.InvariantCulture)} → {targetDup.ToString(CultureInfo.InvariantCulture)}";
                        stage.RateSource = $"{basis} 按总读取量折算（{ratioText}）";
                    }
                    else
                    {
                        stage.RateSource = $"{basis}（同分组同页数配置）";
                    }
                }
            }

            if (rate.HasValue && rate.Value > 0.0 && left > 0.0)
            {
                stage.RateSeconds = rate.Value;
                stage.RemainingSeconds = left * rate.Value;
                stage.Status = "Estimated";
                stage.Note = string.Equals(stage.Prefix, "pagerd", StringComparison.Ordinal)
                    ? $"剩余 {left} 个百分点 × {Math.Round(rate.Value, 4)} 秒/百分点，本轮整轮估时 {FormatDurationStatic(100.0 * rate.Value)}"
                    : $"剩余 {left} {stage.WorkUnit} × {Math.Round(rate.Value, 6)} 秒/{stage.WorkUnit}";
            }
            else
            {
                stage.Status = "Unknown";
                stage.Note = "检查点不足或没有配置可比的实测速率，可填写剩余分钟数";
            }
        }

        private static string FormatDurationStatic(double seconds)
        {
            long s = (long)Math.Round(seconds);
            if (s < 60) return $"{s} 秒";
            long m = s / 60;
            long sec = s % 60;
            if (m < 60) return sec > 0 ? $"{m} 分钟 {sec} 秒" : $"{m} 分钟";
            long h = m / 60;
            long mm = m % 60;
            if (h >= 24)
            {
                long d = h / 24;
                long hh = h % 24;
                return hh > 0 ? $"{d} 天 {hh} 小时" : $"{d} 天";
            }

            return mm > 0 ? $"{h} 小时 {mm} 分钟" : $"{h} 小时";
        }

        private static void ApplyCycleFallback(MutableStage stage, Dictionary<string, MeasuredRate> rates)
        {
            if (string.IsNullOrEmpty(stage.WorkKey) || !rates.TryGetValue(stage.WorkKey, out MeasuredRate? source))
            {
                return;
            }

            stage.RateSeconds = source.UnitRate * stage.Factor;
            stage.RateSource = $"沿用同 Die 阶段 {source.Key} 的实测速率，按目标工作量折算";
        }

        private static NandSegmentSnapshot ToSegmentSnapshot(NandSegmentInput seg) => new NandSegmentSnapshot
        {
            Session = seg.Session.ToSnapshot(),
            Relation = seg.Relation,
            Plan = seg.Plan?.ToSnapshot(),
            BasePlan = seg.BasePlan?.ToSnapshot()
        };
    }
}
