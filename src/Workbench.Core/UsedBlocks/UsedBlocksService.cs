using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;

namespace Workbench.Core.UsedBlocks
{
    public sealed class UsedBlocksService : IUsedBlocksService
    {
        private sealed class OpaquePlanToken
        {
        }

        private const int LegendDetailLimit = 200;
        private readonly ConditionalWeakTable<OpaquePlanToken, UsedBlockExportSnapshot> _issuedPlans =
            new ConditionalWeakTable<OpaquePlanToken, UsedBlockExportSnapshot>();

        public string Version => UsedBlockEngine.Version;

        public string[] Palette => UsedBlockEngine.Palette;

        public long[] ParseDies(string text) => UsedBlockEngine.ParseDies(text);

        public string Compact(IEnumerable<long> values) => UsedBlockEngine.Compact(values);

        public string GetHelpText() => UsedBlockEngine.GetHelpText();

        public Task<UsedBlockAnalysisResult> AnalyzeManyAsync(
            string excelPath,
            IReadOnlyList<UsedBlockScriptEntry> entries,
            IReadOnlyList<string> dataPaths,
            bool colorByScript,
            bool colorByPath,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<UsedBlockAnalysisResult>(cancellationToken);
            }
            Action<string>? reporter = progress != null ? msg => progress.Report(msg) : null;
            return AnalyzeManyMappedAsync(excelPath, entries, dataPaths, colorByScript, colorByPath, reporter, cancellationToken);
        }

        private async Task<UsedBlockAnalysisResult> AnalyzeManyMappedAsync(
            string excelPath,
            IReadOnlyList<UsedBlockScriptEntry> entries,
            IReadOnlyList<string> dataPaths,
            bool colorByScript,
            bool colorByPath,
            Action<string>? reporter,
            CancellationToken cancellationToken)
        {
            UsedBlockPlan plan = await UsedBlockEngine.AnalyzeManyCoreAsync(
                excelPath,
                entries,
                dataPaths,
                colorByScript,
                colorByPath,
                cancellationToken,
                reporter).ConfigureAwait(false);
            UsedBlockExportSnapshot snapshot = plan.GetExportSnapshot();
            OpaquePlanToken token = new OpaquePlanToken();
            _issuedPlans.Add(token, snapshot);
            return MapPlanToResult(plan, token);
        }

        public Task<string> ExportPlanAsync(
            UsedBlockAnalysisResult plan,
            string destination,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (plan == null) { throw new ArgumentNullException(nameof(plan)); }
            if (plan.OpaquePlan is not OpaquePlanToken token ||
                !_issuedPlans.TryGetValue(token, out UsedBlockExportSnapshot? snapshot))
            {
                throw new UsedBlockValidationException("解析计划无效，请重新点击“解析并预览”。");
            }
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<string>(cancellationToken);
            }
            Action<string>? reporter = progress != null ? msg => progress.Report(msg) : null;
            return UsedBlockEngine.ExportSnapshotCoreAsync(snapshot, destination, cancellationToken, reporter);
        }

        public Task<string[]> FilterDropAsync(
            IReadOnlyList<string> paths,
            string kind,
            CancellationToken cancellationToken = default)
        {
            string[] copy = paths != null ? paths.ToArray() : Array.Empty<string>();
            return UsedBlockEngine.FilterDropAsync(copy, kind, cancellationToken);
        }

        private static UsedBlockAnalysisResult MapPlanToResult(UsedBlockPlan plan, OpaquePlanToken token)
        {
            UsedBlockDataScan? scan = plan.DataScan;
            List<UsedBlockChangeItem> changes = new List<UsedBlockChangeItem>(plan.Changes.Count);
            foreach (UsedBlockChange c in plan.Changes)
            {
                changes.Add(new UsedBlockChangeItem
                {
                    Ce = c.Ce,
                    Die = c.Die,
                    CeLabel = c.CeLabel,
                    BeforeCount = c.BeforeCount,
                    RequestedCount = c.RequestedCount,
                    OverlapCount = c.OverlapCount,
                    OverlapText = c.OverlapText,
                    AddedCount = c.AddedCount,
                    AfterCount = c.AfterCount,
                    Duplicates = c.Duplicates,
                    BeforeBlocks = Array.AsReadOnly(ToSortedArray(c.Before)),
                    RequestedBlocks = Array.AsReadOnly(ToSortedArray(c.Requested)),
                    AddedBlocks = Array.AsReadOnly(ToSortedArray(c.Added)),
                    AfterBlocks = Array.AsReadOnly(c.After),
                    SourceScriptIndexes = Array.AsReadOnly(new List<int>(plan.GetSourceJobs(c.Ce, c.Die)).ToArray())
                });
            }

            List<UsedBlockColorGroupItem> colorGroups = new List<UsedBlockColorGroupItem>(plan.ColorGroups.Count);
            foreach (UsedBlockColorGroup g in plan.ColorGroups)
            {
                List<CeDieKey> keys = new List<CeDieKey>(g.Blocks.Keys);
                keys.Sort();
                int take = Math.Min(LegendDetailLimit, keys.Count);
                List<string> lines = new List<string>(take + (keys.Count > take ? 1 : 0));
                for (int i = 0; i < take; i++)
                {
                    CeDieKey k = keys[i];
                    HashSet<long> blockSet = g.Blocks[k];
                    lines.Add($"  CE{k.Ce} / Die {k.Die}（{blockSet.Count} 条）：{UblCommon.Compact(blockSet)}");
                }
                if (keys.Count > take)
                {
                    lines.Add($"  … 其余 {keys.Count - take} 个 CE / Die 组合可在「CE / Die 更新明细」中逐行查看。");
                }
                colorGroups.Add(new UsedBlockColorGroupItem
                {
                    Label = g.Label,
                    Color = g.Color,
                    ColorHex = g.ColorHex,
                    Count = g.Count,
                    SummaryText = $"填充色 {g.ColorHex}\u3000来源：{g.Label}（共 {g.Count} 条新增记录）",
                    CeDieLines = Array.AsReadOnly(lines.ToArray())
                });
            }

            string[] jobStatuses = new string[plan.Jobs.Count];
            for (int i = 0; i < plan.Jobs.Count; i++)
            {
                jobStatuses[i] = $"{plan.Jobs[i].Script.Cases.Count} 个 case · 通过";
            }

            List<UsedBlockCaseRow> sourceCaseRows = plan.CaseRows ?? UsedBlockUiBuilder.BuildCaseRows(plan);
            UsedBlockCaseRow[] clonedCaseRows = new UsedBlockCaseRow[sourceCaseRows.Count];
            for (int i = 0; i < sourceCaseRows.Count; i++)
            {
                UsedBlockCaseRow row = sourceCaseRows[i];
                clonedCaseRows[i] = new UsedBlockCaseRow
                {
                    SourceScript = row.SourceScript,
                    CaseName = row.CaseName,
                    Dies = row.Dies,
                    CeText = row.CeText,
                    BlockCount = row.BlockCount,
                    Blocks = row.Blocks
                };
            }

            return new UsedBlockAnalysisResult
            {
                Version = UsedBlockEngine.Version,
                ExcelPath = plan.ExcelPath,
                ExcelHash = plan.ExcelHash,
                JsonPath = string.IsNullOrEmpty(plan.JsonPath) ? null : plan.JsonPath,
                JsonHash = string.IsNullOrEmpty(plan.JsonHash) ? null : plan.JsonHash,
                ColorByScript = plan.ColorByScript,
                ColorByPath = plan.ColorByPath,
                DataSourceCount = scan != null ? scan.SourcePaths.Count : 0,
                CsvCount = scan != null ? scan.CsvCount : 0,
                MatchedCsvCount = scan != null ? scan.MatchedCount : 0,
                SkippedCsvCount = scan != null ? scan.SkippedCount : 0,
                SkippedCsvExamples = Array.AsReadOnly(scan != null ? scan.SkippedExamples.ToArray() : Array.Empty<string>()),
                ScriptJobCount = plan.Jobs.Count,
                ValidCaseCount = plan.Script.Cases.Count,
                Changes = Array.AsReadOnly(changes.ToArray()),
                CaseRows = Array.AsReadOnly(clonedCaseRows),
                ColorGroups = Array.AsReadOnly(colorGroups.ToArray()),
                JobStatuses = Array.AsReadOnly(jobStatuses),
                HighlightColor = plan.HighlightColor,
                TotalAdded = plan.TotalAdded,
                TotalOverlap = plan.TotalOverlap,
                TotalDuplicates = plan.TotalDuplicates,
                Notes = Array.AsReadOnly(BuildNotes(plan)),
                OpaquePlan = token
            };
        }

        private static long[] ToSortedArray(HashSet<long> values)
        {
            if (values.Count == 0) { return Array.Empty<long>(); }
            long[] arr = new long[values.Count];
            values.CopyTo(arr);
            Array.Sort(arr);
            return arr;
        }

        private static string[] BuildNotes(UsedBlockPlan plan)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            List<string> sections = new List<string>
            {
                "校验通过\r\n\r\n" +
                $"脚本：{plan.Jobs.Count}\r\n" +
                $"有效 case：{plan.Script.Cases.Count}\r\n" +
                $"忽略的配置项：{plan.Script.Ignored.Count}\r\n" +
                $"更新 CE / Die 组合：{plan.Changes.Count}\r\n" +
                $"新增 block 记录：{plan.TotalAdded}\r\n" +
                $"已存在的 block 记录：{plan.TotalOverlap}\r\n" +
                $"原列中将去除的重复条目：{plan.TotalDuplicates}"
            };

            UsedBlockDataScan? scan = plan.DataScan;
            if (scan != null)
            {
                string summary = $"共扫描 {scan.CsvCount.ToString("N0", inv)} 个 CSV，匹配 {scan.MatchedCount.ToString("N0", inv)} 个，跳过 {scan.SkippedCount.ToString("N0", inv)} 个。";
                sections.Add("测试数据\r\n" + summary + "\r\n扫描目录\r\n" + string.Join("\r\n", scan.Paths));
                if (scan.SkippedExamples.Count > 0)
                {
                    sections.Add("跳过的 CSV 示例\r\n" + string.Join("\r\n", scan.SkippedExamples));
                }
                HashSet<long> newSheets = new HashSet<long>();
                foreach (UsedBlockChange c in plan.Changes)
                {
                    if (!plan.Workbook.Sheets.ContainsKey(c.Ce)) { newSheets.Add(c.Ce); }
                }
                if (newSheets.Count > 0)
                {
                    List<long> orderedSheets = new List<long>(newSheets);
                    orderedSheets.Sort();
                    string names = string.Join("、", orderedSheets.Select(ce => "CE" + ce.ToString(inv)));
                    sections.Add("将新建工作表  " + names);
                }
                List<long> uniqueCes = plan.Changes.Select(c => c.Ce).Distinct().OrderBy(ce => ce).ToList();
                List<string> newColsLines = new List<string>();
                foreach (long ce in uniqueCes)
                {
                    List<long> missingDies = new List<long>();
                    plan.Workbook.Sheets.TryGetValue(ce, out UsedBlockSheet? sh);
                    foreach (UsedBlockChange c in plan.Changes)
                    {
                        if (c.Ce != ce) { continue; }
                        if (sh == null || !sh.ColumnsByDie.ContainsKey(c.Die))
                        {
                            missingDies.Add(c.Die);
                        }
                    }
                    if (missingDies.Count > 0)
                    {
                        newColsLines.Add($"CE{ce}   Die {UblCommon.Compact(missingDies)}");
                    }
                }
                if (newColsLines.Count > 0)
                {
                    sections.Add("将新增 Die 列\r\n" + string.Join("\r\n", newColsLines));
                }
            }

            for (int i = 0; i < plan.Jobs.Count; i++)
            {
                UsedBlockScriptJob job = plan.Jobs[i];
                string ignLines = job.Script.Ignored.Count > 0
                    ? string.Join("\r\n", job.Script.Ignored.Select(x => $"  {x.Name}：{x.Reason}"))
                    : "  无";
                sections.Add(
                    $"脚本 {i + 1}：{job.Label}\r\n" +
                    $"路径：{job.Path}\r\n" +
                    $"Die：{UblCommon.Compact(job.Dies)}\r\n" +
                    $"有效 case：{job.Script.Cases.Count}\r\n" +
                    $"忽略项：\r\n{ignLines}");
            }

            sections.Add(UsedBlockEngine.GetHelpText());
            return sections.ToArray();
        }
    }
}
