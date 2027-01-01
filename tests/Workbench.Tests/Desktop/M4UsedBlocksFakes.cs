using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;

namespace Workbench.Tests.Desktop
{
    internal sealed class FakeUsedBlocksDialogService : IUsedBlocksDialogService
    {
        public string? NextExcelPath { get; set; }
        public string[]? NextDataFolders { get; set; }
        public string[]? NextScriptFiles { get; set; }
        public string? NextExportPath { get; set; }

        public Queue<string?> ExcelPaths { get; } = new Queue<string?>();
        public Queue<string[]?> DataFolders { get; } = new Queue<string[]?>();
        public Queue<string[]?> ScriptFiles { get; } = new Queue<string[]?>();
        public Queue<string?> ExportPaths { get; } = new Queue<string?>();

        public List<string?> ExcelPrompts { get; } = new List<string?>();
        public List<string?> DataFolderPrompts { get; } = new List<string?>();
        public List<string?> ScriptPrompts { get; } = new List<string?>();
        public List<string?> ExportExcelPrompts { get; } = new List<string?>();
        public List<string?> ExportSuggestedNames { get; } = new List<string?>();
        public List<string> OpenedOutputs { get; } = new List<string>();
        public List<string> InfoMessages { get; } = new List<string>();
        public List<string> ErrorMessages { get; } = new List<string>();

        public string? PickExcelPath(string? currentPath = null)
        {
            ExcelPrompts.Add(currentPath);
            if (ExcelPaths.Count > 0) return ExcelPaths.Dequeue();
            return NextExcelPath;
        }

        public string[]? PickDataFolders(string? initialDirectory = null)
        {
            DataFolderPrompts.Add(initialDirectory);
            if (DataFolders.Count > 0) return DataFolders.Dequeue();
            return NextDataFolders;
        }

        public string[]? PickScriptFiles(string? initialDirectory = null)
        {
            ScriptPrompts.Add(initialDirectory);
            if (ScriptFiles.Count > 0) return ScriptFiles.Dequeue();
            return NextScriptFiles;
        }

        public string? PickExportPath(string? excelPath = null, string? suggestedFileName = null)
        {
            ExportExcelPrompts.Add(excelPath);
            ExportSuggestedNames.Add(suggestedFileName);
            if (ExportPaths.Count > 0) return ExportPaths.Dequeue();
            return NextExportPath;
        }

        public void OpenOutput(string outputPath) => OpenedOutputs.Add(outputPath);

        public void ShowInfo(string message, string title) => InfoMessages.Add(title + ":" + message);

        public void ShowError(string message, string title) => ErrorMessages.Add(title + ":" + message);
    }

    internal sealed class FakeUsedBlocksService : IUsedBlocksService
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        public sealed class AnalyzeCall
        {
            public AnalyzeCall(string excelPath, IReadOnlyList<UsedBlockScriptEntry> entries, IReadOnlyList<string> dataPaths, bool colorByScript, bool colorByPath)
            {
                ExcelPath = excelPath;
                Entries = entries;
                DataPaths = dataPaths;
                ColorByScript = colorByScript;
                ColorByPath = colorByPath;
            }

            public string ExcelPath { get; }
            public IReadOnlyList<UsedBlockScriptEntry> Entries { get; }
            public IReadOnlyList<string> DataPaths { get; }
            public bool ColorByScript { get; }
            public bool ColorByPath { get; }
        }

        public sealed class ExportCall
        {
            public ExportCall(UsedBlockAnalysisResult plan, string destination)
            {
                Plan = plan;
                Destination = destination;
            }

            public UsedBlockAnalysisResult Plan { get; }
            public string Destination { get; }
        }

        public sealed class DropCall
        {
            public DropCall(IReadOnlyList<string> paths, string kind)
            {
                Paths = paths;
                Kind = kind;
            }

            public IReadOnlyList<string> Paths { get; }
            public string Kind { get; }
        }

        public string Version => "1.4.1";

        public string[] Palette { get; } =
        {
            "FF2F5597", "FF70AD47", "FFC00000", "FF7030A0", "FFED7D31",
            "FF00B0F0", "FFFFC000", "FF5B9BD5", "FFA5A5A5", "FF548235",
            "FFBF8F00", "FF2E75B6", "FFC55A11", "FF833C0C", "FF7F7F7F",
            "FF375623", "FF1F4E79", "FF843C0C", "FF595959", "FF767171"
        };

        public int SimulatedWorkDelayMs { get; set; } = 40;
        public int SimulatedDropDelayMs { get; set; } = 15;
        public UsedBlockAnalysisResult? CannedPlan { get; set; }
        public Func<AnalyzeCall, UsedBlockAnalysisResult>? PlanFactory { get; set; }
        public Func<AnalyzeCall, IProgress<string>?, CancellationToken, Task<UsedBlockAnalysisResult>>? AnalyzeHandler { get; set; }
        public Func<ExportCall, IProgress<string>?, CancellationToken, Task<string>>? ExportHandler { get; set; }
        public Func<DropCall, CancellationToken, Task<string[]>>? FilterDropHandler { get; set; }

        public List<AnalyzeCall> AnalyzeCalls { get; } = new List<AnalyzeCall>();
        public List<ExportCall> ExportCalls { get; } = new List<ExportCall>();
        public List<DropCall> DropCalls { get; } = new List<DropCall>();
        public List<string> ReportedProgress { get; } = new List<string>();

        public long[] ParseDies(string text)
        {
            string normalized = (text ?? string.Empty).Trim().Replace("，", ",").Replace("；", ",").Replace(";", ",");
            if (normalized.Length == 0)
                throw new UsedBlockValidationException("请输入 Die 编号，例如 1-4,8,12-16。");
            normalized = Regex.Replace(normalized, @"\s*-\s*", "-", RegexOptions.CultureInvariant);
            if (Regex.IsMatch(normalized, @"(^,|,$|,\s*,)", RegexOptions.CultureInvariant))
                throw new UsedBlockValidationException("Die 范围存在空项，请删除多余的逗号。");

            var values = new SortedSet<long>();
            foreach (string token in Regex.Split(normalized, @"[,\s]+", RegexOptions.CultureInvariant))
            {
                if (token.Length == 0) continue;
                Match match = Regex.Match(token, @"^([0-9]+)-([0-9]+)$", RegexOptions.CultureInvariant);
                if (match.Success)
                {
                    long first = ParseDieInteger(match.Groups[1].Value);
                    long last = ParseDieInteger(match.Groups[2].Value);
                    if (first > last)
                        throw new UsedBlockValidationException($"Die 范围：范围 '{token}' 起点大于终点。");
                    if (last - first + 1 > 1000000)
                        throw new UsedBlockValidationException("Die 范围：单个范围超过 1,000,000 个编号，请检查输入。");
                    for (long v = first; v <= last; v++)
                    {
                        values.Add(v);
                        if (values.Count > 16384)
                            throw new UsedBlockValidationException("选择的 Die 超过 Excel 的列数限制，请缩小范围。");
                    }
                }
                else
                {
                    values.Add(ParseDieInteger(token));
                }
            }
            if (values.Count == 0)
                throw new UsedBlockValidationException("请输入 Die 编号，例如 1-4,8,12-16。");
            return values.ToArray();
        }

        public string Compact(IEnumerable<long> values)
        {
            if (values == null) return "—";
            List<long> ordered = values.Distinct().OrderBy(v => v).ToList();
            if (ordered.Count == 0) return "—";
            var parts = new List<string>();
            long first = ordered[0], last = ordered[0];
            for (int i = 1; i < ordered.Count; i++)
            {
                long n = ordered[i];
                if (n == last + 1) { last = n; continue; }
                parts.Add(first == last ? first.ToString(Inv) : first.ToString(Inv) + "-" + last.ToString(Inv));
                first = last = n;
            }
            parts.Add(first == last ? first.ToString(Inv) : first.ToString(Inv) + "-" + last.ToString(Inv));
            return string.Join(", ", parts);
        }

        public string GetHelpText() =>
            "处理规则\r\n" +
            "• 输入 Excel 为 .xlsx。sheet 名为 CE0、CE1 等，第一行是 Die 编号，其余单元格为 block。\r\n" +
            "• 可单独添加测试数据目录、JSON 脚本，或同时添加两类来源；每个脚本单独设置 Die 范围。\r\n" +
            "• 任意脚本或范围报错时，整个批次都不能导出；仅在验证通过后生成新文件，不覆盖原始输入。\r\n\r\n" +
            "Used Block List 1.4.1 · 文件在本机处理，无需安装 Excel 或 Python。";

        public Task<UsedBlockAnalysisResult> AnalyzeManyAsync(
            string excelPath,
            IReadOnlyList<UsedBlockScriptEntry> entries,
            IReadOnlyList<string> dataPaths,
            bool colorByScript,
            bool colorByPath,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var entryCopy = (entries ?? Array.Empty<UsedBlockScriptEntry>())
                .Select(e => new UsedBlockScriptEntry(e.Path, e.DieText)).ToList();
            var call = new AnalyzeCall(excelPath ?? string.Empty, entryCopy, (dataPaths ?? Array.Empty<string>()).ToArray(), colorByScript, colorByPath);
            AnalyzeCalls.Add(call);

            if (AnalyzeHandler != null) return AnalyzeHandler(call, progress, cancellationToken);

            return Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                Report(progress, "正在读取 Excel…");
                await Task.Delay(Math.Max(1, SimulatedWorkDelayMs / 2), cancellationToken).ConfigureAwait(false);
                Report(progress, "正在生成预览明细…");
                await Task.Delay(Math.Max(1, SimulatedWorkDelayMs / 2), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                if (string.IsNullOrWhiteSpace(call.ExcelPath))
                    throw new UsedBlockValidationException("请选择原始 Excel（.xlsx）。");
                if (call.Entries.Count == 0 && call.DataPaths.Count == 0)
                    throw new UsedBlockValidationException("请至少添加一个测试数据目录或 JSON 脚本。");

                var errors = new List<string>();
                for (int i = 0; i < call.Entries.Count; i++)
                {
                    try { ParseDies(call.Entries[i].DieText); }
                    catch (UsedBlockValidationException ex)
                    {
                        errors.Add($"脚本 {i + 1}（{Path.GetFileName(call.Entries[i].Path)}）：{ex.Message}");
                    }
                }
                if (errors.Count > 0)
                {
                    throw new UsedBlockValidationException(
                        "以下脚本需要修改，尚未生成合并结果：\n\n" + string.Join("\n\n", errors));
                }

                return CannedPlan ?? (PlanFactory != null ? PlanFactory(call) : BuildPlan(call));
            });
        }

        public Task<string> ExportPlanAsync(
            UsedBlockAnalysisResult plan,
            string destination,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var call = new ExportCall(plan, destination ?? string.Empty);
            ExportCalls.Add(call);
            if (ExportHandler != null) return ExportHandler(call, progress, cancellationToken);

            return Task.Run(async () =>
            {
                Report(progress, "正在生成工作表…");
                await Task.Delay(Math.Max(1, SimulatedWorkDelayMs), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                string full = Path.GetFullPath(call.Destination);
                string? dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = Path.Combine(string.IsNullOrEmpty(dir) ? Path.GetTempPath() : dir, ".used_blocks_" + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    await File.WriteAllTextAsync(tmp, SerializePlan(call.Plan), Utf8NoBom, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    File.Move(tmp, full, true);
                }
                finally
                {
                    if (File.Exists(tmp))
                    {
                        try { File.Delete(tmp); } catch (IOException) { }
                    }
                }
                return full;
            });
        }

        public Task<string[]> FilterDropAsync(
            IReadOnlyList<string> paths,
            string kind,
            CancellationToken cancellationToken = default)
        {
            var call = new DropCall((paths ?? Array.Empty<string>()).ToArray(), kind ?? string.Empty);
            DropCalls.Add(call);
            if (FilterDropHandler != null) return FilterDropHandler(call, cancellationToken);

            return Task.Run(async () =>
            {
                await Task.Delay(Math.Max(1, SimulatedDropDelayMs), cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var valid = new List<string>();
                foreach (string p in call.Paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    if (kind == "dropData")
                    {
                        if (Directory.Exists(p)) valid.Add(p);
                    }
                    else if (kind == "dropExcel")
                    {
                        if (p.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                        {
                            valid.Add(p);
                            break;
                        }
                    }
                    else if (kind == "dropJson")
                    {
                        if (p.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && File.Exists(p)) valid.Add(p);
                    }
                }
                return valid.ToArray();
            });
        }

        public UsedBlockAnalysisResult CreateSamplePlan(
            string excelPath,
            IReadOnlyList<UsedBlockScriptEntry>? entries = null,
            IReadOnlyList<string>? dataPaths = null,
            bool colorByScript = false,
            bool colorByPath = false)
        {
            var effectiveEntries = entries ?? new[]
            {
                new UsedBlockScriptEntry(Path.Combine(Path.GetDirectoryName(excelPath) ?? ".", "scriptA.json"), "1"),
                new UsedBlockScriptEntry(Path.Combine(Path.GetDirectoryName(excelPath) ?? ".", "scriptB.json"), "2")
            };
            return BuildPlan(new AnalyzeCall(excelPath, effectiveEntries.ToArray(), (dataPaths ?? Array.Empty<string>()).ToArray(), colorByScript, colorByPath));
        }

        private UsedBlockAnalysisResult BuildPlan(AnalyzeCall call)
        {
            bool hasData = call.DataPaths.Count > 0;
            long d0 = FirstDieOr(call.Entries, 0, 1);
            long d1 = FirstDieOr(call.Entries, 1, 2);

            var rawChanges = new List<UsedBlockChangeItem>
            {
                MakeChange(0, d0, new long[] { 62, 60 }, new long[] { 1, 2, 3 }, call.Entries.Count > 0 ? new[] { 0 } : Array.Empty<int>()),
                MakeChange(0, 40, Array.Empty<long>(), new long[] { 50 }, Array.Empty<int>()),
                MakeChange(1, d1, new long[] { 81 }, new long[] { 7 }, call.Entries.Count > 1 ? new[] { 1 } : (call.Entries.Count > 0 ? new[] { 0 } : Array.Empty<int>())),
                MakeChange(1, 41, Array.Empty<long>(), new long[] { 60 }, Array.Empty<int>())
            };
            List<UsedBlockChangeItem> changes = rawChanges.OrderBy(c => c.Ce).ThenBy(c => c.Die).ToList();

            var caseRows = new List<UsedBlockCaseRow>();
            for (int i = 0; i < call.Entries.Count; i++)
            {
                caseRows.Add(new UsedBlockCaseRow
                {
                    SourceScript = (i + 1).ToString(Inv) + ". " + Path.GetFileName(call.Entries[i].Path),
                    CaseName = i == 0 ? "read" : (i == 1 ? "t" : "case" + i.ToString(Inv)),
                    Dies = call.Entries[i].DieText,
                    CeText = i == 1 ? "CE1" : "CE0",
                    BlockCount = i == 0 ? 3 : 1,
                    Blocks = i == 0 ? "1-3" : (i == 1 ? "7" : "1")
                });
            }

            string fileA = call.Entries.Count > 0 ? Path.GetFileName(call.Entries[0].Path) : "scriptA.json";
            string fileB = call.Entries.Count > 1 ? Path.GetFileName(call.Entries[1].Path) : "scriptB.json";
            var colorGroups = new List<UsedBlockColorGroupItem>
            {
                new UsedBlockColorGroupItem
                {
                    Label = "脚本 1: " + fileA,
                    Color = Palette[0],
                    ColorHex = "#" + Palette[0].Substring(2),
                    Count = 3,
                    SummaryText = "新增 3 条 Block",
                    CeDieLines = new[] { "CE0 / Die " + d0.ToString(Inv) + "：新增 1-3" }
                },
                new UsedBlockColorGroupItem
                {
                    Label = "脚本 2: " + fileB,
                    Color = Palette[1],
                    ColorHex = "#" + Palette[1].Substring(2),
                    Count = 1,
                    SummaryText = "新增 1 条 Block",
                    CeDieLines = new[] { "CE1 / Die " + d1.ToString(Inv) + "：新增 7" }
                },
                new UsedBlockColorGroupItem
                {
                    Label = "测试数据 CSV",
                    Color = Palette[2],
                    ColorHex = "#" + Palette[2].Substring(2),
                    Count = 2,
                    SummaryText = "新增 2 条 Block",
                    CeDieLines = new[] { "CE0 / Die 40：新增 50", "CE1 / Die 41：新增 60" }
                }
            };

            return new UsedBlockAnalysisResult
            {
                Version = Version,
                ExcelPath = call.ExcelPath,
                ExcelHash = string.Empty,
                ColorByScript = call.ColorByScript,
                ColorByPath = call.ColorByPath,
                DataSourceCount = call.DataPaths.Count,
                CsvCount = hasData ? 3 : 0,
                MatchedCsvCount = hasData ? 2 : 0,
                SkippedCsvCount = hasData ? 1 : 0,
                SkippedCsvExamples = hasData
                    ? new[] { Path.Combine(call.DataPaths[0], "Die_40", "run", "bad name.csv") }
                    : Array.Empty<string>(),
                ScriptJobCount = call.Entries.Count,
                ValidCaseCount = call.Entries.Count > 0 ? call.Entries.Count : (hasData ? 2 : 0),
                Changes = changes,
                CaseRows = caseRows,
                ColorGroups = colorGroups,
                JobStatuses = call.Entries.Select(_ => "1 个 case · 通过").ToArray(),
                TotalAdded = changes.Sum(c => c.AddedCount),
                TotalOverlap = changes.Sum(c => c.OverlapCount),
                TotalDuplicates = 0,
                Notes = Array.Empty<string>(),
                OpaquePlan = new object()
            };
        }

        private UsedBlockChangeItem MakeChange(long ce, long die, long[] before, long[] requested, int[] sourceIndexes)
        {
            var beforeSet = new SortedSet<long>(before);
            var reqSet = new SortedSet<long>(requested);
            List<long> overlap = reqSet.Where(beforeSet.Contains).ToList();
            List<long> added = reqSet.Where(v => !beforeSet.Contains(v)).ToList();
            List<long> after = beforeSet.Concat(added).OrderBy(v => v).ToList();
            return new UsedBlockChangeItem
            {
                Ce = ce,
                Die = die,
                CeLabel = "CE" + ce.ToString(Inv),
                BeforeCount = beforeSet.Count,
                RequestedCount = reqSet.Count,
                OverlapCount = overlap.Count,
                OverlapText = overlap.Count == 0 ? "—" : Compact(overlap),
                AddedCount = added.Count,
                AfterCount = after.Count,
                Duplicates = 0,
                BeforeBlocks = beforeSet.ToList(),
                RequestedBlocks = reqSet.ToList(),
                AddedBlocks = added,
                AfterBlocks = after,
                SourceScriptIndexes = sourceIndexes
            };
        }

        private string SerializePlan(UsedBlockAnalysisResult plan)
        {
            var sb = new StringBuilder();
            sb.AppendLine("VERSION\t" + plan.Version);
            sb.AppendLine("TOTAL_ADDED\t" + plan.TotalAdded.ToString(Inv));
            sb.AppendLine("TOTAL_OVERLAP\t" + plan.TotalOverlap.ToString(Inv));
            sb.AppendLine("LAST_COLOR\tFFD49E");
            foreach (UsedBlockChangeItem c in plan.Changes)
            {
                sb.AppendLine("CELL\t" + c.CeLabel + "\tDie" + c.Die.ToString(Inv) +
                    "\tAFTER\t" + string.Join(",", c.AfterBlocks) +
                    "\tCOUNT\t" + c.AfterCount.ToString(Inv) +
                    "\tADDED\t" + Compact(c.AddedBlocks));
            }
            foreach (UsedBlockColorGroupItem g in plan.ColorGroups)
            {
                string six = ToSixHex(g.ColorHex.Length > 0 ? g.ColorHex : g.Color);
                sb.AppendLine("COLOR\t" + six + "\t" + g.Count.ToString(Inv) + "\t" + g.Label);
                foreach (string line in g.CeDieLines)
                    sb.AppendLine("HILITE\t" + six + "\t" + line);
            }
            return sb.ToString();
        }

        private static string ToSixHex(string value)
        {
            string clean = (value ?? string.Empty).Trim().TrimStart('#');
            return clean.Length == 8 ? clean.Substring(2) : clean;
        }

        private void Report(IProgress<string>? progress, string message)
        {
            ReportedProgress.Add(message);
            progress?.Report(message);
        }

        private long FirstDieOr(IReadOnlyList<UsedBlockScriptEntry> entries, int index, long fallback)
        {
            if (index >= entries.Count) return fallback;
            try
            {
                long[] parsed = ParseDies(entries[index].DieText);
                return parsed.Length > 0 ? parsed[0] : fallback;
            }
            catch (UsedBlockValidationException)
            {
                return fallback;
            }
        }

        private static long ParseDieInteger(string s)
        {
            if (!Regex.IsMatch(s, "^[0-9]+$", RegexOptions.CultureInvariant))
                throw new UsedBlockValidationException($"Die 范围：应为非负整数，实际为 '{s}'。");
            if (!BigInteger.TryParse(s, NumberStyles.None, Inv, out BigInteger n) || n < 0 || n > long.MaxValue)
                throw new UsedBlockValidationException("Die 范围：编号超出支持的非负整数范围。");
            return (long)n;
        }
    }
}
