using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Workbench.UsedBlocks
{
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
            return AnalyzeMany(excelPath, entries, ToScanRequests(dataPaths), colorByScript, colorByPath, cancellationToken);
        }

        public static UsedBlockPlan AnalyzeMany(string excelPath, List<UsedBlockScriptEntry> entries, List<UsedBlockScanRequest> scanRequests,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken)
        {
            entries = entries != null ? new List<UsedBlockScriptEntry>(entries) : new List<UsedBlockScriptEntry>();
            List<UsedBlockScanRequest> scans = scanRequests != null ? new List<UsedBlockScanRequest>(scanRequests) : new List<UsedBlockScanRequest>();
            if (entries.Count == 0 && scans.Count == 0)
            {
                throw new UsedBlockValidationException("请至少添加 session 文件、测试数据目录或 JSON 脚本中的一种来源。");
            }
            cancellationToken.ThrowIfCancellationRequested();
            byte[] excelRaw = UblCommon.ReadFileChecked(excelPath, ".xlsx");
            UsedBlockWorkbook workbook = UsedBlockWorkbookReader.ReadWorkbook(excelRaw, cancellationToken);

            List<UsedBlockScriptJob> jobs = new List<UsedBlockScriptJob>();
            List<string> problems = new List<string>();
            for (int i = 0; i < entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int index = i + 1;
                string jsonPath = entries[i] != null ? entries[i].Path : string.Empty;
                string dieText = entries[i] != null ? entries[i].DieText : string.Empty;
                try
                {
                    long[] dies = UblCommon.ParseDies(dieText);
                    byte[] jsonRaw = UblCommon.ReadFileChecked(jsonPath, ".json");
                    UsedBlockScript script = UsedBlockScriptReader.ReadScript(jsonRaw);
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
            }
            if (problems.Count > 0)
            {
                int take = Math.Min(30, problems.Count);
                throw new UsedBlockValidationException("以下脚本需要修改（可在右侧列表双击 Die 单元格）：\n\n" + string.Join("\n\n", problems.GetRange(0, take).ToArray()));
            }

            UsedBlockDataScan scan = scans.Count > 0 ? UsedBlockDataScanner.ScanDataSourcesRequests(scans, cancellationToken) : null;
            UsedBlockPlan plan = UsedBlockPlanner.MakeMultiPlan(workbook, jobs, scan, colorByScript, colorByPath);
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
            return AnalyzeManyAsync(excelPath, entries, ToScanRequests(dataPaths), colorByScript, colorByPath, cancellationToken);
        }

        public static Task<UsedBlockPlan> AnalyzeManyAsync(string excelPath, List<UsedBlockScriptEntry> entries, List<UsedBlockScanRequest> scanRequests,
            bool colorByScript, bool colorByPath, CancellationToken cancellationToken)
        {
            string excel = excelPath;
            List<UsedBlockScriptEntry> entriesCopy = entries != null ? new List<UsedBlockScriptEntry>(entries) : new List<UsedBlockScriptEntry>();
            List<UsedBlockScanRequest> scansCopy = scanRequests != null ? new List<UsedBlockScanRequest>(scanRequests) : new List<UsedBlockScanRequest>();
            return Task.Factory.StartNew<UsedBlockPlan>(delegate()
            {
                return AnalyzeMany(excel, entriesCopy, scansCopy, colorByScript, colorByPath, cancellationToken);
            }, cancellationToken, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        }

        public static Task<string> ExportPlanAsync(UsedBlockPlan plan, string destination, CancellationToken cancellationToken)
        {
            string dest = destination;
            return Task.Factory.StartNew<string>(delegate()
            {
                UsedBlockExporter.ExportPlan(plan, dest, cancellationToken);
                return Path.GetFullPath(dest);
            }, cancellationToken, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
        }

        public static string GetHelpText()
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine("• 数据来源：可直接多选 session*.dat 文件或文件夹（也可拖入）。session 按其所在目录扫描子目录里的 CSV 文件名。");
            sb.AppendLine("• 识别规则：目录名向上找 Die_编号（找不到时取 session 头的 Die 字段），文件名含独立的 CE_编号 与 B_编号 字段才计入，只统计一次。");
            sb.AppendLine("• JSON 脚本：只读 root 下（或顶层）直接子项中 CE 非空且 specifiedblock 为非空数组的 case；空数组属非固定选块会自动忽略并说明。");
            sb.AppendLine("• 合并规则：按 CE + Die + Block 去重合并，已有 Block 保留原色，本次新增 Block 标色；20 色优先未用过的，用满按上次游标循环。");
            sb.AppendLine("• 导出保护：导出前复查 Excel/JSON 是否改动及目录 CSV 是否变化，禁止覆盖原输入，读回校验通过后才写入新文件。");
            sb.Append("Used Block List 1.4.1 规则 · 本机离线处理，无需 Excel 或 Python。");
            return sb.ToString();
        }
    }
}
