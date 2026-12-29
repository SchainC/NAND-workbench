using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Management.Automation;
using System.Threading;
using System.Text.RegularExpressions;

// Non-owning read-only view, replaying the header in front of the open file stream.
public sealed class WbSessionPrefixStream : Stream
{
    private readonly Stream stream;
    private readonly byte[] prefix;
    private readonly int length;
    private int offset;
    public WbSessionPrefixStream(Stream stream, byte[] prefix, int length)
    {
        this.stream = stream; this.prefix = prefix; this.length = length;
    }
    public override bool CanRead { get { return true; } }
    public override bool CanSeek { get { return false; } }
    public override bool CanWrite { get { return false; } }
    public override long Length { get { throw new NotSupportedException(); } }
    public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
    public override int Read(byte[] buffer, int index, int count)
    {
        int copied = Math.Min(count, length - offset);
        if (copied > 0)
        {
            Buffer.BlockCopy(prefix, offset, buffer, index, copied);
            offset += copied;
        }
        return copied == count ? copied : copied + stream.Read(buffer, index + copied, count - copied);
    }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
    public override void SetLength(long value) { throw new NotSupportedException(); }
    public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
}

// Sorted disjoint intervals. Never expand user-supplied ranges into individual addresses.
public sealed class WbRanges
{
    public sealed class Range
    {
        public int First, Last;
        public long Count { get { return (long)Last - First + 1; } }
    }
    public readonly List<Range> Groups = new List<Range>();
    public long Total;
    public bool Triples;
    public string Issue;
    public long Width;
    private static readonly Regex Syntax = new Regex(@"^\s*(\d+)\s*(?:-\s*(\d+))?\s*$");
    public WbRanges(object items, string label)
    {
        if (items == null) return;
        IList list = items as IList;
        if (list == null) { Issue = label + " 应为数组"; return; }
        foreach (object item in list)
        {
            Match m = Syntax.Match(Convert.ToString(item, CultureInfo.InvariantCulture) ?? "");
            int first, last;
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out first) ||
                !int.TryParse(m.Groups[2].Success ? m.Groups[2].Value : m.Groups[1].Value, out last) || last < first)
            { Issue = label + " 范围无效"; return; }
            Groups.Add(new Range { First = first, Last = last });
        }
        Groups.Sort(delegate(Range a, Range b) { return a.First.CompareTo(b.First); });
        long end = -1;
        Triples = Groups.Count > 0;
        foreach (Range r in Groups)
        {
            if (r.First <= end) { Issue = label + " 范围重复或交叠，无法判断是否重复执行"; return; }
            if (r.First != end + 1 && (r.First % 3 != 0 || (end + 1) % 3 != 0)) Triples = false;
            end = r.Last;
            Width = Total == 0 ? r.Count : (Width == r.Count ? Width : 0);
            Total += r.Count;
        }
        if ((end + 1) % 3 != 0) Triples = false;
    }
    public int Find(long value)
    {
        int lo = 0, hi = Groups.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (value < Groups[mid].First) hi = mid - 1;
            else if (value > Groups[mid].Last) lo = mid + 1;
            else return mid;
        }
        return -1;
    }
}

public static class WbFastSessionParser
{
    public static void StopAndDispose(PowerShell worker)
    {
        ThreadPool.QueueUserWorkItem(delegate(object state)
        {
            PowerShell ps = (PowerShell)state;
            try { ps.Stop(); } catch { }
            try { ps.Dispose(); } catch { }
        }, worker);
    }

    private sealed class Step
    {
        public string Key, Folder, Kind, Unit;
        public int Position, PageStride;
        public WbRanges Blocks, Pages;
        public bool TrackPages, Physical;
    }
    private sealed class Alias { public Step Step; public string How; }
    private sealed class Record
    {
        public int Count;
        public string FirstText, LastText, How, Name;
        public double LastProgress;
        public int ProgressCheckpoints;
        private DateTime firstProgressTime, lastProgressTime;
        private double meanProgress, meanSeconds, progressVariance, progressCovariance;

        public double ProgressRate
        {
            get { return progressVariance > 0 ? progressCovariance / progressVariance : 0; }
        }

        public void AddProgress(double progress, DateTime time)
        {
            if (ProgressCheckpoints > 0 && progress == LastProgress) return;
            // A rollback starts a new sequence. Never mix it with the previous round.
            if (ProgressCheckpoints == 0 || progress < LastProgress || time < lastProgressTime)
            {
                ProgressCheckpoints = 0;
                firstProgressTime = time;
                meanProgress = meanSeconds = progressVariance = progressCovariance = 0;
            }
            // Fit elapsed seconds against progress using all distinct checkpoints in this sequence.
            double seconds = (time - firstProgressTime).TotalSeconds;
            double progressDelta = progress - meanProgress;
            ProgressCheckpoints++;
            meanProgress += progressDelta / ProgressCheckpoints;
            meanSeconds += (seconds - meanSeconds) / ProgressCheckpoints;
            progressVariance += progressDelta * (progress - meanProgress);
            progressCovariance += progressDelta * (seconds - meanSeconds);
            LastProgress = progress;
            lastProgressTime = time;
        }

        public string Issue, FirstPoint, LastPoint;
        public readonly HashSet<long> Points = new HashSet<long>();
        public readonly HashSet<string> Blocks = new HashSet<string>();
        public readonly List<string> BlockOrder = new List<string>();
    }
    private sealed class Block
    {
        public readonly HashSet<long> Seen = new HashSet<long>();
        public int Count;
        public long FirstC, PrevC, LastC, MinC, MaxC;
        public string FirstTime, PrevTime, LastTime;
    }
    private sealed class Cycle
    {
        public readonly List<string> Order = new List<string>();
        public readonly Dictionary<string, Block> Blocks = new Dictionary<string, Block>(StringComparer.OrdinalIgnoreCase);
        public long SegMin, SegMax;
        public bool OutOfOrder;
    }

    private static readonly Regex EventRx = new Regex(@"(?m)^[ \t]*\[(\d{8})-(\d{6})\](\S+)[ \t]+([^\r\n]*)", RegexOptions.Compiled);
    private static readonly Regex CycleRx = new Regex(@"(?i)<block>[ \t]*(\d+)(?=[ \t]+<cycle>)[ \t]+<cycle>[ \t]*(\d+)(?=[ \t<]|$)", RegexOptions.Compiled);
    private static readonly Regex PageRx = new Regex(@"(?i)<iPageNum>[ \t]*([^<\s]*)", RegexOptions.Compiled);
    private static readonly Regex BlockTagRx = new Regex(@"(?i)<block>[ \t]*([^<\s]*)", RegexOptions.Compiled);
    private static readonly Regex TagRx = new Regex(@"(?i)<([^>]+)>[ \t]*([^<\s]+)", RegexOptions.Compiled);

    private static string Get(IDictionary item, string key)
    {
        return item.Contains(key) && item[key] != null ? Convert.ToString(item[key], CultureInfo.InvariantCulture) : "";
    }
    private static bool TryNumber(string text, out long value)
    {
        return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
    private static DateTime LogTime(string text)
    {
        return DateTime.SpecifyKind(DateTime.ParseExact(text, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture), DateTimeKind.Local);
    }
    private static bool TryLogTime(string text, out DateTime value)
    {
        if (!DateTime.TryParseExact(text, "yyyyMMdd-HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out value)) return false;
        value = DateTime.SpecifyKind(value, DateTimeKind.Local);
        return true;
    }
    private static void AddDiagnostic(List<string> diagnostics, ref int invalidCount, int offset, string field, string reason)
    {
        invalidCount++;
        if (diagnostics.Count < 20) diagnostics.Add("偏移 " + offset.ToString(CultureInfo.InvariantCulture) + " 的 " + field + " 字段无效：" + reason);
    }
    public static Hashtable Parse(string text, IEnumerable steps)
    {
        var aliases = new Dictionary<string, List<Alias>>(StringComparer.OrdinalIgnoreCase);
        var folderOwners = new Dictionary<string, List<Step>>(StringComparer.OrdinalIgnoreCase);
        int position = 0;
        foreach (object item in steps)
        {
            IDictionary dict = item as IDictionary;
            if (dict == null) continue;
            var step = new Step { Key = Get(dict, "Key"), Folder = Get(dict, "Folder"), Kind = Get(dict, "Kind"), Position = position++ };
            step.Blocks = dict["BlockRanges"] as WbRanges;
            step.Pages = dict["Pages"] as WbRanges;
            step.Unit = Get(dict, "WorkUnit");
            step.TrackPages = true.Equals(dict["TrackPages"]);
            step.PageStride = step.TrackPages ? (int)dict["PageStride"] : 1;
            step.Physical = true.Equals(dict["Physical"]);
            string logKey = Get(dict, "LogKey");
            if (logKey.Length == 0) logKey = step.Key;
            List<Alias> candidates;
            if (!aliases.TryGetValue(logKey, out candidates))
            {
                candidates = new List<Alias>();
                aliases[logKey] = candidates;
            }
            candidates.Add(new Alias { Step = step, How = "key" });
            List<Step> owners;
            if (!folderOwners.TryGetValue(step.Folder, out owners))
            {
                owners = new List<Step>();
                folderOwners[step.Folder] = owners;
            }
            owners.Add(step);
        }
        foreach (var pair in folderOwners)
            if (!aliases.ContainsKey(pair.Key))
            {
                var candidates = new List<Alias>();
                string ownerKey = pair.Value[0].Key.Split('@')[0];
                bool sameCommand = true;
                foreach (Step owner in pair.Value)
                    if (owner.Key.Split('@')[0] != ownerKey) sameCommand = false;
                if (sameCommand)
                {
                    foreach (Step owner in pair.Value) candidates.Add(new Alias { Step = owner, How = "folder" });
                    aliases[pair.Key] = candidates;
                }
            }

        var records = new Dictionary<string, Record>(StringComparer.OrdinalIgnoreCase);
        var cycles = new Dictionary<string, Cycle>(StringComparer.OrdinalIgnoreCase);
        var diagnostics = new List<string>();
        int invalidCount = 0;
        Match match = EventRx.Match(text ?? "");
        int cursor = 0;
        while (match.Success)
        {
            List<Alias> candidates;
            string name = match.Groups[3].Value;
            if (aliases.TryGetValue(name, out candidates))
            {
                Alias alias = candidates[candidates.Count - 1];
                foreach (Alias candidate in candidates)
                    if (candidate.Step.Position >= cursor) { alias = candidate; break; }
                Step step = alias.Step;
                string timeText = match.Groups[1].Value + "-" + match.Groups[2].Value;
                DateTime eventTime;
                bool valid = TryLogTime(timeText, out eventTime);
                if (!valid) AddDiagnostic(diagnostics, ref invalidCount, match.Index, "时间", "日期或时间超出有效范围");
                string payload = match.Groups[4].Value;
                Match percent = Regex.Match(payload, @"\bProgress:([^\s<]*)");
                double progressValue = 0;
                if (valid && percent.Success && (!double.TryParse(percent.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out progressValue) || double.IsNaN(progressValue) || double.IsInfinity(progressValue) || progressValue < 0 || progressValue > 100))
                {
                    valid = false;
                    AddDiagnostic(diagnostics, ref invalidCount, match.Index, "Progress", "必须是 0 到 100 之间的有限数值");
                }

                long blockNumber = 0, cycleNumber = 0;
                bool hasBlock = false, hasCycle = false;
                if (valid && step.Kind == "Cycle")
                {
                    Match cm = CycleRx.Match(payload);
                    string blockValue = null, cycleValue = null;
                    if (cm.Success) { blockValue = cm.Groups[1].Value; cycleValue = cm.Groups[2].Value; }
                    else foreach (Match tag in TagRx.Matches(payload))
                    {
                        if (tag.Groups[1].Value.Equals("block", StringComparison.OrdinalIgnoreCase)) blockValue = tag.Groups[2].Value;
                        else if (tag.Groups[1].Value.Equals("cycle", StringComparison.OrdinalIgnoreCase)) cycleValue = tag.Groups[2].Value;
                    }
                    hasBlock = blockValue != null && TryNumber(blockValue, out blockNumber);
                    hasCycle = cycleValue != null && TryNumber(cycleValue, out cycleNumber);
                    if (!hasBlock || !hasCycle)
                    {
                        valid = false;
                        AddDiagnostic(diagnostics, ref invalidCount, match.Index, "block/cycle", "缺少字段或数值超出 Int64 范围");
                    }
                }
                else if (valid)
                {
                    Match bm = BlockTagRx.Match(payload);
                    if (bm.Success)
                    {
                        hasBlock = TryNumber(bm.Groups[1].Value, out blockNumber);
                        if (!hasBlock) { valid = false; AddDiagnostic(diagnostics, ref invalidCount, match.Index, "block", "字段缺少完整有效的 Int64 数值"); }
                    }
                }

                if (valid)
                {
                    cursor = step.Position;
                    Record record;
                    if (!records.TryGetValue(step.Key, out record))
                    {
                        record = new Record { FirstText = timeText, How = alias.How, Name = name };
                        records[step.Key] = record;
                    }
                    record.Count++;
                    record.LastText = timeText;
                    if (hasBlock && step.Blocks != null && step.Blocks.Groups.Count != 0)
                    {
                        int group = step.Blocks.Find(blockNumber);
                        if (group < 0) record.Issue = "日志 Block " + blockNumber + " 不在 JSON 计划中";
                        else if (step.Kind == "Once" && step.Unit.Length != 0)
                        {
                            long point = step.Physical ? blockNumber : group;
                            if (step.TrackPages)
                            {
                                long page;
                                Match pm = PageRx.Match(payload);
                                if (!pm.Success || !TryNumber(pm.Groups[1].Value, out page) ||
                                    step.Pages.Find(page) < 0 || page % step.PageStride != 0)
                                    record.Issue = "日志 iPageNum 缺失或与 JSON 页范围不匹配";
                                else point = (blockNumber << 32) | page;
                            }
                            if (record.Issue == null && record.Points.Add(point))
                            {
                                if (record.FirstPoint == null) record.FirstPoint = timeText;
                                record.LastPoint = timeText;
                            }
                        }
                    }
                    if (percent.Success) record.AddProgress(progressValue, eventTime);
                    if (step.Kind == "Cycle")
                    {
                        string blockName = blockNumber.ToString(CultureInfo.InvariantCulture);
                        if (record.Blocks.Add(blockName)) record.BlockOrder.Add(blockName);
                        Cycle progress;
                        if (!cycles.TryGetValue(step.Key, out progress))
                        {
                            progress = new Cycle { SegMin = cycleNumber, SegMax = cycleNumber };
                            cycles[step.Key] = progress;
                        }
                        Block block;
                        if (!progress.Blocks.TryGetValue(blockName, out block))
                        {
                            block = new Block
                            {
                                FirstC = cycleNumber, PrevC = cycleNumber, LastC = cycleNumber,
                                MinC = cycleNumber, MaxC = cycleNumber,
                                FirstTime = timeText, PrevTime = timeText, LastTime = timeText
                            };
                            progress.Blocks[blockName] = block;
                            progress.Order.Add(blockName);
                        }
                        if (block.Seen.Add(cycleNumber))
                        {
                            if (block.Count > 0) { block.PrevC = block.LastC; block.PrevTime = block.LastTime; }
                            if (cycleNumber < block.LastC) progress.OutOfOrder = true;
                            block.LastC = cycleNumber;
                            block.LastTime = timeText;
                            block.Count++;
                        }
                        else
                        {
                            if (cycleNumber == block.FirstC && string.CompareOrdinal(timeText, block.FirstTime) > 0) block.FirstTime = timeText;
                            if (cycleNumber == block.PrevC && string.CompareOrdinal(timeText, block.PrevTime) > 0) block.PrevTime = timeText;
                            if (cycleNumber == block.LastC && string.CompareOrdinal(timeText, block.LastTime) > 0) block.LastTime = timeText;
                        }
                        if (cycleNumber < block.MinC) block.MinC = cycleNumber;
                        if (cycleNumber > block.MaxC) block.MaxC = cycleNumber;
                        if (cycleNumber < progress.SegMin) progress.SegMin = cycleNumber;
                        if (cycleNumber > progress.SegMax) progress.SegMax = cycleNumber;
                    }
                    else if (hasBlock)
                    {
                        string blockName = blockNumber.ToString(CultureInfo.InvariantCulture);
                        if (record.Blocks.Add(blockName)) record.BlockOrder.Add(blockName);
                    }
                }
            }
            match = match.NextMatch();
        }

        var recordOutput = new Hashtable(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in records)
        {
            Record value = pair.Value;
            recordOutput[pair.Key] = new Hashtable
            {
                { "Count", value.Count }, { "FirstText", value.FirstText }, { "LastText", value.LastText },
                { "First", LogTime(value.FirstText) }, { "Last", LogTime(value.LastText) },
                { "Blocks", value.BlockOrder.ToArray() }, { "How", value.How }, { "Name", value.Name },
                { "Points", value.Points }, { "FirstPoint", value.FirstPoint }, { "LastPoint", value.LastPoint },
                { "Issue", value.Issue }, { "LastProgress", value.LastProgress },
                { "ProgressCheckpoints", value.ProgressCheckpoints }, { "ProgressRate", value.ProgressRate }
            };
        }
        var cycleOutput = new Hashtable(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in cycles)
        {
            Cycle value = pair.Value;
            var blocks = new Hashtable(StringComparer.OrdinalIgnoreCase);
            foreach (var blockPair in value.Blocks)
            {
                Block block = blockPair.Value;
                blocks[blockPair.Key] = new Hashtable
                {
                    { "Count", block.Count }, { "FirstC", block.FirstC }, { "FirstTime", block.FirstTime },
                    { "PrevC", block.PrevC }, { "PrevTime", block.PrevTime },
                    { "LastC", block.LastC }, { "LastTime", block.LastTime },
                    { "MinC", block.MinC }, { "MaxC", block.MaxC }
                };
            }
            cycleOutput[pair.Key] = new Hashtable
            {
                { "Order", value.Order.ToArray() }, { "Blocks", blocks },
                { "SegMin", value.SegMin }, { "SegMax", value.SegMax }, { "OutOfOrder", value.OutOfOrder }
            };
        }
        if (invalidCount > diagnostics.Count) diagnostics.Add("另有 " + (invalidCount - diagnostics.Count).ToString(CultureInfo.InvariantCulture) + " 条无效记录未列出");
        return new Hashtable { { "Records", recordOutput }, { "Cycles", cycleOutput }, { "Trusted", invalidCount == 0 }, { "Diagnostics", diagnostics.ToArray() } };
    }
}
