using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;

namespace Workbench.Core.UsedBlocks
{
    // 后台线程只发布最新阶段，UI 定时读取或通过 IProgress<string> 接收更新。
    public sealed class UsedBlockProgress
    {
        private volatile string? _message;
        public string? Message { get => _message; internal set => _message = value; }
    }

    public static class UsedBlockEngine
    {
        public const string Version = "1.4.1";
        public static string[] Palette => (string[])UsedBlockColorLogic.Palette.Clone();

        public static long[] ParseDies(string? text)
        {
            return UblCommon.ParseDies(text);
        }

        public static string Compact(IEnumerable<long>? values)
        {
            return UblCommon.Compact(values);
        }

        public static UsedBlockScript ReadScript(byte[] raw)
        {
            return UsedBlockScriptReader.ReadScript(raw);
        }

        public static UsedBlockWorkbook ReadWorkbook(byte[] raw)
        {
            return UsedBlockWorkbookReader.ReadWorkbook(raw, CancellationToken.None);
        }

        public static UsedBlockDataScan ScanDataSources(IEnumerable<string> paths)
        {
            return UsedBlockDataScanner.ScanDataSources(paths, CancellationToken.None);
        }

        public static UsedBlockDataScan ScanDataSources(IEnumerable<string> paths, CancellationToken cancellationToken)
        {
            return UsedBlockDataScanner.ScanDataSources(paths, cancellationToken);
        }

        public static UsedBlockPlan MakeMultiPlan(UsedBlockWorkbook workbook, List<UsedBlockScriptJob>? jobs, UsedBlockDataScan? dataScan,
            bool colorByScript, bool colorByPath)
        {
            return UsedBlockPlanner.MakeMultiPlan(workbook, jobs, dataScan, colorByScript, colorByPath);
        }

        public static UsedBlockPlan AnalyzeMany(string excelPath, List<UsedBlockScriptEntry>? entries, List<string>? dataPaths)
        {
            return AnalyzeMany(excelPath, entries, dataPaths, false, false, CancellationToken.None);
        }

        public static UsedBlockPlan AnalyzeMany(string excelPath, List<UsedBlockScriptEntry>? entries, List<string>? dataPaths,
            bool colorByScript, bool colorByPath)
        {
            return AnalyzeMany(excelPath, entries, dataPaths, colorByScript, colorByPath, CancellationToken.None);
        }

        public static UsedBlockPlan AnalyzeMany(string excelPath, List<UsedBlockScriptEntry>? entries, List<string>? dataPaths,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken)
        {
            return AnalyzeCore(excelPath, entries, dataPaths, colorByScript, colorByPath, cancellationToken, null);
        }

        internal static UsedBlockPlan AnalyzeCore(string excelPath, IReadOnlyList<UsedBlockScriptEntry>? entries, IReadOnlyList<string>? dataPaths,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken, Action<string>? reportProgress)
        {
            List<UsedBlockScriptEntry> entryList = entries != null ? new List<UsedBlockScriptEntry>(entries) : new List<UsedBlockScriptEntry>();
            List<string> dataList = dataPaths != null ? new List<string>(dataPaths) : new List<string>();
            if (entryList.Count == 0 && dataList.Count == 0)
            {
                throw new UsedBlockValidationException("请至少添加一个测试数据目录，或添加 JSON 脚本并设置 Die。");
            }
            cancellationToken.ThrowIfCancellationRequested();
            reportProgress?.Invoke("正在读取 Excel…");
            byte[] excelRaw = UblCommon.ReadFileChecked(excelPath, ".xlsx", cancellationToken);
            UsedBlockWorkbook workbook = UsedBlockWorkbookReader.ReadWorkbook(excelRaw, cancellationToken);

            List<UsedBlockScriptJob> jobs = new List<UsedBlockScriptJob>();
            List<string> problems = new List<string>();
            long scriptRecords = 0;
            for (int i = 0; i < entryList.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int index = i + 1;
                reportProgress?.Invoke("正在解析脚本 " + index + " / " + entryList.Count + "…");
                string jsonPath = entryList[i] != null ? entryList[i].Path : string.Empty;
                string dieText = entryList[i] != null ? entryList[i].DieText : string.Empty;
                try
                {
                    long[] dies = UblCommon.ParseDies(dieText);
                    byte[] jsonRaw = UblCommon.ReadFileChecked(jsonPath, ".json", cancellationToken);
                    UsedBlockScript script = UsedBlockScriptReader.ReadScript(jsonRaw, cancellationToken);
                    string fullPath = Path.GetFullPath(jsonPath);
                    jobs.Add(new UsedBlockScriptJob(script, dies, fullPath, UblCommon.Sha256Hex(jsonRaw)));
                }
                catch (Exception ex)
                {
                    if (ex is UsedBlockValidationException || ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
                    {
                        string fileName = SafeFileName(jsonPath);
                        problems.Add(string.Format(CultureInfo.InvariantCulture, "脚本 {0}（{1}）：{2}", index, fileName, ex.Message));
                        continue;
                    }
                    throw;
                }
                foreach (UsedBlockCase item in jobs[jobs.Count - 1].Script.Cases) { scriptRecords += item.Blocks.Count; }
                UblCommon.CheckBatchSize(scriptRecords);
            }
            if (problems.Count > 0)
            {
                int take = Math.Min(30, problems.Count);
                throw new UsedBlockValidationException("以下脚本需要修改，尚未生成合并结果：\n\n" + string.Join("\n\n", problems.GetRange(0, take).ToArray()));
            }

            if (dataList.Count > 0) { reportProgress?.Invoke("正在扫描测试数据目录…"); }
            UsedBlockDataScan? scan = dataList.Count > 0 ? UsedBlockDataScanner.ScanDataSources(dataList, cancellationToken) : null;
            reportProgress?.Invoke("正在合并 CE / Die 并分配标色…");
            string fullExcelPath = Path.GetFullPath(excelPath);
            string excelHash = UblCommon.Sha256Hex(excelRaw);
            string? primaryJsonPath = jobs.Count > 0 ? jobs[0].Path : null;
            string? primaryJsonHash = jobs.Count > 0 ? jobs[0].Sha256 : null;
            return UsedBlockPlanner.MakeMultiPlanCore(
                workbook,
                jobs,
                scan,
                colorByScript,
                colorByPath,
                fullExcelPath,
                excelHash,
                primaryJsonPath,
                primaryJsonHash,
                cancellationToken);
        }

        private static string SafeFileName(string? path)
        {
            try { return Path.GetFileName(path ?? string.Empty); }
            catch (Exception) { return path ?? string.Empty; }
        }

        public static byte[] ExportBytes(UsedBlockPlan plan)
        {
            return UsedBlockExporter.ExportBytes(plan, CancellationToken.None);
        }

        public static void VerifySources(UsedBlockPlan plan)
        {
            UsedBlockExporter.VerifySources(plan, CancellationToken.None);
        }

        public static void ExportPlan(UsedBlockPlan plan, string destination)
        {
            UsedBlockExporter.ExportPlan(plan, destination, CancellationToken.None);
        }

        public static Task<UsedBlockPlan> AnalyzeManyAsync(string excelPath, List<UsedBlockScriptEntry>? entries, List<string>? dataPaths,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken)
        {
            return AnalyzeManyAsync(excelPath, entries, dataPaths, colorByScript, colorByPath, cancellationToken, null);
        }

        public static Task<UsedBlockPlan> AnalyzeManyAsync(string excelPath, List<UsedBlockScriptEntry>? entries, List<string>? dataPaths,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken, UsedBlockProgress? progress)
        {
            Action<string>? reporter = progress != null ? msg => progress.Message = msg : null;
            return AnalyzeManyCoreAsync(excelPath, entries, dataPaths, colorByScript, colorByPath, cancellationToken, reporter);
        }

        internal static Task<UsedBlockPlan> AnalyzeManyCoreAsync(string excelPath, IReadOnlyList<UsedBlockScriptEntry>? entries, IReadOnlyList<string>? dataPaths,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken, Action<string>? reportProgress)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<UsedBlockPlan>(cancellationToken);
            }
            string excel = excelPath;
            List<UsedBlockScriptEntry> entriesCopy = entries != null ? new List<UsedBlockScriptEntry>(entries) : new List<UsedBlockScriptEntry>();
            List<string> dataCopy = dataPaths != null ? new List<string>(dataPaths) : new List<string>();
            return Task.Factory.StartNew(() =>
            {
                UsedBlockPlan plan = AnalyzeCore(excel, entriesCopy, dataCopy, colorByScript, colorByPath, cancellationToken, reportProgress);
                reportProgress?.Invoke("正在生成预览明细…");
                plan.CaseRows = UsedBlockUiBuilder.BuildCaseRows(plan, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return plan;
            }, cancellationToken, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        }

        public static Task<string> ExportPlanAsync(UsedBlockPlan plan, string destination, CancellationToken cancellationToken)
        {
            return ExportPlanAsync(plan, destination, cancellationToken, null);
        }

        public static Task<string> ExportPlanAsync(UsedBlockPlan plan, string destination, CancellationToken cancellationToken, UsedBlockProgress? progress)
        {
            Action<string>? reporter = progress != null ? msg => progress.Message = msg : null;
            return ExportPlanCoreAsync(plan, destination, cancellationToken, reporter);
        }

        internal static Task<string> ExportPlanCoreAsync(UsedBlockPlan plan, string destination, CancellationToken cancellationToken, Action<string>? reportProgress)
        {
            if (plan == null) { throw new ArgumentNullException(nameof(plan)); }
            return ExportSnapshotCoreAsync(plan.GetExportSnapshot(), destination, cancellationToken, reportProgress);
        }

        internal static Task<string> ExportSnapshotCoreAsync(UsedBlockExportSnapshot snapshot, string destination, CancellationToken cancellationToken, Action<string>? reportProgress)
        {
            if (snapshot == null) { throw new ArgumentNullException(nameof(snapshot)); }
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<string>(cancellationToken);
            }
            string dest = destination;
            return Task.Factory.StartNew(() =>
            {
                UsedBlockExporter.ExportPlan(snapshot, dest, cancellationToken, reportProgress);
                return Path.GetFullPath(dest);
            }, cancellationToken, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        }

        public static Task<string[]> FilterDropAsync(string[]? paths, string kind, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
            {
                return Task.FromCanceled<string[]>(ct);
            }
            string[] copy = paths != null ? (string[])paths.Clone() : Array.Empty<string>();
            return Task.Factory.StartNew(() =>
            {
                List<string> valid = new List<string>();
                foreach (string path in copy)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(path)) { continue; }
                    if (kind == "dropData")
                    {
                        if (Directory.Exists(path)) { valid.Add(path); }
                    }
                    else if (path.EndsWith(kind == "dropExcel" ? ".xlsx" : ".json", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                    {
                        valid.Add(path);
                        if (kind == "dropExcel") { break; }
                    }
                }
                ct.ThrowIfCancellationRequested();
                return valid.ToArray();
            }, ct, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        }

        public static string GetHelpText()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("处理规则");
            sb.AppendLine("• 输入 Excel 为 .xlsx。sheet 名为 CE0、CE1 等，第一行是 Die 编号，其余单元格为 block。");
            sb.AppendLine("• 可单独添加测试数据目录、JSON 脚本，或同时添加两类来源。");
            sb.AppendLine("• 数据目录按层级递归扫描。Die_40 Port_1 … 目录下，文件名含 CE_0 B_48 的 CSV 对应 Die 40、CE0、Block 48。");
            sb.AppendLine("• 同一 Die、CE、Block 在多个目录、文件或脚本中出现时只计一次。");
            sb.AppendLine("• 测试数据涉及旧清单中没有的 CE 或 Die 时，导出时补建对应工作表或列。");
            sb.AppendLine("• 只读取 JSON 的 root 对象下各直接子项；没有 root 时读取最外层各直接子项。");
            sb.AppendLine("• 同时包含 CE 和 specifiedblock 才处理；缺少任何一个字段均忽略。");
            sb.AppendLine("• 字段存在但为空或格式错误时停止处理，不将空数组推断为全部 block 或全部 CE。");
            sb.AppendLine("• 每个脚本单独设置 Die，该范围应用于这个脚本的全部有效 case 和 CE。");
            sb.AppendLine("• 多选或全选脚本后填写 Die，可一次设置相同范围。相同 CE / Die / Block 跨脚本只计一次。");
            sb.AppendLine("• 脚本展开、目录来源记录、合并请求及更新列结果分别以 1,048,575 条为上限，超量请分批处理。");
            sb.AppendLine("• 任意脚本报错时，整个批次都不能导出。");
            sb.AppendLine("• 对参与更新的列合并、去重并按数字升序排列；其他列的编号内容保留。");
            sb.AppendLine("• 数据目录与 JSON 脚本可分别启用单独标色。关闭的来源共用本批颜色，打开的来源按列表逐个分色。");
            sb.AppendLine("• 多个来源命中同一新增 Block 时，已开启分色的来源优先。两类来源都开启时先按 JSON 列表、再按目录列表确定归属。");
            sb.AppendLine("• 以此前导出的清单继续更新时，已有 Block 保留原色。20 种颜色用完后循环使用。");
            sb.AppendLine("• 单独导入 JSON 时，其 CE 和 Die 必须在旧清单中存在。重复的 Die 表头或非负整数以外的 block 值需先修正。");
            sb.AppendLine("• 不根据 MP、page、background_PECycle 等字段额外推导 block。");
            sb.AppendLine();
            sb.AppendLine("支持带 UTF-8 BOM 的 JSON、Excel 中存为文本的数字、连续范围和多个离散编号。");
            sb.AppendLine("不处理 .xls、.xlsm、加密文件、公式、合并单元格或受保护的 CE 工作表。");
            sb.AppendLine();
            sb.Append("Used Block List " + Version + " · 文件在本机处理，无需安装 Excel 或 Python。");
            return sb.ToString();
        }
    }
}
