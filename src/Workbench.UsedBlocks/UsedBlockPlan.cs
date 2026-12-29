using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace Workbench.UsedBlocks
{
    public sealed class UsedBlockChange
    {
        public long Ce { get; private set; }
        public long Die { get; private set; }
        public HashSet<long> Before { get; private set; }
        public HashSet<long> Requested { get; private set; }
        public HashSet<long> Added { get; private set; }
        public long[] After { get; private set; }
        public int Duplicates { get; private set; }

        private readonly int _overlapCount;

        public string CeLabel { get { return "CE" + Ce.ToString(CultureInfo.InvariantCulture); } }
        public int BeforeCount { get { return Before.Count; } }
        public int RequestedCount { get { return Requested.Count; } }
        public int OverlapCount { get { return _overlapCount; } }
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
        public int AddedCount { get { return Added.Count; } }
        public int AfterCount { get { return After.Length; } }

        public UsedBlockChange(long ce, long die, HashSet<long> before, HashSet<long> requested, HashSet<long> added, long[] after, int duplicates)
        {
            Ce = ce;
            Die = die;
            Before = before;
            Requested = requested;
            Added = added;
            After = after;
            Duplicates = duplicates;
            int overlap = 0;
            foreach (long b in requested) { if (before.Contains(b)) { overlap++; } }
            _overlapCount = overlap;
        }
    }

    public sealed class UsedBlockColorGroup
    {
        public string Label { get; private set; }
        public string Color { get; private set; }
        public Dictionary<CeDieKey, HashSet<long>> Blocks { get; private set; }

        public string ColorHex
        {
            get { return "#" + (Color.Length >= 6 ? Color.Substring(Color.Length - 6) : Color); }
        }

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
        public UsedBlockWorkbook Workbook { get; internal set; }
        public UsedBlockScript Script { get; internal set; }
        public List<long> Dies { get; internal set; }
        public List<UsedBlockCaseRow> CaseRows { get; internal set; }
        public List<UsedBlockChange> Changes { get; internal set; }
        public string ExcelPath { get; internal set; }
        public string JsonPath { get; internal set; }
        public string ExcelHash { get; internal set; }
        public string JsonHash { get; internal set; }
        public List<UsedBlockScriptJob> Jobs { get; internal set; }
        public UsedBlockDataScan DataScan { get; internal set; }
        public bool ColorByScript { get; internal set; }
        public bool ColorByPath { get; internal set; }
        public List<UsedBlockColorGroup> ColorGroups { get; internal set; }

        internal Dictionary<long, List<int>> JobsByCe { get; set; }

        public IEnumerable<int> GetSourceJobs(long ce, long die)
        {
            List<int> indices;
            if (JobsByCe == null || !JobsByCe.TryGetValue(ce, out indices)) { yield break; }
            foreach (int index in indices)
            {
                if (Jobs[index].Dies.BinarySearch(die) >= 0) { yield return index; }
            }
        }

        public string HighlightColor { get { return ColorGroups.Count == 1 ? ColorGroups[0].Color : null; } }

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

    internal static class UsedBlockPlanner
    {
        internal static UsedBlockPlan MakeMultiPlan(UsedBlockWorkbook workbook, List<UsedBlockScriptJob> jobs, UsedBlockDataScan dataScan,
            bool colorByScript, bool colorByPath, CancellationToken ct = default(CancellationToken))
        {
            if (workbook == null) { throw new ArgumentNullException("workbook"); }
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
                HashSet<long> set;
                if (!available.TryGetValue(key.Ce, out set)) { set = new HashSet<long>(); available[key.Ce] = set; }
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
                    List<int> indices;
                    if (!jobsByCe.TryGetValue(ce, out indices)) { jobsByCe[ce] = indices = new List<int>(); }
                    indices.Add(i);
                    HashSet<long> blocks = byCe[ce];
                    HashSet<long> availSet;
                    if (!available.TryGetValue(ce, out availSet))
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
                        HashSet<long> targetSet;
                        targets.TryGetValue(key, out targetSet);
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
                UsedBlockSheet sheet;
                bool hasSheet = workbook.Sheets.TryGetValue(kv.Key, out sheet);
                int missingCount = kv.Value.Count - (hasSheet ? sheet.Columns.Count : 0);
                int lastCol = hasSheet ? sheet.LastColumn : 0;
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
                UsedBlockSheet sheet;
                workbook.Sheets.TryGetValue(key.Ce, out sheet);
                UsedBlockDieColumn col = null;
                if (sheet != null) { sheet.ColumnsByDie.TryGetValue(key.Die, out col); }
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
                ColorByScript = colorByScript,
                ColorByPath = colorByPath,
                ColorGroups = BuildColorGroups(workbook, changes, jobs, dataScan, colorByScript, colorByPath, ct)
            };
            return plan;
        }

        private static string TakeColor(IEnumerator<string> iterator)
        {
            iterator.MoveNext();
            return iterator.Current;
        }

        private static List<UsedBlockColorGroup> BuildColorGroups(UsedBlockWorkbook workbook, List<UsedBlockChange> changes,
            List<UsedBlockScriptJob> jobs, UsedBlockDataScan dataScan, bool colorByScript, bool colorByPath, CancellationToken ct)
        {
            Dictionary<CeDieKey, HashSet<long>> remaining = new Dictionary<CeDieKey, HashSet<long>>();
            foreach (UsedBlockChange c in changes)
            {
                ct.ThrowIfCancellationRequested();
                if (c.Added.Count > 0) { remaining[new CeDieKey(c.Ce, c.Die)] = new HashSet<long>(c.Added); }
            }
            IEnumerator<string> colorIter = UsedBlockColorLogic.BatchColors(workbook.UsedFillColors, workbook.LastColor).GetEnumerator();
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
                    Dictionary<CeDieKey, HashSet<long>> sourceMap;
                    if (!dataScan.SourceTargets.TryGetValue(path, out sourceMap)) { sourceMap = new Dictionary<CeDieKey, HashSet<long>>(); }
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
                HashSet<long> remSet;
                if (!remaining.TryGetValue(req.Key, out remSet)) { continue; }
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
