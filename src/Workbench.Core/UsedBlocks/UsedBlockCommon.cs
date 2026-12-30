using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using Workbench.Core.Contracts;

namespace Workbench.Core.UsedBlocks
{
    public sealed class CeDieKey : IEquatable<CeDieKey>, IComparable<CeDieKey>
    {
        public long Ce { get; }
        public long Die { get; }

        public CeDieKey(long ce, long die)
        {
            Ce = ce;
            Die = die;
        }

        public bool Equals(CeDieKey? other)
        {
            return other != null && other.Ce == Ce && other.Die == Die;
        }

        public override bool Equals(object? obj)
        {
            return Equals(obj as CeDieKey);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return (Ce.GetHashCode() * 397) ^ Die.GetHashCode();
            }
        }

        public int CompareTo(CeDieKey? other)
        {
            if (other == null) { return 1; }
            int c = Ce.CompareTo(other.Ce);
            return c != 0 ? c : Die.CompareTo(other.Die);
        }

        public override string ToString()
        {
            return "CE" + Ce.ToString(CultureInfo.InvariantCulture) + "/" + Die.ToString(CultureInfo.InvariantCulture);
        }
    }

    public sealed class OrderedMap<TKey, TValue> where TKey : notnull
    {
        private readonly Dictionary<TKey, int> _index;
        private readonly List<KeyValuePair<TKey, TValue>> _items;

        public OrderedMap()
            : this(EqualityComparer<TKey>.Default)
        {
        }

        public OrderedMap(IEqualityComparer<TKey> comparer)
        {
            _index = new Dictionary<TKey, int>(comparer);
            _items = new List<KeyValuePair<TKey, TValue>>();
        }

        public int Count => _items.Count;

        public List<KeyValuePair<TKey, TValue>> Items => _items;

        public bool ContainsKey(TKey key)
        {
            return _index.ContainsKey(key);
        }

        public bool TryGetValue(TKey key, out TValue value)
        {
            if (_index.TryGetValue(key, out int idx))
            {
                value = _items[idx].Value;
                return true;
            }
            value = default!;
            return false;
        }

        public TValue this[TKey key]
        {
            get
            {
                if (!_index.TryGetValue(key, out int idx)) { throw new KeyNotFoundException(); }
                return _items[idx].Value;
            }
            set
            {
                if (_index.TryGetValue(key, out int idx))
                {
                    _items[idx] = new KeyValuePair<TKey, TValue>(key, value);
                }
                else
                {
                    _index[key] = _items.Count;
                    _items.Add(new KeyValuePair<TKey, TValue>(key, value));
                }
            }
        }

        public bool Remove(TKey key)
        {
            if (!_index.TryGetValue(key, out int idx)) { return false; }
            _index.Remove(key);
            _items.RemoveAt(idx);
            for (int i = idx; i < _items.Count; i++)
            {
                _index[_items[i].Key] = i;
            }
            return true;
        }
    }

    internal static class UblCommon
    {
        internal const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        internal const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        internal const string PkgRelNs = "http://schemas.openxmlformats.org/package/2006/relationships";
        internal const string CustomNs = "http://schemas.openxmlformats.org/officeDocument/2006/custom-properties";
        internal const string VtNs = "http://schemas.openxmlformats.org/officeDocument/2006/docPropsVTypes";
        internal const string ContentNs = "http://schemas.openxmlformats.org/package/2006/content-types";
        internal const string StyleProperty = "UsedBlockList.HighlightStyles.v1";
        internal const string ColorProperty = "UsedBlockList.LastColor.v1";
        internal const long MaxFileBytes = 64L * 1024L * 1024L;
        internal const long MaxUnpackedBytes = 256L * 1024L * 1024L;
        internal const int MaxItems = 1000000;
        internal const long MaxInteger = 9007199254740991L;
        internal const int MaxExcelDataRows = 1048575;

        // 将单列 Excel 上限同时作为整批预算，限制分配规模。
        internal static void CheckBatchSize(long count)
        {
            if (count > MaxExcelDataRows)
            {
                throw new UsedBlockValidationException("本批 Block 记录超过 1,048,575 条，请减少范围或按 CE / Die 分批处理。");
            }
        }

        internal static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly BigInteger MaxIntegerBig = new BigInteger(MaxInteger);
        private static readonly Regex AsciiDigitsRegex = new Regex("^[0-9]+$", RegexOptions.CultureInvariant);
        private static readonly Regex RangeTokenRegex = new Regex("^([0-9]+)\\s*-\\s*([0-9]+)$", RegexOptions.CultureInvariant);
        private static readonly Regex PositionRegex = new Regex("^([A-Z]+)([1-9][0-9]*)$", RegexOptions.CultureInvariant);

        internal static string Format(string format, params object?[] args)
        {
            return string.Format(Inv, format, args);
        }

        public static long ParseInteger(object? value, string label)
        {
            if (value is bool)
            {
                throw new UsedBlockValidationException(Format("{0}：布尔值不能作为编号。", label));
            }
            BigInteger n;
            if (value is BigInteger big)
            {
                n = big;
            }
            else if (value is string str)
            {
                string s = str.Trim();
                if (!AsciiDigitsRegex.IsMatch(s))
                {
                    throw new UsedBlockValidationException(Format("{0}：应为非负整数，实际为 '{1}'。", label, Preview(value)));
                }
                if (!BigInteger.TryParse(s, NumberStyles.None, Inv, out n))
                {
                    throw new UsedBlockValidationException(Format("{0}：编号超出支持的非负整数范围。", label));
                }
            }
            else
            {
                throw new UsedBlockValidationException(Format("{0}：应为非负整数，实际为 '{1}'。", label, Preview(value)));
            }
            if (n < 0 || n > MaxIntegerBig)
            {
                throw new UsedBlockValidationException(Format("{0}：编号超出支持的非负整数范围。", label));
            }
            return (long)n;
        }

        private static string Preview(object? value)
        {
            string s = value == null ? "None" : (Convert.ToString(value, Inv) ?? "None");
            s = s.Replace("'", "\\'");
            return s.Length > 80 ? s.Substring(0, 80) : s;
        }

        internal static HashSet<long> ExpandToken(object? value, string label)
        {
            if (value is BigInteger)
            {
                return new HashSet<long> { ParseInteger(value, label) };
            }
            if (value is not string s)
            {
                throw new UsedBlockValidationException(Format("{0}：只支持整数或形如 616-619 的字符串。", label));
            }
            string token = s.Trim();
            Match m = RangeTokenRegex.Match(token);
            if (m.Success)
            {
                long first = ParseInteger(m.Groups[1].Value, label);
                long last = ParseInteger(m.Groups[2].Value, label);
                if (first > last)
                {
                    throw new UsedBlockValidationException(Format("{0}：范围 '{1}' 起点大于终点。", label, token));
                }
                if (last - first + 1 > MaxItems)
                {
                    throw new UsedBlockValidationException(Format("{0}：单个范围超过 1,000,000 个编号，请检查输入。", label));
                }
                HashSet<long> range = new HashSet<long>();
                for (long i = first; i <= last; i++) { range.Add(i); }
                return range;
            }
            return new HashSet<long> { ParseInteger(token, label) };
        }

        internal static long[] ParseDies(string? text)
        {
            string normalized = (text ?? string.Empty).Trim().Replace("，", ",").Replace("；", ",").Replace(";", ",");
            if (normalized.Length == 0)
            {
                throw new UsedBlockValidationException("请输入 Die 编号，例如 1-4,8,12-16。");
            }
            normalized = Regex.Replace(normalized, "\\s*-\\s*", "-", RegexOptions.CultureInvariant);
            if (Regex.IsMatch(normalized, "(^,|,$|,\\s*,)", RegexOptions.CultureInvariant))
            {
                throw new UsedBlockValidationException("Die 范围存在空项，请删除多余的逗号。");
            }
            HashSet<long> values = new HashSet<long>();
            string[] tokens = Regex.Split(normalized, "[,\\s]+", RegexOptions.CultureInvariant);
            foreach (string token in tokens)
            {
                if (token.Length == 0) { continue; }
                foreach (long v in ExpandToken(token, "Die 范围")) { values.Add(v); }
                if (values.Count > 16384)
                {
                    throw new UsedBlockValidationException("选择的 Die 超过 Excel 的列数限制，请缩小范围。");
                }
            }
            List<long> sorted = new List<long>(values);
            sorted.Sort();
            return sorted.ToArray();
        }

        internal static string Compact(IEnumerable<long>? values)
        {
            if (values == null) { return "—"; }
            List<long> ordered = new List<long>(values);
            if (ordered.Count == 0) { return "—"; }
            ordered.Sort();
            List<string> parts = new List<string>();
            long first = ordered[0], last = ordered[0];
            for (int i = 1; i < ordered.Count; i++)
            {
                long n = ordered[i];
                if (n == last) { continue; }
                if (n == last + 1)
                {
                    last = n;
                }
                else
                {
                    parts.Add(first == last ? first.ToString(Inv) : Format("{0}-{1}", first, last));
                    first = last = n;
                }
            }
            parts.Add(first == last ? first.ToString(Inv) : Format("{0}-{1}", first, last));
            return string.Join(", ", parts.ToArray());
        }

        internal static int ColumnNumber(string letters)
        {
            int n = 0;
            foreach (char ch in letters)
            {
                n = n * 26 + (ch - 'A') + 1;
                if (n > 16384) { return n; }
            }
            return n;
        }

        internal static string ColumnName(int n)
        {
            StringBuilder sb = new StringBuilder();
            while (n > 0)
            {
                n = Math.DivRem(n - 1, 26, out int mod);
                sb.Insert(0, (char)('A' + mod));
            }
            return sb.ToString();
        }

        internal static void Position(string? address, out int col, out int row)
        {
            Match m = PositionRegex.Match(address ?? string.Empty);
            if (!m.Success)
            {
                throw new UsedBlockValidationException(Format("Excel 单元格地址无效：'{0}'。", address));
            }
            long c = 0;
            string letters = m.Groups[1].Value;
            foreach (char ch in letters)
            {
                c = c * 26 + (ch - 'A') + 1;
                if (c > 16384) { break; }
            }
            if (!long.TryParse(m.Groups[2].Value, NumberStyles.None, Inv, out long r) || c > 16384 || r > 1048576)
            {
                throw new UsedBlockValidationException(Format("Excel 单元格 {0} 超出工作表范围。", address));
            }
            col = (int)c;
            row = (int)r;
        }

        private static bool HasControlChar(string value)
        {
            foreach (char ch in value)
            {
                if (ch < 0x20 || ch == 0x7F) { return true; }
            }
            return false;
        }

        private static void ValidateTargetSyntax(string candidate)
        {
            if (HasControlChar(candidate) ||
                candidate.StartsWith("//", StringComparison.Ordinal) ||
                candidate.IndexOf(':') >= 0 ||
                candidate.IndexOf('\\') >= 0)
            {
                throw new UsedBlockValidationException("Excel 包含不支持的外部部件路径。");
            }
        }

        internal static string PartPath(string? source, string? target)
        {
            source = source ?? string.Empty;
            target = target ?? string.Empty;
            ValidateTargetSyntax(target);
            string unescapedTarget;
            try
            {
                unescapedTarget = Uri.UnescapeDataString(target);
            }
            catch (UriFormatException ex)
            {
                throw new UsedBlockValidationException("Excel 包含不支持的外部部件路径。", ex);
            }
            ValidateTargetSyntax(unescapedTarget);

            string combined;
            if (target.StartsWith("/", StringComparison.Ordinal))
            {
                combined = target.TrimStart('/');
            }
            else
            {
                int slash = source.LastIndexOf('/');
                string dir = slash >= 0 ? source.Substring(0, slash) : string.Empty;
                combined = dir.Length > 0 ? dir + "/" + target : target;
            }
            string[] parts = combined.Split('/');
            List<string> stack = new List<string>();
            foreach (string part in parts)
            {
                if (part.Length == 0 || part == ".") { continue; }
                string unescapedPart;
                try { unescapedPart = Uri.UnescapeDataString(part); }
                catch (UriFormatException ex) { throw new UsedBlockValidationException("Excel 包含不支持的外部部件路径。", ex); }
                if (unescapedPart == "..")
                {
                    if (stack.Count > 0 && stack[stack.Count - 1] != "..") { stack.RemoveAt(stack.Count - 1); }
                    else { stack.Add(".."); }
                }
                else
                {
                    stack.Add(part);
                }
            }
            string path = string.Join("/", stack.ToArray());
            if (path.StartsWith("../", StringComparison.Ordinal) || path == ".." ||
                path.IndexOf(':') >= 0 || path.IndexOf('\\') >= 0 || HasControlChar(path))
            {
                throw new UsedBlockValidationException("Excel 包含不支持的外部部件路径。");
            }
            return path;
        }

        internal static byte[] ReadFileChecked(string? path, string extension, CancellationToken ct)
        {
            FileInfo? info = null;
            try
            {
                if (!string.IsNullOrEmpty(path)) { info = new FileInfo(path); }
            }
            catch (Exception) { info = null; }
            if (info == null || !info.Exists)
            {
                throw new UsedBlockValidationException(Format("请选择存在的 {0} 文件。", extension));
            }
            if (!string.Equals(info.Extension, extension, StringComparison.OrdinalIgnoreCase))
            {
                throw new UsedBlockValidationException(Format("请选择 {0} 格式的文件。", extension));
            }
            if (info.Length > MaxFileBytes)
            {
                throw new UsedBlockValidationException(Format("文件 {0} 超过 64 MiB，请使用更小的输入文件。", info.Name));
            }
            try
            {
                using (FileStream fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    return ReadAllBytes(fs, ct);
                }
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException || ex is OutOfMemoryException) { throw; }
                throw new UsedBlockValidationException(Format("无法读取 {0}：{1}", info.Name, ex.Message), ex);
            }
        }

        private static byte[] ReadAllBytes(Stream stream, CancellationToken ct)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buffer = new byte[65536];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    ms.Write(buffer, 0, read);
                }
                return ms.ToArray();
            }
        }

        internal static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) { sb.Append(b.ToString("x2", Inv)); }
                return sb.ToString();
            }
        }

        internal static string Sha256File(string path, CancellationToken ct)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (SHA256 sha = SHA256.Create())
            {
                byte[] buffer = new byte[65536];
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    sha.TransformBlock(buffer, 0, read, null, 0);
                }
                sha.TransformFinalBlock(buffer, 0, 0);
                byte[] hash = sha.Hash ?? Array.Empty<byte>();
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) { sb.Append(b.ToString("x2", Inv)); }
                return sb.ToString();
            }
        }

        internal static bool HashSetEqual<T>(HashSet<T> a, HashSet<T> b)
        {
            return a.Count == b.Count && a.SetEquals(b);
        }

        internal static bool TargetDictEqual(Dictionary<CeDieKey, HashSet<long>> a, Dictionary<CeDieKey, HashSet<long>> b)
        {
            if (a.Count != b.Count) { return false; }
            foreach (KeyValuePair<CeDieKey, HashSet<long>> kv in a)
            {
                if (!b.TryGetValue(kv.Key, out HashSet<long>? other)) { return false; }
                if (!kv.Value.SetEquals(other)) { return false; }
            }
            return true;
        }

        internal static bool SourceDictEqual(Dictionary<string, Dictionary<CeDieKey, HashSet<long>>> a,
            Dictionary<string, Dictionary<CeDieKey, HashSet<long>>> b)
        {
            if (a.Count != b.Count) { return false; }
            foreach (KeyValuePair<string, Dictionary<CeDieKey, HashSet<long>>> kv in a)
            {
                if (!b.TryGetValue(kv.Key, out Dictionary<CeDieKey, HashSet<long>>? other)) { return false; }
                if (!TargetDictEqual(kv.Value, other)) { return false; }
            }
            return true;
        }
    }

    internal static class UblXml
    {
        internal static XmlDocument Load(byte[] data)
        {
            if (ContainsAsciiIgnoreCase(data, "<!DOCTYPE") || ContainsAsciiIgnoreCase(data, "<!ENTITY"))
            {
                throw new UsedBlockValidationException("Excel 中包含不支持的 XML 实体定义。");
            }
            try
            {
                XmlReaderSettings settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    IgnoreComments = true,
                    IgnoreWhitespace = false
                };
                XmlDocument doc = new XmlDocument
                {
                    PreserveWhitespace = false
                };
                using (MemoryStream ms = new MemoryStream(data, false))
                using (XmlReader reader = XmlReader.Create(ms, settings))
                {
                    doc.Load(reader);
                }
                return doc;
            }
            catch (XmlException ex)
            {
                throw new UsedBlockValidationException("Excel 内部 XML 损坏：" + ex.Message, ex);
            }
        }

        internal static byte[] Serialize(XmlDocument doc)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                XmlWriterSettings settings = new XmlWriterSettings
                {
                    Encoding = new UTF8Encoding(false),
                    Indent = false,
                    OmitXmlDeclaration = false,
                    NewLineHandling = NewLineHandling.None
                };
                using (XmlWriter writer = XmlWriter.Create(ms, settings))
                {
                    doc.Save(writer);
                }
                return ms.ToArray();
            }
        }

        private static bool ContainsAsciiIgnoreCase(byte[]? data, string needle)
        {
            if (data == null || data.Length < needle.Length) { return false; }
            for (int i = 0; i <= data.Length - needle.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    int b = data[i + j];
                    if (b >= 'a' && b <= 'z') { b -= 32; }
                    char c = needle[j];
                    if (c >= 'a' && c <= 'z') { c = (char)(c - 32); }
                    if (b != c) { match = false; break; }
                }
                if (match) { return true; }
            }
            return false;
        }

        internal static List<XmlElement> Children(XmlNode? node)
        {
            List<XmlElement> list = new List<XmlElement>();
            if (node == null) { return list; }
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child is XmlElement el) { list.Add(el); }
            }
            return list;
        }

        internal static XmlElement? FirstChild(XmlNode? node, string localName)
        {
            if (node == null) { return null; }
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child is XmlElement el && el.LocalName == localName) { return el; }
            }
            return null;
        }

        internal static XmlElement? FirstChildNs(XmlNode? node, string localName)
        {
            if (node == null) { return null; }
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child is XmlElement el && el.LocalName == localName && el.NamespaceURI == UblCommon.MainNs) { return el; }
            }
            return null;
        }

        internal static List<XmlElement> ChildrenNs(XmlNode? node, string localName)
        {
            List<XmlElement> list = new List<XmlElement>();
            if (node == null) { return list; }
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child is XmlElement el && el.LocalName == localName && el.NamespaceURI == UblCommon.MainNs) { list.Add(el); }
            }
            return list;
        }

        internal static void CollectDescendantsNs(XmlNode? node, string localName, List<XmlElement> result)
        {
            if (node == null) { return; }
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child is XmlElement el)
                {
                    if (el.LocalName == localName && el.NamespaceURI == UblCommon.MainNs) { result.Add(el); }
                    CollectDescendantsNs(el, localName, result);
                }
            }
        }

        internal static List<XmlElement> DescendantsNs(XmlNode? node, string localName)
        {
            List<XmlElement> list = new List<XmlElement>();
            CollectDescendantsNs(node, localName, list);
            return list;
        }

        internal static XmlElement? DirectChildInNs(XmlNode? node, string localName, string ns)
        {
            if (node == null) { return null; }
            foreach (XmlNode child in node.ChildNodes)
            {
                if (child is XmlElement el && el.LocalName == localName && el.NamespaceURI == ns) { return el; }
            }
            return null;
        }

        internal static string? ElementText(XmlElement? el)
        {
            if (el == null) { return null; }
            if (el.FirstChild != null && (el.FirstChild.NodeType == XmlNodeType.Text || el.FirstChild.NodeType == XmlNodeType.CDATA))
            {
                return el.FirstChild.Value;
            }
            return null;
        }

        internal static void ClearChildren(XmlNode node)
        {
            while (node.HasChildNodes) { node.RemoveChild(node.FirstChild!); }
        }
    }
}
