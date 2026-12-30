using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using Workbench.Core.Contracts;

namespace Workbench.Core.UsedBlocks
{
    public sealed class UsedBlockDataScan
    {
        public List<string> Paths { get; internal set; } = new List<string>();
        public List<string> SourcePaths { get; internal set; } = new List<string>();
        public Dictionary<CeDieKey, HashSet<long>> Targets { get; internal set; } = new Dictionary<CeDieKey, HashSet<long>>();
        public Dictionary<string, Dictionary<CeDieKey, HashSet<long>>> SourceTargets { get; internal set; } = new Dictionary<string, Dictionary<CeDieKey, HashSet<long>>>(StringComparer.Ordinal);
        public long CsvCount { get; internal set; }
        public long MatchedCount { get; internal set; }
        public List<string> SkippedExamples { get; internal set; } = new List<string>();

        public long SkippedCount => CsvCount - MatchedCount;
    }

    internal static class UsedBlockDataScanner
    {
        private static readonly Regex DieRegex = new Regex("^Die_([0-9]+)(?=\\s|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex FieldRegex = new Regex("(?<!\\S)(CE|B)_(\\S*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private const int ExampleLimit = 10;

        private readonly struct ScanFrame
        {
            internal readonly string Root;
            internal readonly string Directory;
            internal readonly long? Die;
            internal readonly int Owner;

            internal ScanFrame(string root, string directory, long? die, int owner)
            {
                Root = root;
                Directory = directory;
                Die = die;
                Owner = owner;
            }
        }

        private static string TrimDirectoryEnd(string path)
        {
            string root = Path.GetPathRoot(path) ?? string.Empty;
            string full = path;
            while (full.Length > root.Length && (full.EndsWith("\\", StringComparison.Ordinal) || full.EndsWith("/", StringComparison.Ordinal)))
            {
                full = full.Substring(0, full.Length - 1);
            }
            return full;
        }

        private static bool IsWithinValidatedRoot(string root, string candidate)
        {
            string normalizedRoot = TrimDirectoryEnd(root);
            string normalizedCandidate = TrimDirectoryEnd(candidate);
            if (string.Equals(normalizedRoot, normalizedCandidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            string prefix = normalizedRoot.EndsWith("\\", StringComparison.Ordinal) || normalizedRoot.EndsWith("/", StringComparison.Ordinal)
                ? normalizedRoot
                : normalizedRoot + Path.DirectorySeparatorChar;
            return normalizedCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        private static void ValidateNoReparseAncestors(string fullPath, string displayPath, bool requireDirectory)
        {
            string normalized = TrimDirectoryEnd(fullPath);
            string pathRoot = Path.GetPathRoot(normalized) ?? string.Empty;
            List<string> chain = new List<string>();
            string? current = normalized;
            while (!string.IsNullOrEmpty(current))
            {
                chain.Add(current);
                if (!string.IsNullOrEmpty(pathRoot) && string.Equals(current, pathRoot, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                string? parent;
                try { parent = Path.GetDirectoryName(current); }
                catch (Exception ex)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "无法访问测试数据目录 {0}：{1}", displayPath, ex.Message), ex);
                }
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                current = parent;
            }

            for (int i = chain.Count - 1; i >= 0; i--)
            {
                string component = chain[i];
                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(component);
                }
                catch (Exception ex) when (ex is FileNotFoundException || ex is DirectoryNotFoundException)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "无法访问测试数据目录 {0}：目录不存在或无法访问", displayPath), ex);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException || ex is ArgumentException || ex is NotSupportedException)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "无法访问测试数据目录 {0}：{1}", displayPath, ex.Message), ex);
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "测试数据目录不能是或位于重解析点路径下：{0}（命中：{1}）", displayPath, component));
                }
                if (requireDirectory && i == 0 && (attrs & FileAttributes.Directory) == 0)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "请选择测试数据目录：{0}", displayPath));
                }
            }
        }

        private static bool TryValidateNonReparseDescendant(string validatedRoot, string fullPath, bool expectedDirectory, out string normalizedPath)
        {
            normalizedPath = TrimDirectoryEnd(Path.GetFullPath(fullPath));
            if (!IsWithinValidatedRoot(validatedRoot, normalizedPath))
            {
                throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "扫描路径越出已验证目录范围：{0}", normalizedPath));
            }
            FileAttributes freshAttrs;
            try
            {
                freshAttrs = File.GetAttributes(normalizedPath);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "无法完整读取路径 {0}：{1}", normalizedPath, ex.Message), ex);
            }
            if ((freshAttrs & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
            bool actualDirectory = (freshAttrs & FileAttributes.Directory) != 0;
            return actualDirectory == expectedDirectory;
        }

        private static long? DieNumber(string? directoryName, string fullPathForMessage)
        {
            Match m = DieRegex.Match(directoryName ?? string.Empty);
            if (!m.Success) { return null; }
            return UblCommon.ParseInteger(m.Groups[1].Value, string.Format(CultureInfo.InvariantCulture, "目录 {0} 的 Die", fullPathForMessage));
        }

        private static void ParseCeBlock(string? stem, out long ce, out long block)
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

        internal static UsedBlockDataScan ScanDataSources(IEnumerable<string>? paths, CancellationToken ct)
        {
            List<string> selected = new List<string>();
            HashSet<string> selectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (paths != null)
            {
                foreach (string path in paths)
                {
                    ct.ThrowIfCancellationRequested();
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
                    ValidateNoReparseAncestors(full, path, requireDirectory: true);
                    if (selectedSet.Add(full)) { selected.Add(full); }
                }
            }
            if (selected.Count == 0)
            {
                throw new UsedBlockValidationException("请至少添加一个测试数据目录。");
            }

            Dictionary<string, int> priority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < selected.Count; i++) { priority[selected[i]] = i; }

            List<string> roots = new List<string>();
            foreach (string path in selected)
            {
                bool hasAncestorSelected = false;
                string? dir = Path.GetDirectoryName(path);
                while (!string.IsNullOrEmpty(dir))
                {
                    if (priority.ContainsKey(dir)) { hasAncestorSelected = true; break; }
                    string? parent;
                    try { parent = Path.GetDirectoryName(dir); }
                    catch (Exception) { break; }
                    if (string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) { break; }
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
                string? firstSkip = null;
                long? die = null;
                string? walk = root;
                while (!string.IsNullOrEmpty(walk))
                {
                    string name = walk;
                    try { name = new DirectoryInfo(walk).Name; }
                    catch (Exception) { }
                    die = DieNumber(name, walk);
                    if (die.HasValue) { break; }
                    string? parent;
                    try { parent = Path.GetDirectoryName(walk); }
                    catch (Exception) { break; }
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, walk, StringComparison.OrdinalIgnoreCase)) { break; }
                    walk = parent;
                }

                Stack<ScanFrame> pending = new Stack<ScanFrame>();
                pending.Push(new ScanFrame(root, root, die, priority[root]));
                while (pending.Count > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    ScanFrame frame = pending.Pop();
                    if (!IsWithinValidatedRoot(frame.Root, frame.Directory))
                    {
                        throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "扫描路径越出已验证目录范围：{0}", frame.Directory));
                    }
                    ValidateNoReparseAncestors(frame.Directory, frame.Directory, requireDirectory: true);
                    Dictionary<CeDieKey, HashSet<long>> blocksInSource = perSource[frame.Owner];
                    try
                    {
                        DirectoryInfo directoryInfo = new DirectoryInfo(frame.Directory);
                        foreach (FileSystemInfo entry in directoryInfo.EnumerateFileSystemInfos())
                        {
                            ct.ThrowIfCancellationRequested();
                            FileAttributes attrs = entry.Attributes;
                            bool isDir = (attrs & FileAttributes.Directory) != 0;
                            bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
                            if (isDir)
                            {
                                if (isReparse) { continue; }
                                if (!TryValidateNonReparseDescendant(frame.Root, entry.FullName, expectedDirectory: true, out string childPath))
                                {
                                    continue;
                                }
                                long? childDie = DieNumber(entry.Name, childPath);
                                int childOwner = frame.Owner;
                                if (priority.TryGetValue(childPath, out int po) && po < childOwner) { childOwner = po; }
                                pending.Push(new ScanFrame(frame.Root, childPath, childDie.HasValue ? childDie : frame.Die, childOwner));
                            }
                            else if (!isReparse && entry.Name.ToLowerInvariant().EndsWith(".csv", StringComparison.Ordinal))
                            {
                                if (!TryValidateNonReparseDescendant(frame.Root, entry.FullName, expectedDirectory: false, out string filePath))
                                {
                                    continue;
                                }
                                csvCount++;
                                long ce, block;
                                try
                                {
                                    if (!frame.Die.HasValue) { throw new UsedBlockValidationException("上级目录中缺少 Die_编号"); }
                                    string fileName = entry.Name;
                                    ParseCeBlock(fileName.Substring(0, fileName.Length - 4), out ce, out block);
                                }
                                catch (UsedBlockValidationException vex)
                                {
                                    string example = filePath + "（" + vex.Message + "）";
                                    if (firstSkip == null) { firstSkip = example; }
                                    if (examples.Count < ExampleLimit) { examples.Add(example); }
                                    continue;
                                }
                                CeDieKey key = new CeDieKey(ce, frame.Die.Value);
                                if (!blocksInSource.TryGetValue(key, out HashSet<long>? targetSet))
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
                        "目录 {0} 中有 {1} 个 CSV，未找到可提取 Die、CE、Block 的文件{2}。", root, csvCount - rootCsvs, detail));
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
                    if (!targets.TryGetValue(kv.Key, out HashSet<long>? unionSet))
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
                CsvCount = csvCount,
                MatchedCount = matchedCount,
                SkippedExamples = examples
            };
        }
    }
}
