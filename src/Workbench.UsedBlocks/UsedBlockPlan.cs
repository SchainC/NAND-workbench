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
            bool colorByScript, bool colorByPath)
        {
            if (workbook == null) { throw new ArgumentNullException("workbook"); }
            jobs = jobs != null ? new List<UsedBlockScriptJob>(jobs) : new List<UsedBlockScriptJob>();
            if (jobs.Count == 0 && dataScan == null)
            {
                throw new UsedBlockValidationException("请至少添加一个测试数据目录，或添加 JSON 脚本并设置 Die。");
            }

            Dictionary<CeDieKey, HashSet<long>> targets = new Dictionary<CeDieKey, HashSet<long>>();
            if (dataScan != null)
            {
                foreach (KeyValuePair<CeDieKey, HashSet<long>> kv in dataScan.Targets)
                {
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

            List<string> problems = new List<string>();
            for (int i = 0; i < jobs.Count; i++)
            {
                UsedBlockScriptJob job = jobs[i];
                string label = string.Format(CultureInfo.InvariantCulture, "脚本 {0}（{1}）", i + 1, job.Label);
                if (job.Dies.Count == 0)
                {
                    problems.Add(label + "：必须选择至少一个 Die");
                    continue;
                }
                Dictionary<long, HashSet<long>> byCe = job.Script.ByCe();
                List<long> ceKeys = new List<long>(byCe.Keys);
                ceKeys.Sort();
                foreach (long ce in ceKeys)
                {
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
                    foreach (long die in job.Dies)
                    {
                        CeDieKey key = new CeDieKey(ce, die);
                        HashSet<long> targetSet;
                        if (!targets.TryGetValue(key, out targetSet)) { targetSet = new HashSet<long>(); targets[key] = targetSet; }
                        targetSet.UnionWith(blocks);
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
            foreach (CeDieKey key in sortedTargetKeys)
            {
                allDies.Add(key.Die);
                UsedBlockSheet sheet;
                workbook.Sheets.TryGetValue(key.Ce, out sheet);
                UsedBlockDieColumn col = null;
                if (sheet != null) { sheet.ColumnsByDie.TryGetValue(key.Die, out col); }
                HashSet<long> before = col != null ? new HashSet<long>(col.Blocks) : new HashSet<long>();
                HashSet<long> requested = new HashSet<long>(targets[key]);
                HashSet<long> afterSet = new HashSet<long>(before);
                afterSet.UnionWith(requested);
                List<long> afterList = new List<long>(afterSet);
                afterList.Sort();
                if (afterList.Count > UblCommon.MaxExcelDataRows)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "CE{0} / Die {1} 的结果超过 Excel 行数限制。", key.Ce, key.Die));
                }
                HashSet<long> added = new HashSet<long>();
                foreach (long b in requested) { if (!before.Contains(b)) { added.Add(b); } }
                int duplicates = col != null ? col.RawCount - before.Count : 0;
                changes.Add(new UsedBlockChange(key.Ce, key.Die, before, requested, added, afterList.ToArray(), duplicates));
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
                DataScan = dataScan,
                ColorByScript = colorByScript,
                ColorByPath = colorByPath,
                ColorGroups = BuildColorGroups(workbook, changes, jobs, dataScan, colorByScript, colorByPath)
            };
            return plan;
        }

        private static string TakeColor(IEnumerator<string> iterator)
        {
            iterator.MoveNext();
            return iterator.Current;
        }

        private static List<UsedBlockColorGroup> BuildColorGroups(UsedBlockWorkbook workbook, List<UsedBlockChange> changes,
            List<UsedBlockScriptJob> jobs, UsedBlockDataScan dataScan, bool colorByScript, bool colorByPath)
        {
            OrderedMap<CeDieKey, HashSet<long>> remaining = new OrderedMap<CeDieKey, HashSet<long>>();
            foreach (UsedBlockChange c in changes)
            {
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
                    Dictionary<long, HashSet<long>> byCe = job.Script.ByCe();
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
                    AssignGroup(string.Format(CultureInfo.InvariantCulture, "JSON {0} · {1}", i + 1, pathOrLabel), requests, remaining, groups, colorIter);
                }
            }

            if (colorByPath && dataScan != null)
            {
                for (int i = 0; i < dataScan.SourcePaths.Count; i++)
                {
                    string path = dataScan.SourcePaths[i];
                    Dictionary<CeDieKey, HashSet<long>> sourceMap;
                    if (!dataScan.SourceTargets.TryGetValue(path, out sourceMap)) { sourceMap = new Dictionary<CeDieKey, HashSet<long>>(); }
                    List<KeyValuePair<CeDieKey, HashSet<long>>> requests = new List<KeyValuePair<CeDieKey, HashSet<long>>>();
                    List<CeDieKey> keys = new List<CeDieKey>(sourceMap.Keys);
                    keys.Sort();
                    foreach (CeDieKey key in keys) { requests.Add(new KeyValuePair<CeDieKey, HashSet<long>>(key, sourceMap[key])); }
                    AssignGroup(string.Format(CultureInfo.InvariantCulture, "数据目录 {0} · {1}", i + 1, path), requests, remaining, groups, colorIter);
                }
            }

            if (remaining.Count > 0)
            {
                Dictionary<CeDieKey, HashSet<long>> rest = new Dictionary<CeDieKey, HashSet<long>>();
                foreach (KeyValuePair<CeDieKey, HashSet<long>> kv in remaining.Items) { rest[kv.Key] = new HashSet<long>(kv.Value); }
                groups.Add(new UsedBlockColorGroup("本次统一标色", TakeColor(colorIter), rest));
            }
            return groups;
        }

        private static void AssignGroup(string label, List<KeyValuePair<CeDieKey, HashSet<long>>> requests,
            OrderedMap<CeDieKey, HashSet<long>> remaining, List<UsedBlockColorGroup> groups, IEnumerator<string> colorIter)
        {
            Dictionary<CeDieKey, HashSet<long>> owned = new Dictionary<CeDieKey, HashSet<long>>();
            foreach (KeyValuePair<CeDieKey, HashSet<long>> req in requests)
            {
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
                        HashSet<long> next = new HashSet<long>(remSet);
                        next.ExceptWith(added);
                        remaining[req.Key] = next;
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
