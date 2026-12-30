using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using Workbench.Core.Contracts;

namespace Workbench.Core.UsedBlocks
{
    public sealed class UsedBlockDieColumn
    {
        public long Die { get; }
        public int Col { get; }
        public List<string> Addresses { get; }
        public HashSet<long> Blocks { get; }
        public Dictionary<long, int> Styles { get; }
        public int RawCount { get; }
        public long? FirstStyleKey { get; internal set; }

        public int DefaultStyle
        {
            get
            {
                if (FirstStyleKey.HasValue && Styles.TryGetValue(FirstStyleKey.Value, out int s))
                {
                    return s;
                }
                return 0;
            }
        }

        public UsedBlockDieColumn(long die, int col, List<string>? addresses, HashSet<long>? blocks, Dictionary<long, int>? styles, int rawCount)
        {
            Die = die;
            Col = col;
            Addresses = addresses ?? new List<string>();
            Blocks = blocks ?? new HashSet<long>();
            Styles = styles ?? new Dictionary<long, int>();
            RawCount = rawCount;
        }
    }

    public sealed class UsedBlockSheet
    {
        public string Name { get; internal set; } = string.Empty;
        public long Ce { get; internal set; }
        public string Path { get; internal set; } = string.Empty;
        public XmlDocument Tree { get; internal set; } = new XmlDocument();
        public List<UsedBlockDieColumn> Columns { get; internal set; } = new List<UsedBlockDieColumn>();
        public Dictionary<long, UsedBlockDieColumn> ColumnsByDie { get; internal set; } = new Dictionary<long, UsedBlockDieColumn>();
        public int LastColumn { get; internal set; }
    }

    public sealed class UsedBlockWorkbook
    {
        public byte[] Raw { get; internal set; } = Array.Empty<byte>();
        public Dictionary<string, byte[]> Parts { get; internal set; } = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        public Dictionary<long, UsedBlockSheet> Sheets { get; internal set; } = new Dictionary<long, UsedBlockSheet>();
        public List<long> SheetOrder { get; internal set; } = new List<long>();
        public OrderedMap<int, int> StyleMap { get; internal set; } = new OrderedMap<int, int>();
        public string CustomPath { get; internal set; } = "docProps/custom.xml";
        public HashSet<string> UsedFillColors { get; internal set; } = new HashSet<string>(StringComparer.Ordinal);
        public List<HashSet<string>> ColorsByStyle { get; internal set; } = new List<HashSet<string>>();
        public string? LastColor { get; internal set; }
    }

    internal static class UsedBlockWorkbookReader
    {
        private static readonly Regex CeSheetRegex = new Regex("^CE([0-9]+)$", RegexOptions.CultureInvariant);
        private static readonly Regex NumericRegex = new Regex("^([+-]?)([0-9]*)(?:\\.([0-9]*))?(?:[eE]([+-]?[0-9]+))?$", RegexOptions.CultureInvariant);

        internal static UsedBlockWorkbook ReadWorkbook(byte[] raw, CancellationToken ct)
        {
            Dictionary<string, byte[]> parts = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            try
            {
                using (MemoryStream ms = new MemoryStream(raw, false))
                using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Read, false))
                {
                    List<ZipArchiveEntry> entries = new List<ZipArchiveEntry>(zip.Entries);
                    long totalSize = 0;
                    foreach (ZipArchiveEntry entry in entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (entry.Length < 0 || entry.Length > UblCommon.MaxUnpackedBytes || totalSize > UblCommon.MaxUnpackedBytes - entry.Length)
                        {
                            throw new UsedBlockValidationException("Excel 文件解压后过大，请使用仅含 block 清单的文件。");
                        }
                        totalSize += entry.Length;
                    }
                    if (entries.Count > 10000)
                    {
                        throw new UsedBlockValidationException("Excel 文件解压后过大，请使用仅含 block 清单的文件。");
                    }
                    foreach (ZipArchiveEntry entry in entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (parts.ContainsKey(entry.FullName))
                        {
                            throw new UsedBlockValidationException("Excel 包含重复部件，无法安全处理。");
                        }
                        using (Stream es = entry.Open())
                        using (MemoryStream buffer = new MemoryStream())
                        {
                            byte[] chunk = new byte[65536];
                            int read;
                            long written = 0;
                            while ((read = es.Read(chunk, 0, chunk.Length)) > 0)
                            {
                                ct.ThrowIfCancellationRequested();
                                written += read;
                                if (written > UblCommon.MaxUnpackedBytes)
                                {
                                    throw new UsedBlockValidationException("Excel 文件解压后过大，请使用仅含 block 清单的文件。");
                                }
                                buffer.Write(chunk, 0, read);
                            }
                            parts[entry.FullName] = buffer.ToArray();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (ex is UsedBlockValidationException || ex is OperationCanceledException || ex is OutOfMemoryException) { throw; }
                if (ex is InvalidDataException || ex is IOException || ex is ArgumentException || ex is NotSupportedException)
                {
                    throw new UsedBlockValidationException("无法打开 Excel。请使用未加密的 .xlsx 文件。", ex);
                }
                throw;
            }

            foreach (string required in new string[] { "xl/workbook.xml", "xl/_rels/workbook.xml.rels", "xl/styles.xml", "[Content_Types].xml", "_rels/.rels" })
            {
                if (!parts.ContainsKey(required)) { throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "Excel 缺少必要部件：{0}。", required)); }
            }

            List<string> strings = new List<string>();
            if (parts.TryGetValue("xl/sharedStrings.xml", out byte[]? sstBytes))
            {
                XmlElement? sst = UblXml.Load(sstBytes).DocumentElement;
                foreach (XmlElement si in UblXml.ChildrenNs(sst, "si"))
                {
                    ct.ThrowIfCancellationRequested();
                    StringBuilder sb = new StringBuilder();
                    foreach (XmlElement t in UblXml.DescendantsNs(si, "t")) { sb.Append(UblXml.ElementText(t) ?? string.Empty); }
                    strings.Add(sb.ToString());
                }
            }

            Dictionary<string, string> relationships = new Dictionary<string, string>(StringComparer.Ordinal);
            XmlElement? theme = null;
            XmlDocument relsDoc = UblXml.Load(parts["xl/_rels/workbook.xml.rels"]);
            foreach (XmlElement r in UblXml.Children(relsDoc.DocumentElement))
            {
                if (r.GetAttribute("TargetMode") != "External")
                {
                    string path = UblCommon.PartPath("xl/workbook.xml", r.GetAttribute("Target"));
                    relationships[r.GetAttribute("Id")] = path;
                    if (r.GetAttribute("Type").EndsWith("/theme", StringComparison.Ordinal) && parts.TryGetValue(path, out byte[]? themeBytes))
                    {
                        theme = UblXml.Load(themeBytes).DocumentElement;
                    }
                }
            }

            List<HashSet<string>> colorsByStyle;
            try
            {
                XmlElement stylesRoot = UblXml.Load(parts["xl/styles.xml"]).DocumentElement
                    ?? throw new FormatException("样式表根节点为空");
                colorsByStyle = UsedBlockColorLogic.StyleColors(stylesRoot, theme);
            }
            catch (Exception ex)
            {
                if (ex is FormatException || ex is IndexOutOfRangeException || ex is ArgumentOutOfRangeException || ex is OverflowException || ex is InvalidOperationException)
                {
                    throw new UsedBlockValidationException("Excel 样式表中的填充颜色或索引无效。", ex);
                }
                throw;
            }

            HashSet<int> usedStyles = new HashSet<int>();
            string customPath = "docProps/custom.xml";
            foreach (XmlElement r in UblXml.Children(UblXml.Load(parts["_rels/.rels"]).DocumentElement))
            {
                if (r.GetAttribute("Type").EndsWith("/custom-properties", StringComparison.Ordinal))
                {
                    customPath = UblCommon.PartPath("", r.HasAttribute("Target") ? r.GetAttribute("Target") : customPath);
                }
            }

            OrderedMap<int, int> styleMap = new OrderedMap<int, int>();
            string? lastColor = null;
            if (parts.TryGetValue(customPath, out byte[]? customBytes))
            {
                foreach (XmlElement prop in UblXml.Children(UblXml.Load(customBytes).DocumentElement))
                {
                    string propName = prop.GetAttribute("name");
                    List<XmlElement> propChildren = UblXml.Children(prop);
                    if (propName == UblCommon.ColorProperty && propChildren.Count > 0)
                    {
                        string? colorText = UblXml.ElementText(propChildren[0]);
                        if (colorText != null && IsPaletteColor(colorText)) { lastColor = colorText; }
                    }
                    if (propName == UblCommon.StyleProperty && propChildren.Count > 0)
                    {
                        try
                        {
                            string? text = UblXml.ElementText(propChildren[0]);
                            object? parsed = StrictJsonParser.Parse(!string.IsNullOrEmpty(text) ? text : "{}");
                            if (parsed is not JsonObject mappingObj) { throw new FormatException("not object"); }
                            OrderedMap<int, int> parsedMap = new OrderedMap<int, int>();
                            for (int i = 0; i < mappingObj.Keys.Count; i++)
                            {
                                int k = int.Parse(mappingObj.Keys[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
                                int v = ConvertJsonToInt(mappingObj.Values[i]);
                                if (k < 0 || v < 0 || k == v) { throw new FormatException("invalid style mapping"); }
                                parsedMap[k] = v;
                            }
                            styleMap = parsedMap;
                        }
                        catch (Exception ex)
                        {
                            if (ex is OutOfMemoryException) { throw; }
                            throw new UsedBlockValidationException("本工具的历史标色记录损坏。", ex);
                        }
                    }
                }
            }

            Dictionary<long, UsedBlockSheet> sheets = new Dictionary<long, UsedBlockSheet>();
            List<long> sheetOrder = new List<long>();
            XmlElement? book = UblXml.Load(parts["xl/workbook.xml"]).DocumentElement;
            XmlElement? sheetsEl = UblXml.FirstChildNs(book, "sheets");
            foreach (XmlElement sh in UblXml.ChildrenNs(sheetsEl, "sheet"))
            {
                ct.ThrowIfCancellationRequested();
                string name = sh.GetAttribute("name");
                Match match = CeSheetRegex.Match(name);
                if (!match.Success) { continue; }
                long ce = UblCommon.ParseInteger(match.Groups[1].Value, "CE sheet 名");
                if (sheets.ContainsKey(ce))
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "存在多个对应 CE{0} 的 sheet，请消除重名映射。", ce));
                }
                string rid = sh.GetAttribute("id", UblCommon.RelNs);
                string? sheetPath = null;
                if (!string.IsNullOrEmpty(rid)) { relationships.TryGetValue(rid, out sheetPath); }
                if (string.IsNullOrEmpty(sheetPath) || !parts.TryGetValue(sheetPath, out byte[]? sheetBytes))
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "sheet {0} 的数据不存在。", name));
                }
                XmlDocument tree = UblXml.Load(sheetBytes);
                XmlElement? treeRoot = tree.DocumentElement;
                if (UblXml.FirstChildNs(treeRoot, "mergeCells") != null)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "sheet {0} 包含合并单元格，不符合每列一个 Die 的格式。", name));
                }
                if (UblXml.FirstChildNs(treeRoot, "sheetProtection") != null)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "sheet {0} 已受保护，请先取消工作表保护。", name));
                }

                Dictionary<int, int> columnDefaults = new Dictionary<int, int>();
                XmlElement? colsEl = UblXml.FirstChildNs(treeRoot, "cols");
                foreach (XmlElement entry in UblXml.ChildrenNs(colsEl, "col"))
                {
                    if (!entry.HasAttribute("style")) { continue; }
                    int start = int.Parse(entry.GetAttribute("min"), NumberStyles.Integer, CultureInfo.InvariantCulture);
                    int end = Math.Min(16384, int.Parse(entry.GetAttribute("max"), NumberStyles.Integer, CultureInfo.InvariantCulture));
                    int style = int.Parse(entry.GetAttribute("style"), NumberStyles.Integer, CultureInfo.InvariantCulture);
                    for (int c = Math.Max(1, start); c <= end; c++) { columnDefaults[c] = style; }
                }
                Dictionary<int, int> rowDefaults = new Dictionary<int, int>();
                XmlElement? sheetData = UblXml.FirstChildNs(treeRoot, "sheetData");
                foreach (XmlElement rowEl in UblXml.ChildrenNs(sheetData, "row"))
                {
                    ct.ThrowIfCancellationRequested();
                    if (rowEl.HasAttribute("s") && rowEl.GetAttribute("customFormat") != "0")
                    {
                        rowDefaults[int.Parse(rowEl.GetAttribute("r"), NumberStyles.Integer, CultureInfo.InvariantCulture)] =
                            int.Parse(rowEl.GetAttribute("s"), NumberStyles.Integer, CultureInfo.InvariantCulture);
                    }
                }

                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                SortedDictionary<int, List<XmlElement>> byCol = new SortedDictionary<int, List<XmlElement>>();
                int maxCol = 0;
                foreach (XmlElement rowEl in UblXml.ChildrenNs(sheetData, "row"))
                {
                    ct.ThrowIfCancellationRequested();
                    foreach (XmlElement cell in UblXml.ChildrenNs(rowEl, "c"))
                    {
                        string address = cell.GetAttribute("r");
                        UblCommon.Position(address, out int colNum, out _);
                        if (!seen.Add(address))
                        {
                            throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "sheet {0} 存在重复单元格 {1}。", name, address));
                        }
                        if (!byCol.TryGetValue(colNum, out List<XmlElement>? colList)) { colList = new List<XmlElement>(); byCol[colNum] = colList; }
                        colList.Add(cell);
                        if (colNum > maxCol) { maxCol = colNum; }
                    }
                }

                List<UsedBlockDieColumn> columns = new List<UsedBlockDieColumn>();
                Dictionary<long, UsedBlockDieColumn> columnsByDie = new Dictionary<long, UsedBlockDieColumn>();
                foreach (KeyValuePair<int, List<XmlElement>> pair in byCol)
                {
                    int colIndex = pair.Key;
                    long? header = null;
                    HashSet<long> blocks = new HashSet<long>();
                    Dictionary<long, int> styles = new Dictionary<long, int>();
                    int count = 0;
                    long? firstStyleKey = null;
                    List<string> addresses = new List<string>();
                    foreach (XmlElement cell in pair.Value)
                    {
                        ct.ThrowIfCancellationRequested();
                        string address = cell.GetAttribute("r");
                        UblCommon.Position(address, out _, out int rowNum);
                        long? value = CellValue(cell, strings, name + "!" + address);
                        addresses.Add(address);
                        if (rowNum == 1) { header = value; }
                        else if (value.HasValue)
                        {
                            count++;
                            blocks.Add(value.Value);
                            int style;
                            if (cell.HasAttribute("s")) { style = int.Parse(cell.GetAttribute("s"), NumberStyles.Integer, CultureInfo.InvariantCulture); }
                            else if (rowDefaults.TryGetValue(rowNum, out int rowStyle)) { style = rowStyle; }
                            else if (columnDefaults.TryGetValue(colIndex, out int colStyle)) { style = colStyle; }
                            else { style = 0; }
                            if (style < 0 || style >= colorsByStyle.Count)
                            {
                                throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "{0}!{1} 的样式编号无效。", name, address));
                            }
                            usedStyles.Add(style);
                            bool exists = styles.TryGetValue(value.Value, out int existingStyle);
                            if (!exists)
                            {
                                if (!firstStyleKey.HasValue) { firstStyleKey = value.Value; }
                                styles[value.Value] = style;
                            }
                            else if (colorsByStyle[existingStyle].Count == 0 && colorsByStyle[style].Count > 0)
                            {
                                styles[value.Value] = style;
                            }
                        }
                    }
                    if (!header.HasValue)
                    {
                        if (count > 0)
                        {
                            throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "{0}!{1}1 缺少 Die 编号，但该列已有 block。", name, UblCommon.ColumnName(colIndex)));
                        }
                        continue;
                    }
                    if (columnsByDie.ContainsKey(header.Value))
                    {
                        throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "sheet {0} 的 Die {1} 表头重复。", name, header.Value));
                    }
                    UsedBlockDieColumn dieCol = new UsedBlockDieColumn(header.Value, colIndex, addresses, blocks, styles, count)
                    {
                        FirstStyleKey = firstStyleKey
                    };
                    columns.Add(dieCol);
                    columnsByDie[header.Value] = dieCol;
                }

                sheets[ce] = new UsedBlockSheet
                {
                    Name = name,
                    Ce = ce,
                    Path = sheetPath,
                    Tree = tree,
                    Columns = columns,
                    ColumnsByDie = columnsByDie,
                    LastColumn = maxCol
                };
                sheetOrder.Add(ce);
            }

            if (sheets.Count == 0)
            {
                throw new UsedBlockValidationException("Excel 中没有形如 CE0、CE1 的 sheet。sheet 名区分大小写。");
            }
            HashSet<string> usedColors = new HashSet<string>(StringComparer.Ordinal);
            foreach (int style in usedStyles)
            {
                foreach (string color in colorsByStyle[style]) { usedColors.Add(color); }
            }
            return new UsedBlockWorkbook
            {
                Raw = raw,
                Parts = parts,
                Sheets = sheets,
                SheetOrder = sheetOrder,
                StyleMap = styleMap,
                CustomPath = customPath,
                UsedFillColors = usedColors,
                ColorsByStyle = colorsByStyle,
                LastColor = lastColor
            };
        }

        private static bool IsPaletteColor(string color)
        {
            foreach (string p in UsedBlockColorLogic.Palette) { if (string.Equals(p, color, StringComparison.Ordinal)) { return true; } }
            return false;
        }

        private static int ConvertJsonToInt(object? value)
        {
            if (value is BigInteger b)
            {
                if (b < int.MinValue || b > int.MaxValue) { throw new OverflowException(); }
                return (int)b;
            }
            if (value is bool flag) { return flag ? 1 : 0; }
            if (value is string s) { return int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture); }
            throw new FormatException("invalid integer");
        }

        private static long? CellValue(XmlElement cell, List<string> strings, string label)
        {
            if (UblXml.FirstChildNs(cell, "f") != null)
            {
                throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "{0} 是公式。Die 和 block 必须是明确的数字，请先转为值。", label));
            }
            string typ = cell.HasAttribute("t") ? cell.GetAttribute("t") : "n";
            XmlElement? val = UblXml.FirstChildNs(cell, "v");
            string? valueStr;

            if (typ == "inlineStr")
            {
                XmlElement? inline = UblXml.FirstChildNs(cell, "is");
                StringBuilder sb = new StringBuilder();
                if (inline != null)
                {
                    foreach (XmlElement t in UblXml.DescendantsNs(inline, "t")) { sb.Append(UblXml.ElementText(t) ?? string.Empty); }
                }
                valueStr = sb.ToString();
            }
            else
            {
                if (val == null) { return null; }
                string? valText = UblXml.ElementText(val);
                if (valText == null) { return null; }
                if (typ == "s")
                {
                    if (!int.TryParse(valText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) || idx < 0 || idx >= strings.Count)
                    {
                        throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "{0} 的文本索引无效。", label));
                    }
                    valueStr = strings[idx];
                }
                else if (typ == "n")
                {
                    return ParseNumericInteger(valText, label);
                }
                else if (typ == "str")
                {
                    valueStr = valText;
                }
                else
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "{0} 的数据类型不受支持（{1}），请使用数字。", label, typ));
                }
            }
            if (string.IsNullOrWhiteSpace(valueStr)) { return null; }
            return UblCommon.ParseInteger(valueStr, label);
        }

        private static long ParseNumericInteger(string rawText, string label)
        {
            string s = rawText.Trim();
            Match m = NumericRegex.Match(s);
            if (!m.Success) { throw NumericError(label); }
            string intPart = m.Groups[2].Value;
            string fracPart = m.Groups[3].Value;
            if (intPart.Length + fracPart.Length == 0) { throw NumericError(label); }

            string digits = (intPart + fracPart).TrimStart('0');
            if (digits.Length == 0) { return 0L; }

            long exp = 0;
            string expText = m.Groups[4].Value;
            if (expText.Length > 0)
            {
                string expDigits = expText.TrimStart('+', '-').TrimStart('0');
                if (expDigits.Length > 9) { exp = expText.StartsWith("-", StringComparison.Ordinal) ? -1000000000L : 1000000000L; }
                else { exp = long.Parse(expText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture); }
            }
            long effectiveExp = exp - fracPart.Length;
            string remaining;
            int appendZeros = 0;
            if (effectiveExp < 0)
            {
                long needZeros = -effectiveExp;
                if (needZeros >= digits.Length) { throw NumericError(label); }
                int nz = (int)needZeros;
                for (int i = digits.Length - nz; i < digits.Length; i++)
                {
                    if (digits[i] != '0') { throw NumericError(label); }
                }
                remaining = digits.Substring(0, digits.Length - nz);
            }
            else
            {
                remaining = digits;
                if (effectiveExp > 32) { throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "{0}：编号超出支持的非负整数范围。", label)); }
                appendZeros = (int)effectiveExp;
            }
            string finalDigits = remaining + new string('0', appendZeros);
            BigInteger big = BigInteger.Parse(finalDigits, NumberStyles.None, CultureInfo.InvariantCulture);
            if (m.Groups[1].Value == "-") { big = -big; }
            return UblCommon.ParseInteger(big, label);
        }

        private static UsedBlockValidationException NumericError(string label)
        {
            return new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "{0} 不是非负整数。", label));
        }
    }
}
