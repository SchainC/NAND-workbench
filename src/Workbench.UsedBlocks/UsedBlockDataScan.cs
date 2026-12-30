using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;

namespace Workbench.UsedBlocks
{
    public sealed class UsedBlockScanRequest
    {
        public string Path { get; private set; }
        public long? FallbackDie { get; private set; }

        public UsedBlockScanRequest(string path, long? fallbackDie)
        {
            Path = path;
            FallbackDie = fallbackDie;
        }
    }

    public sealed class UsedBlockDataScan
    {
        public List<string> Paths { get; internal set; }
        public List<string> SourcePaths { get; internal set; }
        public Dictionary<CeDieKey, HashSet<long>> Targets { get; internal set; }
        public Dictionary<string, Dictionary<CeDieKey, HashSet<long>>> SourceTargets { get; internal set; }
        public Dictionary<string, long> FallbackDies { get; internal set; }
        public long CsvCount { get; internal set; }
        public long MatchedCount { get; internal set; }
        public List<string> SkippedExamples { get; internal set; }

        public long SkippedCount { get { return CsvCount - MatchedCount; } }
    }

    internal static class UsedBlockDataScanner
    {
        private static readonly Regex DieRegex = new Regex("^Die_([0-9]+)(?=\\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex FieldRegex = new Regex("(?<!\\S)(CE|B)_(\\S*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private const int ExampleLimit = 10;

        private struct ScanFrame
        {
            internal string Directory;
            internal long? Die;
            internal int Owner;

            internal ScanFrame(string directory, long? die, int owner)
            {
                Directory = directory;
                Die = die;
                Owner = owner;
            }
        }

        internal static string TrimDirectoryEnd(string path)
        {
            string root = Path.GetPathRoot(path) ?? string.Empty;
            string full = path;
            while (full.Length > root.Length && (full.EndsWith("\\", StringComparison.Ordinal) || full.EndsWith("/", StringComparison.Ordinal)))
            {
                full = full.Substring(0, full.Length - 1);
            }
            return full;
        }

        internal static long? DieNumber(string directoryName, string fullPathForMessage)
        {
            Match m = DieRegex.Match(directoryName ?? string.Empty);
            if (!m.Success) { return null; }
            return UblCommon.ParseInteger(m.Groups[1].Value, string.Format(CultureInfo.InvariantCulture, "目录 {0} 的 Die", fullPathForMessage));
        }

        private static void ParseCeBlock(string stem, out long ce, out long block)
        {
            MatchCollection matches = FieldRegex.Matches(stem ?? string.Empty);
            if (matches.Count == 2)
            {
                string firstName = matches[0].Groups[1].Value;
                string secondName = matches[1].Groups[1].Value;
                if (!string.Equals(firstName, secondName, StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(firstName, "CE", StringComparison.OrdinalIgnoreCase))
                    {
                        ce = UblCommon.ParseInteger(matches[0].Groups[2].Value, "CE");
                        block = UblCommon.ParseInteger(matches[1].Groups[2].Value, "Block");
                    }
                    else
                    {
                        ce = UblCommon.ParseInteger(matches[1].Groups[2].Value, "CE");
                        block = UblCommon.ParseInteger(matches[0].Groups[2].Value, "Block");
                    }
                    return;
                }
            }
            throw new UsedBlockValidationException("文件名需各含一个独立的 CE_编号 和 B_编号 字段");
        }

        internal static string[] FindSessionFiles(string rootDir, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(rootDir))
            {
                throw new UsedBlockValidationException("请选择要扫描 session 文件的文件夹。");
            }
            string root;
            try { root = TrimDirectoryEnd(Path.GetFullPath(rootDir)); }
            catch (Exception ex) { throw new UsedBlockValidationException("无法访问文件夹：" + ex.Message, ex); }
            if (!Directory.Exists(root))
            {
                throw new UsedBlockValidationException("文件夹不存在或无法访问：" + root);
            }

            List<string> found = new List<string>();
            Stack<string> pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                string dir = pending.Pop();
                try
                {
                    DirectoryInfo di = new DirectoryInfo(dir);
                    foreach (FileSystemInfo entry in di.EnumerateFileSystemInfos())
                    {
                        FileAttributes attrs;
                        try { attrs = entry.Attributes; }
                        catch (FileNotFoundException) { continue; }
                        bool isDir = (attrs & FileAttributes.Directory) != 0;
                        bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
                        if (isDir)
                        {
                            if (!isReparse) { pending.Push(entry.FullName); }
                        }
                        else if (!isReparse && entry.Name.StartsWith("session", StringComparison.OrdinalIgnoreCase) && entry.Name.EndsWith(".dat", StringComparison.OrdinalIgnoreCase))
                        {
                            found.Add(entry.FullName);
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (ex is OperationCanceledException) { throw; }
                    if (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "无法完整读取目录 {0}：{1}", dir, ex.Message), ex);
                    }
                    throw;
                }
            }
            found.Sort(StringComparer.OrdinalIgnoreCase);
            return found.ToArray();
        }

        internal static UsedBlockDataScan ScanDataSources(IEnumerable<string> paths, CancellationToken ct)
        {
            List<UsedBlockScanRequest> requests = new List<UsedBlockScanRequest>();
            if (paths != null)
            {
                foreach (string p in paths) { requests.Add(new UsedBlockScanRequest(p, null)); }
            }
            return ScanDataSourcesRequests(requests, ct);
        }

        internal static UsedBlockDataScan ScanDataSourcesRequests(List<UsedBlockScanRequest> requests, CancellationToken ct)
        {
            List<string> selected = new List<string>();
            HashSet<string> selectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, long> fallbackDies = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            if (requests != null)
            {
                foreach (UsedBlockScanRequest req in requests)
                {
                    ct.ThrowIfCancellationRequested();
                    string path = req != null ? req.Path : null;
                    if (string.IsNullOrEmpty(path))
                    {
                        throw new UsedBlockValidationException("测试数据目录路径为空。");
                    }
                    string full;
                    try
                    {
                        full = TrimDirectoryEnd(Path.GetFullPath(path));
                    }
                    catch (Exception ex)
                    {
                        throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "无法访问测试数据目录 {0}：{1}", path, ex.Message), ex);
                    }
                    if (File.Exists(full))
                    {
                        throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "请选择测试数据目录：{0}", path));
                    }
                    if (!Directory.Exists(full))
                    {
                        throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "无法访问测试数据目录 {0}：目录不存在或无法访问", path));
                    }
                    if (selectedSet.Add(full)) { selected.Add(full); }
                    if (req.FallbackDie.HasValue && !fallbackDies.ContainsKey(full))
                    {
                        fallbackDies[full] = req.FallbackDie.Value;
                    }
                }
            }
            if (selected.Count == 0)
            {
                throw new UsedBlockValidationException("请至少添加一个 session 文件、数据目录或 JSON 脚本。");
            }

            Dictionary<string, int> priority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < selected.Count; i++) { priority[selected[i]] = i; }

            List<string> roots = new List<string>();
            foreach (string path in selected)
            {
                bool hasAncestorSelected = false;
                string dir = Path.GetDirectoryName(path);
                while (!string.IsNullOrEmpty(dir))
                {
                    if (priority.ContainsKey(dir)) { hasAncestorSelected = true; break; }
                    string parent;
                    try { parent = Path.GetDirectoryName(dir); }
                    catch (Exception) { break; }
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) { break; }
                    dir = parent;
                }
                if (!hasAncestorSelected) { roots.Add(path); }
            }

            List<Dictionary<CeDieKey, HashSet<long>>> perSource = new List<Dictionary<CeDieKey, HashSet<long>>>();
            for (int i = 0; i < selected.Count; i++) { perSource.Add(new Dictionary<CeDieKey, HashSet<long>>()); }
            List<string> examples = new List<string>();
            long csvCount = 0, matchedCount = 0, sourceRecords = 0;

            foreach (string root in roots)
            {
                long rootMatches = matchedCount, rootCsvs = csvCount;
                string firstSkip = null;
                long? die = null;
                string walk = root;
                while (!string.IsNullOrEmpty(walk))
                {
                    string name = walk;
                    try { name = new DirectoryInfo(walk).Name; }
                    catch (Exception) { }
                    die = DieNumber(name, walk);
                    if (die.HasValue) { break; }
                    string parent;
                    try { parent = Path.GetDirectoryName(walk); }
                    catch (Exception) { break; }
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, walk, StringComparison.OrdinalIgnoreCase)) { break; }
                    walk = parent;
                }
                long fd;
                if (!die.HasValue && fallbackDies.TryGetValue(root, out fd)) { die = fd; }

                Stack<ScanFrame> pending = new Stack<ScanFrame>();
                pending.Push(new ScanFrame(root, die, priority[root]));
                while (pending.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    ScanFrame frame = pending.Pop();
                    Dictionary<CeDieKey, HashSet<long>> blocksInSource = perSource[frame.Owner];
                    try
                    {
                        DirectoryInfo directoryInfo = new DirectoryInfo(frame.Directory);
                        foreach (FileSystemInfo entry in directoryInfo.EnumerateFileSystemInfos())
                        {
                            ct.ThrowIfCancellationRequested();
                            FileAttributes attrs;
                            try { attrs = entry.Attributes; }
                            catch (FileNotFoundException) { continue; }
                            catch (DirectoryNotFoundException) { continue; }
                            bool isDir = (attrs & FileAttributes.Directory) != 0;
                            bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
                            if (isDir)
                            {
                                if (isReparse) { continue; }
                                string childPath = TrimDirectoryEnd(entry.FullName);
                                long? childDie = DieNumber(entry.Name, childPath);
                                int childOwner = frame.Owner;
                                int po;
                                if (priority.TryGetValue(childPath, out po) && po < childOwner) { childOwner = po; }
                                pending.Push(new ScanFrame(childPath, childDie.HasValue ? childDie : frame.Die, childOwner));
                            }
                            else if (!isReparse && entry.Name.ToLowerInvariant().EndsWith(".csv", StringComparison.Ordinal))
                            {
                                csvCount++;
                                long ce, block;
                                try
                                {
                                    if (!frame.Die.HasValue) { throw new UsedBlockValidationException("上级目录中缺少 Die_编号，且未提供 Die 信息"); }
                                    string fileName = entry.Name;
                                    ParseCeBlock(fileName.Substring(0, fileName.Length - 4), out ce, out block);
                                }
                                catch (UsedBlockValidationException vex)
                                {
                                    string example = entry.FullName + "（" + vex.Message + "）";
                                    if (firstSkip == null) { firstSkip = example; }
                                    if (examples.Count < ExampleLimit) { examples.Add(example); }
                                    continue;
                                }
                                HashSet<long> targetSet;
                                CeDieKey key = new CeDieKey(ce, frame.Die.Value);
                                if (!blocksInSource.TryGetValue(key, out targetSet))
                                {
                                    targetSet = new HashSet<long>();
                                    blocksInSource[key] = targetSet;
                                }
                                if (targetSet.Add(block)) { UblCommon.CheckBatchSize(++sourceRecords); }
                                matchedCount++;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (ex is UsedBlockValidationException || ex is OperationCanceledException) { throw; }
                        if (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
                        {
                            throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "无法完整读取目录 {0}：{1}", frame.Directory, ex.Message), ex);
                        }
                        throw;
                    }
                }
                if (matchedCount == rootMatches)
                {
                    string detail = firstSkip != null ? "，例如 " + firstSkip : string.Empty;
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture,
                        "目录 {0} 中有 {1} 个 CSV，未找到可提取 Die、CE、Block 的文件{2}。请确认选的是含测试结果 CSV 的 session 目录。", root, csvCount - rootCsvs, detail));
                }
            }

            Dictionary<string, Dictionary<CeDieKey, HashSet<long>>> sourceTargets =
                new Dictionary<string, Dictionary<CeDieKey, HashSet<long>>>(StringComparer.Ordinal);
            Dictionary<CeDieKey, HashSet<long>> targets = new Dictionary<CeDieKey, HashSet<long>>();
            for (int i = 0; i < selected.Count; i++)
            {
                sourceTargets[selected[i]] = perSource[i];
                foreach (KeyValuePair<CeDieKey, HashSet<long>> kv in perSource[i])
                {
                    HashSet<long> unionSet;
                    if (!targets.TryGetValue(kv.Key, out unionSet))
                    {
                        unionSet = new HashSet<long>();
                        targets[kv.Key] = unionSet;
                    }
                    unionSet.UnionWith(kv.Value);
                }
            }

            return new UsedBlockDataScan
            {
                Paths = new List<string>(roots),
                SourcePaths = new List<string>(selected),
                Targets = targets,
                SourceTargets = sourceTargets,
                FallbackDies = fallbackDies,
                CsvCount = csvCount,
                MatchedCount = matchedCount,
                SkippedExamples = examples
            };
        }
    }
}
