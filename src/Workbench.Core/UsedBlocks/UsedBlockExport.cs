using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml;
using Workbench.Core.Contracts;

namespace Workbench.Core.UsedBlocks
{
    internal static class UsedBlockExporter
    {
        private sealed class StyleContext
        {
            internal XmlDocument StylesDoc = new XmlDocument();
            internal XmlElement Fills = null!;
            internal XmlElement Xfs = null!;
            internal List<XmlElement> XfList = new List<XmlElement>();
            internal OrderedMap<int, int> Mapping = new OrderedMap<int, int>();
            internal Dictionary<long, int> Reverse = new Dictionary<long, int>();
            internal Dictionary<string, int> FillIds = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        private sealed class WorkingSheet
        {
            internal string Name = string.Empty;
            internal string Path = string.Empty;
            internal XmlDocument Tree = new XmlDocument();
            internal Dictionary<long, UsedBlockExportSnapshot.DieColumnSnapshot> ColumnsByDie =
                new Dictionary<long, UsedBlockExportSnapshot.DieColumnSnapshot>();
            internal int LastColumn;
        }

        private sealed class MutableDieColumn
        {
            internal readonly int Col;
            internal readonly int DefaultStyle;
            internal readonly ImmutableDictionary<long, int> Styles;

            internal MutableDieColumn(int col, int defaultStyle, ImmutableDictionary<long, int> styles)
            {
                Col = col;
                DefaultStyle = defaultStyle;
                Styles = styles;
            }
        }

        internal static byte[] ExportBytes(UsedBlockPlan plan, CancellationToken ct, Action<string>? reportProgress = null)
        {
            if (plan == null) { throw new ArgumentNullException(nameof(plan)); }
            return ExportBytes(plan.GetExportSnapshot(), ct, reportProgress);
        }

        internal static byte[] ExportBytes(UsedBlockExportSnapshot snapshot, CancellationToken ct, Action<string>? reportProgress = null)
        {
            if (snapshot == null) { throw new ArgumentNullException(nameof(snapshot)); }
            UsedBlockExportSnapshot.WorkbookSnapshot wb = snapshot.Workbook;
            Dictionary<string, byte[]> parts = wb.CloneParts();

            StyleContext sc = new StyleContext
            {
                StylesDoc = UblXml.Load(parts["xl/styles.xml"])
            };
            XmlElement? stylesRoot = sc.StylesDoc.DocumentElement;
            XmlElement? fills = UblXml.FirstChildNs(stylesRoot, "fills");
            XmlElement? xfs = UblXml.FirstChildNs(stylesRoot, "cellXfs");
            sc.XfList = UblXml.Children(xfs);
            if (fills == null || xfs == null || sc.XfList.Count == 0)
            {
                throw new UsedBlockValidationException("Excel 样式表不完整，无法保留格式。");
            }
            sc.Fills = fills;
            sc.Xfs = xfs;

            sc.Mapping = new OrderedMap<int, int>();
            foreach (KeyValuePair<int, int> kv in wb.StyleMap) { sc.Mapping[kv.Key] = kv.Value; }
            foreach (KeyValuePair<int, int> kv in sc.Mapping.Items)
            {
                if (kv.Key < 0 || kv.Key >= sc.XfList.Count || kv.Value < 0 || kv.Value >= sc.XfList.Count)
                {
                    throw new UsedBlockValidationException("新增标色记录与 Excel 样式表不一致。");
                }
            }

            sc.FillIds = new Dictionary<string, int>(StringComparer.Ordinal);
            List<XmlElement> fillList = UblXml.Children(sc.Fills);
            for (int i = 0; i < fillList.Count; i++)
            {
                XmlElement? pattern = UblXml.FirstChildNs(fillList[i], "patternFill");
                if (pattern != null && pattern.GetAttribute("patternType") == "solid")
                {
                    XmlElement? fg = UblXml.FirstChildNs(pattern, "fgColor");
                    if (fg != null && NonNamespaceAttributeCount(fg) == 1 && fg.HasAttribute("rgb"))
                    {
                        sc.FillIds[fg.GetAttribute("rgb")] = i;
                    }
                }
            }

            sc.Reverse = new Dictionary<long, int>();
            foreach (KeyValuePair<int, int> kv in sc.Mapping.Items)
            {
                XmlElement markedXf = sc.XfList[kv.Key];
                if (markedXf.GetAttribute("applyFill") == "1")
                {
                    int fillId = 0;
                    string fillText = markedXf.GetAttribute("fillId");
                    if (fillText.Length > 0) { fillId = int.Parse(fillText, NumberStyles.Integer, CultureInfo.InvariantCulture); }
                    sc.Reverse[MakeReverseKey(kv.Value, fillId)] = kv.Key;
                }
            }

            Dictionary<CeDieKey, Dictionary<long, string>> colorLookup = new Dictionary<CeDieKey, Dictionary<long, string>>();
            foreach (UsedBlockExportSnapshot.ColorGroupSnapshot group in snapshot.ColorGroups)
            {
                ct.ThrowIfCancellationRequested();
                foreach (KeyValuePair<CeDieKey, ImmutableHashSet<long>> kv in group.Blocks)
                {
                    if (!colorLookup.TryGetValue(kv.Key, out Dictionary<long, string>? byBlock))
                    {
                        byBlock = new Dictionary<long, string>();
                        colorLookup[kv.Key] = byBlock;
                    }
                    foreach (long b in kv.Value) { byBlock[b] = group.Color; }
                }
            }

            Dictionary<long, List<UsedBlockExportSnapshot.ChangeSnapshot>> byCe =
                new Dictionary<long, List<UsedBlockExportSnapshot.ChangeSnapshot>>();
            List<long> ceOrder = new List<long>();
            foreach (UsedBlockExportSnapshot.ChangeSnapshot change in snapshot.Changes)
            {
                if (!byCe.TryGetValue(change.Ce, out List<UsedBlockExportSnapshot.ChangeSnapshot>? list))
                {
                    list = new List<UsedBlockExportSnapshot.ChangeSnapshot>();
                    byCe[change.Ce] = list;
                    ceOrder.Add(change.Ce);
                }
                list.Add(change);
            }

            Dictionary<long, WorkingSheet> sheets = new Dictionary<long, WorkingSheet>();
            foreach (KeyValuePair<long, UsedBlockExportSnapshot.SheetSnapshot> kv in wb.Sheets)
            {
                Dictionary<long, UsedBlockExportSnapshot.DieColumnSnapshot> colMap =
                    new Dictionary<long, UsedBlockExportSnapshot.DieColumnSnapshot>();
                foreach (KeyValuePair<long, UsedBlockExportSnapshot.DieColumnSnapshot> colKv in kv.Value.ColumnsByDie)
                {
                    colMap[colKv.Key] = colKv.Value;
                }
                sheets[kv.Key] = new WorkingSheet
                {
                    Name = kv.Value.Name,
                    Path = kv.Value.Path,
                    Tree = kv.Value.LoadTree(),
                    ColumnsByDie = colMap,
                    LastColumn = kv.Value.LastColumn
                };
            }
            List<long> newCes = new List<long>();
            foreach (long ce in ceOrder) { if (!sheets.ContainsKey(ce)) { newCes.Add(ce); } }
            if (newCes.Count > 0)
            {
                newCes.Sort();
                Dictionary<long, WorkingSheet> created = AddCeSheets(parts, newCes);
                foreach (KeyValuePair<long, WorkingSheet> kv in created) { sheets[kv.Key] = kv.Value; }
            }

            int sheetIndex = 0;
            foreach (long ce in ceOrder)
            {
                ct.ThrowIfCancellationRequested();
                sheetIndex++;
                reportProgress?.Invoke("正在生成工作表 " + sheetIndex + " / " + ceOrder.Count + "（CE" + ce + "）…");
                List<UsedBlockExportSnapshot.ChangeSnapshot> changes = byCe[ce];
                WorkingSheet sheet = sheets[ce];
                XmlDocument tree = sheet.Tree;
                XmlElement? treeRoot = tree.DocumentElement;
                XmlElement? data = UblXml.FirstChildNs(treeRoot, "sheetData");
                if (data == null)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "sheet {0} 缺少数据区域。", sheet.Name));
                }

                Dictionary<int, XmlElement> rows = new Dictionary<int, XmlElement>();
                foreach (XmlElement rowEl in UblXml.Children(data))
                {
                    int rowNum = int.Parse(rowEl.HasAttribute("r") ? rowEl.GetAttribute("r") : "0", NumberStyles.Integer, CultureInfo.InvariantCulture);
                    rows[rowNum] = rowEl;
                }

                Dictionary<long, MutableDieColumn> cols = new Dictionary<long, MutableDieColumn>();
                foreach (KeyValuePair<long, UsedBlockExportSnapshot.DieColumnSnapshot> kv in sheet.ColumnsByDie)
                {
                    cols[kv.Key] = new MutableDieColumn(kv.Value.Col, kv.Value.DefaultStyle, kv.Value.Styles);
                }
                HashSet<long> newDiesSet = new HashSet<long>();
                foreach (UsedBlockExportSnapshot.ChangeSnapshot c in changes) { if (!cols.ContainsKey(c.Die)) { newDiesSet.Add(c.Die); } }
                List<long> newDies = new List<long>(newDiesSet);
                newDies.Sort();
                if (newDies.Count > 0)
                {
                    if (!rows.TryGetValue(1, out XmlElement? header))
                    {
                        header = tree.CreateElement("row", UblCommon.MainNs);
                        header.SetAttribute("r", "1");
                        rows[1] = header;
                    }
                    List<XmlElement> headerCells = UblXml.ChildrenNs(header, "c");
                    string? headerStyle = null;
                    if (headerCells.Count > 0 && headerCells[headerCells.Count - 1].HasAttribute("s"))
                    {
                        headerStyle = headerCells[headerCells.Count - 1].GetAttribute("s");
                    }
                    int startCol = sheet.LastColumn + 1;
                    for (int i = 0; i < newDies.Count; i++)
                    {
                        long die = newDies[i];
                        int colIndex = startCol + i;
                        XmlElement cell = CreateCell(tree, UblCommon.ColumnName(colIndex) + "1", "n", headerStyle, die.ToString(CultureInfo.InvariantCulture));
                        header.AppendChild(cell);
                        cols[die] = new MutableDieColumn(colIndex, 0, ImmutableDictionary<long, int>.Empty);
                    }
                }

                HashSet<int> targetCols = new HashSet<int>();
                foreach (UsedBlockExportSnapshot.ChangeSnapshot c in changes) { targetCols.Add(cols[c.Die].Col); }
                foreach (KeyValuePair<int, XmlElement> rowKv in rows)
                {
                    ct.ThrowIfCancellationRequested();
                    if (rowKv.Key == 1) { continue; }
                    foreach (XmlElement cell in UblXml.ChildrenNs(rowKv.Value, "c"))
                    {
                        UblCommon.Position(cell.GetAttribute("r"), out int cellCol, out _);
                        if (targetCols.Contains(cellCol)) { rowKv.Value.RemoveChild(cell); }
                    }
                }

                foreach (UsedBlockExportSnapshot.ChangeSnapshot change in changes)
                {
                    MutableDieColumn col = cols[change.Die];
                    string prefix = UblCommon.ColumnName(col.Col);
                    int defaultStyle = col.DefaultStyle;
                    colorLookup.TryGetValue(new CeDieKey(ce, change.Die), out Dictionary<long, string>? colors);
                    for (int idx = 0; idx < change.After.Length; idx++)
                    {
                        ct.ThrowIfCancellationRequested();
                        int rowNum = idx + 2;
                        if (!rows.TryGetValue(rowNum, out XmlElement? rowEl))
                        {
                            rowEl = tree.CreateElement("row", UblCommon.MainNs);
                            rowEl.SetAttribute("r", rowNum.ToString(CultureInfo.InvariantCulture));
                            rows[rowNum] = rowEl;
                        }
                        long block = change.After[idx];
                        if (!col.Styles.TryGetValue(block, out int style)) { style = defaultStyle; }
                        if (colors != null && colors.TryGetValue(block, out string? colorForBlock))
                        {
                            style = Highlighted(sc, style, colorForBlock);
                        }
                        string sText = style.ToString(CultureInfo.InvariantCulture);
                        XmlElement outCell = CreateCell(tree, prefix + rowNum.ToString(CultureInfo.InvariantCulture), "n", sText, block.ToString(CultureInfo.InvariantCulture));
                        rowEl.AppendChild(outCell);
                    }
                }

                UblXml.ClearChildren(data);
                List<int> sortedRowNums = new List<int>(rows.Keys);
                sortedRowNums.Sort();
                foreach (int rowNum in sortedRowNums)
                {
                    ct.ThrowIfCancellationRequested();
                    XmlElement rowEl = rows[rowNum];
                    List<XmlElement> childElements = UblXml.Children(rowEl);
                    List<XmlElement> sortedCells = childElements.OrderBy(el =>
                    {
                        UblCommon.Position(el.GetAttribute("r"), out int cc, out _);
                        return cc;
                    }).ToList();
                    foreach (XmlElement child in childElements) { rowEl.RemoveChild(child); }
                    foreach (XmlElement cell in sortedCells) { rowEl.AppendChild(cell); }
                    if (rowEl.HasAttribute("spans")) { rowEl.RemoveAttribute("spans"); }
                    data.AppendChild(rowEl);
                }

                List<XmlElement> allCells = UblXml.DescendantsNs(data, "c");
                if (allCells.Count > 0)
                {
                    int maxCol = 0, maxRow = 0;
                    foreach (XmlElement c in allCells)
                    {
                        UblCommon.Position(c.GetAttribute("r"), out int cc, out int rr);
                        if (cc > maxCol) { maxCol = cc; }
                        if (rr > maxRow) { maxRow = rr; }
                    }
                    XmlElement? dimension = UblXml.FirstChildNs(treeRoot, "dimension");
                    if (dimension != null)
                    {
                        dimension.SetAttribute("ref", string.Format(CultureInfo.InvariantCulture, "A1:{0}{1}", UblCommon.ColumnName(maxCol), maxRow));
                    }
                }
                ct.ThrowIfCancellationRequested();
                parts[sheet.Path] = UblXml.Serialize(tree);
            }

            if (!StyleMapEquals(wb.StyleMap, sc.Mapping))
            {
                parts["xl/styles.xml"] = UblXml.Serialize(sc.StylesDoc);
            }
            if (snapshot.ColorGroups.Length > 0)
            {
                string lastColor = snapshot.ColorGroups[snapshot.ColorGroups.Length - 1].Color;
                string lastSix = lastColor.Substring(lastColor.Length - 6);
                UpdateStyleProperty(parts, wb.CustomPath, sc.Mapping, lastSix);
            }

            reportProgress?.Invoke("正在压缩工作簿…");
            return WriteZip(wb.CopyRaw(), parts, ct);
        }

        private static int NonNamespaceAttributeCount(XmlElement el)
        {
            int count = 0;
            foreach (XmlAttribute attr in el.Attributes)
            {
                if (attr.Prefix != "xmlns" && !(attr.Prefix == string.Empty && attr.LocalName == "xmlns")) { count++; }
            }
            return count;
        }

        private static XmlElement CreateCell(XmlDocument doc, string address, string type, string? styleText, string valueText)
        {
            XmlElement cell = doc.CreateElement("c", UblCommon.MainNs);
            cell.SetAttribute("r", address);
            cell.SetAttribute("t", type);
            if (styleText != null) { cell.SetAttribute("s", styleText); }
            XmlElement v = doc.CreateElement("v", UblCommon.MainNs);
            v.InnerText = valueText;
            cell.AppendChild(v);
            return cell;
        }

        private static long MakeReverseKey(int baseStyle, int fillId)
        {
            unchecked
            {
                return ((long)baseStyle << 32) | (uint)fillId;
            }
        }

        private static int BaseStyle(StyleContext sc, int style)
        {
            HashSet<int> visited = new HashSet<int>();
            while (sc.Mapping.TryGetValue(style, out int next))
            {
                if (!visited.Add(style))
                {
                    throw new UsedBlockValidationException("新增标色记录包含循环，无法处理。");
                }
                style = next;
            }
            if (style < 0 || style >= sc.XfList.Count)
            {
                throw new UsedBlockValidationException("Excel 包含无效的样式编号。");
            }
            return style;
        }

        private static int Highlighted(StyleContext sc, int style, string color)
        {
            style = BaseStyle(sc, style);
            if (!sc.FillIds.TryGetValue(color, out int fillId))
            {
                fillId = UblXml.Children(sc.Fills).Count;
                XmlElement fill = sc.StylesDoc.CreateElement("fill", UblCommon.MainNs);
                XmlElement pattern = sc.StylesDoc.CreateElement("patternFill", UblCommon.MainNs);
                pattern.SetAttribute("patternType", "solid");
                XmlElement fg = sc.StylesDoc.CreateElement("fgColor", UblCommon.MainNs);
                fg.SetAttribute("rgb", color);
                XmlElement bg = sc.StylesDoc.CreateElement("bgColor", UblCommon.MainNs);
                bg.SetAttribute("indexed", "64");
                pattern.AppendChild(fg);
                pattern.AppendChild(bg);
                fill.AppendChild(pattern);
                sc.Fills.AppendChild(fill);
                sc.Fills.SetAttribute("count", (fillId + 1).ToString(CultureInfo.InvariantCulture));
                sc.FillIds[color] = fillId;
            }
            long reverseKey = MakeReverseKey(style, fillId);
            if (sc.Reverse.TryGetValue(reverseKey, out int existing)) { return existing; }

            XmlElement newXf = (XmlElement)sc.XfList[style].CloneNode(true);
            newXf.SetAttribute("fillId", fillId.ToString(CultureInfo.InvariantCulture));
            newXf.SetAttribute("applyFill", "1");
            int n = sc.XfList.Count;
            sc.Xfs.AppendChild(newXf);
            sc.Xfs.SetAttribute("count", (n + 1).ToString(CultureInfo.InvariantCulture));
            sc.XfList.Add(newXf);
            sc.Mapping[n] = style;
            sc.Reverse[reverseKey] = n;
            return n;
        }

        private static bool StyleMapEquals(ImmutableArray<KeyValuePair<int, int>> a, OrderedMap<int, int> b)
        {
            if (a.Length != b.Count) { return false; }
            foreach (KeyValuePair<int, int> kv in a)
            {
                if (!b.TryGetValue(kv.Key, out int bv) || bv != kv.Value) { return false; }
            }
            return true;
        }

        private static Dictionary<long, WorkingSheet> AddCeSheets(Dictionary<string, byte[]> parts, List<long> newCes)
        {
            const string bookPath = "xl/workbook.xml", relsPath = "xl/_rels/workbook.xml.rels", typesPath = "[Content_Types].xml";
            XmlDocument book = UblXml.Load(parts[bookPath]);
            XmlDocument rels = UblXml.Load(parts[relsPath]);
            XmlDocument types = UblXml.Load(parts[typesPath]);
            XmlElement? listings = UblXml.FirstChildNs(book.DocumentElement, "sheets");
            if (listings == null) { throw new UsedBlockValidationException("Excel 工作簿缺少 sheets 节点，无法新建工作表。"); }
            HashSet<string> usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int sheetId = 0;
            foreach (XmlElement sh in UblXml.ChildrenNs(listings, "sheet"))
            {
                usedNames.Add(sh.GetAttribute("name"));
                int id = int.Parse(sh.GetAttribute("sheetId"), NumberStyles.Integer, CultureInfo.InvariantCulture);
                if (id > sheetId) { sheetId = id; }
            }
            HashSet<string> usedIds = new HashSet<string>(StringComparer.Ordinal);
            XmlElement relsRoot = rels.DocumentElement ?? throw new UsedBlockValidationException("Excel 关系表根节点缺失。");
            string relNs = relsRoot.NamespaceURI.Length > 0 ? relsRoot.NamespaceURI : UblCommon.PkgRelNs;
            foreach (XmlElement rel in UblXml.Children(relsRoot)) { usedIds.Add(rel.GetAttribute("Id")); }

            XmlElement typesRoot = types.DocumentElement ?? throw new UsedBlockValidationException("Excel Content_Types 根节点缺失。");
            string typeNs = typesRoot.NamespaceURI.Length > 0 ? typesRoot.NamespaceURI : UblCommon.ContentNs;

            Dictionary<long, WorkingSheet> result = new Dictionary<long, WorkingSheet>();
            int partNumber = 0;
            foreach (long ce in newCes)
            {
                string name = "CE" + ce.ToString(CultureInfo.InvariantCulture);
                if (usedNames.Contains(name))
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "无法新建 {0}，已有同名工作表。请检查原表中 CE 名的大小写。", name));
                }
                sheetId++;
                partNumber++;
                string rid;
                string target;
                string path;
                while (true)
                {
                    target = string.Format(CultureInfo.InvariantCulture, "worksheets/sheet{0}.xml", partNumber);
                    path = "xl/" + target;
                    rid = string.Format(CultureInfo.InvariantCulture, "rIdUBLsheet{0}", partNumber);
                    if (!parts.ContainsKey(path) && !usedIds.Contains(rid)) { break; }
                    partNumber++;
                }
                XmlElement sheetEl = book.CreateElement("sheet", UblCommon.MainNs);
                sheetEl.SetAttribute("name", name);
                sheetEl.SetAttribute("sheetId", sheetId.ToString(CultureInfo.InvariantCulture));
                XmlAttribute idAttr = book.CreateAttribute("r", "id", UblCommon.RelNs);
                idAttr.Value = rid;
                sheetEl.SetAttributeNode(idAttr);
                listings.AppendChild(sheetEl);
                usedNames.Add(name);

                XmlElement relEl = rels.CreateElement("Relationship", relNs);
                relEl.SetAttribute("Id", rid);
                relEl.SetAttribute("Type", UblCommon.RelNs + "/worksheet");
                relEl.SetAttribute("Target", target);
                relsRoot.AppendChild(relEl);

                XmlElement overrideEl = types.CreateElement("Override", typeNs);
                overrideEl.SetAttribute("PartName", "/" + path);
                overrideEl.SetAttribute("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
                typesRoot.AppendChild(overrideEl);

                XmlDocument tree = new XmlDocument();
                XmlElement ws = tree.CreateElement("worksheet", UblCommon.MainNs);
                tree.AppendChild(ws);
                XmlElement dimension = tree.CreateElement("dimension", UblCommon.MainNs);
                dimension.SetAttribute("ref", "A1");
                ws.AppendChild(dimension);
                XmlElement sheetData = tree.CreateElement("sheetData", UblCommon.MainNs);
                ws.AppendChild(sheetData);

                result[ce] = new WorkingSheet
                {
                    Name = name,
                    Path = path,
                    Tree = tree,
                    ColumnsByDie = new Dictionary<long, UsedBlockExportSnapshot.DieColumnSnapshot>(),
                    LastColumn = 0
                };
            }

            parts[bookPath] = UblXml.Serialize(book);
            parts[relsPath] = UblXml.Serialize(rels);
            parts[typesPath] = UblXml.Serialize(types);
            return result;
        }

        private static void UpdateStyleProperty(Dictionary<string, byte[]> parts, string path, OrderedMap<int, int> mapping, string lastColor)
        {
            XmlDocument custom;
            if (parts.TryGetValue(path, out byte[]? original)) { custom = UblXml.Load(original); }
            else
            {
                custom = new XmlDocument();
                XmlElement rootEl = custom.CreateElement("Properties", UblCommon.CustomNs);
                custom.AppendChild(rootEl);
            }
            XmlElement root = custom.DocumentElement ?? throw new UsedBlockValidationException("自定义属性根节点缺失。");
            Dictionary<string, XmlElement> byName = new Dictionary<string, XmlElement>(StringComparer.Ordinal);
            int newPid = 1;
            foreach (XmlElement prop in UblXml.Children(root))
            {
                byName[prop.GetAttribute("name")] = prop;
                if (int.TryParse(prop.GetAttribute("pid"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) && pid >= newPid)
                {
                    newPid = pid;
                }
            }
            newPid++;

            string jsonMapping = SerializeMapping(mapping);
            string[] names = new string[] { UblCommon.StyleProperty, UblCommon.ColorProperty };
            string[] values = new string[] { jsonMapping, lastColor };
            for (int i = 0; i < names.Length; i++)
            {
                if (!byName.TryGetValue(names[i], out XmlElement? prop))
                {
                    prop = custom.CreateElement("property", UblCommon.CustomNs);
                    prop.SetAttribute("fmtid", "{D5CDD505-2E9C-101B-9397-08002B2CF9AE}");
                    prop.SetAttribute("pid", newPid.ToString(CultureInfo.InvariantCulture));
                    prop.SetAttribute("name", names[i]);
                    newPid++;
                    root.AppendChild(prop);
                }
                UblXml.ClearChildren(prop);
                XmlElement val = custom.CreateElement("lpwstr", UblCommon.VtNs);
                val.InnerText = values[i];
                prop.AppendChild(val);
            }
            parts[path] = UblXml.Serialize(custom);

            XmlDocument ctDoc = UblXml.Load(parts["[Content_Types].xml"]);
            XmlElement ctRoot = ctDoc.DocumentElement ?? throw new UsedBlockValidationException("Excel Content_Types 根节点缺失。");
            bool hasOverride = false;
            foreach (XmlElement e in UblXml.Children(ctRoot))
            {
                if (e.GetAttribute("PartName") == "/" + path) { hasOverride = true; break; }
            }
            if (!hasOverride)
            {
                string ctNs = ctRoot.NamespaceURI.Length > 0 ? ctRoot.NamespaceURI : UblCommon.ContentNs;
                XmlElement ov = ctDoc.CreateElement("Override", ctNs);
                ov.SetAttribute("PartName", "/" + path);
                ov.SetAttribute("ContentType", "application/vnd.openxmlformats-officedocument.custom-properties+xml");
                ctRoot.AppendChild(ov);
                parts["[Content_Types].xml"] = UblXml.Serialize(ctDoc);
            }

            XmlDocument relsDoc = UblXml.Load(parts["_rels/.rels"]);
            XmlElement relsRoot = relsDoc.DocumentElement ?? throw new UsedBlockValidationException("Excel 包关系表根节点缺失。");
            bool hasRel = false;
            HashSet<string> usedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (XmlElement e in UblXml.Children(relsRoot))
            {
                if (e.GetAttribute("Type").EndsWith("/custom-properties", StringComparison.Ordinal)) { hasRel = true; }
                usedIds.Add(e.GetAttribute("Id"));
            }
            if (!hasRel)
            {
                string rNs = relsRoot.NamespaceURI.Length > 0 ? relsRoot.NamespaceURI : UblCommon.PkgRelNs;
                int idx = 1;
                string rid;
                while (usedIds.Contains(rid = "rIdUBL" + idx.ToString(CultureInfo.InvariantCulture))) { idx++; }
                XmlElement rel = relsDoc.CreateElement("Relationship", rNs);
                rel.SetAttribute("Id", rid);
                rel.SetAttribute("Type", UblCommon.RelNs + "/custom-properties");
                rel.SetAttribute("Target", path);
                relsRoot.AppendChild(rel);
                parts["_rels/.rels"] = UblXml.Serialize(relsDoc);
            }
        }

        private static string SerializeMapping(OrderedMap<int, int> mapping)
        {
            StringBuilder sb = new StringBuilder("{");
            for (int i = 0; i < mapping.Items.Count; i++)
            {
                if (i > 0) { sb.Append(','); }
                sb.Append('"').Append(mapping.Items[i].Key.ToString(CultureInfo.InvariantCulture)).Append("\":")
                  .Append(mapping.Items[i].Value.ToString(CultureInfo.InvariantCulture));
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static void WriteChunks(Stream stream, byte[] content, CancellationToken ct)
        {
            int offset = 0;
            while (offset < content.Length)
            {
                ct.ThrowIfCancellationRequested();
                int count = Math.Min(65536, content.Length - offset);
                stream.Write(content, offset, count);
                offset += count;
            }
        }

        private static byte[] WriteZip(byte[] originalRaw, Dictionary<string, byte[]> parts, CancellationToken ct)
        {
            using (MemoryStream output = new MemoryStream())
            {
                HashSet<string> existing = new HashSet<string>(StringComparer.Ordinal);
                using (MemoryStream inMs = new MemoryStream(originalRaw, false))
                using (ZipArchive original = new ZipArchive(inMs, ZipArchiveMode.Read, false))
                {
                    UsedBlockWorkbookReader.ValidatePackageBeforeWrite(original.Entries.Select(e => e.FullName), parts, ct);
                    using (ZipArchive zip = new ZipArchive(output, ZipArchiveMode.Create, true))
                    {
                        foreach (ZipArchiveEntry info in original.Entries)
                        {
                            ZipArchiveEntry entry = zip.CreateEntry(info.FullName, CompressionLevel.Optimal);
                            try { entry.LastWriteTime = info.LastWriteTime; } catch (Exception) { }
                            byte[] content = parts[info.FullName];
                            using (Stream es = entry.Open()) { WriteChunks(es, content, ct); }
                            existing.Add(info.FullName);
                        }
                        List<string> extra = new List<string>();
                        foreach (string name in parts.Keys) { if (!existing.Contains(name)) { extra.Add(name); } }
                        extra.Sort(StringComparer.Ordinal);
                        foreach (string name in extra)
                        {
                            ZipArchiveEntry entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                            byte[] content = parts[name];
                            using (Stream es = entry.Open()) { WriteChunks(es, content, ct); }
                        }
                    }
                }
                return output.ToArray();
            }
        }

        internal static void VerifySources(UsedBlockPlan plan, CancellationToken ct)
        {
            if (plan == null) { throw new ArgumentNullException(nameof(plan)); }
            VerifySources(plan.GetExportSnapshot(), ct);
        }

        internal static void VerifySources(UsedBlockExportSnapshot snapshot, CancellationToken ct)
        {
            List<KeyValuePair<string?, string?>> sources = new List<KeyValuePair<string?, string?>>
            {
                new KeyValuePair<string?, string?>(snapshot.ExcelPath, snapshot.ExcelHash)
            };
            foreach (UsedBlockExportSnapshot.JobSnapshot job in snapshot.Jobs) { sources.Add(new KeyValuePair<string?, string?>(job.Path, job.Sha256)); }
            if (snapshot.Jobs.Length == 0) { sources.Add(new KeyValuePair<string?, string?>(snapshot.JsonPath, snapshot.JsonHash)); }
            foreach (KeyValuePair<string?, string?> pair in sources)
            {
                ct.ThrowIfCancellationRequested();
                string? path = pair.Key;
                if (string.IsNullOrEmpty(path)) { continue; }
                string current;
                try { current = UblCommon.Sha256File(path, ct); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "输入文件 {0} 已无法读取，请修改文件选择后重新解析。", Path.GetFileName(path)), ex);
                }
                if (!string.Equals(current, pair.Value, StringComparison.OrdinalIgnoreCase))
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "输入文件 {0} 在预览后已修改，请重新点击“解析并预览”，再导出。", Path.GetFileName(path)));
                }
            }

            if (snapshot.DataScan != null)
            {
                ImmutableArray<string> paths = snapshot.ColorByPath ? snapshot.DataScan.SourcePaths : snapshot.DataScan.Paths;
                UsedBlockDataScan currentScan = UsedBlockDataScanner.ScanDataSources(paths, ct);
                if (!snapshot.DataScan.TargetsEqual(currentScan.Targets))
                {
                    throw new UsedBlockValidationException("测试数据中的 Die、CE 或 Block 在预览后已变化，请重新解析并预览。");
                }
                if (snapshot.ColorByPath && !snapshot.DataScan.SourceTargetsEqual(currentScan.SourceTargets))
                {
                    throw new UsedBlockValidationException("测试数据的来源目录在预览后已变化，请重新解析并核对分色。");
                }
            }
        }

        internal static void ExportPlan(UsedBlockPlan plan, string destination, CancellationToken ct, Action<string>? reportProgress = null)
        {
            if (plan == null) { throw new ArgumentNullException(nameof(plan)); }
            ExportPlan(plan.GetExportSnapshot(), destination, ct, reportProgress);
        }

        internal static void ExportPlan(UsedBlockExportSnapshot snapshot, string destination, CancellationToken ct, Action<string>? reportProgress = null)
        {
            if (snapshot == null) { throw new ArgumentNullException(nameof(snapshot)); }
            if (string.IsNullOrEmpty(destination)) { throw new UsedBlockValidationException("导出文件的扩展名必须是 .xlsx。"); }
            string output = Path.GetFullPath(destination);
            if (!string.Equals(Path.GetExtension(output), ".xlsx", StringComparison.OrdinalIgnoreCase))
            {
                throw new UsedBlockValidationException("导出文件的扩展名必须是 .xlsx。");
            }
            reportProgress?.Invoke("正在复核输入文件和目录…");
            VerifySources(snapshot, ct);

            List<string?> sourcesToCheck = new List<string?> { snapshot.ExcelPath, snapshot.JsonPath };
            foreach (UsedBlockExportSnapshot.JobSnapshot job in snapshot.Jobs) { sourcesToCheck.Add(job.Path); }
            foreach (string? source in sourcesToCheck)
            {
                if (string.IsNullOrEmpty(source)) { continue; }
                string sourceFull = Path.GetFullPath(source);
                if (string.Equals(output, sourceFull, StringComparison.OrdinalIgnoreCase) ||
                    (File.Exists(output) && string.Equals(Path.GetFullPath(sourceFull), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase)))
                {
                    throw new UsedBlockValidationException("请使用新的文件名，不能覆盖原始输入文件。");
                }
            }

            ct.ThrowIfCancellationRequested();
            byte[] data = ExportBytes(snapshot, ct, reportProgress);
            reportProgress?.Invoke("正在回读并校验导出结果…");
            UsedBlockWorkbook actual = UsedBlockWorkbookReader.ReadWorkbook(data, ct);

            Dictionary<CeDieKey, HashSet<long>> expected = new Dictionary<CeDieKey, HashSet<long>>();
            foreach (KeyValuePair<long, UsedBlockExportSnapshot.SheetSnapshot> sheetKv in snapshot.Workbook.Sheets)
            {
                foreach (KeyValuePair<long, UsedBlockExportSnapshot.DieColumnSnapshot> colKv in sheetKv.Value.ColumnsByDie)
                {
                    expected[new CeDieKey(sheetKv.Key, colKv.Key)] = new HashSet<long>(colKv.Value.Blocks);
                }
            }
            foreach (UsedBlockExportSnapshot.ChangeSnapshot c in snapshot.Changes) { expected[new CeDieKey(c.Ce, c.Die)] = new HashSet<long>(c.After); }

            foreach (KeyValuePair<CeDieKey, HashSet<long>> kv in expected)
            {
                ct.ThrowIfCancellationRequested();
                UsedBlockDieColumn? col = null;
                if (actual.Sheets.TryGetValue(kv.Key.Ce, out UsedBlockSheet? sheet))
                {
                    sheet.ColumnsByDie.TryGetValue(kv.Key.Die, out col);
                }
                if (col == null || !col.Blocks.SetEquals(kv.Value))
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "导出校验失败：CE{0} / Die {1} 的数据不一致。", kv.Key.Ce, kv.Key.Die));
                }
            }

            foreach (UsedBlockExportSnapshot.ChangeSnapshot change in snapshot.Changes)
            {
                if (change.Before.Count > 0)
                {
                    UsedBlockDieColumn result = actual.Sheets[change.Ce].ColumnsByDie[change.Die];
                    UsedBlockExportSnapshot.DieColumnSnapshot original = snapshot.Workbook.Sheets[change.Ce].ColumnsByDie[change.Die];
                    foreach (long b in change.Before)
                    {
                        if (result.Styles[b] != original.Styles[b])
                        {
                            throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "导出校验失败：CE{0} / Die {1} 的原有 Block 样式发生变化。", change.Ce, change.Die));
                        }
                    }
                }
            }

            foreach (UsedBlockExportSnapshot.ColorGroupSnapshot group in snapshot.ColorGroups)
            {
                ct.ThrowIfCancellationRequested();
                string colorSix = group.Color.Substring(group.Color.Length - 6);
                foreach (KeyValuePair<CeDieKey, ImmutableHashSet<long>> kv in group.Blocks)
                {
                    UsedBlockDieColumn result = actual.Sheets[kv.Key.Ce].ColumnsByDie[kv.Key.Die];
                    foreach (long b in kv.Value)
                    {
                        HashSet<string> resolved = actual.ColorsByStyle[result.Styles[b]];
                        if (resolved.Count != 1 || !resolved.Contains(colorSix))
                        {
                            throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "导出校验失败：CE{0} / Die {1} 的新增 Block 标色不一致。", kv.Key.Ce, kv.Key.Die));
                        }
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            reportProgress?.Invoke("正在保存 Excel…");
            string? parent = Path.GetDirectoryName(output);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            {
                throw new UsedBlockValidationException("导出目标文件夹不存在：" + (parent ?? destination));
            }
            string temp = Path.Combine(parent, ".used_blocks_" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (FileStream fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    WriteChunks(fs, data, ct);
                    fs.Flush(true);
                }
                ct.ThrowIfCancellationRequested();
                // 目标被占用或文件系统不支持原子替换时直接失败，不能退回覆盖复制。
                if (File.Exists(output)) { File.Replace(temp, output, null); }
                else { File.Move(temp, output); }
            }
            finally
            {
                try { if (File.Exists(temp)) { File.Delete(temp); } } catch (Exception) { }
            }
        }
    }
}
