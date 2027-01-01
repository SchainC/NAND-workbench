using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Workbench.Core.Contracts;
using Workbench.Core.Dppm;
using Xunit;

namespace Workbench.Tests.Core.M3
{
    [Trait("Category", "Core")]
    public sealed class DppmWorkbookTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly DppmWorkbookStore _store = new DppmWorkbookStore();

        public DppmWorkbookTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "wb-dppm-cs-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                {
                    Directory.Delete(_tempDir, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup races.
            }
        }

        private static string ComputeSha256(string path) =>
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

        private static string ReadZipPart(string path, string part)
        {
            using var fs = File.OpenRead(path);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true);
            using var sr = new StreamReader(zip.GetEntry(part)!.Open(), Encoding.UTF8);
            return sr.ReadToEnd();
        }

        private static void WriteSyntheticWorkbook(
            string path,
            bool singleSheet = false,
            bool badHeader = false,
            bool badInput = false,
            bool missingConfidence = false,
            bool duplicateSheet = false,
            bool strictNs = false,
            bool externalRel = false,
            bool withDtd = false)
        {
            string ns = strictNs ? "http://purl.oclc.org/ooxml/spreadsheetml/main" : "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            const string relsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
            string officeNs = strictNs ? "http://purl.oclc.org/ooxml/officeDocument/relationships" : "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

            var headers = new[] { "日期", "批次号", "产品 / 料号", "检验总数", "不良数", "不良率", "DPPM 点估计", "DPPM 上限", "目标DPPM", "判定" };
            if (badHeader) headers[3] = "检验数量";
            string headerCells = string.Concat(headers.Select((_, i) => $"<c r=\"{(char)('A' + i)}6\" t=\"s\"><v>{i}</v></c>"));
            string shared = string.Concat(headers.Select(h => $"<si><t>{h}</t></si>"))
                + "<si><t>PersonalWorkbench:DppmBatchWorkbook:1</t></si>"
                + "<si><t>0007</t></si>"
                + "<si><t>其他页未使用</t></si>"
                + "<si><r><t>料</t></r><r><t>号&lt;&amp;</t></r><rPh sb=\"0\" eb=\"1\"><t>注音</t></rPh></si>"
                + "<si><t>合计 / 整体</t></si>"
                + "<si><t>2025-07-06</t></si>";

            string otherSheet = singleSheet ? string.Empty : "<sheet name=\"DPPM计算器\" sheetId=\"1\" r:id=\"unused\"/>";
            if (duplicateSheet) otherSheet += "<sheet name=\"批次记录\" sheetId=\"3\" r:id=\"unused\"/>";
            int serial = singleSheet ? 1 : 61;
            string base1904 = singleSheet ? "<workbookPr date1904=\"1\"/>" : string.Empty;
            string badTotal = badInput ? "10.5" : "1.2E3";
            string confidence = missingConfidence ? string.Empty : "<row r=\"2\"><c r=\"H2\"><v>0.95</v></c></row>";
            string dtd = withDtd ? "<!DOCTYPE worksheet [<!ENTITY boom \"x\">]>" : string.Empty;
            string officeTarget = externalRel
                ? "<Relationship Id=\"book\" Type=\"" + officeNs + "/officeDocument\" Target=\"https://evil.invalid/book.xml\" TargetMode=\"External\"/>"
                : "<Relationship Id=\"book\" Type=\"" + officeNs + "/officeDocument\" Target=\"/custom/book/main.xml\"/>";

            var parts = new Dictionary<string, string>
            {
                ["[Content_Types].xml"] = "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/custom/book/main.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/custom/tables/batches.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/custom/unused/other.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/custom/shared text.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml\"/></Types>",
                ["_rels/.rels"] = $"<Relationships xmlns=\"{relsNs}\">{officeTarget}</Relationships>",
                ["custom/book/main.xml"] = $"<workbook xmlns=\"{ns}\" xmlns:r=\"{officeNs}\">{base1904}<sheets>{otherSheet}<sheet name=\"批次记录\" sheetId=\"2\" r:id=\"wanted\"/></sheets></workbook>",
                ["custom/book/_rels/main.xml.rels"] = $"<Relationships xmlns=\"{relsNs}\"><Relationship Id=\"unused\" Type=\"{officeNs}/worksheet\" Target=\"/custom/unused/other.xml\"/><Relationship Id=\"wanted\" Type=\"{officeNs}/worksheet\" Target=\"../tables/batches.xml\"/><Relationship Id=\"text\" Type=\"{officeNs}/sharedStrings\" Target=\"../shared%20text.xml\"/></Relationships>",
                ["custom/shared%20text.xml"] = $"<sst xmlns=\"{ns}\">{shared}</sst>",
                ["custom/unused/other.xml"] = $"<worksheet xmlns=\"{ns}\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"s\"><v>12</v></c></row></sheetData></worksheet>",
                ["custom/tables/batches.xml"] = $@"{dtd}<worksheet xmlns=""{ns}""><sheetData>
<row r=""1"" hidden=""1""><c r=""A1"" t=""s""><v>10</v></c></row>
{confidence}
<row r=""6"">{headerCells}</row>
<row r=""7""><c r=""A7""><v>{serial}</v></c><c r=""B7"" t=""s""><v>11</v></c><c r=""C7"" t=""s""><v>13</v></c><c r=""D7""><v>{badTotal}</v></c><c r=""E7""><v>0</v></c><c r=""F7"" t=""e""><f>E7/D7</f><v>#REF!</v></c><c r=""I7""><v>1.25E+2</v></c></row>
<row r=""8""/>
<row r=""9""><c r=""B9"" t=""inlineStr""><is><t xml:space=""preserve""> </t></is></c><c r=""G9""><f>1+2</f><v>3</v></c></row>
<row r=""10""><c r=""A10"" t=""s""><v>14</v></c><c r=""D10""><v>1000</v></c><c r=""I10"" t=""inlineStr""><is><t>批次达标率</t></is></c></row>
<row r=""11""><c r=""A11"" t=""s""><v>15</v></c><c r=""B11"" t=""inlineStr""><is><r><t>00</t></r><r><t>08</t></r></is></c><c r=""D11""><v>123</v></c><c r=""E11""><v>1</v></c></row>
<row r=""12""><c r=""A12"" t=""d""><v>2025-07-02T22:30:00Z</v></c><c r=""B12"" t=""inlineStr""><is><t>ISO</t></is></c></row>
<row r=""13""><c r=""E13""><v>0</v></c></row>
</sheetData></worksheet>"
            };

            using var stream = new FileStream(path, FileMode.CreateNew);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            foreach (KeyValuePair<string, string> kvp in parts)
            {
                ZipArchiveEntry entry = zip.CreateEntry(kvp.Key);
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(kvp.Value);
            }
        }

        [Fact]
        public void Read_HandlesSharedStringsRichTextPhoneticsDatesAndSharedRead()
        {
            string original = Path.Combine(_tempDir, "批次 原模板.xlsx");
            WriteSyntheticWorkbook(original);
            string originalHash = ComputeSha256(original);

            DppmWorkbookData batch;
            using (File.Open(original, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            {
                batch = _store.Read(original);
            }

            Assert.False(batch.IsOwned);
            Assert.IsType<ObservableCollection<DppmBatchRow>>(batch.Rows);
            Assert.Equal(0.95m, batch.Confidence);
            Assert.Equal(4, batch.Rows.Count);
            Assert.Equal("1900-03-01", batch.Rows[0].Date);
            Assert.Equal("0007", batch.Rows[0].Lot);
            Assert.Equal("料号<&", batch.Rows[0].Product);
            Assert.Equal("1200", batch.Rows[0].Total);
            Assert.Equal("0", batch.Rows[0].Defective);
            Assert.Equal("125", batch.Rows[0].Target);
            Assert.Null(batch.Rows[0].Rate);
            Assert.Null(batch.Rows[0].Dppm);
            Assert.Null(batch.Rows[0].UpperOne);
            Assert.Null(batch.Rows[0].PointVerdict);
            Assert.Equal("2025-07-06", batch.Rows[1].Date);
            Assert.Equal("0008", batch.Rows[1].Lot);
            Assert.Equal(string.Empty, batch.Rows[1].Target);
            Assert.Equal("2025-07-02", batch.Rows[2].Date);
            Assert.Equal(string.Empty, batch.Rows[3].Date);
            Assert.Equal("0", batch.Rows[3].Defective);
            Assert.Equal(originalHash, ComputeSha256(original));

            string resaved = Path.Combine(_tempDir, "Excel 另存.xlsx");
            WriteSyntheticWorkbook(resaved, singleSheet: true, strictNs: true);
            DppmWorkbookData external = _store.Read(resaved);
            Assert.True(external.IsOwned);
            Assert.Equal("1904-01-02", external.Rows[0].Date);
        }

        [Fact]
        public void Write_AndReadRoundtrip_IsCultureInvariantAndEscapesOoxmlSequences()
        {
            string path = Path.Combine(_tempDir, "自定义 批次记录.xlsx");
            var rows = new ObservableCollection<DppmBatchRow>();
            int[] counts = { 2, 2, 2, 2, 2, 2, 2, 2, 3, 10, 10, 11 };
            for (int i = 0; i < counts.Length; i++)
            {
                int total = i == 11 ? 8000 : 10000;
                rows.Add(new DppmBatchRow
                {
                    Date = "2025-07-06",
                    Lot = (i + 7).ToString("D4", CultureInfo.InvariantCulture),
                    Product = "  料号 <&> _x0041_  ",
                    Total = total.ToString(CultureInfo.InvariantCulture),
                    Defective = counts[i].ToString(CultureInfo.InvariantCulture),
                    Target = "500.25",
                    Rate = counts[i] / (double)total,
                    Dppm = 1_000_000.0 * counts[i] / total,
                    UpperOne = null,
                    PointVerdict = i < 9 ? "达标" : "未达标"
                });
            }

            var summary = new DppmSummaryResult
            {
                Total = 118000,
                Defective = 50,
                Dppm = 423.728814,
                UpperOne = 536.331136,
                PassRate = 0.75
            };

            CultureInfo previous = Thread.CurrentThread.CurrentCulture;
            DppmWorkbookData roundtrip;
            try
            {
                Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
                _store.Write(path, 0.95m, rows, summary);
                roundtrip = _store.Read(path);
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = previous;
            }

            Assert.True(roundtrip.IsOwned);
            Assert.Equal(12, roundtrip.Rows.Count);
            Assert.Equal(118000L, roundtrip.Rows.Sum(r => long.Parse(r.Total, CultureInfo.InvariantCulture)));
            Assert.Equal(50L, roundtrip.Rows.Sum(r => long.Parse(r.Defective, CultureInfo.InvariantCulture)));
            Assert.Equal("0007", roundtrip.Rows[0].Lot);
            Assert.Equal(rows[0].Product, roundtrip.Rows[0].Product);
            Assert.Equal("500.25", roundtrip.Rows[0].Target);

            string sheet = ReadZipPart(path, "xl/worksheets/sheet1.xml");
            Assert.Matches(@"<c r=""A7"" s=""1""><v>\d+</v></c>", sheet);
            Assert.Contains("<c r=\"B7\" t=\"inlineStr\">", sheet);
            Assert.Contains("<c r=\"F7\" s=\"2\"><v>0.0002</v></c>", sheet);
            Assert.Contains("<c r=\"J7\" t=\"inlineStr\"><is><t xml:space=\"preserve\">达标</t>", sheet);
            Assert.DoesNotMatch(@"<f[\s>]", sheet);
            Assert.Contains("<c r=\"D19\"><v>118000</v></c><c r=\"E19\"><v>50</v></c>", sheet);
            Assert.Contains("<c r=\"G19\"><v>423.728814</v></c><c r=\"H19\"><v>536.331136</v></c>", sheet);
            Assert.Contains("<c r=\"J19\" s=\"2\"><v>0.75</v></c>", sheet);

            // Atomic replace protections and failure rollback.
            string original = Path.Combine(_tempDir, "template.xlsx");
            WriteSyntheticWorkbook(original);
            string origHash = ComputeSha256(original);
            IOException overwriteEx = Assert.Throws<IOException>(() => _store.Write(original, 0.95m, rows, replace: false));
            Assert.Contains("已存在", overwriteEx.Message);
            Assert.Equal(origHash, ComputeSha256(original));

            string priorHash = ComputeSha256(path);
            rows[0].Defective = "0";
            rows[0].Rate = 0;
            rows[0].Dppm = 0;

            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.ThrowsAny<IOException>(() => _store.Write(path, 0.9m, rows, replace: true));
            }
            Assert.Equal(priorHash, ComputeSha256(path));

            rows[^1].Date = "2025-02-29";
            InvalidDataException dateEx = Assert.Throws<InvalidDataException>(() => _store.Write(path, 0.9m, rows, replace: true));
            Assert.Contains("日期无效", dateEx.Message);
            Assert.Equal(priorHash, ComputeSha256(path));

            rows[^1].Date = "2025-07-06";
            rows[^1].Target = "1E-29";
            InvalidDataException precisionEx = Assert.Throws<InvalidDataException>(() => _store.Write(path, 0.9m, rows, replace: true));
            Assert.Contains("目标 DPPM超出数值精度", precisionEx.Message);

            rows[^1].Target = "500.25";
            _store.Write(path, 0.9m, rows, replace: true);
            DppmWorkbookData updated = _store.Read(path);
            Assert.True(updated.IsOwned);
            Assert.Equal(0.9m, updated.Confidence);
            Assert.Equal("0", updated.Rows[0].Defective);
            Assert.Contains("<c r=\"E7\"><v>0</v></c>", ReadZipPart(path, "xl/worksheets/sheet1.xml"));

            string emptyPath = Path.Combine(_tempDir, "空批次.xlsx");
            Assert.ThrowsAny<IOException>(() => _store.Write(emptyPath, 0.95m, Array.Empty<DppmBatchRow>(), replace: true));
            Assert.False(File.Exists(emptyPath));
            _store.Write(emptyPath, 0.95m, Array.Empty<DppmBatchRow>());
            Assert.Empty(_store.Read(emptyPath).Rows);
            Assert.Empty(Directory.GetFiles(_tempDir, ".dppm-*.tmp"));
        }

        [Fact]
        public void Read_RejectsInvalidStructureDtdAndExternalRelationships()
        {
            string badHeader = Path.Combine(_tempDir, "bad-header.xlsx");
            WriteSyntheticWorkbook(badHeader, badHeader: true);
            Assert.Contains("D6 表头", Assert.Throws<InvalidDataException>(() => _store.Read(badHeader)).Message);

            string badInput = Path.Combine(_tempDir, "bad-input.xlsx");
            WriteSyntheticWorkbook(badInput, badInput: true);
            Assert.Contains("第 7 行的检验总数", Assert.Throws<InvalidDataException>(() => _store.Read(badInput)).Message);

            string missingConf = Path.Combine(_tempDir, "missing-conf.xlsx");
            WriteSyntheticWorkbook(missingConf, missingConfidence: true);
            Assert.Contains("缺少 H2", Assert.Throws<InvalidDataException>(() => _store.Read(missingConf)).Message);

            string dupSheet = Path.Combine(_tempDir, "dup-sheet.xlsx");
            WriteSyntheticWorkbook(dupSheet, duplicateSheet: true);
            Assert.Contains("重复", Assert.Throws<InvalidDataException>(() => _store.Read(dupSheet)).Message);

            string externalRel = Path.Combine(_tempDir, "external-rel.xlsx");
            WriteSyntheticWorkbook(externalRel, externalRel: true);
            Assert.Contains("内部", Assert.Throws<InvalidDataException>(() => _store.Read(externalRel)).Message);

            string dtd = Path.Combine(_tempDir, "dtd.xlsx");
            WriteSyntheticWorkbook(dtd, withDtd: true);
            Assert.ThrowsAny<Exception>(() => _store.Read(dtd));
        }
    }
}
