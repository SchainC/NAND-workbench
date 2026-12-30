using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Workbench.UsedBlocks
{
    // 后台线程只发布最新阶段，Dispatcher 定时读取，不在线程池执行 PowerShell 回调。
    public sealed class UsedBlockProgress
    {
        private volatile string _message;
        public string Message { get { return _message; } internal set { _message = value; } }
    }

    public static class UsedBlockEngine
    {
        public const string Version = "1.4.1";
        public static string[] Palette { get { return (string[])UsedBlockColorLogic.Palette.Clone(); } }

        public static long[] ParseDies(string text)
        {
            return UblCommon.ParseDies(text);
        }

        public static string Compact(IEnumerable<long> values)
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

        public static UsedBlockDataScan ScanDataSources(List<UsedBlockScanRequest> scanRequests, CancellationToken cancellationToken)
        {
            return UsedBlockDataScanner.ScanDataSourcesRequests(scanRequests, cancellationToken);
        }

        public static string[] FindSessionFiles(string rootDir)
        {
            return UsedBlockDataScanner.FindSessionFiles(rootDir, CancellationToken.None);
        }

        public static string[] FindSessionFiles(string rootDir, CancellationToken cancellationToken)
        {
            return UsedBlockDataScanner.FindSessionFiles(rootDir, cancellationToken);
        }

        public static Task<string[]> FindSessionFilesAsync(string rootDir, CancellationToken cancellationToken)
        {
            string root = rootDir;
            return Task.Factory.StartNew<string[]>(delegate()
            {
                return UsedBlockDataScanner.FindSessionFiles(root, cancellationToken);
            }, cancellationToken, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        }

        public static UsedBlockPlan MakeMultiPlan(UsedBlockWorkbook workbook, List<UsedBlockScriptJob> jobs, UsedBlockDataScan dataScan,
            bool colorByScript, bool colorByPath)
        {
            return UsedBlockPlanner.MakeMultiPlan(workbook, jobs, dataScan, colorByScript, colorByPath);
        }

        public static UsedBlockPlan AnalyzeMany(string excelPath, List<UsedBlockScriptEntry> entries, List<string> dataPaths)
        {
            return AnalyzeMany(excelPath, entries, ToScanRequests(dataPaths), false, false, CancellationToken.None);
        }

        public static UsedBlockPlan AnalyzeMany(string excelPath, List<UsedBlockScriptEntry> entries, List<string> dataPaths,
            bool colorByScript, bool colorByPath)
        {
            return AnalyzeMany(excelPath, entries, ToScanRequests(dataPaths), colorByScript, colorByPath, CancellationToken.None);
        }

        public static UsedBlockPlan AnalyzeMany(string excelPath, List<UsedBlockScriptEntry> entries, List<string> dataPaths,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken)
        {
            return AnalyzeCore(excelPath, entries, ToScanRequests(dataPaths), colorByScript, colorByPath, cancellationToken, null);
        }

        public static UsedBlockPlan AnalyzeMany(string excelPath, List<UsedBlockScriptEntry> entries, List<string> dataPaths,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken, UsedBlockProgress progress)
        {
            return AnalyzeCore(excelPath, entries, ToScanRequests(dataPaths), colorByScript, colorByPath, cancellationToken, progress);
        }

        public static UsedBlockPlan AnalyzeMany(string excelPath, List<UsedBlockScriptEntry> entries, List<UsedBlockScanRequest> scanRequests,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken)
        {
            return AnalyzeCore(excelPath, entries, scanRequests, colorByScript, colorByPath, cancellationToken, null);
        }

        public static UsedBlockPlan AnalyzeMany(string excelPath, List<UsedBlockScriptEntry> entries, List<UsedBlockScanRequest> scanRequests,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken, UsedBlockProgress progress)
        {
            return AnalyzeCore(excelPath, entries, scanRequests, colorByScript, colorByPath, cancellationToken, progress);
        }

        private static UsedBlockPlan AnalyzeCore(string excelPath, List<UsedBlockScriptEntry> entries, List<UsedBlockScanRequest> scanRequests,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken, UsedBlockProgress progress)
        {
            entries = entries != null ? new List<UsedBlockScriptEntry>(entries) : new List<UsedBlockScriptEntry>();
            List<UsedBlockScanRequest> scans = scanRequests != null ? new List<UsedBlockScanRequest>(scanRequests) : new List<UsedBlockScanRequest>();
            if (entries.Count == 0 && scans.Count == 0)
            {
                throw new UsedBlockValidationException("请至少添加 session 文件、测试数据目录或 JSON 脚本中的一种来源。");
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (progress != null) { progress.Message = "正在读取 Excel…"; }
            byte[] excelRaw = UblCommon.ReadFileChecked(excelPath, ".xlsx", cancellationToken);
            UsedBlockWorkbook workbook = UsedBlockWorkbookReader.ReadWorkbook(excelRaw, cancellationToken);

            List<UsedBlockScriptJob> jobs = new List<UsedBlockScriptJob>();
            List<string> problems = new List<string>();
            long scriptRecords = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int index = i + 1;
                if (progress != null) { progress.Message = "正在解析脚本 " + index + " / " + entries.Count + "…"; }
                string jsonPath = entries[i] != null ? entries[i].Path : string.Empty;
                string dieText = entries[i] != null ? entries[i].DieText : string.Empty;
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
                throw new UsedBlockValidationException("以下脚本需要修改（可在右侧列表双击 Die 单元格）：\n\n" + string.Join("\n\n", problems.GetRange(0, take).ToArray()));
            }

            if (progress != null && scans.Count > 0) { progress.Message = "正在扫描测试数据…"; }
            UsedBlockDataScan scan = scans.Count > 0 ? UsedBlockDataScanner.ScanDataSourcesRequests(scans, cancellationToken) : null;
            if (progress != null) { progress.Message = "正在合并 CE / Die 并分配标色…"; }
            UsedBlockPlan plan = UsedBlockPlanner.MakeMultiPlan(workbook, jobs, scan, colorByScript, colorByPath, cancellationToken);
            plan.ExcelPath = Path.GetFullPath(excelPath);
            plan.ExcelHash = UblCommon.Sha256Hex(excelRaw);
            if (jobs.Count > 0)
            {
                plan.JsonPath = jobs[0].Path;
                plan.JsonHash = jobs[0].Sha256;
            }
            return plan;
        }

        private static List<UsedBlockScanRequest> ToScanRequests(List<string> dataPaths)
        {
            List<UsedBlockScanRequest> result = new List<UsedBlockScanRequest>();
            if (dataPaths != null)
            {
                foreach (string p in dataPaths) { result.Add(new UsedBlockScanRequest(p, null)); }
            }
            return result;
        }

        private static string SafeFileName(string path)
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

        public static Task<UsedBlockPlan> AnalyzeManyAsync(string excelPath, List<UsedBlockScriptEntry> entries, List<string> dataPaths,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken)
        {
            return AnalyzeManyAsync(excelPath, entries, ToScanRequests(dataPaths), colorByScript, colorByPath, cancellationToken, null);
        }

        public static Task<UsedBlockPlan> AnalyzeManyAsync(string excelPath, List<UsedBlockScriptEntry> entries, List<string> dataPaths,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken, UsedBlockProgress progress)
        {
            return AnalyzeManyAsync(excelPath, entries, ToScanRequests(dataPaths), colorByScript, colorByPath, cancellationToken, progress);
        }

        public static Task<UsedBlockPlan> AnalyzeManyAsync(string excelPath, List<UsedBlockScriptEntry> entries, List<UsedBlockScanRequest> scanRequests,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken)
        {
            return AnalyzeManyAsync(excelPath, entries, scanRequests, colorByScript, colorByPath, cancellationToken, null);
        }

        public static Task<UsedBlockPlan> AnalyzeManyAsync(string excelPath, List<UsedBlockScriptEntry> entries, List<UsedBlockScanRequest> scanRequests,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken, UsedBlockProgress progress)
        {
            string excel = excelPath;
            List<UsedBlockScriptEntry> entriesCopy = entries != null ? new List<UsedBlockScriptEntry>(entries) : new List<UsedBlockScriptEntry>();
            List<UsedBlockScanRequest> scansCopy = scanRequests != null ? new List<UsedBlockScanRequest>(scanRequests) : new List<UsedBlockScanRequest>();
            return Task.Factory.StartNew<UsedBlockPlan>(delegate()
            {
                cancellationToken.ThrowIfCancellationRequested();
                UsedBlockPlan plan = AnalyzeCore(excel, entriesCopy, scansCopy, colorByScript, colorByPath, cancellationToken, progress);
                if (progress != null) { progress.Message = "正在生成预览明细…"; }
                plan.CaseRows = UsedBlockUiBuilder.BuildCaseRows(plan, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return plan;
            }, cancellationToken, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        }

        public static Task<string> ExportPlanAsync(UsedBlockPlan plan, string destination, CancellationToken cancellationToken)
        {
            return ExportPlanAsync(plan, destination, cancellationToken, null);
        }

        public static Task<string> ExportPlanAsync(UsedBlockPlan plan, string destination, CancellationToken cancellationToken, UsedBlockProgress progress)
        {
            string dest = destination;
            return Task.Factory.StartNew<string>(delegate()
            {
                UsedBlockExporter.ExportPlan(plan, dest, cancellationToken, progress);
                return Path.GetFullPath(dest);
            }, cancellationToken, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        }

        public static Task<string[]> FilterDropAsync(string[] paths, string kind, CancellationToken ct)
        {
            string[] copy = paths != null ? (string[])paths.Clone() : new string[0];
            return Task.Factory.StartNew<string[]>(delegate()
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
                    else if (kind == "dropSessionData")
                    {
                        if (Directory.Exists(path)) { valid.Add(path); }
                        else if (File.Exists(path))
                        {
                            string name = Path.GetFileName(path);
                            if (name.StartsWith("session", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
                            {
                                valid.Add(path);
                            }
                        }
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
            sb.AppendLine("• 数据来源：可直接多选 session*.dat 文件或多选文件夹（也可拖入），也支持递归选择文件夹和单独添加 JSON 脚本。");
            sb.AppendLine("• 识别规则：session 按其所在目录扫描子目录 CSV；向上找 Die_编号（找不到时取 session 头的 Die 字段），文件名含独立的 CE_编号 与 B_编号 才计入。");
            sb.AppendLine("• JSON 脚本：只读 root 下（或顶层）直接子项中 CE 非空且 specifiedblock 为非空数组的 case；空数组属非固定选块会自动忽略并在说明中列出。每个脚本在列表中双击 Die 单元格单独设置。");
            sb.AppendLine("• 合并规则：按 CE + Die + Block 去重合并，已有 Block 保留原色，本次新增 Block 标色；20 色优先未用过的，用满循环。可勾选按脚本或按来源分色。");
            sb.AppendLine("• 输入 Excel 为 .xlsx，sheet 名为 CE0、CE1 等，第一行是 Die 编号。缺少的 CE 工作表或 Die 列会在导出时自动补建。只处理非负整数 block，不根据 MP、page 等字段推导。");
            sb.AppendLine("• 脚本展开、来源记录与合并结果分别以 1,048,575 条为整批上限，超量会停止本批并提示分批处理；任一脚本格式错误需先修正后再解析。");
            sb.AppendLine("• 导出保护：导出前复查 Excel/JSON 与目录 CSV 是否变化，禁止覆盖原输入；采用同目录临时文件原子替换，校验或替换失败不会破坏已有目标文件。");
            sb.Append("Used Block List " + Version + " · 本机离线处理，无需 Excel 或 Python。");
            return sb.ToString();
        }
    }
}
