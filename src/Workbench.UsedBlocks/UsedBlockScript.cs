using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace Workbench.UsedBlocks
{
    public sealed class UsedBlockCase
    {
        public string Name { get; private set; }
        public long[] Ces { get; private set; }
        public HashSet<long> Blocks { get; private set; }

        public UsedBlockCase(string name, long[] ces, HashSet<long> blocks)
        {
            Name = name;
            Ces = ces;
            Blocks = blocks;
        }
    }

    public sealed class UsedBlockIgnoredItem
    {
        public string Name { get; private set; }
        public string Reason { get; private set; }

        public UsedBlockIgnoredItem(string name, string reason)
        {
            Name = name;
            Reason = reason;
        }
    }

    public sealed class UsedBlockScript
    {
        public List<UsedBlockCase> Cases { get; private set; }
        public List<UsedBlockIgnoredItem> Ignored { get; private set; }

        public UsedBlockScript(List<UsedBlockCase> cases, List<UsedBlockIgnoredItem> ignored)
        {
            Cases = cases ?? new List<UsedBlockCase>();
            Ignored = ignored ?? new List<UsedBlockIgnoredItem>();
        }

        public Dictionary<long, HashSet<long>> ByCe()
        {
            return ByCe(CancellationToken.None);
        }

        internal Dictionary<long, HashSet<long>> ByCe(CancellationToken ct)
        {
            Dictionary<long, HashSet<long>> result = new Dictionary<long, HashSet<long>>();
            long indexed = 0;
            foreach (UsedBlockCase item in Cases)
            {
                foreach (long ce in item.Ces)
                {
                    ct.ThrowIfCancellationRequested();
                    HashSet<long> set;
                    if (!result.TryGetValue(ce, out set))
                    {
                        set = new HashSet<long>();
                        result[ce] = set;
                    }
                    int previous = set.Count;
                    set.UnionWith(item.Blocks);
                    indexed += set.Count - previous;
                    UblCommon.CheckBatchSize(indexed);
                }
            }
            return result;
        }
    }

    public sealed class UsedBlockScriptEntry
    {
        public string Path { get; private set; }
        public string DieText { get; private set; }

        public UsedBlockScriptEntry(string path, string dieText)
        {
            Path = path;
            DieText = dieText;
        }
    }

    public sealed class UsedBlockScriptJob
    {
        public UsedBlockScript Script { get; private set; }
        public List<long> Dies { get; private set; }
        public string Path { get; private set; }
        public string Sha256 { get; private set; }
        public string Label { get { return string.IsNullOrEmpty(Path) ? "未命名脚本" : System.IO.Path.GetFileName(Path); } }

        public UsedBlockScriptJob(UsedBlockScript script, IEnumerable<long> dies, string path, string sha256)
        {
            Script = script;
            Dies = dies != null ? new List<long>(dies) : new List<long>();
            Dies.Sort();
            List<long> dedup = new List<long>();
            foreach (long d in Dies) { if (dedup.Count == 0 || dedup[dedup.Count - 1] != d) { dedup.Add(d); } }
            Dies = dedup;
            Path = path ?? string.Empty;
            Sha256 = sha256 ?? string.Empty;
        }
    }

    internal static class UsedBlockScriptReader
    {
        internal static UsedBlockScript ReadScript(byte[] raw, CancellationToken ct = default(CancellationToken))
        {
            object parsed;
            try
            {
                parsed = StrictJsonParser.ParseUtf8(raw, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (UsedBlockValidationException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new UsedBlockValidationException("JSON 无法读取，请保存为 UTF-8 并检查语法：" + ex.Message, ex);
            }

            JsonObject root = parsed as JsonObject;
            if (root == null)
            {
                throw new UsedBlockValidationException("JSON 最外层必须是对象。");
            }
            object rootValue;
            JsonObject container;
            if (root.TryGetValue("root", out rootValue)) { container = rootValue as JsonObject; }
            else { container = root; }
            if (container == null)
            {
                throw new UsedBlockValidationException("JSON 的 root 必须是包含各 case 的对象。");
            }

            List<UsedBlockCase> cases = new List<UsedBlockCase>();
            List<UsedBlockIgnoredItem> ignored = new List<UsedBlockIgnoredItem>();
            long expandedCount = 0;
            for (int i = 0; i < container.Keys.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                string name = container.Keys[i];
                JsonObject entry = container.Values[i] as JsonObject;
                if (entry == null)
                {
                    ignored.Add(new UsedBlockIgnoredItem(name, "不是 case 对象"));
                    continue;
                }
                List<string> missing = new List<string>();
                if (!entry.ContainsKey("CE")) { missing.Add("CE"); }
                if (!entry.ContainsKey("specifiedblock")) { missing.Add("specifiedblock"); }
                if (missing.Count > 0)
                {
                    ignored.Add(new UsedBlockIgnoredItem(name, "缺少 " + string.Join(" / ", missing.ToArray())));
                    continue;
                }
                object ceObj = entry["CE"];
                object blockObj = entry["specifiedblock"];
                List<object> ces = ceObj as List<object>;
                List<object> blocks = blockObj as List<object>;
                if (ces == null || ces.Count == 0)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "case {0}：CE 必须是非空数组，例如 [0, 1]。", name));
                }
                if (blocks == null)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "case {0}：specifiedblock 必须是数组。", name));
                }
                if (blocks.Count == 0)
                {
                    ignored.Add(new UsedBlockIgnoredItem(name, "specifiedblock 为空数组（非固定选块），已跳过；需要时可用 session 或目录 CSV 精确统计"));
                    continue;
                }
                HashSet<long> ceSet = new HashSet<long>();
                foreach (object v in ces) { ceSet.Add(UblCommon.ParseInteger(v, string.Format(CultureInfo.InvariantCulture, "case {0} / CE", name))); }
                List<long> ceList = new List<long>(ceSet);
                ceList.Sort();

                HashSet<long> expanded = new HashSet<long>();
                for (int j = 0; j < blocks.Count; j++)
                {
                    ct.ThrowIfCancellationRequested();
                    string label = string.Format(CultureInfo.InvariantCulture, "case {0} / specifiedblock 第 {1} 项", name, j + 1);
                    foreach (long b in UblCommon.ExpandToken(blocks[j], label)) { expanded.Add(b); }
                    if (expanded.Count > UblCommon.MaxItems)
                    {
                        throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "case {0}：block 总数过多，请检查范围。", name));
                    }
                }
                expandedCount += expanded.Count;
                UblCommon.CheckBatchSize(expandedCount);
                cases.Add(new UsedBlockCase(name, ceList.ToArray(), expanded));
            }
            if (cases.Count == 0)
            {
                throw new UsedBlockValidationException("没有找到带非空 specifiedblock 的有效 case（空数组属于非固定选块，未按全部 Block 推断）。若统计实测用过的 Block，请直接添加 session 文件或测试目录。");
            }
            return new UsedBlockScript(cases, ignored);
        }
    }
}
