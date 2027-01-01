using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Workbench.Core.Contracts;
using Workbench.Core.UsedBlocks;
using Xunit;

namespace Workbench.Tests.Core.M4
{
    [Trait("Category", "Core")]
    public sealed class UsedBlocksTests : IDisposable
    {
        private const string NsMain = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private const string NsRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private const string NsPkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _runDir;
        private readonly byte[] _baseRaw;
        private readonly UsedBlockWorkbook _baseWb;
        private readonly IUsedBlocksService _service = new UsedBlocksService();

        public UsedBlocksTests()
        {
            _runDir = Path.Combine(Path.GetTempPath(), "wb-usedblocks-core-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_runDir);
            _baseRaw = NewFixtureRawBook();
            _baseWb = UsedBlockEngine.ReadWorkbook(_baseRaw);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_runDir))
                {
                    Directory.Delete(_runDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup of isolated temp directory.
            }
        }

        #region Helpers

        private string WriteUtf8(string relativePath, string content)
        {
            string full = Path.Combine(_runDir, relativePath);
            string? parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent)) { Directory.CreateDirectory(parent); }
            File.WriteAllText(full, content, Utf8NoBom);
            return full;
        }

        private string WriteBytes(string relativePath, byte[] bytes)
        {
            string full = Path.Combine(_runDir, relativePath);
            string? parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent)) { Directory.CreateDirectory(parent); }
            File.WriteAllBytes(full, bytes);
            return full;
        }

        private static UsedBlockValidationException AssertValidationError(Action action, string? expectedSubstring = null)
        {
            UsedBlockValidationException ex = Assert.Throws<UsedBlockValidationException>(action);
            if (!string.IsNullOrEmpty(expectedSubstring))
            {
                Assert.Contains(expectedSubstring, ex.Message, StringComparison.Ordinal);
            }
            return ex;
        }

        private static Dictionary<string, byte[]> NewFixtureParts()
        {
            return new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["[Content_Types].xml"] = Utf8NoBom.GetBytes(
                    "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                    "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                    "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                    "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                    "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
                    "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                    "<Override PartName=\"/xl/worksheets/sheet2.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                    "</Types>"),
                ["_rels/.rels"] = Utf8NoBom.GetBytes(
                    $"<Relationships xmlns=\"{NsPkgRel}\"><Relationship Id=\"rId1\" Type=\"{NsRel}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>"),
                ["xl/workbook.xml"] = Utf8NoBom.GetBytes(
                    $"<workbook xmlns=\"{NsMain}\" xmlns:r=\"{NsRel}\"><sheets><sheet name=\"CE0\" sheetId=\"1\" r:id=\"rId1\"/><sheet name=\"CE1\" sheetId=\"2\" r:id=\"rId2\"/></sheets></workbook>"),
                ["xl/_rels/workbook.xml.rels"] = Utf8NoBom.GetBytes(
                    $"<Relationships xmlns=\"{NsPkgRel}\"><Relationship Id=\"rId1\" Type=\"{NsRel}/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"{NsRel}/worksheet\" Target=\"/xl/worksheets/sheet2.xml\"/></Relationships>"),
                ["xl/styles.xml"] = Utf8NoBom.GetBytes(
                    $"<styleSheet xmlns=\"{NsMain}\"><fonts count=\"1\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts><fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills><borders count=\"1\"><border/></borders><cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs><cellXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/></cellXfs></styleSheet>"),
                ["xl/worksheets/sheet1.xml"] = Utf8NoBom.GetBytes(
                    $"<worksheet xmlns=\"{NsMain}\"><dimension ref=\"A1:B5\"/><sheetData>" +
                    "<row r=\"1\"><c r=\"A1\" t=\"n\"><v>1</v></c><c r=\"B1\" t=\"inlineStr\"><is><t>2</t></is></c></row>" +
                    "<row r=\"2\"><c r=\"A2\" t=\"n\"><v>62</v></c><c r=\"B2\" t=\"n\"><v>99</v></c></row>" +
                    "<row r=\"3\"><c r=\"A3\" t=\"inlineStr\"><is><t>60</t></is></c></row>" +
                    "<row r=\"4\"><c r=\"A4\" t=\"n\"><v>60</v></c></row>" +
                    "<row r=\"5\"><c r=\"A5\" s=\"0\"/></row>" +
                    "</sheetData></worksheet>"),
                ["xl/worksheets/sheet2.xml"] = Utf8NoBom.GetBytes(
                    $"<worksheet xmlns=\"{NsMain}\"><dimension ref=\"A1:B2\"/><sheetData>" +
                    "<row r=\"1\"><c r=\"A1\" t=\"n\"><v>1</v></c><c r=\"B1\" t=\"n\"><v>2</v></c></row>" +
                    "<row r=\"2\"><c r=\"A2\" t=\"n\"><v>80</v></c><c r=\"B2\" t=\"n\"><v>81</v></c></row>" +
                    "</sheetData></worksheet>")
            };
        }

        private static byte[] PackParts(IDictionary<string, byte[]> parts)
        {
            using MemoryStream ms = new MemoryStream();
            using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (KeyValuePair<string, byte[]> kv in parts)
                {
                    ZipArchiveEntry entry = zip.CreateEntry(kv.Key, CompressionLevel.Optimal);
                    using Stream st = entry.Open();
                    st.Write(kv.Value, 0, kv.Value.Length);
                }
            }
            return ms.ToArray();
        }

        private static Dictionary<string, byte[]> ExpandParts(byte[] raw)
        {
            Dictionary<string, byte[]> map = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            using MemoryStream ms = new MemoryStream(raw, writable: false);
            using ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Read);
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                using Stream st = entry.Open();
                using MemoryStream copy = new MemoryStream();
                st.CopyTo(copy);
                map[entry.FullName] = copy.ToArray();
            }
            return map;
        }

        private static byte[] NewFixtureRawBook() => PackParts(NewFixtureParts());

        private static byte[] EditXmlPart(byte[] raw, string part, string oldText, string newText)
        {
            Dictionary<string, byte[]> parts = ExpandParts(raw);
            string text = Utf8NoBom.GetString(parts[part]);
            Assert.Contains(oldText, text, StringComparison.Ordinal);
            parts[part] = Utf8NoBom.GetBytes(text.Replace(oldText, newText, StringComparison.Ordinal));
            return PackParts(parts);
        }

        private sealed record StyleSpec(string AttrName, string AttrValue, int NumFmt);

        private static byte[] AddFormattedStyles(
            byte[] raw,
            StyleSpec[] formats,
            Dictionary<int, Dictionary<string, int>> assignments,
            string indexedRgb = "",
            string themeRgb = "")
        {
            Dictionary<string, byte[]> parts = ExpandParts(raw);
            XmlDocument styles = new XmlDocument();
            styles.LoadXml(Utf8NoBom.GetString(parts["xl/styles.xml"]));
            XmlNamespaceManager nsm = new XmlNamespaceManager(styles.NameTable);
            nsm.AddNamespace("m", NsMain);
            XmlElement fills = (XmlElement)styles.SelectSingleNode("/m:styleSheet/m:fills", nsm)!;
            XmlElement xfs = (XmlElement)styles.SelectSingleNode("/m:styleSheet/m:cellXfs", nsm)!;
            List<string> indices = new List<string>();
            int fIndex = fills.SelectNodes("m:fill", nsm)!.Count;
            int xIndex = xfs.SelectNodes("m:xf", nsm)!.Count;

            foreach (StyleSpec fmt in formats)
            {
                XmlElement xf = (XmlElement)xfs.SelectNodes("m:xf", nsm)![0]!.CloneNode(true);
                xf.SetAttribute("fillId", fIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                xf.SetAttribute("applyFill", "1");
                xf.SetAttribute("numFmtId", fmt.NumFmt.ToString(System.Globalization.CultureInfo.InvariantCulture));
                xfs.AppendChild(xf);

                XmlElement fill = styles.CreateElement("fill", NsMain);
                XmlElement pattern = styles.CreateElement("patternFill", NsMain);
                pattern.SetAttribute("patternType", "solid");
                XmlElement fg = styles.CreateElement("fgColor", NsMain);
                fg.SetAttribute(fmt.AttrName == "theme" ? "theme" : "rgb", fmt.AttrValue);
                pattern.AppendChild(fg);
                fill.AppendChild(pattern);
                fills.AppendChild(fill);

                indices.Add(xIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
                fIndex++;
                xIndex++;
            }

            fills.SetAttribute("count", fills.SelectNodes("m:fill", nsm)!.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            xfs.SetAttribute("count", xfs.SelectNodes("m:xf", nsm)!.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));

            if (!string.IsNullOrEmpty(indexedRgb))
            {
                XmlElement colors = styles.CreateElement("colors", NsMain);
                XmlElement ic = styles.CreateElement("indexedColors", NsMain);
                XmlElement rc = styles.CreateElement("rgbColor", NsMain);
                rc.SetAttribute("rgb", indexedRgb);
                ic.AppendChild(rc);
                colors.AppendChild(ic);
                styles.DocumentElement!.AppendChild(colors);
            }

            parts["xl/styles.xml"] = SerializeXml(styles);

            if (!string.IsNullOrEmpty(themeRgb))
            {
                Dictionary<string, string> slotColors = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["lt1"] = "FFFFFF",
                    ["dk1"] = "000000",
                    ["lt2"] = "EEEEEE",
                    ["dk2"] = "222222",
                    ["accent1"] = themeRgb,
                    ["accent2"] = "778899",
                    ["accent3"] = "778899",
                    ["accent4"] = "778899",
                    ["accent5"] = "778899",
                    ["accent6"] = "778899",
                    ["hlink"] = "0000FF",
                    ["folHlink"] = "AA00FF"
                };
                string[] ordered = { "lt1", "dk1", "lt2", "dk2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink" };
                string colorsXml = string.Concat(ordered.Select(n => $"<a:{n}><a:srgbClr val=\"{slotColors[n]}\"/></a:{n}>"));
                string themeXml = $"<a:theme xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"><a:themeElements><a:clrScheme name=\"Fixture\">{colorsXml}</a:clrScheme></a:themeElements></a:theme>";
                parts["xl/theme/custom-theme.xml"] = Utf8NoBom.GetBytes(themeXml);
                string relsXml = Utf8NoBom.GetString(parts["xl/_rels/workbook.xml.rels"]).Replace(
                    "</Relationships>",
                    $"<Relationship xmlns=\"{NsPkgRel}\" Id=\"rIdTheme\" Type=\"{NsRel}/theme\" Target=\"theme/custom-theme.xml\"/></Relationships>",
                    StringComparison.Ordinal);
                parts["xl/_rels/workbook.xml.rels"] = Utf8NoBom.GetBytes(relsXml);
            }

            foreach (KeyValuePair<int, Dictionary<string, int>> ceEntry in assignments)
            {
                string path = $"xl/worksheets/sheet{ceEntry.Key + 1}.xml";
                XmlDocument sheetDoc = new XmlDocument();
                sheetDoc.LoadXml(Utf8NoBom.GetString(parts[path]));
                XmlNamespaceManager nsm2 = new XmlNamespaceManager(sheetDoc.NameTable);
                nsm2.AddNamespace("m", NsMain);
                foreach (KeyValuePair<string, int> cellEntry in ceEntry.Value)
                {
                    XmlElement node = (XmlElement)sheetDoc.SelectSingleNode($"//m:c[@r='{cellEntry.Key}']", nsm2)!;
                    node.SetAttribute("s", indices[cellEntry.Value]);
                }
                parts[path] = SerializeXml(sheetDoc);
            }

            return PackParts(parts);
        }

        private static byte[] SerializeXml(XmlDocument doc)
        {
            using MemoryStream ms = new MemoryStream();
            XmlWriterSettings settings = new XmlWriterSettings { Encoding = Utf8NoBom, OmitXmlDeclaration = false };
            using (XmlWriter writer = XmlWriter.Create(ms, settings))
            {
                doc.Save(writer);
            }
            return ms.ToArray();
        }

        private static UsedBlockScriptJob MakeJob(string json, long[] dies, string path = "")
        {
            UsedBlockScript script = UsedBlockEngine.ReadScript(Utf8NoBom.GetBytes(json));
            return new UsedBlockScriptJob(script, dies, path, string.Empty);
        }

        private static UsedBlockPlan MakePlan(
            UsedBlockWorkbook wb,
            UsedBlockScriptJob[] jobs,
            bool colorByScript = false,
            bool colorByPath = false,
            UsedBlockDataScan? scan = null)
        {
            return UsedBlockEngine.MakeMultiPlan(wb, jobs.ToList(), scan, colorByScript, colorByPath);
        }

        private static bool HasFill(UsedBlockWorkbook wb, long ce, long die, long block, string hex6)
        {
            int st = wb.Sheets[ce].ColumnsByDie[die].Styles[block];
            return wb.ColorsByStyle[st].Contains(hex6);
        }

        private static int GetStyleCount(byte[] raw, string nodeName)
        {
            XmlDocument doc = new XmlDocument();
            doc.LoadXml(Utf8NoBom.GetString(ExpandParts(raw)["xl/styles.xml"]));
            XmlNamespaceManager nsm = new XmlNamespaceManager(doc.NameTable);
            nsm.AddNamespace("m", NsMain);
            string parent = nodeName == "fills" ? "fills" : "cellXfs";
            return doc.SelectNodes($"/m:styleSheet/m:{parent}/m:*", nsm)!.Count;
        }

        private static string[] ReadColumnOrderedNumbers(byte[] raw, long ce, long die)
        {
            UsedBlockWorkbook wb = UsedBlockEngine.ReadWorkbook(raw);
            UsedBlockSheet sheet = wb.Sheets[ce];
            UsedBlockDieColumn col = sheet.ColumnsByDie[die];
            XmlNamespaceManager nsm = new XmlNamespaceManager(sheet.Tree.NameTable);
            nsm.AddNamespace("m", NsMain);
            List<string> result = new List<string>();
            foreach (XmlElement node in sheet.Tree.SelectNodes("/m:worksheet/m:sheetData/m:row/m:c", nsm)!)
            {
                string addr = node.GetAttribute("r");
                int idx = 0;
                while (idx < addr.Length && char.IsLetter(addr[idx])) { idx++; }
                int rowNum = int.Parse(addr.Substring(idx), System.Globalization.CultureInfo.InvariantCulture);
                if (rowNum <= 1) { continue; }
                int cnum = 0;
                for (int i = 0; i < idx; i++) { cnum = cnum * 26 + (addr[i] - 'A' + 1); }
                if (cnum == col.Col)
                {
                    XmlNode? v = node.SelectSingleNode("m:v", nsm);
                    if (v != null) { result.Add(v.InnerText); }
                }
            }
            return result.ToArray();
        }

        #endregion

        [Fact]
        public void ParseDiesAndCompact_HandlesMixedDelimitersAndRejectsInvalidInputs()
        {
            Assert.Equal("1,2,3,4,8,12,13,14,15,16", string.Join(",", UsedBlockEngine.ParseDies("1-4，8；12-16,4")));
            Assert.Equal("0,2,3", string.Join(",", UsedBlockEngine.ParseDies("0  2 - 3")));

            string[] invalid = { "", "3-1", "-1", "2.5", "A", "1,,2", ",1", "1,", "1-999999999" };
            foreach (string bad in invalid)
            {
                AssertValidationError(() => UsedBlockEngine.ParseDies(bad));
            }

            Assert.Equal("60-63, 616-619", UsedBlockEngine.Compact(new long[] { 63, 60, 62, 61, 616, 618, 617, 619 }));
            Assert.Equal("1-3, 5", UsedBlockEngine.Compact(new long[] { 3, 1, 2, 1, 3, 5 }));
            Assert.Equal("—", UsedBlockEngine.Compact(Array.Empty<long>()));
        }

        [Fact]
        public void ReadScript_SupportsBomTopLevelIgnoredItemsAndStrictJsonValidation()
        {
            UsedBlockScript s1 = UsedBlockEngine.ReadScript(Utf8NoBom.GetBytes(
                "{\"read\":{\"CE\":[0,1],\"specifiedblock\":[\"616-619\",\"60-63\",62]},\"erase_2\":{\"CE\":[1],\"specifiedblock\":[\"70\"]}}"));
            Dictionary<long, HashSet<long>> by1 = s1.ByCe();
            Assert.Equal(8, by1[0].Count);
            Assert.Contains(616L, by1[0]);
            Assert.Equal(9, by1[1].Count);
            Assert.Contains(70L, by1[1]);

            UsedBlockScript s2 = UsedBlockEngine.ReadScript(Utf8NoBom.GetBytes(
                "{\"good\":{\"CE\":[0],\"specifiedblock\":[\"1\"]},\"no_ce\":{\"specifiedblock\":null},\"no_block\":{\"CE\":\"all\"},\"background_PECycle\":{\"previous_PE\":{\"CE\":[9],\"specifiedblock\":[900]}}}"));
            Assert.Single(s2.Cases);
            Assert.Equal(3, s2.Ignored.Count);
            Assert.Equal("缺少 CE", s2.Ignored[0].Reason);

            byte[] bomPayload = new byte[] { 0xEF, 0xBB, 0xBF }
                .Concat(Utf8NoBom.GetBytes("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"0\"]}}"))
                .ToArray();
            UsedBlockScript s3 = UsedBlockEngine.ReadScript(bomPayload);
            Assert.Single(s3.Cases);
            Assert.Contains(0L, s3.Cases[0].Blocks);

            string[] invalidScripts =
            {
                "{\"read\":{\"CE\":[],\"specifiedblock\":[1]}}",
                "{\"read\":{\"CE\":[0],\"specifiedblock\":[]}}",
                "{\"read\":{\"CE\":null,\"specifiedblock\":[1]}}",
                "{\"read\":{\"CE\":[true],\"specifiedblock\":[1]}}",
                "{\"read\":{\"CE\":[0],\"specifiedblock\":[false]}}",
                "{\"read\":{\"CE\":[0],\"specifiedblock\":[\"5-2\"]}}",
                "{\"read\":{\"CE\":[0],\"specifiedblock\":[\"all\"]}}",
                "{\"read\":{\"CE\":[0],\"specifiedblock\":[1.5]}}",
                "{\"read\":{\"CE\":[0],\"specifiedblock\":[1.0]}}",
                "{\"read\":{\"CE\":[0],\"specifiedblock\":[1e2]}}",
                "{\"root\":null}",
                "{\"root\":[]}",
                "[]",
                "{\"root\":{}}",
                "{\"read\":{\"CE\":[0],\"specifiedblock\":[NaN]}}",
                "{\"read\":{\"CE\":[0],\"specifiedblock\":[Infinity]}}"
            };
            foreach (string bad in invalidScripts)
            {
                AssertValidationError(() => UsedBlockEngine.ReadScript(Utf8NoBom.GetBytes(bad)));
            }

            AssertValidationError(
                () => UsedBlockEngine.ReadScript(Utf8NoBom.GetBytes("{\"root\":{\"read\":{\"CE\":[0],\"CE\":[1],\"specifiedblock\":[1]}}}")),
                "重复");
            AssertValidationError(
                () => UsedBlockEngine.ReadScript(Utf8NoBom.GetBytes("{\"root\":{\"cfg\":{\"a\":1,\"a\":2},\"read\":{\"CE\":[0],\"specifiedblock\":[1]}}}")),
                "重复");
            AssertValidationError(
                () => UsedBlockEngine.ReadScript(Utf8NoBom.GetBytes("{\"root\":{\"config\":{\"specifiedblock\":[1]}}}")));
        }

        [Fact]
        public void WorkbookParsingAndValidation_EnforcesStructureAndNumericRules()
        {
            Assert.Equal(2, _baseWb.Sheets[0].ColumnsByDie[1].Blocks.Count);
            Assert.Contains(60L, _baseWb.Sheets[0].ColumnsByDie[1].Blocks);
            Assert.Equal(3, _baseWb.Sheets[0].ColumnsByDie[1].RawCount);

            UsedBlockScriptJob largeJob = MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"1-524288\"]}}", new long[] { 1, 2 });
            AssertValidationError(() => MakePlan(_baseWb, new[] { largeJob }), "分批处理");

            UsedBlockScriptJob missingCe = MakeJob("{\"read\":{\"CE\":[2],\"specifiedblock\":[1]}}", new long[] { 1 }, "M.json");
            AssertValidationError(() => MakePlan(_baseWb, new[] { missingCe }), "缺少 CE2");

            UsedBlockScriptJob missingDie = MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[1]}}", new long[] { 1, 3 });
            AssertValidationError(() => MakePlan(_baseWb, new[] { missingDie }), "缺少 Die：3");

            byte[] dupHeader = EditXmlPart(_baseRaw, "xl/worksheets/sheet1.xml", "<t>2</t>", "<t>1</t>");
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(dupHeader), "表头重复");

            byte[] formula = EditXmlPart(_baseRaw, "xl/worksheets/sheet1.xml", "<v>62</v>", "<f>60+2</f><v>62</v>");
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(formula), "公式");

            byte[] noHead = EditXmlPart(_baseRaw, "xl/worksheets/sheet1.xml", "<c r=\"A1\" t=\"n\"><v>1</v></c>", "<c r=\"A1\"/>");
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(noHead), "缺少 Die");

            foreach (string badNum in new[] { "1.2", "-1", "NaN" })
            {
                byte[] badBook = EditXmlPart(_baseRaw, "xl/worksheets/sheet1.xml", "<v>62</v>", $"<v>{badNum}</v>");
                AssertValidationError(() => UsedBlockEngine.ReadWorkbook(badBook));
            }

            byte[] sci = EditXmlPart(_baseRaw, "xl/worksheets/sheet1.xml", "<v>62</v>", "<v>6.2e1</v>");
            Assert.Contains(62L, UsedBlockEngine.ReadWorkbook(sci).Sheets[0].ColumnsByDie[1].Blocks);

            byte[] decInt = EditXmlPart(_baseRaw, "xl/worksheets/sheet1.xml", "<v>62</v>", "<v>62.000</v>");
            Assert.Contains(62L, UsedBlockEngine.ReadWorkbook(decInt).Sheets[0].ColumnsByDie[1].Blocks);
        }

        [Fact]
        public void BasicExportColorsAndStyleRetention_PreserveUnmodifiedPartsAndAvoidCollisions()
        {
            UsedBlockScriptJob jMain = MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"60-63\",\"616-619\"]}}", new long[] { 1 }, "S.json");
            UsedBlockPlan pMain = MakePlan(_baseWb, new[] { jMain });
            Assert.Equal(6, pMain.Changes[0].Added.Count);
            Assert.Equal(1, pMain.Changes[0].Duplicates);

            byte[] outMain = UsedBlockEngine.ExportBytes(pMain);
            Assert.Equal("60,61,62,63,616,617,618,619", string.Join(",", ReadColumnOrderedNumbers(outMain, 0, 1)));
            Assert.Equal(_baseWb.Parts["xl/worksheets/sheet2.xml"], ExpandParts(outMain)["xl/worksheets/sheet2.xml"]);
            Assert.Equal(_baseWb.Parts["xl/workbook.xml"], ExpandParts(outMain)["xl/workbook.xml"]);

            UsedBlockScriptJob jTwoCe = MakeJob("{\"r1\":{\"CE\":[0,1],\"specifiedblock\":[1]},\"r2\":{\"CE\":[1],\"specifiedblock\":[2]}}", new long[] { 1, 2 }, "T.json");
            UsedBlockWorkbook wbTwoCe = UsedBlockEngine.ReadWorkbook(UsedBlockEngine.ExportBytes(MakePlan(_baseWb, new[] { jTwoCe })));
            Assert.True(wbTwoCe.Sheets[0].ColumnsByDie[1].Blocks.SetEquals(new long[] { 1, 60, 62 }));
            Assert.True(wbTwoCe.Sheets[0].ColumnsByDie[2].Blocks.SetEquals(new long[] { 1, 99 }));
            Assert.True(wbTwoCe.Sheets[1].ColumnsByDie[1].Blocks.SetEquals(new long[] { 1, 2, 80 }));
            Assert.True(wbTwoCe.Sheets[1].ColumnsByDie[2].Blocks.SetEquals(new long[] { 1, 2, 81 }));

            UsedBlockWorkbook wbHi = UsedBlockEngine.ReadWorkbook(outMain);
            Assert.Equal("FFDDF4E7", pMain.HighlightColor);
            string hiSix = pMain.HighlightColor!.Substring(2);
            Assert.True(HasFill(wbHi, 0, 1, 61, hiSix));
            Assert.False(HasFill(wbHi, 0, 1, 60, hiSix));

            UsedBlockPlan pSecond = MakePlan(wbHi, new[] { jMain });
            byte[] outSecond = UsedBlockEngine.ExportBytes(pSecond);
            Assert.Empty(pSecond.Changes[0].Added);
            Assert.Null(pSecond.HighlightColor);
            Assert.Equal(GetStyleCount(outMain, "fills"), GetStyleCount(outSecond, "fills"));
            Assert.Equal(GetStyleCount(outMain, "xfs"), GetStyleCount(outSecond, "xfs"));

            UsedBlockWorkbook wbBatch = _baseWb;
            HashSet<string> usedBatchColors = new HashSet<string>(StringComparer.Ordinal);
            List<(long Ce, long Die, long Block, string Hex)> history = new List<(long, long, long, string)>();
            foreach ((long Ce, long Die, long Block) item in new[] { (0L, 1L, 61L), (1L, 2L, 3L), (0L, 1L, 2L) })
            {
                UsedBlockScriptJob jb = MakeJob($"{{\"read\":{{\"CE\":[{item.Ce}],\"specifiedblock\":[{item.Block}]}}}}", new[] { item.Die }, "B.json");
                UsedBlockPlan pb = MakePlan(wbBatch, new[] { jb });
                wbBatch = UsedBlockEngine.ReadWorkbook(UsedBlockEngine.ExportBytes(pb));
                string hex = pb.HighlightColor!.Substring(2);
                Assert.True(HasFill(wbBatch, item.Ce, item.Die, item.Block, hex));
                Assert.True(usedBatchColors.Add(hex));
                history.Add((item.Ce, item.Die, item.Block, hex));
            }
            foreach ((long Ce, long Die, long Block, string Hex) h in history)
            {
                Assert.True(HasFill(wbBatch, h.Ce, h.Die, h.Block, h.Hex));
            }

            // External manual fills and numFmtId retention.
            StyleSpec[] fmtA = { new StyleSpec("rgb", "00DDF4E7", 1), new StyleSpec("rgb", "FFFF0000", 3) };
            byte[] fmtRaw = AddFormattedStyles(NewFixtureRawBook(), fmtA, new Dictionary<int, Dictionary<string, int>>
            {
                [0] = new Dictionary<string, int> { ["A2"] = 0, ["B2"] = 1 }
            });
            UsedBlockPlan pFmt = MakePlan(UsedBlockEngine.ReadWorkbook(fmtRaw), new[] { MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"60-63\"]}}", new long[] { 1, 2 }) });
            byte[] fmtOutBytes = UsedBlockEngine.ExportBytes(pFmt);
            UsedBlockWorkbook outFmt = UsedBlockEngine.ReadWorkbook(fmtOutBytes);
            string pSix = pFmt.HighlightColor!.Substring(2);
            Assert.NotEqual("DDF4E7", pSix);
            Assert.NotEqual("FF0000", pSix);
            Assert.True(HasFill(outFmt, 0, 1, 62, "DDF4E7"));
            Assert.True(HasFill(outFmt, 0, 2, 99, "FF0000"));
            XmlDocument fmtStyles = new XmlDocument();
            fmtStyles.LoadXml(Utf8NoBom.GetString(ExpandParts(fmtOutBytes)["xl/styles.xml"]));
            XmlNamespaceManager nsFmt = new XmlNamespaceManager(fmtStyles.NameTable);
            nsFmt.AddNamespace("m", NsMain);
            XmlNodeList xfNodes = fmtStyles.SelectNodes("/m:styleSheet/m:cellXfs/m:xf", nsFmt)!;
            Assert.Equal("1", ((XmlElement)xfNodes[outFmt.Sheets[0].ColumnsByDie[1].Styles[61]]!).GetAttribute("numFmtId"));
            Assert.Equal("3", ((XmlElement)xfNodes[outFmt.Sheets[0].ColumnsByDie[2].Styles[61]]!).GetAttribute("numFmtId"));

            // Duplicate blocks keep the first colored style.
            byte[] rawDup = EditXmlPart(NewFixtureRawBook(), "xl/worksheets/sheet1.xml", "<c r=\"A5\" s=\"0\"/>", "<c r=\"A5\" t=\"n\"><v>60</v></c>");
            byte[] dupFmt = AddFormattedStyles(
                rawDup,
                new[] { new StyleSpec("rgb", "FFDDF4E7", 0), new StyleSpec("rgb", "FFFF0000", 0) },
                new Dictionary<int, Dictionary<string, int>> { [0] = new Dictionary<string, int> { ["A4"] = 0, ["A5"] = 1 } });
            byte[] outDupBytes = UsedBlockEngine.ExportBytes(MakePlan(UsedBlockEngine.ReadWorkbook(dupFmt), new[] { MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[61]}}", new long[] { 1 }) }));
            Assert.Equal(1, ReadColumnOrderedNumbers(outDupBytes, 0, 1).Count(v => v == "60"));
            Assert.True(HasFill(UsedBlockEngine.ReadWorkbook(outDupBytes), 0, 1, 60, "DDF4E7"));

            // Theme color fill recognition & avoidance.
            byte[] thRaw = AddFormattedStyles(
                NewFixtureRawBook(),
                new[] { new StyleSpec("theme", "4", 0) },
                new Dictionary<int, Dictionary<string, int>> { [1] = new Dictionary<string, int> { ["B2"] = 0 } },
                themeRgb: "DDF4E7");
            UsedBlockWorkbook wbTh = UsedBlockEngine.ReadWorkbook(thRaw);
            UsedBlockPlan pTh = MakePlan(wbTh, new[] { jMain });
            byte[] outThBytes = UsedBlockEngine.ExportBytes(pTh);
            Assert.Contains("DDF4E7", wbTh.UsedFillColors);
            Assert.NotEqual("FFDDF4E7", pTh.HighlightColor);
            Assert.Equal(wbTh.Parts["xl/worksheets/sheet2.xml"], ExpandParts(outThBytes)["xl/worksheets/sheet2.xml"]);

            // Custom indexed color fill recognition & avoidance.
            byte[] ixBase = AddFormattedStyles(
                NewFixtureRawBook(),
                new[] { new StyleSpec("rgb", "TEMPIDX", 0) },
                new Dictionary<int, Dictionary<string, int>> { [1] = new Dictionary<string, int> { ["B2"] = 0 } },
                indexedRgb: "FFDDF4E7");
            Dictionary<string, byte[]> ixParts = ExpandParts(ixBase);
            ixParts["xl/styles.xml"] = Utf8NoBom.GetBytes(Utf8NoBom.GetString(ixParts["xl/styles.xml"]).Replace("rgb=\"TEMPIDX\"", "indexed=\"0\"", StringComparison.Ordinal));
            UsedBlockWorkbook wbIx = UsedBlockEngine.ReadWorkbook(PackParts(ixParts));
            UsedBlockPlan pIx = MakePlan(wbIx, new[] { jMain });
            Assert.Contains("DDF4E7", wbIx.UsedFillColors);
            Assert.NotEqual("FFDDF4E7", pIx.HighlightColor);

            // Header / blank cell fill does not reserve color quota.
            byte[] decRaw = AddFormattedStyles(
                NewFixtureRawBook(),
                new[] { new StyleSpec("rgb", "FFDDF4E7", 0) },
                new Dictionary<int, Dictionary<string, int>> { [0] = new Dictionary<string, int> { ["B1"] = 0, ["A5"] = 0 } });
            Assert.Equal("FFDDF4E7", MakePlan(UsedBlockEngine.ReadWorkbook(decRaw), new[] { jMain }).HighlightColor);

            // Row and column inherited styles stay attached to sorted blocks.
            byte[] inheritedBase = AddFormattedStyles(NewFixtureRawBook(), new[] { new StyleSpec("rgb", "FFDDF4E7", 0) }, new Dictionary<int, Dictionary<string, int>>());
            foreach ((string Old, string New) repl in new[]
            {
                ("<row r=\"2\">", "<row r=\"2\" s=\"1\" customFormat=\"1\">"),
                ("<sheetData>", "<cols><col min=\"1\" max=\"1\" style=\"1\"/></cols><sheetData>")
            })
            {
                UsedBlockWorkbook inhWb = UsedBlockEngine.ReadWorkbook(EditXmlPart(inheritedBase, "xl/worksheets/sheet1.xml", repl.Old, repl.New));
                UsedBlockPlan pInh = MakePlan(inhWb, new[] { MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[61]}}", new long[] { 1 }) });
                UsedBlockWorkbook outInh = UsedBlockEngine.ReadWorkbook(UsedBlockEngine.ExportBytes(pInh));
                Assert.True(HasFill(outInh, 0, 1, 62, "DDF4E7"));
                Assert.True(HasFill(outInh, 0, 1, 61, pInh.HighlightColor!.Substring(2)));
                Assert.NotEqual("FFDDF4E7", pInh.HighlightColor);
            }

            // 20 consecutive batches use 20 distinct colors.
            UsedBlockWorkbook wb20 = UsedBlockEngine.ReadWorkbook(NewFixtureRawBook());
            HashSet<string> seen20 = new HashSet<string>(StringComparer.Ordinal);
            for (int b = 0; b < 20; b++)
            {
                UsedBlockPlan p20 = MakePlan(wb20, new[] { MakeJob($"{{\"read\":{{\"CE\":[0],\"specifiedblock\":[{b}]}}}}", new long[] { 1 }) });
                wb20 = UsedBlockEngine.ReadWorkbook(UsedBlockEngine.ExportBytes(p20));
                Assert.True(seen20.Add(p20.HighlightColor!));
            }
            Assert.Equal(20, seen20.Count);

            // ExportBytes is pure / deterministic.
            UsedBlockPlan planImm = MakePlan(_baseWb, new[] { jMain });
            string beforeXml = planImm.Workbook.Sheets[0].Tree.OuterXml;
            byte[] exp1 = UsedBlockEngine.ExportBytes(planImm);
            byte[] exp2 = UsedBlockEngine.ExportBytes(planImm);
            Assert.Equal(beforeXml, planImm.Workbook.Sheets[0].Tree.OuterXml);
            Assert.Equal(exp1, exp2);

            // mc:Ignorable namespace prefix preserved.
            byte[] nsRaw = EditXmlPart(
                _baseRaw,
                "xl/worksheets/sheet1.xml",
                $"<worksheet xmlns=\"{NsMain}\">",
                $"<worksheet xmlns=\"{NsMain}\" xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\" xmlns:x14ac=\"http://schemas.microsoft.com/office/spreadsheetml/2009/9/ac\" mc:Ignorable=\"x14ac\">");
            byte[] outNs = ExpandParts(UsedBlockEngine.ExportBytes(MakePlan(UsedBlockEngine.ReadWorkbook(nsRaw), new[] { jMain })))["xl/worksheets/sheet1.xml"];
            Assert.Contains("xmlns:x14ac=", Utf8NoBom.GetString(outNs), StringComparison.Ordinal);
        }

        [Fact]
        public void AtomicExportGuards_RefuseOverwriteLockedTargetAndModifiedSources()
        {
            string ioDir = Path.Combine(_runDir, "io_guard");
            Directory.CreateDirectory(ioDir);
            string ioExcel = WriteBytes(Path.Combine("io_guard", "input.xlsx"), NewFixtureRawBook());
            byte[] origBytes = File.ReadAllBytes(ioExcel);
            string ioScript = WriteUtf8(Path.Combine("io_guard", "s.json"), "{\"root\":{\"read\":{\"CE\":[0],\"specifiedblock\":[\"60-63\"]}}}");
            string ioOut = Path.Combine(ioDir, "output.xlsx");

            UsedBlockPlan pIo = UsedBlockEngine.AnalyzeMany(ioExcel, new List<UsedBlockScriptEntry> { new UsedBlockScriptEntry(ioScript, "1") }, new List<string>());
            Assert.Equal("60, 62", pIo.Changes[0].OverlapText);
            Assert.Equal(2, pIo.Changes[0].OverlapCount);

            AssertValidationError(() => UsedBlockEngine.ExportPlan(pIo, ioExcel), "不能覆盖");
            UsedBlockEngine.ExportPlan(pIo, ioOut);
            Assert.True(UsedBlockEngine.ReadWorkbook(File.ReadAllBytes(ioOut)).Sheets[0].ColumnsByDie[1].Blocks.SetEquals(new long[] { 60, 61, 62, 63 }));
            Assert.Equal(origBytes, File.ReadAllBytes(ioExcel));

            string lockedPath = WriteBytes(Path.Combine("io_guard", "locked.xlsx"), origBytes);
            using (File.Open(lockedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Assert.ThrowsAny<IOException>(() => UsedBlockEngine.ExportPlan(pIo, lockedPath));
                Assert.Equal(origBytes, File.ReadAllBytes(lockedPath));
            }
            Assert.Empty(Directory.GetFiles(ioDir, ".used_blocks_*.tmp"));

            UsedBlockEngine.ExportPlan(pIo, lockedPath);
            Assert.Equal(4, UsedBlockEngine.ReadWorkbook(File.ReadAllBytes(lockedPath)).Sheets[0].ColumnsByDie[1].Blocks.Count);

            byte[] firstOutBytes = File.ReadAllBytes(ioOut);
            File.WriteAllText(ioScript, "{\"root\":{}}", Utf8NoBom);
            AssertValidationError(() => UsedBlockEngine.ExportPlan(pIo, ioOut), "预览后已修改");
            Assert.Equal(firstOutBytes, File.ReadAllBytes(ioOut));
            Assert.Empty(Directory.GetFiles(ioDir, "*.tmp"));
        }

        [Fact]
        public void DataScanAndRoundTrip_HandleNestedSourcesSkippedCsvsAndNewSheets()
        {
            string scanDir = Path.Combine(_runDir, "scan_case");
            string dataRoot = Path.Combine(scanDir, "Data");
            foreach (string rel in new[]
            {
                "Die_40 Port_1 20260325-133232/group/nested/2 CE_0 B_48 PE_1002.csv",
                "Die_40 Port_1 20260325-133232/group/nested/ce_0 b_048 repeat.CSV",
                "Die_41 Port_2/B_12 CE_1.csv"
            })
            {
                WriteBytes(Path.Combine("scan_case", "Data", rel), Array.Empty<byte>());
            }
            string anotherRun = Path.Combine(scanDir, "another run");
            WriteBytes(Path.Combine("scan_case", "another run", "Die_40 Port_2", "CE_1 B_0.csv"), Array.Empty<byte>());
            string validSub = Path.Combine(dataRoot, "Die_40 Port_1 20260325-133232", "group", "nested");

            UsedBlockDataScan scanExact = UsedBlockEngine.ScanDataSources(new[] { validSub, anotherRun, dataRoot, dataRoot });
            Assert.Equal(4, scanExact.CsvCount);
            Assert.Equal(4, scanExact.MatchedCount);
            Assert.Equal(0, scanExact.SkippedCount);
            Assert.Equal(3, scanExact.Targets.Count);
            Assert.Equal(2, scanExact.Paths.Count);

            UsedBlockDataScan scanSingle = UsedBlockEngine.ScanDataSources(new[] { validSub });
            Assert.Single(scanSingle.Targets);
            Assert.Contains(48L, scanSingle.Targets[new CeDieKey(0, 40)]);

            string skipData = Path.Combine(scanDir, "skip_data");
            WriteBytes(Path.Combine("scan_case", "skip_data", "Die_0", "CE_0 B_0.csv"), Array.Empty<byte>());
            foreach (string name in new[] { "missing.csv", "ACE_0 B_99.csv", "CE_1 B_-2.csv", "CE_0 CE_1 B_4.csv", "CE_1 B_4 B_5.csv", "CE_x B_9.csv" })
            {
                WriteBytes(Path.Combine("scan_case", "skip_data", "Die_0", name), Array.Empty<byte>());
            }
            WriteBytes(Path.Combine("scan_case", "skip_data", "outside", "CE_1 B_9.csv"), Array.Empty<byte>());
            WriteBytes(Path.Combine("scan_case", "skip_data", "Die_2x", "CE_1 B_8.csv"), Array.Empty<byte>());
            WriteBytes(Path.Combine("scan_case", "skip_data", "Die_0", "CE_1 B_5.dat"), Array.Empty<byte>());

            UsedBlockDataScan skipScan = UsedBlockEngine.ScanDataSources(new[] { skipData });
            Assert.Equal(9, skipScan.CsvCount);
            Assert.Equal(1, skipScan.MatchedCount);
            Assert.Equal(8, skipScan.SkippedCount);
            Assert.Equal(8, skipScan.SkippedExamples.Count);
            Assert.Contains(skipScan.SkippedExamples, e => e.Contains("CE_1 B_-2.csv", StringComparison.Ordinal));

            string emptyDir = Path.Combine(scanDir, "empty");
            Directory.CreateDirectory(emptyDir);
            string fileAsDir = WriteBytes(Path.Combine("scan_case", "dummy.xlsx"), NewFixtureRawBook());
            AssertValidationError(() => UsedBlockEngine.ScanDataSources(new[] { validSub, emptyDir }), "未找到可提取");
            AssertValidationError(() => UsedBlockEngine.ScanDataSources(new[] { validSub, Path.Combine(scanDir, "absent") }));
            AssertValidationError(() => UsedBlockEngine.ScanDataSources(new[] { validSub, fileAsDir }));
            AssertValidationError(() => UsedBlockEngine.ScanDataSources(Array.Empty<string>()));

            // Data-only auto-creates missing CE sheets and Die columns.
            string onlyDir = Path.Combine(scanDir, "only");
            foreach (string rel in new[] { "Die_1\\CE_0 B_60.csv", "Die_3\\CE_0 B_16.csv", "Die_3\\CE_0 B_2.csv", "Die_4\\CE_3 B_9.csv" })
            {
                WriteBytes(Path.Combine("scan_case", "only", rel), Array.Empty<byte>());
            }
            string exBaseOnly = WriteBytes(Path.Combine("scan_case", "only", "original.xlsx"), NewFixtureRawBook());
            UsedBlockPlan pOnly = UsedBlockEngine.AnalyzeMany(exBaseOnly, new List<UsedBlockScriptEntry>(), new List<string> { onlyDir });
            string outOnly = Path.Combine(onlyDir, "first.xlsx");
            UsedBlockEngine.ExportPlan(pOnly, outOnly);
            UsedBlockWorkbook wbOnly = UsedBlockEngine.ReadWorkbook(File.ReadAllBytes(outOnly));
            Assert.Equal(3, pOnly.TotalAdded);
            Assert.Equal(new long[] { 0, 1, 3 }, wbOnly.SheetOrder);
            Assert.Equal(new long[] { 1, 2, 3 }, wbOnly.Sheets[0].Columns.Select(c => c.Die));
            Assert.Equal(new long[] { 4 }, wbOnly.Sheets[3].Columns.Select(c => c.Die));

            UsedBlockPlan pOnlyAgain = UsedBlockEngine.AnalyzeMany(outOnly, new List<UsedBlockScriptEntry>(), new List<string> { onlyDir });
            Assert.Equal(0, pOnlyAgain.TotalAdded);
            Assert.Null(pOnlyAgain.HighlightColor);

            // Content change allowed; filename rename rejected.
            string changeDir = Path.Combine(scanDir, "rescan");
            string csvTarget = WriteBytes(Path.Combine("scan_case", "rescan", "Die_1", "CE_0 B_8.csv"), Array.Empty<byte>());
            string exChange = WriteBytes(Path.Combine("scan_case", "rescan", "in.xlsx"), NewFixtureRawBook());
            UsedBlockPlan pChange = UsedBlockEngine.AnalyzeMany(exChange, new List<UsedBlockScriptEntry>(), new List<string> { changeDir });
            File.WriteAllText(csvTarget, "content changed only", Utf8NoBom);
            string outChange = Path.Combine(changeDir, "result.xlsx");
            UsedBlockEngine.ExportPlan(pChange, outChange);
            Assert.True(File.Exists(outChange));

            byte[] firstChangeBytes = File.ReadAllBytes(outChange);
            File.Move(csvTarget, Path.Combine(Path.GetDirectoryName(csvTarget)!, "CE_0 B_9.csv"));
            AssertValidationError(() => UsedBlockEngine.ExportPlan(pChange, outChange), "预览后已变化");
            Assert.Equal(firstChangeBytes, File.ReadAllBytes(outChange));
        }

        [Fact]
        public void MultiScriptAndMixedScopes_MergeIndependentlyAndTrackSourceErrors()
        {
            UsedBlockScriptJob ja = MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"1-3\"]}}", new long[] { 1 }, "A.json");
            UsedBlockScriptJob jb = MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"3-5\"]}}", new long[] { 2 }, "B.json");
            UsedBlockWorkbook outA = UsedBlockEngine.ReadWorkbook(UsedBlockEngine.ExportBytes(MakePlan(_baseWb, new[] { ja, jb })));
            Assert.True(outA.Sheets[0].ColumnsByDie[1].Blocks.SetEquals(new long[] { 1, 2, 3, 60, 62 }));
            Assert.True(outA.Sheets[0].ColumnsByDie[2].Blocks.SetEquals(new long[] { 3, 4, 5, 99 }));

            UsedBlockPlan pSame = MakePlan(_baseWb, new[]
            {
                MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"1-3\"]}}", new long[] { 1, 2 }, "A"),
                MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"3-5\"]}}", new long[] { 1, 2 }, "B")
            });
            Assert.Equal(10, pSame.TotalAdded);
            Assert.Equal(2, pSame.Script.Cases.Count);

            UsedBlockPlan pPart = MakePlan(_baseWb, new[]
            {
                MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"1-3\"]}}", new long[] { 1, 2 }, "A"),
                MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"3-5\"]}}", new long[] { 2 }, "B")
            });
            Assert.Equal(2, pPart.Changes.Count);
            Assert.True(pPart.Changes[0].Requested.SetEquals(new long[] { 1, 2, 3 }));
            Assert.Equal(new[] { 0 }, pPart.GetSourceJobs(0, 1).ToArray());
            Assert.Equal(new[] { 0, 1 }, pPart.GetSourceJobs(0, 2).ToArray());
            Assert.Empty(pPart.GetSourceJobs(1, 1));

            UsedBlockScriptJob jDup = MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"1-3\"]}}", new long[] { 1 }, "A");
            UsedBlockPlan pDup = MakePlan(_baseWb, new[] { jDup, jDup, jDup });
            Assert.Single(pDup.Changes);
            Assert.Equal(3, pDup.Changes[0].Added.Count);

            UsedBlockScriptJob jBad2 = MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"3-5\"]}}", new long[] { 3 }, "B.json");
            UsedBlockValidationException missEx = AssertValidationError(() => MakePlan(_baseWb, new[] { ja, jBad2 }), "脚本 2（B.json）");
            Assert.Contains("缺少 Die：3", missEx.Message, StringComparison.Ordinal);

            AssertValidationError(() => MakePlan(_baseWb, Array.Empty<UsedBlockScriptJob>()));
            AssertValidationError(() => MakePlan(_baseWb, new[] { MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[1]}}", Array.Empty<long>(), "E.json") }));

            // Mixed JSON + data scope: JSON cannot invent CE sheet even if data observed Die.
            string jsonScopeDir = Path.Combine(_runDir, "json_scope");
            WriteBytes(Path.Combine("json_scope", "Die_3", "CE_0 B_11.csv"), Array.Empty<byte>());
            string exJs = WriteBytes(Path.Combine("json_scope", "in.xlsx"), NewFixtureRawBook());
            string jsForNew = WriteUtf8(Path.Combine("json_scope", "j.json"), "{\"read\":{\"CE\":[1],\"specifiedblock\":[11]}}");
            AssertValidationError(
                () => UsedBlockEngine.AnalyzeMany(exJs, new List<UsedBlockScriptEntry> { new UsedBlockScriptEntry(jsForNew, "3") }, new List<string> { jsonScopeDir }),
                "脚本 1");
            File.WriteAllText(jsForNew, "{\"read\":{\"CE\":[0],\"specifiedblock\":[10,11]}}", Utf8NoBom);
            UsedBlockPlan pMixScope = UsedBlockEngine.AnalyzeMany(exJs, new List<UsedBlockScriptEntry> { new UsedBlockScriptEntry(jsForNew, "2-3") }, new List<string> { jsonScopeDir });
            Assert.Equal(2, pMixScope.Changes.Count);
            Assert.Equal(4, pMixScope.TotalAdded);

            // Same filename in different folders tracked independently.
            string inMulti = WriteBytes(Path.Combine("multi_files", "input.xlsx"), NewFixtureRawBook());
            string j1p = WriteUtf8(Path.Combine("multi_files", "1", "test.json"), "{\"read\":{\"CE\":[0],\"specifiedblock\":[1]}}");
            string j2p = WriteUtf8(Path.Combine("multi_files", "2", "test.json"), "{\"read\":{\"CE\":[0],\"specifiedblock\":[2]}}");
            UsedBlockPlan pSameName = UsedBlockEngine.AnalyzeMany(
                inMulti,
                new List<UsedBlockScriptEntry> { new UsedBlockScriptEntry(j1p, "1"), new UsedBlockScriptEntry(j2p, "2") },
                new List<string>());
            Assert.Equal(2, pSameName.Changes.Count);
            Assert.NotEqual(pSameName.Jobs[0].Path, pSameName.Jobs[1].Path);

            AssertValidationError(
                () => UsedBlockEngine.AnalyzeMany(
                    inMulti,
                    new List<UsedBlockScriptEntry> { new UsedBlockScriptEntry(j1p, "1"), new UsedBlockScriptEntry(j2p, "") },
                    new List<string>()),
                "脚本 2（test.json）");

            string outTwo = Path.Combine(_runDir, "multi_files", "result.xlsx");
            UsedBlockEngine.ExportPlan(pSameName, outTwo);
            byte[] twoBytes = File.ReadAllBytes(outTwo);
            File.WriteAllText(j2p, "{}", Utf8NoBom);
            UsedBlockValidationException modEx = AssertValidationError(() => UsedBlockEngine.ExportPlan(pSameName, outTwo), "test.json");
            Assert.Contains("预览后已修改", modEx.Message, StringComparison.Ordinal);
            Assert.Equal(twoBytes, File.ReadAllBytes(outTwo));

            File.Delete(j2p);
            UsedBlockValidationException delEx = AssertValidationError(() => UsedBlockEngine.ExportPlan(pSameName, outTwo), "test.json");
            Assert.Contains("无法读取", delEx.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void ColorSwitchesCyclePriorityAndNestedOwnership_MatchV141Semantics()
        {
            string inputExcel = WriteBytes(Path.Combine("color_switch", "input.xlsx"), NewFixtureRawBook());
            string aJ = WriteUtf8(Path.Combine("color_switch", "A.json"), "{\"read\":{\"CE\":[0],\"specifiedblock\":[1,2,60]}}");
            string bJ = WriteUtf8(Path.Combine("color_switch", "B.json"), "{\"read\":{\"CE\":[0],\"specifiedblock\":[2,3]}}");
            string run1 = Path.Combine(_runDir, "color_switch", "run1");
            string run2 = Path.Combine(_runDir, "color_switch", "run2");
            foreach (int b in new[] { 2, 4, 5 }) { WriteBytes(Path.Combine("color_switch", "run1", "Die_1", $"CE_0 B_{b}.csv"), Array.Empty<byte>()); }
            foreach (int b in new[] { 5, 6 }) { WriteBytes(Path.Combine("color_switch", "run2", "Die_1", $"CE_0 B_{b}.csv"), Array.Empty<byte>()); }

            string[] palette = UsedBlockEngine.Palette;
            long[][][] expectedBySwitch =
            {
                new[] { new long[] { 1, 2, 3, 4, 5, 6 } },
                new[] { new long[] { 1, 2 }, new long[] { 3 }, new long[] { 4, 5, 6 } },
                new[] { new long[] { 2, 4, 5 }, new long[] { 6 }, new long[] { 1, 3 } },
                new[] { new long[] { 1, 2 }, new long[] { 3 }, new long[] { 4, 5 }, new long[] { 6 } }
            };

            for (int swIdx = 0; swIdx < 4; swIdx++)
            {
                bool cs = swIdx == 1 || swIdx == 3;
                bool cp = swIdx >= 2;
                UsedBlockPlan pSw = UsedBlockEngine.AnalyzeMany(
                    inputExcel,
                    new List<UsedBlockScriptEntry> { new UsedBlockScriptEntry(aJ, "1"), new UsedBlockScriptEntry(bJ, "1") },
                    new List<string> { run1, run2 },
                    cs,
                    cp);
                Assert.Equal(expectedBySwitch[swIdx].Length, pSw.ColorGroups.Count);
                for (int i = 0; i < expectedBySwitch[swIdx].Length; i++)
                {
                    Assert.True(pSw.ColorGroups[i].Blocks[new CeDieKey(0, 1)].SetEquals(expectedBySwitch[swIdx][i]));
                    Assert.Equal("FF" + palette[i], pSw.ColorGroups[i].Color);
                }
            }

            // 21 groups wrap back to palette[0] and save cursor; zero-added batch does not advance cursor.
            UsedBlockScriptJob[] jobs21 = Enumerable.Range(0, 21)
                .Select(i => MakeJob($"{{\"read\":{{\"CE\":[0],\"specifiedblock\":[{1000 + i}]}}}}", new long[] { 1 }))
                .ToArray();
            UsedBlockPlan pCy = MakePlan(_baseWb, jobs21, colorByScript: true);
            Assert.Equal(21, pCy.ColorGroups.Count);
            for (int i = 0; i < 21; i++)
            {
                Assert.Equal("FF" + palette[i % 20], pCy.ColorGroups[i].Color);
            }
            UsedBlockWorkbook wbCyOut = UsedBlockEngine.ReadWorkbook(UsedBlockEngine.ExportBytes(pCy));
            Assert.Equal(palette[0], wbCyOut.LastColor);

            UsedBlockPlan pNoop = MakePlan(wbCyOut, jobs21, colorByScript: true);
            UsedBlockWorkbook wbAfterNoop = UsedBlockEngine.ReadWorkbook(UsedBlockEngine.ExportBytes(pNoop));
            Assert.Empty(pNoop.ColorGroups);
            Assert.Equal(palette[0], wbAfterNoop.LastColor);

            UsedBlockPlan pNext = MakePlan(wbAfterNoop, new[] { MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[2001]}}", new long[] { 1 }) });
            Assert.Equal("FF" + palette[1], pNext.HighlightColor);

            // Moving CSV between source dirs breaks colorByPath plan but not shared-color plan.
            string mvA = Path.Combine(_runDir, "color_switch", "mvA");
            string mvB = Path.Combine(_runDir, "color_switch", "mvB");
            string movedCsv = WriteBytes(Path.Combine("color_switch", "mvA", "Die_1", "CE_0 B_10.csv"), Array.Empty<byte>());
            WriteBytes(Path.Combine("color_switch", "mvA", "Die_1", "CE_0 B_11.csv"), Array.Empty<byte>());
            WriteBytes(Path.Combine("color_switch", "mvB", "Die_1", "CE_0 B_12.csv"), Array.Empty<byte>());
            string exMv = WriteBytes(Path.Combine("color_switch", "mv.xlsx"), NewFixtureRawBook());
            UsedBlockPlan pMvSplit = UsedBlockEngine.AnalyzeMany(exMv, new List<UsedBlockScriptEntry>(), new List<string> { mvA, mvB }, false, true);
            UsedBlockPlan pMvShared = UsedBlockEngine.AnalyzeMany(exMv, new List<UsedBlockScriptEntry>(), new List<string> { mvA, mvB }, false, false);
            File.Move(movedCsv, Path.Combine(mvB, "Die_1", "CE_0 B_10.csv"));
            string outMv = Path.Combine(_runDir, "color_switch", "mv_out.xlsx");
            AssertValidationError(() => UsedBlockEngine.ExportPlan(pMvSplit, outMv), "来源目录");
            UsedBlockEngine.ExportPlan(pMvShared, outMv);
            Assert.True(File.Exists(outMv));

            // Nested directory ownership: first selected wins.
            string spRoot = Path.Combine(_runDir, "sp_paths", "Data");
            string runSp = Path.Combine(spRoot, "Die_40", "run");
            string innerSp = Path.Combine(runSp, "stage");
            WriteBytes(Path.Combine("sp_paths", "Data", "Die_40", "CE_0 B_8.csv"), Array.Empty<byte>());
            WriteBytes(Path.Combine("sp_paths", "Data", "Die_40", "run", "CE_1 B_9.csv"), Array.Empty<byte>());
            WriteBytes(Path.Combine("sp_paths", "Data", "Die_40", "run", "stage", "CE_0 B_7.csv"), Array.Empty<byte>());

            UsedBlockDataScan childFirst = UsedBlockEngine.ScanDataSources(new[] { innerSp, spRoot, runSp, innerSp });
            Assert.Equal(3, childFirst.CsvCount);
            Assert.Equal(3, childFirst.MatchedCount);
            Assert.Single(childFirst.Paths);
            Assert.Equal(Path.GetFullPath(spRoot), childFirst.Paths[0]);
            Assert.Equal(3, childFirst.SourcePaths.Count);
            Assert.Single(childFirst.SourceTargets[Path.GetFullPath(innerSp)]);
            Assert.Empty(childFirst.SourceTargets[Path.GetFullPath(runSp)]);

            UsedBlockDataScan parentFirst = UsedBlockEngine.ScanDataSources(new[] { spRoot, innerSp });
            Dictionary<CeDieKey, HashSet<long>> parentTargets = parentFirst.SourceTargets[Path.GetFullPath(spRoot)];
            Assert.Equal(2, parentTargets.Count);
            Assert.True(parentTargets[new CeDieKey(0, 40)].SetEquals(new long[] { 7, 8 }));
            Assert.True(parentTargets[new CeDieKey(1, 40)].SetEquals(new long[] { 9 }));
            Assert.Empty(parentFirst.SourceTargets[Path.GetFullPath(innerSp)]);
        }

        [Fact]
        public void FileAndOoxmlLimits_RejectLegacyExtOversizedDtdDuplicateEntriesAndLowercaseSheets()
        {
            string dataDir = Path.Combine(_runDir, "limits_data", "Die_1");
            WriteBytes(Path.Combine("limits_data", "Die_1", "CE_0 B_1.csv"), Array.Empty<byte>());
            string xlsPath = WriteBytes("legacy.xls", NewFixtureRawBook());
            AssertValidationError(() => UsedBlockEngine.AnalyzeMany(xlsPath, new List<UsedBlockScriptEntry>(), new List<string> { dataDir }));

            string bigPath = Path.Combine(_runDir, "big.xlsx");
            using (FileStream fs = File.Open(bigPath, FileMode.Create, FileAccess.Write))
            {
                fs.SetLength(65L * 1024L * 1024L);
            }
            string dummyScript = WriteUtf8("dummy.json", "{\"read\":{\"CE\":[0],\"specifiedblock\":[1]}}");
            AssertValidationError(() => UsedBlockEngine.AnalyzeMany(bigPath, new List<UsedBlockScriptEntry> { new UsedBlockScriptEntry(dummyScript, "1") }, new List<string>()));

            Dictionary<string, byte[]> dtdParts = ExpandParts(_baseRaw);
            dtdParts["xl/styles.xml"] = Utf8NoBom.GetBytes($"<!DOCTYPE foo><styleSheet xmlns=\"{NsMain}\"/>");
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(PackParts(dtdParts)), "实体定义");

            Dictionary<string, byte[]> dupParts = ExpandParts(NewFixtureRawBook());
            byte[] dupZipBytes;
            using (MemoryStream ms = new MemoryStream())
            {
                using (ZipArchive zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (KeyValuePair<string, byte[]> kv in dupParts)
                    {
                        ZipArchiveEntry e = zip.CreateEntry(kv.Key);
                        using Stream s = e.Open();
                        s.Write(kv.Value, 0, kv.Value.Length);
                    }
                    ZipArchiveEntry dup = zip.CreateEntry("[Content_Types].xml");
                    using Stream sDup = dup.Open();
                    byte[] ct = dupParts["[Content_Types].xml"];
                    sDup.Write(ct, 0, ct.Length);
                }
                dupZipBytes = ms.ToArray();
            }
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(dupZipBytes), "重复部件");

            Dictionary<string, byte[]> lowerParts = ExpandParts(NewFixtureRawBook());
            lowerParts["xl/workbook.xml"] = Utf8NoBom.GetBytes(
                Utf8NoBom.GetString(lowerParts["xl/workbook.xml"])
                    .Replace("name=\"CE0\"", "name=\"ce0\"", StringComparison.Ordinal)
                    .Replace("name=\"CE1\"", "name=\"ce1\"", StringComparison.Ordinal));
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(PackParts(lowerParts)), "形如 CE0");

            // Stress-section budget guards (cross-script duplicate budget & merged budget).
            string budgetJson = WriteUtf8("budget.json", "{\"read\":{\"CE\":[0],\"specifiedblock\":[\"1-524288\"]}}");
            string inExcel = WriteBytes("budget.xlsx", NewFixtureRawBook());
            AssertValidationError(
                () => UsedBlockEngine.AnalyzeMany(
                    inExcel,
                    new List<UsedBlockScriptEntry>
                    {
                        new UsedBlockScriptEntry(budgetJson, "1"),
                        new UsedBlockScriptEntry(budgetJson, "1")
                    },
                    new List<string>()),
                "分批处理");

            UsedBlockScriptJob mergedLimit = MakeJob("{\"read\":{\"CE\":[0],\"specifiedblock\":[\"101-524387\"]}}", new long[] { 1, 2 });
            AssertValidationError(() => MakePlan(_baseWb, new[] { mergedLimit }), "分批处理");
        }

        [Fact]
        public async Task ServiceAndAsyncApi_MapFullResultReportProgressAndRespectCancellation()
        {
            Assert.Equal("1.4.1", _service.Version);
            Assert.Equal(20, _service.Palette.Length);
            Assert.Equal(new long[] { 1, 2, 4 }, _service.ParseDies("4,1-2"));
            Assert.Equal("1-2, 4", _service.Compact(new long[] { 4, 2, 1 }));
            Assert.Contains("Used Block List 1.4.1", _service.GetHelpText(), StringComparison.Ordinal);

            string asyncExcel = WriteBytes(Path.Combine("svc", "in.xlsx"), NewFixtureRawBook());
            string asyncScript = WriteUtf8(Path.Combine("svc", "s.json"), "{\"root\":{\"read\":{\"CE\":[0],\"specifiedblock\":[1,60]},\"ignored_item\":{\"specifiedblock\":[2]}}}");
            string dataDir = Path.Combine(_runDir, "svc", "data");
            WriteBytes(Path.Combine("svc", "data", "Die_1", "CE_0 B_3.csv"), Array.Empty<byte>());
            WriteBytes(Path.Combine("svc", "data", "Die_3", "CE_2 B_5.csv"), Array.Empty<byte>());
            WriteBytes(Path.Combine("svc", "data", "Die_1", "bad.csv"), Array.Empty<byte>());

            List<string> reported = new List<string>();
            IProgress<string> progress = new SynchronousProgress(reported.Add);

            UsedBlockAnalysisResult result = await _service.AnalyzeManyAsync(
                asyncExcel,
                new[] { new UsedBlockScriptEntry(asyncScript, "1") },
                new[] { dataDir },
                colorByScript: true,
                colorByPath: true,
                progress: progress,
                cancellationToken: CancellationToken.None);

            Assert.Equal("1.4.1", result.Version);
            Assert.Equal(Path.GetFullPath(asyncExcel), result.ExcelPath);
            Assert.Equal(64, result.ExcelHash.Length);
            Assert.Equal(Path.GetFullPath(asyncScript), result.JsonPath);
            Assert.Equal(64, result.JsonHash!.Length);
            Assert.True(result.ColorByScript);
            Assert.True(result.ColorByPath);
            Assert.Equal(1, result.DataSourceCount);
            Assert.Equal(3, result.CsvCount);
            Assert.Equal(2, result.MatchedCsvCount);
            Assert.Equal(1, result.SkippedCsvCount);
            Assert.Single(result.SkippedCsvExamples);
            Assert.Contains("bad.csv", result.SkippedCsvExamples[0], StringComparison.Ordinal);
            Assert.Equal(1, result.ScriptJobCount);
            Assert.Equal(1, result.ValidCaseCount);
            Assert.Equal(new[] { "1 个 case · 通过" }, result.JobStatuses);
            Assert.NotNull(result.OpaquePlan);
            Assert.IsNotType<UsedBlockPlan>(result.OpaquePlan);
            Assert.Equal(2, result.Changes.Count);

            UsedBlockChangeItem ce0d1 = result.Changes[0];
            Assert.Equal(0, ce0d1.Ce);
            Assert.Equal(1, ce0d1.Die);
            Assert.Equal("CE0", ce0d1.CeLabel);
            Assert.Equal(new long[] { 60, 62 }, ce0d1.BeforeBlocks);
            Assert.Equal(new long[] { 1, 3, 60 }, ce0d1.RequestedBlocks);
            Assert.Equal(new long[] { 1, 3 }, ce0d1.AddedBlocks);
            Assert.Equal(new long[] { 1, 3, 60, 62 }, ce0d1.AfterBlocks);
            Assert.Equal(new[] { 0 }, ce0d1.SourceScriptIndexes);
            Assert.Equal(1, ce0d1.OverlapCount);
            Assert.Equal("60", ce0d1.OverlapText);
            Assert.Equal(1, ce0d1.Duplicates);

            Assert.Single(result.CaseRows);
            Assert.Equal("1, 60", result.CaseRows[0].Blocks);

            Assert.Equal(2, result.ColorGroups.Count);
            Assert.Null(result.HighlightColor);
            Assert.StartsWith("填充色 #", result.ColorGroups[0].SummaryText, StringComparison.Ordinal);
            Assert.Contains("\u3000来源：", result.ColorGroups[0].SummaryText, StringComparison.Ordinal);
            Assert.Single(result.ColorGroups[0].CeDieLines);
            Assert.Equal(3, result.TotalAdded);
            Assert.Equal(1, result.TotalOverlap);
            Assert.Equal(1, result.TotalDuplicates);
            Assert.Contains(result.Notes, n => n.Contains("将新建工作表  CE2", StringComparison.Ordinal));
            Assert.Contains(result.Notes, n => n.Contains("将新增 Die 列", StringComparison.Ordinal));
            Assert.Contains(result.Notes, n => n.Contains("ignored_item", StringComparison.Ordinal));
            Assert.Contains(result.Notes, n => n.Contains("Used Block List 1.4.1", StringComparison.Ordinal));
            Assert.NotEmpty(reported);

            string outPath = Path.Combine(_runDir, "svc", "out.xlsx");
            string exported = await _service.ExportPlanAsync(result, outPath, progress, CancellationToken.None);
            Assert.Equal(Path.GetFullPath(outPath), exported);
            Assert.True(File.Exists(outPath));

            // Invalid OpaquePlan rejected.
            UsedBlockAnalysisResult badPlan = new UsedBlockAnalysisResult { OpaquePlan = "invalid" };
            await Assert.ThrowsAsync<UsedBlockValidationException>(() => _service.ExportPlanAsync(badPlan, outPath));

            // FilterDropAsync behavior.
            Assert.Equal(new[] { asyncExcel }, await _service.FilterDropAsync(new[] { asyncScript, asyncExcel, dataDir }, "dropExcel"));
            Assert.Equal(new[] { asyncScript }, await _service.FilterDropAsync(new[] { asyncExcel, asyncScript, "missing.json" }, "dropJson"));
            Assert.Equal(new[] { dataDir }, await _service.FilterDropAsync(new[] { asyncExcel, dataDir, "missing" }, "dropData"));

            // Pre-canceled token cancels immediately.
            using CancellationTokenSource cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() => UsedBlockEngine.ScanDataSources(new[] { dataDir }, cts.Token));
            Task<UsedBlockAnalysisResult> canceledAnalyze = _service.AnalyzeManyAsync(asyncExcel, new[] { new UsedBlockScriptEntry(asyncScript, "1") }, Array.Empty<string>(), false, false, null, cts.Token);
            Task<string[]> canceledDrop = _service.FilterDropAsync(new[] { asyncExcel }, "dropExcel", cts.Token);
            Assert.True(canceledAnalyze.IsCanceled);
            Assert.True(canceledDrop.IsCanceled);
        }

        [Fact]
        public async Task ColorGroups_CapsCeDieLinesAt200WithOverflowNotice()
        {
            string excelPath = WriteBytes(Path.Combine("cap200", "in.xlsx"), NewFixtureRawBook());
            string dataDir = Path.Combine(_runDir, "cap200", "data");
            for (int die = 1; die <= 205; die++)
            {
                WriteBytes(Path.Combine("cap200", "data", $"Die_{die}", "CE_0 B_1.csv"), Array.Empty<byte>());
            }

            UsedBlockAnalysisResult result = await _service.AnalyzeManyAsync(
                excelPath,
                Array.Empty<UsedBlockScriptEntry>(),
                new[] { dataDir },
                colorByScript: false,
                colorByPath: false);

            Assert.Single(result.ColorGroups);
            UsedBlockColorGroupItem group = result.ColorGroups[0];
            Assert.Equal(201, group.CeDieLines.Count);
            Assert.Contains("其余 5 个 CE / Die 组合", group.CeDieLines[200], StringComparison.Ordinal);
            Assert.Equal("#DDF4E7", group.ColorHex);
            Assert.Equal("FFDDF4E7", result.HighlightColor);
        }

        [Fact]
        public void DataScan_RejectsJunctionRootAndSubdirectoryUnderJunctionAncestor()
        {
            string realRoot = Path.Combine(_runDir, "reparse_real");
            string realSub = Path.Combine(realRoot, "Die_1");
            Directory.CreateDirectory(realSub);
            WriteBytes(Path.Combine("reparse_real", "Die_1", "CE_0 B_1.csv"), Array.Empty<byte>());

            string junctionRoot = Path.Combine(_runDir, "reparse_junction");
            CreateDirectoryJunction(junctionRoot, realRoot);
            try
            {
                AssertValidationError(() => UsedBlockEngine.ScanDataSources(new[] { junctionRoot }), "重解析点");

                string ordinarySubUnderJunction = Path.Combine(junctionRoot, "Die_1");
                Assert.True(Directory.Exists(ordinarySubUnderJunction));
                Assert.Equal((FileAttributes)0, File.GetAttributes(ordinarySubUnderJunction) & FileAttributes.ReparsePoint);
                AssertValidationError(() => UsedBlockEngine.ScanDataSources(new[] { ordinarySubUnderJunction }), "重解析点");

                // Valid real root still scans normally.
                UsedBlockDataScan okScan = UsedBlockEngine.ScanDataSources(new[] { realRoot });
                Assert.Equal(1, okScan.MatchedCount);

                // Reparse child inside a valid real root is still skipped without scanning its target.
                string realExtra = Path.Combine(_runDir, "reparse_extra");
                Directory.CreateDirectory(Path.Combine(realExtra, "Die_2"));
                WriteBytes(Path.Combine("reparse_extra", "Die_2", "CE_0 B_99.csv"), Array.Empty<byte>());
                string nestedJunction = Path.Combine(realRoot, "linked_child");
                CreateDirectoryJunction(nestedJunction, realExtra);
                try
                {
                    UsedBlockDataScan skipLinkedChild = UsedBlockEngine.ScanDataSources(new[] { realRoot });
                    Assert.Equal(1, skipLinkedChild.MatchedCount);
                    Assert.DoesNotContain(new CeDieKey(0, 2), skipLinkedChild.Targets.Keys);
                }
                finally
                {
                    TryDeleteDirectoryLink(nestedJunction);
                }
            }
            finally
            {
                TryDeleteDirectoryLink(junctionRoot);
            }
        }

        [Fact]
        public async Task ServiceAndEnginePlans_AreImmutableAgainstUiAndPlanMutation()
        {
            string excelPath = WriteBytes(Path.Combine("immut", "in.xlsx"), NewFixtureRawBook());
            string scriptPath = WriteUtf8(Path.Combine("immut", "s.json"), "{\"root\":{\"read\":{\"CE\":[0],\"specifiedblock\":[61,63]}}}");

            UsedBlockAnalysisResult preview = await _service.AnalyzeManyAsync(
                excelPath,
                new[] { new UsedBlockScriptEntry(scriptPath, "1") },
                Array.Empty<string>(),
                colorByScript: false,
                colorByPath: false);

            // OpaquePlan cannot be cast to mutable UsedBlockPlan.
            Assert.NotNull(preview.OpaquePlan);
            Assert.Null(preview.OpaquePlan as UsedBlockPlan);

            // All UI-projected collections are truly read-only.
            Assert.Throws<NotSupportedException>(() => ((IList<UsedBlockChangeItem>)preview.Changes).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<long>)preview.Changes[0].AfterBlocks)[0] = 999);
            Assert.Throws<NotSupportedException>(() => ((IList<long>)preview.Changes[0].AddedBlocks).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<UsedBlockCaseRow>)preview.CaseRows).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<UsedBlockColorGroupItem>)preview.ColorGroups).Clear());
            Assert.Throws<NotSupportedException>(() => ((IList<string>)preview.ColorGroups[0].CeDieLines)[0] = "tampered");
            Assert.Throws<NotSupportedException>(() => ((IList<string>)preview.Notes)[0] = "tampered");
            Assert.Throws<NotSupportedException>(() => ((IList<string>)preview.JobStatuses)[0] = "tampered");
            Assert.Throws<NotSupportedException>(() => ((IList<string>)preview.SkippedCsvExamples).Add("tampered"));

            // Mutate mutable DTO fields on CaseRows; export must remain unchanged.
            preview.CaseRows[0].Blocks = "999999";

            string outService = Path.Combine(_runDir, "immut", "svc_out.xlsx");
            await _service.ExportPlanAsync(preview, outService);
            UsedBlockWorkbook svcWb = UsedBlockEngine.ReadWorkbook(File.ReadAllBytes(outService));
            Assert.True(svcWb.Sheets[0].ColumnsByDie[1].Blocks.SetEquals(new long[] { 60, 61, 62, 63 }));

            // Token from another service instance or replaced with a fake UsedBlockPlan is rejected.
            IUsedBlocksService otherService = new UsedBlocksService();
            await Assert.ThrowsAsync<UsedBlockValidationException>(() => otherService.ExportPlanAsync(preview, outService));
            UsedBlockPlan forgedPlan = UsedBlockEngine.AnalyzeMany(excelPath, new List<UsedBlockScriptEntry> { new UsedBlockScriptEntry(scriptPath, "1") }, new List<string>());
            UsedBlockAnalysisResult tamperedResult = new UsedBlockAnalysisResult { OpaquePlan = forgedPlan };
            await Assert.ThrowsAsync<UsedBlockValidationException>(() => _service.ExportPlanAsync(tamperedResult, outService));

            // Mutating direct UsedBlockEngine plan & workbook objects after AnalyzeMany cannot alter exported output or bypass verification.
            long[] afterCopy = forgedPlan.Changes[0].After;
            afterCopy[0] = 777;
            forgedPlan.Changes[0].Added.Clear();
            forgedPlan.Changes.Clear();
            forgedPlan.ColorGroups.Clear();
            forgedPlan.Workbook.Raw[0] = 0xFF;
            forgedPlan.Workbook.Parts["xl/worksheets/sheet1.xml"][0] = 0xFF;
            forgedPlan.Workbook.Sheets.Clear();
            forgedPlan.Jobs.Clear();

            string outEngine = Path.Combine(_runDir, "immut", "engine_out.xlsx");
            UsedBlockEngine.ExportPlan(forgedPlan, outEngine);
            UsedBlockWorkbook engWb = UsedBlockEngine.ReadWorkbook(File.ReadAllBytes(outEngine));
            Assert.True(engWb.Sheets[0].ColumnsByDie[1].Blocks.SetEquals(new long[] { 60, 61, 62, 63 }));

            // Source verification still detects modified script even though forgedPlan.Jobs was cleared.
            File.WriteAllText(scriptPath, "{\"root\":{}}", Utf8NoBom);
            AssertValidationError(() => UsedBlockEngine.ExportPlan(forgedPlan, outEngine), "预览后已修改");
        }

        [Fact]
        public void ReadWorkbook_RejectsZipBombAndForgedDeclaredSizes()
        {
            // 1) Entry with benign declared size in ZIP headers whose actual decompressed size exceeds declared size.
            byte[] forgedSmall = ForgeEntryUncompressedSize(NewFixtureRawBook(), "xl/worksheets/sheet2.xml", 12);
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(forgedSmall), "声明不一致");

            // 2) Entry with oversized forged declared size (larger than actual bytes).
            byte[] forgedLarge = ForgeEntryUncompressedSize(NewFixtureRawBook(), "xl/worksheets/sheet2.xml", 999999);
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(forgedLarge), "声明不一致");

            // 3) True zip bomb: two entries with small benign declared sizes (100 bytes each) whose actual
            //    decompressed stream exceeds 256 MiB in aggregate (compares compressed ~260 KiB payload).
            Dictionary<string, byte[]> bombParts = NewFixtureParts();
            byte[] bombChunk = new byte[130 * 1024 * 1024];
            bombParts["xl/bomb1.bin"] = bombChunk;
            bombParts["xl/bomb2.bin"] = bombChunk;
            byte[] bombRaw = PackParts(bombParts);
            bombRaw = ForgeEntryUncompressedSize(bombRaw, "xl/bomb1.bin", 100);
            bombRaw = ForgeEntryUncompressedSize(bombRaw, "xl/bomb2.bin", 100);
            Assert.True(bombRaw.Length < 1024 * 1024);
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(bombRaw));
        }

        [Fact]
        public void ReadWorkbook_RejectsExternalRelationshipsInRootAndAllRelsParts()
        {
            // Root _rels/.rels custom-properties with TargetMode="External".
            byte[] extRootCustom = EditXmlPart(
                NewFixtureRawBook(),
                "_rels/.rels",
                "</Relationships>",
                $"<Relationship Id=\"rIdCustom\" Type=\"{NsRel}/custom-properties\" Target=\"https://evil.invalid/custom.xml\" TargetMode=\"External\"/></Relationships>");
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(extRootCustom), "External");

            // Workbook rels with TargetMode="External".
            byte[] extWorkbook = EditXmlPart(
                NewFixtureRawBook(),
                "xl/_rels/workbook.xml.rels",
                "</Relationships>",
                $"<Relationship Id=\"rIdExt\" Type=\"{NsRel}/hyperlink\" Target=\"https://evil.invalid/\" TargetMode=\"External\"/></Relationships>");
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(extWorkbook), "External");

            // Secondary worksheet .rels with TargetMode="External".
            Dictionary<string, byte[]> wsRelParts = ExpandParts(NewFixtureRawBook());
            wsRelParts["xl/worksheets/_rels/sheet1.xml.rels"] = Utf8NoBom.GetBytes(
                $"<Relationships xmlns=\"{NsPkgRel}\"><Relationship Id=\"rIdH\" Type=\"{NsRel}/hyperlink\" Target=\"https://evil.invalid/\" TargetMode=\"external\"/></Relationships>");
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(PackParts(wsRelParts)), "external");

            // Root custom-properties targeting traversal path.
            byte[] travCustom = EditXmlPart(
                NewFixtureRawBook(),
                "_rels/.rels",
                "</Relationships>",
                $"<Relationship Id=\"rIdCustom\" Type=\"{NsRel}/custom-properties\" Target=\"../outside.xml\"/></Relationships>");
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(travCustom), "外部部件路径");

            // Percent-encoded traversal target.
            byte[] encTrav = EditXmlPart(
                NewFixtureRawBook(),
                "xl/_rels/workbook.xml.rels",
                "</Relationships>",
                $"<Relationship Id=\"rIdEnc\" Type=\"{NsRel}/worksheet\" Target=\"%2e%2e/%2e%2e/outside.xml\"/></Relationships>");
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(encTrav), "外部部件路径");
        }

        [Fact]
        public void ReadWorkbook_RejectsUnsafeZipEntryNamesAndCaseCollisions()
        {
            string[] unsafeNames =
            {
                "../escape.xml",
                "xl/../escape.xml",
                "/xl/extra.xml",
                "xl\\backslash.xml",
                "xl/ctrl\x07.xml",
                "xl/drive:stream.xml"
            };
            foreach (string badName in unsafeNames)
            {
                byte[] badZip = PackExtraEntry(NewFixtureRawBook(), badName, Utf8NoBom.GetBytes("<x/>"));
                AssertValidationError(() => UsedBlockEngine.ReadWorkbook(badZip));
            }

            // Case-colliding duplicate entry name.
            byte[] caseDup = PackExtraEntry(NewFixtureRawBook(), "XL/STYLES.XML", NewFixtureParts()["xl/styles.xml"]);
            AssertValidationError(() => UsedBlockEngine.ReadWorkbook(caseDup), "重复部件");
        }

        private static void CreateDirectoryJunction(string linkPath, string targetPath)
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            using System.Diagnostics.Process proc = System.Diagnostics.Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J");
            proc.StandardInput.Close();
            string stdout = proc.StandardOutput.ReadToEnd();
            string stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0)
            {
                throw new InvalidOperationException($"mklink /J failed ({proc.ExitCode}): {stdout} {stderr}");
            }
        }

        private static void TryDeleteDirectoryLink(string linkPath)
        {
            try
            {
                if (Directory.Exists(linkPath))
                {
                    Directory.Delete(linkPath, recursive: false);
                }
            }
            catch
            {
            }
        }

        private static byte[] PackExtraEntry(byte[] baseRaw, string entryName, byte[] content)
        {
            using MemoryStream ms = new MemoryStream();
            using (ZipArchive src = new ZipArchive(new MemoryStream(baseRaw, writable: false), ZipArchiveMode.Read))
            using (ZipArchive dst = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (ZipArchiveEntry e in src.Entries)
                {
                    ZipArchiveEntry copy = dst.CreateEntry(e.FullName, CompressionLevel.Optimal);
                    using Stream sIn = e.Open();
                    using Stream sOut = copy.Open();
                    sIn.CopyTo(sOut);
                }
                ZipArchiveEntry extra = dst.CreateEntry(entryName, CompressionLevel.Optimal);
                using Stream extraStream = extra.Open();
                extraStream.Write(content, 0, content.Length);
            }
            return ms.ToArray();
        }

        private static byte[] ForgeEntryUncompressedSize(byte[] zipBytes, string targetEntryName, uint forgedSize)
        {
            byte[] copy = (byte[])zipBytes.Clone();
            byte[] nameBytes = Utf8NoBom.GetBytes(targetEntryName);
            int patchedLocal = 0;
            int patchedCentral = 0;

            for (int i = 0; i <= copy.Length - 30; i++)
            {
                // Local file header signature: 0x04034B50
                if (copy[i] == 0x50 && copy[i + 1] == 0x4B && copy[i + 2] == 0x03 && copy[i + 3] == 0x04)
                {
                    ushort nameLen = BitConverter.ToUInt16(copy, i + 26);
                    if (nameLen == nameBytes.Length && i + 30 + nameLen <= copy.Length &&
                        copy.AsSpan(i + 30, nameLen).SequenceEqual(nameBytes))
                    {
                        byte[] lenBytes = BitConverter.GetBytes(forgedSize);
                        Buffer.BlockCopy(lenBytes, 0, copy, i + 22, 4);
                        patchedLocal++;
                    }
                }
                // Central directory file header signature: 0x02014B50
                else if (i <= copy.Length - 46 && copy[i] == 0x50 && copy[i + 1] == 0x4B && copy[i + 2] == 0x01 && copy[i + 3] == 0x02)
                {
                    ushort nameLen = BitConverter.ToUInt16(copy, i + 28);
                    if (nameLen == nameBytes.Length && i + 46 + nameLen <= copy.Length &&
                        copy.AsSpan(i + 46, nameLen).SequenceEqual(nameBytes))
                    {
                        byte[] lenBytes = BitConverter.GetBytes(forgedSize);
                        Buffer.BlockCopy(lenBytes, 0, copy, i + 24, 4);
                        patchedCentral++;
                    }
                }
            }
            Assert.True(patchedLocal == 1 && patchedCentral == 1,
                $"Expected to patch 1 local & 1 central header for {targetEntryName}, got local={patchedLocal}, central={patchedCentral}.");
            return copy;
        }

        private sealed class SynchronousProgress : IProgress<string>
        {
            private readonly Action<string> _handler;

            public SynchronousProgress(Action<string> handler) => _handler = handler;

            public void Report(string value) => _handler(value);
        }
    }
}
