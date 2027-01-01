using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Threading;
using System.Xml;
using Workbench.Core.Contracts;

namespace Workbench.Core.UsedBlocks
{
    public sealed class UsedBlockChange
    {
        public long Ce { get; }
        public long Die { get; }
        public HashSet<long> Before { get; }
        public HashSet<long> Requested { get; }
        public HashSet<long> Added { get; }
        public long[] After => (long[])_after.Clone();
        public int Duplicates { get; }

        private readonly long[] _after;
        private readonly int _overlapCount;

        public string CeLabel => "CE" + Ce.ToString(CultureInfo.InvariantCulture);
        public int BeforeCount => Before.Count;
        public int RequestedCount => Requested.Count;
        public int OverlapCount => _overlapCount;

        public string OverlapText
        {
            get
            {
                if (_overlapCount == 0) { return "—"; }
                HashSet<long> overlap = new HashSet<long>();
                foreach (long b in Requested) { if (Before.Contains(b)) { overlap.Add(b); } }
                return UblCommon.Compact(overlap);
            }
        }

        public int AddedCount => Added.Count;
        public int AfterCount => _after.Length;

        public UsedBlockChange(long ce, long die, HashSet<long> before, HashSet<long> requested, HashSet<long> added, long[] after, int duplicates)
        {
            Ce = ce;
            Die = die;
            Before = before;
            Requested = requested;
            Added = added;
            _after = after != null ? (long[])after.Clone() : Array.Empty<long>();
            Duplicates = duplicates;
            int overlap = 0;
            foreach (long b in requested) { if (before.Contains(b)) { overlap++; } }
            _overlapCount = overlap;
        }
    }

    public sealed class UsedBlockColorGroup
    {
        public string Label { get; }
        public string Color { get; }
        public Dictionary<CeDieKey, HashSet<long>> Blocks { get; }

        public string ColorHex => "#" + (Color.Length >= 6 ? Color.Substring(Color.Length - 6) : Color);

        public long Count
        {
            get
            {
                long total = 0;
                foreach (HashSet<long> set in Blocks.Values) { total += set.Count; }
                return total;
            }
        }

        public UsedBlockColorGroup(string label, string color, Dictionary<CeDieKey, HashSet<long>> blocks)
        {
            Label = label;
            Color = color;
            Blocks = blocks;
        }
    }

    public sealed class UsedBlockPlan
    {
        public UsedBlockWorkbook Workbook { get; internal set; } = new UsedBlockWorkbook();
        public UsedBlockScript Script { get; internal set; } = new UsedBlockScript(null, null);
        public List<long> Dies { get; internal set; } = new List<long>();
        public List<UsedBlockCaseRow>? CaseRows { get; internal set; }
        public List<UsedBlockChange> Changes { get; internal set; } = new List<UsedBlockChange>();
        public string ExcelPath { get; internal set; } = string.Empty;
        public string? JsonPath { get; internal set; }
        public string ExcelHash { get; internal set; } = string.Empty;
        public string? JsonHash { get; internal set; }
        public List<UsedBlockScriptJob> Jobs { get; internal set; } = new List<UsedBlockScriptJob>();
        public UsedBlockDataScan? DataScan { get; internal set; }
        public bool ColorByScript { get; internal set; }
        public bool ColorByPath { get; internal set; }
        public List<UsedBlockColorGroup> ColorGroups { get; internal set; } = new List<UsedBlockColorGroup>();

        internal Dictionary<long, List<int>>? JobsByCe { get; set; }
        internal UsedBlockExportSnapshot? ExportSnapshot { get; private set; }

        internal void CaptureSnapshot()
        {
            ExportSnapshot = UsedBlockExportSnapshot.FromPlan(this);
        }

        internal UsedBlockExportSnapshot GetExportSnapshot()
        {
            return ExportSnapshot ?? throw new UsedBlockValidationException("解析计划无效，请重新点击“解析并预览”。");
        }

        public IEnumerable<int> GetSourceJobs(long ce, long die)
        {
            if (JobsByCe == null || !JobsByCe.TryGetValue(ce, out List<int>? indices)) { yield break; }
            foreach (int index in indices)
            {
                if (Jobs[index].Dies.BinarySearch(die) >= 0) { yield return index; }
            }
        }

        public string? HighlightColor => ColorGroups.Count == 1 ? ColorGroups[0].Color : null;

        public long TotalAdded
        {
            get { long n = 0; foreach (UsedBlockChange c in Changes) { n += c.Added.Count; } return n; }
        }

        public long TotalOverlap
        {
            get { long n = 0; foreach (UsedBlockChange c in Changes) { n += c.OverlapCount; } return n; }
        }

        public long TotalDuplicates
        {
            get { long n = 0; foreach (UsedBlockChange c in Changes) { n += c.Duplicates; } return n; }
        }
    }

    internal sealed class UsedBlockExportSnapshot
    {
        internal sealed class JobSnapshot
        {
            internal string Path { get; }
            internal string Sha256 { get; }

            internal JobSnapshot(string path, string sha256)
            {
                Path = path;
                Sha256 = sha256;
            }
        }

        internal sealed class DataScanSnapshot
        {
            internal ImmutableArray<string> Paths { get; }
            internal ImmutableArray<string> SourcePaths { get; }
            internal ImmutableDictionary<CeDieKey, ImmutableHashSet<long>> Targets { get; }
            internal ImmutableDictionary<string, ImmutableDictionary<CeDieKey, ImmutableHashSet<long>>> SourceTargets { get; }

            internal DataScanSnapshot(UsedBlockDataScan scan)
            {
                Paths = scan.Paths.ToImmutableArray();
                SourcePaths = scan.SourcePaths.ToImmutableArray();
                Targets = CopyTargets(scan.Targets);
                ImmutableDictionary<string, ImmutableDictionary<CeDieKey, ImmutableHashSet<long>>>.Builder sb =
                    ImmutableDictionary.CreateBuilder<string, ImmutableDictionary<CeDieKey, ImmutableHashSet<long>>>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, Dictionary<CeDieKey, HashSet<long>>> kv in scan.SourceTargets)
                {
                    sb[kv.Key] = CopyTargets(kv.Value);
                }
                SourceTargets = sb.ToImmutable();
            }

            private static ImmutableDictionary<CeDieKey, ImmutableHashSet<long>> CopyTargets(Dictionary<CeDieKey, HashSet<long>> source)
            {
                ImmutableDictionary<CeDieKey, ImmutableHashSet<long>>.Builder builder =
                    ImmutableDictionary.CreateBuilder<CeDieKey, ImmutableHashSet<long>>();
                foreach (KeyValuePair<CeDieKey, HashSet<long>> kv in source)
                {
                    builder[new CeDieKey(kv.Key.Ce, kv.Key.Die)] = kv.Value.ToImmutableHashSet();
                }
                return builder.ToImmutable();
            }

            internal bool TargetsEqual(Dictionary<CeDieKey, HashSet<long>> current)
            {
                return DictEqual(Targets, current);
            }

            internal bool SourceTargetsEqual(Dictionary<string, Dictionary<CeDieKey, HashSet<long>>> current)
            {
                if (SourceTargets.Count != current.Count) { return false; }
                foreach (KeyValuePair<string, ImmutableDictionary<CeDieKey, ImmutableHashSet<long>>> kv in SourceTargets)
                {
                    if (!current.TryGetValue(kv.Key, out Dictionary<CeDieKey, HashSet<long>>? other)) { return false; }
                    if (!DictEqual(kv.Value, other)) { return false; }
                }
                return true;
            }

            private static bool DictEqual(ImmutableDictionary<CeDieKey, ImmutableHashSet<long>> expected, Dictionary<CeDieKey, HashSet<long>> current)
            {
                if (expected.Count != current.Count) { return false; }
                foreach (KeyValuePair<CeDieKey, ImmutableHashSet<long>> kv in expected)
                {
                    if (!current.TryGetValue(kv.Key, out HashSet<long>? other)) { return false; }
                    if (kv.Value.Count != other.Count || !kv.Value.SetEquals(other)) { return false; }
                }
                return true;
            }
        }

        internal sealed class DieColumnSnapshot
        {
            internal long Die { get; }
            internal int Col { get; }
            internal int DefaultStyle { get; }
            internal ImmutableHashSet<long> Blocks { get; }
            internal ImmutableDictionary<long, int> Styles { get; }

            internal DieColumnSnapshot(UsedBlockDieColumn col)
            {
                Die = col.Die;
                Col = col.Col;
                DefaultStyle = col.DefaultStyle;
                Blocks = col.Blocks.ToImmutableHashSet();
                Styles = col.Styles.ToImmutableDictionary();
            }
        }

        internal sealed class SheetSnapshot
        {
            private readonly byte[] _treeXml;

            internal string Name { get; }
            internal long Ce { get; }
            internal string Path { get; }
            internal int LastColumn { get; }
            internal ImmutableDictionary<long, DieColumnSnapshot> ColumnsByDie { get; }

            internal SheetSnapshot(UsedBlockSheet sheet)
            {
                Name = sheet.Name;
                Ce = sheet.Ce;
                Path = sheet.Path;
                LastColumn = sheet.LastColumn;
                _treeXml = UblXml.Serialize(sheet.Tree);
                ImmutableDictionary<long, DieColumnSnapshot>.Builder cols =
                    ImmutableDictionary.CreateBuilder<long, DieColumnSnapshot>();
                foreach (KeyValuePair<long, UsedBlockDieColumn> kv in sheet.ColumnsByDie)
                {
                    cols[kv.Key] = new DieColumnSnapshot(kv.Value);
                }
                ColumnsByDie = cols.ToImmutable();
            }

            internal XmlDocument LoadTree()
            {
                return UblXml.Load(_treeXml);
            }
        }

        internal sealed class WorkbookSnapshot
        {
            private readonly byte[] _raw;
            private readonly ImmutableDictionary<string, byte[]> _parts;

            internal ImmutableDictionary<long, SheetSnapshot> Sheets { get; }
            internal ImmutableArray<KeyValuePair<int, int>> StyleMap { get; }
            internal string CustomPath { get; }

            internal WorkbookSnapshot(UsedBlockWorkbook workbook)
            {
                _raw = (byte[])workbook.Raw.Clone();
                ImmutableDictionary<string, byte[]>.Builder parts =
                    ImmutableDictionary.CreateBuilder<string, byte[]>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, byte[]> kv in workbook.Parts)
                {
                    parts[kv.Key] = (byte[])kv.Value.Clone();
                }
                _parts = parts.ToImmutable();

                ImmutableDictionary<long, SheetSnapshot>.Builder sheets =
                    ImmutableDictionary.CreateBuilder<long, SheetSnapshot>();
                foreach (KeyValuePair<long, UsedBlockSheet> kv in workbook.Sheets)
                {
                    sheets[kv.Key] = new SheetSnapshot(kv.Value);
                }
                Sheets = sheets.ToImmutable();
                StyleMap = workbook.StyleMap.Items.ToImmutableArray();
                CustomPath = workbook.CustomPath;
            }

            internal byte[] CopyRaw()
            {
                return (byte[])_raw.Clone();
            }

            internal Dictionary<string, byte[]> CloneParts()
            {
                Dictionary<string, byte[]> copy = new Dictionary<string, byte[]>(_parts.Count, StringComparer.Ordinal);
                foreach (KeyValuePair<string, byte[]> kv in _parts)
                {
                    copy[kv.Key] = (byte[])kv.Value.Clone();
                }
                return copy;
            }
        }

        internal sealed class ChangeSnapshot
        {
            internal long Ce { get; }
            internal long Die { get; }
            internal ImmutableHashSet<long> Before { get; }
            internal ImmutableArray<long> After { get; }

            internal ChangeSnapshot(UsedBlockChange change)
            {
                Ce = change.Ce;
                Die = change.Die;
                Before = change.Before.ToImmutableHashSet();
                After = change.After.ToImmutableArray();
            }
        }

        internal sealed class ColorGroupSnapshot
        {
            internal string Color { get; }
            internal ImmutableDictionary<CeDieKey, ImmutableHashSet<long>> Blocks { get; }

            internal ColorGroupSnapshot(UsedBlockColorGroup group)
            {
                Color = group.Color;
                ImmutableDictionary<CeDieKey, ImmutableHashSet<long>>.Builder blocks =
                    ImmutableDictionary.CreateBuilder<CeDieKey, ImmutableHashSet<long>>();
                foreach (KeyValuePair<CeDieKey, HashSet<long>> kv in group.Blocks)
                {
                    blocks[new CeDieKey(kv.Key.Ce, kv.Key.Die)] = kv.Value.ToImmutableHashSet();
                }
                Blocks = blocks.ToImmutable();
            }
        }

        internal WorkbookSnapshot Workbook { get; }
        internal string ExcelPath { get; }
        internal string ExcelHash { get; }
        internal string? JsonPath { get; }
        internal string? JsonHash { get; }
        internal bool ColorByPath { get; }
        internal ImmutableArray<JobSnapshot> Jobs { get; }
        internal DataScanSnapshot? DataScan { get; }
        internal ImmutableArray<ChangeSnapshot> Changes { get; }
        internal ImmutableArray<ColorGroupSnapshot> ColorGroups { get; }

        private UsedBlockExportSnapshot(UsedBlockPlan plan)
        {
            Workbook = new WorkbookSnapshot(plan.Workbook);
            ExcelPath = plan.ExcelPath;
            ExcelHash = plan.ExcelHash;
            JsonPath = plan.JsonPath;
            JsonHash = plan.JsonHash;
            ColorByPath = plan.ColorByPath;

            ImmutableArray<JobSnapshot>.Builder jobs = ImmutableArray.CreateBuilder<JobSnapshot>(plan.Jobs.Count);
            foreach (UsedBlockScriptJob job in plan.Jobs)
            {
                jobs.Add(new JobSnapshot(job.Path, job.Sha256));
            }
            Jobs = jobs.MoveToImmutable();

            DataScan = plan.DataScan != null ? new DataScanSnapshot(plan.DataScan) : null;

            ImmutableArray<ChangeSnapshot>.Builder changes = ImmutableArray.CreateBuilder<ChangeSnapshot>(plan.Changes.Count);
            foreach (UsedBlockChange change in plan.Changes)
            {
                changes.Add(new ChangeSnapshot(change));
            }
            Changes = changes.MoveToImmutable();

            ImmutableArray<ColorGroupSnapshot>.Builder groups = ImmutableArray.CreateBuilder<ColorGroupSnapshot>(plan.ColorGroups.Count);
            foreach (UsedBlockColorGroup group in plan.ColorGroups)
            {
                groups.Add(new ColorGroupSnapshot(group));
            }
            ColorGroups = groups.MoveToImmutable();
        }

        internal static UsedBlockExportSnapshot FromPlan(UsedBlockPlan plan)
        {
            if (plan == null) { throw new ArgumentNullException(nameof(plan)); }
            return new UsedBlockExportSnapshot(plan);
        }
    }

    internal static class UsedBlockPlanner
    {
        internal static UsedBlockPlan MakeMultiPlan(UsedBlockWorkbook workbook, List<UsedBlockScriptJob>? jobs, UsedBlockDataScan? dataScan,
            bool colorByScript, bool colorByPath, CancellationToken ct = default)
        {
            return MakeMultiPlanCore(workbook, jobs, dataScan, colorByScript, colorByPath, string.Empty, string.Empty, null, null, ct);
        }

        internal static UsedBlockPlan MakeMultiPlanCore(UsedBlockWorkbook workbook, List<UsedBlockScriptJob>? jobs, UsedBlockDataScan? dataScan,
            bool colorByScript, bool colorByPath, string excelPath, string excelHash, string? jsonPath, string? jsonHash, CancellationToken ct = default)
        {
            if (workbook == null) { throw new ArgumentNullException(nameof(workbook)); }
            jobs = jobs != null ? new List<UsedBlockScriptJob>(jobs) : new List<UsedBlockScriptJob>();
            if (jobs.Count == 0 && dataScan == null)
            {
                throw new UsedBlockValidationException("请至少添加一个测试数据目录，或添加 JSON 脚本并设置 Die。");
            }

            Dictionary<CeDieKey, HashSet<long>> targets = new Dictionary<CeDieKey, HashSet<long>>();
            long requestedCount = 0;
            if (dataScan != null)
            {
                foreach (KeyValuePair<CeDieKey, HashSet<long>> kv in dataScan.Targets)
                {
                    ct.ThrowIfCancellationRequested();
                    requestedCount += kv.Value.Count;
                    UblCommon.CheckBatchSize(requestedCount);
                    targets[new CeDieKey(kv.Key.Ce, kv.Key.Die)] = new HashSet<long>(kv.Value);
                }
            }

            Dictionary<long, HashSet<long>> available = new Dictionary<long, HashSet<long>>();
            foreach (KeyValuePair<long, UsedBlockSheet> kv in workbook.Sheets)
            {
                HashSet<long> set = new HashSet<long>();
                foreach (long die in kv.Value.ColumnsByDie.Keys) { set.Add(die); }
                available[kv.Key] = set;
            }
            foreach (CeDieKey key in targets.Keys)
            {
                if (!available.TryGetValue(key.Ce, out HashSet<long>? set)) { set = new HashSet<long>(); available[key.Ce] = set; }
                set.Add(key.Die);
            }

            Dictionary<long, List<int>> jobsByCe = new Dictionary<long, List<int>>();
            List<string> problems = new List<string>();
            for (int i = 0; i < jobs.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                UsedBlockScriptJob job = jobs[i];
                string label = string.Format(CultureInfo.InvariantCulture, "脚本 {0}（{1}）", i + 1, job.Label);
                if (job.Dies.Count == 0)
                {
                    problems.Add(label + "：必须选择至少一个 Die");
                    continue;
                }
                Dictionary<long, HashSet<long>> byCe = job.Script.ByCe(ct);
                List<long> ceKeys = new List<long>(byCe.Keys);
                ceKeys.Sort();
                foreach (long ce in ceKeys)
                {
                    if (!jobsByCe.TryGetValue(ce, out List<int>? indices)) { jobsByCe[ce] = indices = new List<int>(); }
                    indices.Add(i);
                    HashSet<long> blocks = byCe[ce];
                    if (!available.TryGetValue(ce, out HashSet<long>? availSet))
                    {
                        problems.Add(string.Format(CultureInfo.InvariantCulture, "{0}：缺少 CE{1} 对应的 sheet", label, ce));
                        continue;
                    }
                    HashSet<long> missing = new HashSet<long>();
                    foreach (long die in job.Dies) { if (!availSet.Contains(die)) { missing.Add(die); } }
                    if (missing.Count > 0)
                    {
                        problems.Add(string.Format(CultureInfo.InvariantCulture, "{0}：CE{1} 缺少 Die：{2}", label, ce, UblCommon.Compact(missing)));
                        continue;
                    }
                    // 同一脚本的 CE × Die 展开是整批去重记录数的下界。
                    UblCommon.CheckBatchSize((long)blocks.Count * job.Dies.Count);
                    foreach (long die in job.Dies)
                    {
                        ct.ThrowIfCancellationRequested();
                        CeDieKey key = new CeDieKey(ce, die);
                        targets.TryGetValue(key, out HashSet<long>? targetSet);
                        int previous = targetSet == null ? 0 : targetSet.Count;
                        // 大范围合入稀疏目录记录时预分配，避免集合逐次翻倍后将空槽复制到新增和标色集合。
                        if (targetSet == null || blocks.Count > 2L * previous)
                        {
                            HashSet<long> sized = new HashSet<long>(previous + blocks.Count);
                            if (targetSet != null) { sized.UnionWith(targetSet); }
                            targets[key] = targetSet = sized;
                        }
                        targetSet.UnionWith(blocks);
                        requestedCount += targetSet.Count - previous;
                        UblCommon.CheckBatchSize(requestedCount);
                    }
                }
            }

            if (problems.Count > 0)
            {
                int take = Math.Min(30, problems.Count);
                throw new UsedBlockValidationException("无法更新，请检查脚本的 Die 设置和清单表头：\n\n" + string.Join("\n", problems.GetRange(0, take).ToArray()));
            }

            foreach (KeyValuePair<long, HashSet<long>> kv in available)
            {
                bool hasSheet = workbook.Sheets.TryGetValue(kv.Key, out UsedBlockSheet? sheet);
                int missingCount = kv.Value.Count - (hasSheet && sheet != null ? sheet.Columns.Count : 0);
                int lastCol = hasSheet && sheet != null ? sheet.LastColumn : 0;
                if (missingCount > 0 && lastCol + (long)missingCount > 16384)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "CE{0} 的新增 Die 超出 Excel 列数限制。", kv.Key));
                }
            }

            List<CeDieKey> sortedTargetKeys = new List<CeDieKey>(targets.Keys);
            sortedTargetKeys.Sort();
            List<UsedBlockChange> changes = new List<UsedBlockChange>();
            HashSet<long> allDies = new HashSet<long>();
            long mergedCount = 0;
            foreach (CeDieKey key in sortedTargetKeys)
            {
                ct.ThrowIfCancellationRequested();
                allDies.Add(key.Die);
                UsedBlockDieColumn? col = null;
                if (workbook.Sheets.TryGetValue(key.Ce, out UsedBlockSheet? sheet))
                {
                    sheet.ColumnsByDie.TryGetValue(key.Die, out col);
                }
                HashSet<long> before = col != null ? new HashSet<long>(col.Blocks) : new HashSet<long>();
                // targets 是本次构建私有的副本，可直接交给预览。只排序一次最终数组。
                HashSet<long> requested = targets[key];
                HashSet<long> added = new HashSet<long>(requested);
                added.ExceptWith(before);
                if (added.Count * 2L < requested.Count) { added.TrimExcess(); }
                mergedCount += before.Count + (long)added.Count;
                UblCommon.CheckBatchSize(mergedCount);
                long[] after = new long[before.Count + added.Count];
                before.CopyTo(after);
                added.CopyTo(after, before.Count);
                Array.Sort(after);
                int duplicates = col != null ? col.RawCount - before.Count : 0;
                changes.Add(new UsedBlockChange(key.Ce, key.Die, before, requested, added, after, duplicates));
            }

            List<UsedBlockCase> allCases = new List<UsedBlockCase>();
            List<UsedBlockIgnoredItem> allIgnored = new List<UsedBlockIgnoredItem>();
            foreach (UsedBlockScriptJob job in jobs)
            {
                allCases.AddRange(job.Script.Cases);
                allIgnored.AddRange(job.Script.Ignored);
            }
            List<long> dies = new List<long>(allDies);
            dies.Sort();

            UsedBlockPlan plan = new UsedBlockPlan
            {
                Workbook = workbook,
                Script = new UsedBlockScript(allCases, allIgnored),
                Dies = dies,
                Changes = changes,
                Jobs = jobs,
                JobsByCe = jobsByCe,
                DataScan = dataScan,
                ExcelPath = excelPath,
                ExcelHash = excelHash,
                JsonPath = jsonPath,
                JsonHash = jsonHash,
                ColorByScript = colorByScript,
                ColorByPath = colorByPath,
                ColorGroups = BuildColorGroups(workbook, changes, jobs, dataScan, colorByScript, colorByPath, ct)
            };
            plan.CaptureSnapshot();
            return plan;
        }

        private static string TakeColor(IEnumerator<string> iterator)
        {
            iterator.MoveNext();
            return iterator.Current;
        }

        private static List<UsedBlockColorGroup> BuildColorGroups(UsedBlockWorkbook workbook, List<UsedBlockChange> changes,
            List<UsedBlockScriptJob> jobs, UsedBlockDataScan? dataScan, bool colorByScript, bool colorByPath, CancellationToken ct)
        {
            Dictionary<CeDieKey, HashSet<long>> remaining = new Dictionary<CeDieKey, HashSet<long>>();
            foreach (UsedBlockChange c in changes)
            {
                ct.ThrowIfCancellationRequested();
                if (c.Added.Count > 0) { remaining[new CeDieKey(c.Ce, c.Die)] = new HashSet<long>(c.Added); }
            }
            using IEnumerator<string> colorIter = UsedBlockColorLogic.BatchColors(workbook.UsedFillColors, workbook.LastColor).GetEnumerator();
            List<UsedBlockColorGroup> groups = new List<UsedBlockColorGroup>();

            if (colorByScript)
            {
                for (int i = 0; i < jobs.Count; i++)
                {
                    UsedBlockScriptJob job = jobs[i];
                    List<KeyValuePair<CeDieKey, HashSet<long>>> requests = new List<KeyValuePair<CeDieKey, HashSet<long>>>();
                    Dictionary<long, HashSet<long>> byCe = job.Script.ByCe(ct);
                    List<long> ceKeys = new List<long>(byCe.Keys);
                    ceKeys.Sort();
                    foreach (long ce in ceKeys)
                    {
                        foreach (long die in job.Dies)
                        {
                            requests.Add(new KeyValuePair<CeDieKey, HashSet<long>>(new CeDieKey(ce, die), byCe[ce]));
                        }
                    }
                    string pathOrLabel = !string.IsNullOrEmpty(job.Path) ? job.Path : job.Label;
                    AssignGroup(string.Format(CultureInfo.InvariantCulture, "JSON {0} · {1}", i + 1, pathOrLabel), requests, remaining, groups, colorIter, ct);
                }
            }

            if (colorByPath && dataScan != null)
            {
                for (int i = 0; i < dataScan.SourcePaths.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    string path = dataScan.SourcePaths[i];
                    if (!dataScan.SourceTargets.TryGetValue(path, out Dictionary<CeDieKey, HashSet<long>>? sourceMap))
                    {
                        sourceMap = new Dictionary<CeDieKey, HashSet<long>>();
                    }
                    List<KeyValuePair<CeDieKey, HashSet<long>>> requests = new List<KeyValuePair<CeDieKey, HashSet<long>>>();
                    List<CeDieKey> keys = new List<CeDieKey>(sourceMap.Keys);
                    keys.Sort();
                    foreach (CeDieKey key in keys) { requests.Add(new KeyValuePair<CeDieKey, HashSet<long>>(key, sourceMap[key])); }
                    AssignGroup(string.Format(CultureInfo.InvariantCulture, "数据目录 {0} · {1}", i + 1, path), requests, remaining, groups, colorIter, ct);
                }
            }

            if (remaining.Count > 0)
            {
                groups.Add(new UsedBlockColorGroup("本次统一标色", TakeColor(colorIter), remaining));
            }
            return groups;
        }

        private static void AssignGroup(string label, List<KeyValuePair<CeDieKey, HashSet<long>>> requests,
            Dictionary<CeDieKey, HashSet<long>> remaining, List<UsedBlockColorGroup> groups, IEnumerator<string> colorIter, CancellationToken ct)
        {
            Dictionary<CeDieKey, HashSet<long>> owned = new Dictionary<CeDieKey, HashSet<long>>();
            foreach (KeyValuePair<CeDieKey, HashSet<long>> req in requests)
            {
                ct.ThrowIfCancellationRequested();
                if (!remaining.TryGetValue(req.Key, out HashSet<long>? remSet)) { continue; }
                HashSet<long> added = new HashSet<long>();
                foreach (long b in req.Value) { if (remSet.Contains(b)) { added.Add(b); } }
                if (added.Count > 0)
                {
                    owned[req.Key] = added;
                    if (added.Count == remSet.Count) { remaining.Remove(req.Key); }
                    else
                    {
                        remSet.ExceptWith(added);
                    }
                }
            }
            if (owned.Count > 0)
            {
                groups.Add(new UsedBlockColorGroup(label, TakeColor(colorIter), owned));
            }
        }
    }
}
