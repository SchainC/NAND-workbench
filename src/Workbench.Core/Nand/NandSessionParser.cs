using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Workbench.Core.Contracts;

namespace Workbench.Core.Nand
{
    internal sealed class SessionPrefixStream : Stream
    {
        private readonly Stream _stream;
        private readonly byte[] _prefix;
        private readonly int _length;
        private int _offset;

        public SessionPrefixStream(Stream stream, byte[] prefix, int length)
        {
            _stream = stream;
            _prefix = prefix;
            _length = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int index, int count)
        {
            int copied = Math.Min(count, _length - _offset);
            if (copied > 0)
            {
                Buffer.BlockCopy(_prefix, _offset, buffer, index, copied);
                _offset += copied;
            }

            return copied == count ? copied : copied + _stream.Read(buffer, index + copied, count - copied);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal sealed class StepRecordData
    {
        public int Count { get; set; }
        public string FirstText { get; set; } = string.Empty;
        public string LastText { get; set; } = string.Empty;
        public DateTime First { get; set; }
        public DateTime Last { get; set; }
        public List<string> BlockOrder { get; } = new List<string>();
        public HashSet<string> Blocks { get; } = new HashSet<string>(StringComparer.Ordinal);
        public string How { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public HashSet<long> Points { get; } = new HashSet<long>();
        public string? FirstPoint { get; set; }
        public string? LastPoint { get; set; }
        public string? Issue { get; set; }
        public double LastProgress { get; set; }
        public int ProgressCheckpoints { get; set; }
        public double ProgressRate => _progressVariance > 0.0 ? _progressCovariance / _progressVariance : 0.0;

        private DateTime _firstProgressTime;
        private DateTime _lastProgressTime;
        private double _meanProgress;
        private double _meanSeconds;
        private double _progressVariance;
        private double _progressCovariance;

        public void AddProgress(double progress, DateTime time)
        {
            if (ProgressCheckpoints > 0 && progress == LastProgress)
            {
                return;
            }

            // A rollback starts a new sequence; never mix it with the previous round.
            if (ProgressCheckpoints == 0 || progress < LastProgress || time < _lastProgressTime)
            {
                ProgressCheckpoints = 0;
                _firstProgressTime = time;
                _meanProgress = 0.0;
                _meanSeconds = 0.0;
                _progressVariance = 0.0;
                _progressCovariance = 0.0;
            }

            // Fit elapsed seconds against progress using all distinct checkpoints in this sequence.
            double seconds = (time - _firstProgressTime).TotalSeconds;
            double progressDelta = progress - _meanProgress;
            ProgressCheckpoints++;
            _meanProgress += progressDelta / ProgressCheckpoints;
            _meanSeconds += (seconds - _meanSeconds) / ProgressCheckpoints;
            _progressVariance += progressDelta * (progress - _meanProgress);
            _progressCovariance += progressDelta * (seconds - _meanSeconds);
            LastProgress = progress;
            _lastProgressTime = time;
        }
    }

    internal sealed class CycleBlockData
    {
        public HashSet<long> Seen { get; } = new HashSet<long>();
        public int Count { get; set; }
        public long FirstC { get; set; }
        public long PrevC { get; set; }
        public long LastC { get; set; }
        public long MinC { get; set; }
        public long MaxC { get; set; }
        public string FirstTime { get; set; } = string.Empty;
        public string PrevTime { get; set; } = string.Empty;
        public string LastTime { get; set; } = string.Empty;
    }

    internal sealed class CycleProgressData
    {
        public List<string> Order { get; } = new List<string>();
        public Dictionary<string, CycleBlockData> Blocks { get; } = new Dictionary<string, CycleBlockData>(StringComparer.OrdinalIgnoreCase);
        public long? SegMin { get; set; }
        public long? SegMax { get; set; }
        public bool OutOfOrder { get; set; }
    }

    internal sealed class CycleCheckpointPoint
    {
        public long Cycle { get; init; }
        public string TimeText { get; init; } = string.Empty;
    }

    internal sealed class SessionParseIndex
    {
        public Dictionary<string, StepRecordData> Records { get; } = new Dictionary<string, StepRecordData>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, CycleProgressData> Cycles { get; } = new Dictionary<string, CycleProgressData>(StringComparer.OrdinalIgnoreCase);
        public bool Trusted { get; set; } = true;
        public bool Remapped { get; set; }
        public List<string> Diagnostics { get; } = new List<string>();
    }

    internal static class NandSessionRecordParser
    {
        private sealed class StepAlias
        {
            public NandPlanStep Step { get; init; } = null!;
            public int Position { get; init; }
            public string How { get; init; } = string.Empty;
        }

        private sealed class BlockMapCandidate
        {
            public string Starts { get; init; } = string.Empty;
            public string FirstLogKey { get; init; } = string.Empty;
            public bool Mismatch { get; init; }
            public NandPlanStep Step { get; init; } = null!;
            public bool Conflict { get; set; }
            public bool Confirmed { get; set; }
        }

        internal static readonly Regex EventRegex = new Regex(
            @"(?m)^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+([^\r\n]*)",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        internal static readonly Regex CycleFastRegex = new Regex(
            @"(?i)<block>[ \t]*(\d+)(?=[ \t]+<cycle>)[ \t]+<cycle>[ \t]*(\d+)(?=[ \t<]|$)",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex PageRegex = new Regex(
            @"(?i)<iPageNum>[ \t]*([^<\s]*)",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex BlockTagRegex = new Regex(
            @"(?i)<block>[ \t]*([^<\s]*)",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        internal static readonly Regex TagRegex = new Regex(
            @"(?i)<([^>]+)>[ \t]*([^<\s]+)",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex ProgressRegex = new Regex(
            @"\bProgress:([^\s<]*)",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        internal static DateTime ParseLogTime(string text)
        {
            return DateTime.SpecifyKind(
                DateTime.ParseExact(text, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture),
                DateTimeKind.Local);
        }

        internal static bool TryParseLogTime(string text, out DateTime value)
        {
            if (!DateTime.TryParseExact(text, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out value))
            {
                return false;
            }

            value = DateTime.SpecifyKind(value, DateTimeKind.Local);
            return true;
        }

        private static bool TryParseNonNegativeInt64(string text, out long value)
        {
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        }

        private static void AddDiagnostic(List<string> diagnostics, ref int invalidCount, int offset, string field, string reason)
        {
            invalidCount++;
            if (diagnostics.Count < 20)
            {
                diagnostics.Add("偏移 " + offset.ToString(CultureInfo.InvariantCulture) + " 的 " + field + " 字段无效：" + reason);
            }
        }

        internal static SessionParseIndex Parse(string? text, IReadOnlyList<NandPlanStep> steps, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var aliases = new Dictionary<string, List<StepAlias>>(StringComparer.OrdinalIgnoreCase);
            var folderOwners = new Dictionary<string, List<(NandPlanStep Step, int Position)>>(StringComparer.OrdinalIgnoreCase);

            for (int position = 0; position < steps.Count; position++)
            {
                NandPlanStep step = steps[position];
                string logKey = string.IsNullOrEmpty(step.LogKey) ? step.Key : step.LogKey;
                if (!aliases.TryGetValue(logKey, out List<StepAlias>? candidates))
                {
                    candidates = new List<StepAlias>();
                    aliases[logKey] = candidates;
                }

                candidates.Add(new StepAlias { Step = step, Position = position, How = "key" });

                if (!folderOwners.TryGetValue(step.Folder, out List<(NandPlanStep Step, int Position)>? owners))
                {
                    owners = new List<(NandPlanStep Step, int Position)>();
                    folderOwners[step.Folder] = owners;
                }

                owners.Add((step, position));
            }

            foreach (KeyValuePair<string, List<(NandPlanStep Step, int Position)>> pair in folderOwners)
            {
                if (aliases.ContainsKey(pair.Key) || pair.Value.Count == 0)
                {
                    continue;
                }

                string ownerKey = pair.Value[0].Step.Key.Split('@')[0];
                bool sameCommand = true;
                foreach ((NandPlanStep step, _) in pair.Value)
                {
                    if (!string.Equals(step.Key.Split('@')[0], ownerKey, StringComparison.Ordinal))
                    {
                        sameCommand = false;
                        break;
                    }
                }

                if (sameCommand)
                {
                    var candidates = new List<StepAlias>(pair.Value.Count);
                    foreach ((NandPlanStep step, int position) in pair.Value)
                    {
                        candidates.Add(new StepAlias { Step = step, Position = position, How = "folder" });
                    }

                    aliases[pair.Key] = candidates;
                }
            }

            var index = new SessionParseIndex();
            int invalidCount = 0;
            Match match = EventRegex.Match(text ?? string.Empty);
            int cursor = 0;

            while (match.Success)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = match.Groups[3].Value;
                if (aliases.TryGetValue(name, out List<StepAlias>? candidates))
                {
                    StepAlias alias = candidates[candidates.Count - 1];
                    foreach (StepAlias candidate in candidates)
                    {
                        if (candidate.Position >= cursor)
                        {
                            alias = candidate;
                            break;
                        }
                    }

                    NandPlanStep step = alias.Step;
                    string timeText = match.Groups[1].Value + "-" + match.Groups[2].Value;
                    bool valid = TryParseLogTime(timeText, out DateTime eventTime);
                    if (!valid)
                    {
                        AddDiagnostic(index.Diagnostics, ref invalidCount, match.Index, "时间", "日期或时间超出有效范围");
                    }

                    string payload = match.Groups[4].Value;
                    Match percent = ProgressRegex.Match(payload);
                    double progressValue = 0.0;
                    if (valid && percent.Success &&
                        (!double.TryParse(percent.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out progressValue) ||
                         double.IsNaN(progressValue) || double.IsInfinity(progressValue) ||
                         progressValue < 0.0 || progressValue > 100.0))
                    {
                        valid = false;
                        AddDiagnostic(index.Diagnostics, ref invalidCount, match.Index, "Progress", "必须是 0 到 100 之间的有限数值");
                    }

                    long blockNumber = 0;
                    long cycleNumber = 0;
                    bool hasBlock = false;
                    bool hasCycle = false;

                    if (valid && string.Equals(step.Kind, "Cycle", StringComparison.Ordinal))
                    {
                        Match cm = CycleFastRegex.Match(payload);
                        string? blockValue = null;
                        string? cycleValue = null;
                        if (cm.Success)
                        {
                            blockValue = cm.Groups[1].Value;
                            cycleValue = cm.Groups[2].Value;
                        }
                        else
                        {
                            foreach (Match tag in TagRegex.Matches(payload))
                            {
                                string tagName = tag.Groups[1].Value;
                                if (tagName.Equals("block", StringComparison.OrdinalIgnoreCase))
                                {
                                    blockValue = tag.Groups[2].Value;
                                }
                                else if (tagName.Equals("cycle", StringComparison.OrdinalIgnoreCase))
                                {
                                    cycleValue = tag.Groups[2].Value;
                                }
                            }
                        }

                        hasBlock = blockValue != null && TryParseNonNegativeInt64(blockValue, out blockNumber);
                        hasCycle = cycleValue != null && TryParseNonNegativeInt64(cycleValue, out cycleNumber);
                        if (!hasBlock || !hasCycle)
                        {
                            valid = false;
                            AddDiagnostic(index.Diagnostics, ref invalidCount, match.Index, "block/cycle", "缺少字段或数值超出 Int64 范围");
                        }
                    }
                    else if (valid)
                    {
                        Match bm = BlockTagRegex.Match(payload);
                        if (bm.Success)
                        {
                            hasBlock = TryParseNonNegativeInt64(bm.Groups[1].Value, out blockNumber);
                            if (!hasBlock)
                            {
                                valid = false;
                                AddDiagnostic(index.Diagnostics, ref invalidCount, match.Index, "block", "字段缺少完整有效的 Int64 数值");
                            }
                        }
                    }

                    if (valid)
                    {
                        cursor = alias.Position;
                        if (!index.Records.TryGetValue(step.Key, out StepRecordData? record))
                        {
                            record = new StepRecordData
                            {
                                FirstText = timeText,
                                First = eventTime,
                                How = alias.How,
                                Name = name
                            };
                            index.Records[step.Key] = record;
                        }

                        record.Count++;
                        record.LastText = timeText;
                        record.Last = eventTime;

                        if (hasBlock && step.BlockRanges.Groups.Count != 0)
                        {
                            int group = step.BlockRanges.Find(blockNumber);
                            if (group < 0)
                            {
                                record.Issue = "日志 Block " + blockNumber.ToString(CultureInfo.InvariantCulture) + " 不在 JSON 计划中";
                            }
                            else if (string.Equals(step.Kind, "Once", StringComparison.Ordinal) && step.WorkUnit.Length != 0)
                            {
                                long point = step.Physical ? blockNumber : group;
                                if (step.TrackPages)
                                {
                                    Match pm = PageRegex.Match(payload);
                                    if (!pm.Success ||
                                        !TryParseNonNegativeInt64(pm.Groups[1].Value, out long page) ||
                                        step.Pages.Find(page) < 0 ||
                                        page % step.PageStride != 0)
                                    {
                                        record.Issue = "日志 iPageNum 缺失或与 JSON 页范围不匹配";
                                    }
                                    else
                                    {
                                        point = (blockNumber << 32) | page;
                                    }
                                }

                                if (record.Issue == null && record.Points.Add(point))
                                {
                                    if (record.FirstPoint == null)
                                    {
                                        record.FirstPoint = timeText;
                                    }

                                    record.LastPoint = timeText;
                                }
                            }
                        }

                        if (percent.Success)
                        {
                            record.AddProgress(progressValue, eventTime);
                        }

                        if (string.Equals(step.Kind, "Cycle", StringComparison.Ordinal))
                        {
                            string blockName = blockNumber.ToString(CultureInfo.InvariantCulture);
                            if (record.Blocks.Add(blockName))
                            {
                                record.BlockOrder.Add(blockName);
                            }

                            if (!index.Cycles.TryGetValue(step.Key, out CycleProgressData? progress))
                            {
                                progress = new CycleProgressData { SegMin = cycleNumber, SegMax = cycleNumber };
                                index.Cycles[step.Key] = progress;
                            }

                            if (!progress.Blocks.TryGetValue(blockName, out CycleBlockData? block))
                            {
                                block = new CycleBlockData
                                {
                                    FirstC = cycleNumber,
                                    PrevC = cycleNumber,
                                    LastC = cycleNumber,
                                    MinC = cycleNumber,
                                    MaxC = cycleNumber,
                                    FirstTime = timeText,
                                    PrevTime = timeText,
                                    LastTime = timeText
                                };
                                progress.Blocks[blockName] = block;
                                progress.Order.Add(blockName);
                            }

                            if (block.Seen.Add(cycleNumber))
                            {
                                if (block.Count > 0)
                                {
                                    block.PrevC = block.LastC;
                                    block.PrevTime = block.LastTime;
                                }

                                if (cycleNumber < block.LastC)
                                {
                                    progress.OutOfOrder = true;
                                }

                                block.LastC = cycleNumber;
                                block.LastTime = timeText;
                                block.Count++;
                            }
                            else
                            {
                                if (cycleNumber == block.FirstC && string.CompareOrdinal(timeText, block.FirstTime) > 0)
                                {
                                    block.FirstTime = timeText;
                                }

                                if (cycleNumber == block.PrevC && string.CompareOrdinal(timeText, block.PrevTime) > 0)
                                {
                                    block.PrevTime = timeText;
                                }

                                if (cycleNumber == block.LastC && string.CompareOrdinal(timeText, block.LastTime) > 0)
                                {
                                    block.LastTime = timeText;
                                }
                            }

                            if (cycleNumber < block.MinC) block.MinC = cycleNumber;
                            if (cycleNumber > block.MaxC) block.MaxC = cycleNumber;
                            if (!progress.SegMin.HasValue || cycleNumber < progress.SegMin.Value) progress.SegMin = cycleNumber;
                            if (!progress.SegMax.HasValue || cycleNumber > progress.SegMax.Value) progress.SegMax = cycleNumber;
                        }
                        else if (hasBlock)
                        {
                            string blockName = blockNumber.ToString(CultureInfo.InvariantCulture);
                            if (record.Blocks.Add(blockName))
                            {
                                record.BlockOrder.Add(blockName);
                            }
                        }
                    }
                }

                match = match.NextMatch();
            }

            if (invalidCount > index.Diagnostics.Count)
            {
                index.Diagnostics.Add("另有 " + (invalidCount - index.Diagnostics.Count).ToString(CultureInfo.InvariantCulture) + " 条无效记录未列出");
            }

            index.Trusted = invalidCount == 0;
            return index;
        }

        internal static SessionParseIndex GetSessionRecords(
            NandSessionData session,
            NandPlanModel plan,
            Dictionary<string, NandAddressRanges>? blockMaps = null,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            blockMaps ??= new Dictionary<string, NandAddressRanges>(StringComparer.OrdinalIgnoreCase);
            SessionParseIndex index = Parse(session.Text, plan.Steps, cancellationToken);
            string scriptLeaf = string.IsNullOrEmpty(session.Script) ? string.Empty : SafeGetFileName(session.Script);
            if (!index.Trusted || string.IsNullOrEmpty(scriptLeaf) || !string.Equals(scriptLeaf, plan.Name, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }

            if (blockMaps.Count == 0)
            {
                bool mismatch = index.Records.Values.Any(r => !string.IsNullOrEmpty(r.Issue));
                if (!mismatch)
                {
                    return index;
                }
            }

            // Same-named scripts may only swap test blocks. Verify actual starting addresses using 2+ distinct complete MP steps.
            var candidates = new Dictionary<string, BlockMapCandidate>(StringComparer.OrdinalIgnoreCase);
            foreach (NandPlanStep step in plan.Steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!step.MapAnchor || !string.IsNullOrEmpty(step.WorkIssue))
                {
                    continue;
                }

                if (!index.Records.TryGetValue(step.Key, out StepRecordData? r) || r.BlockOrder.Count != step.GroupCount)
                {
                    continue;
                }

                string key = step.Layout;
                string starts = string.Join(",", r.BlockOrder);
                if (!candidates.TryGetValue(key, out BlockMapCandidate? candidate))
                {
                    candidates[key] = new BlockMapCandidate
                    {
                        Starts = starts,
                        FirstLogKey = step.LogKey,
                        Mismatch = !string.IsNullOrEmpty(r.Issue),
                        Step = step
                    };
                }
                else if (!string.Equals(candidate.Starts, starts, StringComparison.Ordinal))
                {
                    candidate.Conflict = true;
                }
                else if (!string.Equals(step.LogKey, candidate.FirstLogKey, StringComparison.OrdinalIgnoreCase))
                {
                    candidate.Confirmed = true;
                }
            }

            foreach (KeyValuePair<string, BlockMapCandidate> kvp in candidates)
            {
                BlockMapCandidate c = kvp.Value;
                if (!c.Confirmed || c.Conflict || !c.Mismatch || blockMaps.ContainsKey(kvp.Key))
                {
                    continue;
                }

                long width = c.Step.BlockRanges.Width;
                var rangeItems = new List<object?>();
                foreach (string startText in c.Starts.Split(','))
                {
                    long start = long.Parse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    rangeItems.Add($"{start.ToString(CultureInfo.InvariantCulture)}-{(start + width - 1).ToString(CultureInfo.InvariantCulture)}");
                }

                NandAddressRanges actual = NandPlanParser.ParseAddressRanges(rangeItems, "Block");
                if (string.IsNullOrEmpty(actual.Issue) && actual.Total == c.Step.BlockCount)
                {
                    blockMaps[kvp.Key] = actual;
                }
            }

            if (blockMaps.Count == 0)
            {
                return index;
            }

            var effectiveSteps = new List<NandPlanStep>(plan.Steps.Count);
            foreach (NandPlanStep step in plan.Steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrEmpty(step.Layout) && blockMaps.TryGetValue(step.Layout, out NandAddressRanges? mapped))
                {
                    effectiveSteps.Add(step.WithBlockRanges(mapped));
                }
                else
                {
                    effectiveSteps.Add(step);
                }
            }

            index = Parse(session.Text, effectiveSteps, cancellationToken);
            index.Remapped = true;
            return index;
        }

        internal static Dictionary<string, CycleCheckpointPoint>? GetCycleCheckpoint(
            string? text,
            string name,
            CycleProgressData cycleProgress,
            int targetIndex,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var states = new Dictionary<string, (HashSet<long> Seen, int Count)>(StringComparer.OrdinalIgnoreCase);
            var found = new Dictionary<string, CycleCheckpointPoint>(StringComparer.OrdinalIgnoreCase);
            foreach (string block in cycleProgress.Order)
            {
                states[block] = (new HashSet<long>(), 0);
            }

            Match m = EventRegex.Match(text ?? string.Empty);
            while (m.Success)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(m.Groups[3].Value, name, StringComparison.OrdinalIgnoreCase))
                {
                    string payload = m.Groups[4].Value;
                    Match cm = CycleFastRegex.Match(payload);
                    string? blockValue = null;
                    string? cycleValue = null;
                    if (cm.Success)
                    {
                        blockValue = cm.Groups[1].Value;
                        cycleValue = cm.Groups[2].Value;
                    }
                    else
                    {
                        foreach (Match tag in TagRegex.Matches(payload))
                        {
                            string tagName = tag.Groups[1].Value;
                            if (tagName.Equals("block", StringComparison.OrdinalIgnoreCase))
                            {
                                blockValue = tag.Groups[2].Value;
                            }
                            else if (tagName.Equals("cycle", StringComparison.OrdinalIgnoreCase))
                            {
                                cycleValue = tag.Groups[2].Value;
                            }
                        }
                    }

                    if (blockValue != null && cycleValue != null &&
                        TryParseNonNegativeInt64(blockValue, out long blockNumber) &&
                        TryParseNonNegativeInt64(cycleValue, out long cycle))
                    {
                        string timeText = m.Groups[1].Value + "-" + m.Groups[2].Value;
                        if (TryParseLogTime(timeText, out _))
                        {
                            string block = blockNumber.ToString(CultureInfo.InvariantCulture);
                            if (states.TryGetValue(block, out var state))
                            {
                                if (state.Seen.Add(cycle))
                                {
                                    if (state.Count == targetIndex)
                                    {
                                        found[block] = new CycleCheckpointPoint { Cycle = cycle, TimeText = timeText };
                                    }

                                    states[block] = (state.Seen, state.Count + 1);
                                }
                            }
                        }
                    }
                }

                m = m.NextMatch();
            }

            return found.Count == cycleProgress.Order.Count ? found : null;
        }

        private static string SafeGetFileName(string path)
        {
            try
            {
                return Path.GetFileName(path);
            }
            catch
            {
                return string.Empty;
            }
        }
    }

    public sealed class NandSessionParser : INandSessionParser
    {
        private const int PrefixBufferSize = 65536;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly Encoding GbkEncoding;

        private static readonly Regex FirstEventRegex = new Regex(
            @"(?m)^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex LastEventRegex = new Regex(
            @"(?m)^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+",
            RegexOptions.CultureInvariant | RegexOptions.Multiline | RegexOptions.RightToLeft | RegexOptions.Compiled);
        private static readonly Regex LastLineRegex = new Regex(
            @"^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+(.*)$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex PlainCompleteRegex = new Regex(
            @"^(?:Total:\d+\s+Index:\d+|Progress:\d+(?:\.\d+)?\s+page:\d+-\d+)\s*$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Regex HeaderFieldRegex = new Regex(
            @"(?m)^[ \t]*<(\w+)[ \t]*>[ \t]*(.*?)[ \t]*\r?$",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        static NandSessionParser()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            GbkEncoding = Encoding.GetEncoding(936);
        }

        public NandSessionHeader ReadHeader(string path) => ReadHeader(path, CancellationToken.None);

        public NandSessionHeader ReadHeader(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("session 路径不能为空。", nameof(path));
            }

            string fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"session 文件不存在：{fullPath}", fullPath);
            }

            using var fs = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            byte[] head = new byte[PrefixBufferSize];
            int count = ReadPrefix(fs, head, cancellationToken);
            return ParseHeader(fullPath, head, count, count < fs.Length);
        }

        public NandSessionData ReadSession(string path) => ReadSession(path, CancellationToken.None);

        public NandSessionData ReadSession(string path, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("session 路径不能为空。", nameof(path));
            }

            string fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"session 文件不存在：{fullPath}", fullPath);
            }

            long length;
            NandSessionHeader metadata;
            string text;

            using (var fs = new FileStream(
                       fullPath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                length = fs.Length;
                byte[] head = new byte[PrefixBufferSize];
                int count = ReadPrefix(fs, head, cancellationToken);
                metadata = ParseHeader(fullPath, head, count, count < fs.Length);
                cancellationToken.ThrowIfCancellationRequested();

                // Replay the already-read header bytes in front of the live stream so body UTF-8/BOM handling is preserved.
                using var sr = new StreamReader(
                    new SessionPrefixStream(fs, head, count),
                    Encoding.UTF8,
                    detectEncodingFromByteOrderMarks: true);
                var builder = new StringBuilder();
                var chars = new char[8192];
                int readChars;
                while ((readChars = sr.Read(chars, 0, chars.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    builder.Append(chars, 0, readChars);
                }
                text = builder.ToString();
            }

            cancellationToken.ThrowIfCancellationRequested();
            DateTime writeTime = File.GetLastWriteTime(fullPath);

            // Trailing record without newline: if residual tokens remain after stripping complete tags, ignore it.
            string scan = text;
            int partial = 0;
            int lastStart = text.LastIndexOf('\n') + 1;
            if (lastStart < text.Length)
            {
                string lastLine = text.Substring(lastStart).TrimEnd('\r');
                Match lm = LastLineRegex.Match(lastLine);
                if (lm.Success)
                {
                    string payload = lm.Groups[4].Value;
                    string rest = NandSessionRecordParser.TagRegex.Replace(payload, string.Empty).Trim();
                    bool plainComplete = PlainCompleteRegex.IsMatch(payload);
                    if (!plainComplete && (rest.Length != 0 || !NandSessionRecordParser.TagRegex.IsMatch(payload)))
                    {
                        partial = 1;
                        scan = text.Substring(0, lastStart);
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            DateTime? firstTime = null;
            DateTime? lastTime = null;
            Match first = FirstEventRegex.Match(scan);
            if (first.Success && NandSessionRecordParser.TryParseLogTime(first.Groups[1].Value + "-" + first.Groups[2].Value, out DateTime parsedFirst))
            {
                firstTime = parsedFirst;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (scan.Length > 0)
            {
                Match last = LastEventRegex.Match(scan);
                if (last.Success && NandSessionRecordParser.TryParseLogTime(last.Groups[1].Value + "-" + last.Groups[2].Value, out DateTime parsedLast))
                {
                    lastTime = parsedLast;
                }
            }

            return new NandSessionData
            {
                Path = fullPath,
                Name = Path.GetFileName(fullPath),
                Dir = Path.GetDirectoryName(fullPath) ?? string.Empty,
                Length = length,
                LastWriteTime = writeTime,
                Header = metadata.Header,
                Script = metadata.Script,
                Die = metadata.Die,
                Text = scan,
                FirstEventTime = firstTime,
                LastEventTime = lastTime,
                PartialLines = partial
            };
        }

        public string? FindSessionPlanPath(NandSessionHeader header, string? selectedPlanPath, string? planRoot = null)
        {
            if (header == null || string.IsNullOrEmpty(header.Script))
            {
                return null;
            }

            if (SafeFileExists(header.Script))
            {
                return header.Script;
            }

            string name;
            try
            {
                name = Path.GetFileName(header.Script);
            }
            catch
            {
                return null;
            }

            if (string.IsNullOrEmpty(name))
            {
                return null;
            }

            // Priority: configured planRoot (recursive, reparse-point-safe, wildcard-safe) -> session.Dir + up to 2 parents -> selectedPlanPath directory.
            if (!string.IsNullOrEmpty(planRoot) && SafeDirectoryExists(planRoot))
            {
                string? found = FindFileInDirectoryTreeSafe(planRoot, name);
                if (!string.IsNullOrEmpty(found))
                {
                    return found;
                }
            }

            if (!string.IsNullOrEmpty(header.Dir))
            {
                string candidate = Path.Combine(header.Dir, name);
                if (SafeFileExists(candidate))
                {
                    return candidate;
                }

                string parent = header.Dir;
                for (int depth = 0; depth < 2 && !string.IsNullOrEmpty(parent); depth++)
                {
                    try
                    {
                        DirectoryInfo? parentInfo = Directory.GetParent(parent);
                        parent = parentInfo?.FullName ?? string.Empty;
                    }
                    catch
                    {
                        parent = string.Empty;
                    }

                    if (string.IsNullOrEmpty(parent))
                    {
                        break;
                    }

                    candidate = Path.Combine(parent, name);
                    if (SafeFileExists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            if (!string.IsNullOrEmpty(selectedPlanPath))
            {
                try
                {
                    string? selectedDir = Path.GetDirectoryName(selectedPlanPath);
                    if (!string.IsNullOrEmpty(selectedDir))
                    {
                        string candidate = Path.Combine(selectedDir, name);
                        if (SafeFileExists(candidate))
                        {
                            return candidate;
                        }
                    }
                }
                catch
                {
                    // Ignore invalid selectedPlanPath.
                }
            }

            return null;
        }

        private static int ReadPrefix(Stream stream, byte[] buffer, CancellationToken cancellationToken = default)
        {
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (read <= 0)
                {
                    break;
                }

                totalRead += read;
            }

            return totalRead;
        }

        private static NandSessionHeader ParseHeader(string path, byte[] buffer, int count, bool truncated)
        {
            int offset = 0;
            if (count >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            {
                offset = 3;
            }

            // Locate the first event boundary on raw ASCII bytes so invalid body bytes never force GBK fallback on a UTF-8 header.
            string asciiHead = Encoding.ASCII.GetString(buffer, offset, count - offset);
            Match firstAscii = FirstEventRegex.Match(asciiHead);
            int headCount = count - offset;
            if (firstAscii.Success)
            {
                headCount = firstAscii.Index;
            }
            else if (truncated)
            {
                headCount = asciiHead.LastIndexOf('\n') + 1;
            }

            string headText;
            try
            {
                headText = StrictUtf8.GetString(buffer, offset, headCount);
            }
            catch (DecoderFallbackException)
            {
                headText = GbkEncoding.GetString(buffer, offset, headCount);
            }

            DateTime? firstTime = null;
            if (firstAscii.Success && asciiHead.IndexOf('\n', firstAscii.Index) >= 0)
            {
                if (NandSessionRecordParser.TryParseLogTime(firstAscii.Groups[1].Value + "-" + firstAscii.Groups[2].Value, out DateTime parsed))
                {
                    firstTime = parsed;
                }
            }

            var header = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match h in HeaderFieldRegex.Matches(headText))
            {
                header[h.Groups[1].Value] = h.Groups[2].Value;
            }

            header.TryGetValue("Script", out string? script);
            string? die = header.TryGetValue("Die", out string? rawDie) ? rawDie.Trim() : null;

            return new NandSessionHeader
            {
                Path = path,
                Name = Path.GetFileName(path),
                Dir = Path.GetDirectoryName(path) ?? string.Empty,
                Header = header,
                FirstEventTime = firstTime,
                Script = script,
                Die = die
            };
        }

        private static string? FindFileInDirectoryTreeSafe(string rootDir, string fileName)
        {
            if (string.IsNullOrEmpty(fileName) ||
                fileName.IndexOfAny(new[] { '*', '?' }) >= 0 ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return null;
            }

            string rootFull;
            try
            {
                rootFull = Path.GetFullPath(rootDir);
            }
            catch
            {
                return null;
            }

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<string>();
            visited.Add(rootFull);
            stack.Push(rootFull);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                try
                {
                    string candidate = Path.Combine(dir, fileName);
                    if (SafeFileExists(candidate))
                    {
                        return candidate;
                    }
                }
                catch
                {
                    // Ignore invalid combined path and continue scanning remaining directories.
                }

                string[] children;
                try
                {
                    children = Directory.GetDirectories(dir);
                }
                catch
                {
                    continue;
                }

                Array.Sort(children, StringComparer.OrdinalIgnoreCase);
                for (int i = children.Length - 1; i >= 0; i--)
                {
                    string child = children[i];
                    try
                    {
                        FileAttributes attrs = File.GetAttributes(child);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        string childFull = Path.GetFullPath(child);
                        if (visited.Add(childFull))
                        {
                            stack.Push(childFull);
                        }
                    }
                    catch
                    {
                        // Skip inaccessible or broken child directory.
                    }
                }
            }

            return null;
        }

        private static bool SafeFileExists(string path)
        {
            try
            {
                return File.Exists(path);
            }
            catch
            {
                return false;
            }
        }

        private static bool SafeDirectoryExists(string path)
        {
            try
            {
                return Directory.Exists(path);
            }
            catch
            {
                return false;
            }
        }
    }
}
