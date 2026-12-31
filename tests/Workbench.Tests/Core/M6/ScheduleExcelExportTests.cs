using System;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Workbench.Core.Schedule;
using Xunit;

namespace Workbench.Tests.Core.M6
{
    [Trait("Category", "Core")]
    public sealed class ScheduleExcelExportTests : IDisposable
    {
        private const string ScheduleSheet = "xl/worksheets/sheet1.xml";
        private const string DetailsSheet = "xl/worksheets/sheet2.xml";
        private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private static readonly XNamespace OfficeRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private static readonly XNamespace PackageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
        private static readonly XNamespace ContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

        private readonly ScheduleTestDirectory temp = new();

        public void Dispose() => temp.Dispose();

        [Fact]
        public void SaveExcel_WritesTwoStyledSheetsAndStoresFormulaLikeTextLiterally()
        {
            var (plan, rows) = Sample();
            string path = temp.PathFor("full.xlsx");
            ScheduleExcelExporter.SaveExcel(plan, rows, path, compact: false);

            using var zip = ZipFile.OpenRead(path);
            Assert.Equal(new[]
            {
                "[Content_Types].xml", "_rels/.rels", "xl/_rels/workbook.xml.rels", "xl/styles.xml",
                "xl/workbook.xml", ScheduleSheet, DetailsSheet
            }, zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
            XElement types = ReadPart(zip, "[Content_Types].xml");
            Assert.Equal(new[] { "/xl/workbook.xml", "/xl/styles.xml", "/" + ScheduleSheet, "/" + DetailsSheet },
                types.Elements(ContentTypes + "Override").Select(node => (string?)node.Attribute("PartName")));
            XElement packageRels = ReadPart(zip, "_rels/.rels");
            Assert.Equal("xl/workbook.xml", (string?)Assert.Single(packageRels.Elements(PackageRelationships + "Relationship")).Attribute("Target"));
            XElement workbookRels = ReadPart(zip, "xl/_rels/workbook.xml.rels");
            Assert.Equal(new[] { "worksheets/sheet1.xml", "worksheets/sheet2.xml", "styles.xml" },
                workbookRels.Elements(PackageRelationships + "Relationship").Select(node => (string?)node.Attribute("Target")));

            XElement book = ReadPart(zip, "xl/workbook.xml");
            XElement[] sheets = book.Descendants(Main + "sheet").ToArray();
            Assert.Equal(new[] { "项目排期", "排期明细" }, sheets.Select(sheet => (string?)sheet.Attribute("name")));
            Assert.Equal(new[] { "rId1", "rId2" }, sheets.Select(sheet => (string?)sheet.Attribute(OfficeRelationships + "id")));

            XElement chart = ReadPart(zip, ScheduleSheet);
            XElement details = ReadPart(zip, DetailsSheet);
            XElement styles = ReadPart(zip, "xl/styles.xml");
            XElement chartPane = Assert.Single(chart.Descendants(Main + "pane"));
            Assert.Equal("1", (string?)chartPane.Attribute("xSplit"));
            Assert.Equal("3", (string?)chartPane.Attribute("ySplit"));
            Assert.Equal("frozen", (string?)chartPane.Attribute("state"));
            Assert.Equal("B4", (string?)chartPane.Attribute("topLeftCell"));
            Assert.Equal("B2", (string?)Assert.Single(details.Descendants(Main + "pane")).Attribute("topLeftCell"));

            Assert.Equal(plan.Name, Cell(chart, "A1").Value);
            Assert.Equal("28", Cell(chart, "B3").Value);
            Assert.Equal("4", Cell(chart, "I3").Value);
            Assert.Equal("2026年1月", Cell(chart, "B1").Value);
            Assert.Equal("2026年2月", Cell(chart, "F1").Value);
            Assert.Equal("周三", Cell(chart, "B2").Value);
            Assert.Equal(new[] { "A1:A3", "B1:E1", "F1:I1" },
                chart.Descendants(Main + "mergeCell").Select(merge => (string?)merge.Attribute("ref")));
            Assert.Equal(new[] { "29", "5.5" }, chart.Descendants(Main + "col").Select(col => (string?)col.Attribute("width")));
            Assert.Equal(new[] { "29", "15", "11", "20", "13", "42", "10" },
                details.Descendants(Main + "col").Select(col => (string?)col.Attribute("width")));
            Assert.Equal("FFD45533", FillColor(styles, Cell(chart, "D4")));
            Assert.Equal("FF2255CC", FillColor(styles, Cell(chart, "E5")));
            Assert.Equal("FFEDF2EF", FillColor(styles, Cell(chart, "H4")));
            Assert.Equal("FFFFFFFF", FillColor(styles, Cell(chart, "G5")));
            Assert.Equal("FF1B5940", FillColor(styles, Cell(chart, "A1")));

            Assert.Equal("inlineStr", (string?)Cell(details, "A2").Attribute("t"));
            Assert.Equal("=SUM(1,2)", Cell(details, "A2").Value);
            Assert.Equal("+第二项", Cell(details, "A3").Value);
            Assert.Equal(rows[0].Row.Note, Cell(details, "H2").Value);
            Assert.Empty(details.Descendants(Main + "f"));
            Assert.Empty(chart.Descendants(Main + "f"));
            Assert.Equal("2026-01-30", Cell(details, "B2").Value);
            Assert.Equal("2026-02-02", Cell(details, "C2").Value);
            Assert.Equal("测试项目", Cell(details, "A1").Value);
            Assert.Equal("锁定", Cell(details, "I1").Value);
            Assert.Equal("是", Cell(details, "I3").Value);
        }

        [Fact]
        public void Compact_HidesOnlyUnoccupiedRestDays()
        {
            var (plan, rows) = Sample();
            string path = temp.PathFor("compact.xlsx");
            ScheduleExcelExporter.SaveExcel(plan, rows, path, compact: true);

            using var zip = ZipFile.OpenRead(path);
            XElement chart = ReadPart(zip, ScheduleSheet);
            Assert.Equal("30", Cell(chart, "D3").Value);
            Assert.Equal("31", Cell(chart, "E3").Value);
            Assert.Equal("1", Cell(chart, "F3").Value);
            Assert.Equal("4", Cell(chart, "H3").Value);
            Assert.DoesNotContain(chart.Descendants(Main + "c"), node => (string?)node.Attribute("r") == "I3");
        }

        [Fact]
        public void Compact_ExportsEmptyPlanEvenWhenEveryDayIsHidden()
        {
            var plan = new SchedulePlan { Start = Date("2026-01-31") };
            string path = temp.PathFor("empty.xlsx");
            ScheduleExcelExporter.SaveExcel(plan, [], path, compact: true);

            using var zip = ZipFile.OpenRead(path);
            XElement chart = ReadPart(zip, ScheduleSheet);
            XElement dayHeaders = Assert.Single(chart.Descendants(Main + "row"), row => (string?)row.Attribute("r") == "3");
            Assert.Empty(dayHeaders.Elements(Main + "c"));
            Assert.Equal("A1:A3", (string?)chart.Element(Main + "dimension")!.Attribute("ref"));
        }

        [Fact]
        public void SaveExcel_ExportsAChartWiderThanTheLegacyImageLimit()
        {
            var plan = new SchedulePlan { Start = Date("2026-01-01") };
            DateTime end = Date("2028-01-01");
            var row = MakeRow("超长", "#123456", plan.Start, end, [plan.Start, end]);
            string path = temp.PathFor("long.xlsx");

            ScheduleExcelExporter.SaveExcel(plan, [row], path, compact: false);

            using var zip = ZipFile.OpenRead(path);
            Assert.Equal("2028-01-01", Cell(ReadPart(zip, DetailsSheet), "C2").Value);
        }

        [Fact]
        public void SaveExcel_AtomicallyReplacesUnlockedTargetAndPreservesLockedTarget()
        {
            var (plan, rows) = Sample();
            string path = temp.PathFor("existing.xlsx");
            File.WriteAllText(path, "original", ScheduleTestDirectory.Utf8NoBom);
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Assert.ThrowsAny<IOException>(() => ScheduleExcelExporter.SaveExcel(plan, rows, path, compact: false));

            Assert.Equal("original", File.ReadAllText(path, ScheduleTestDirectory.Utf8NoBom));
            Assert.Empty(Directory.EnumerateFiles(temp.Root, ".schedule-*.tmp"));

            ScheduleExcelExporter.SaveExcel(plan, rows, path, compact: false);
            using var zip = ZipFile.OpenRead(path);
            Assert.Equal(Main + "workbook", ReadPart(zip, "xl/workbook.xml").Name);
            Assert.Empty(Directory.EnumerateFiles(temp.Root, ".schedule-*.tmp"));
        }

        [Fact]
        public void SaveExcel_RejectsInvalidRowsAndSpansBeforeTouchingTheDestination()
        {
            var (plan, rows) = Sample();
            string path = temp.PathFor("original.xlsx");
            File.WriteAllText(path, "original", ScheduleTestDirectory.Utf8NoBom);
            ScheduledRow[] excess = Enumerable.Repeat(rows[0], 501).ToArray();
            Assert.Contains("500 行", Assert.Throws<ArgumentException>(
                () => ScheduleExcelExporter.SaveExcel(plan, excess, path, compact: false)).Message);

            var longPlan = new SchedulePlan { Start = Date("2026-01-01") };
            DateTime end = Date("2036-01-09");
            ScheduledRow tooLong = MakeRow("超过上限", "#123456", longPlan.Start, end, [longPlan.Start, end]);
            Assert.Contains("3660 天", Assert.Throws<ArgumentException>(
                () => ScheduleExcelExporter.SaveExcel(longPlan, [tooLong], path, compact: false)).Message);

            rows[0].Row.Note = "invalid\u0001";
            Assert.Contains("控制字符", Assert.Throws<ArgumentException>(
                () => ScheduleExcelExporter.SaveExcel(plan, rows, path, compact: false)).Message);
            Assert.Equal("original", File.ReadAllText(path, ScheduleTestDirectory.Utf8NoBom));
            Assert.Empty(Directory.EnumerateFiles(temp.Root, ".schedule-*.tmp"));
        }

        [Fact]
        public void SaveExcel_SupportsFiveHundredRowsAcrossTheFull3660DaySpan()
        {
            var plan = new SchedulePlan { Start = Date("2020-01-01") };
            DateTime end = plan.Start.AddDays(3659);
            ScheduledRow row = MakeRow("上限测试", "#4477CC", plan.Start, end, [plan.Start, end]);
            ScheduledRow[] rows = Enumerable.Repeat(row, 500).ToArray();
            string path = temp.PathFor("limit.xlsx");

            ScheduleExcelExporter.SaveExcel(plan, rows, path, compact: false);

            using var zip = ZipFile.OpenRead(path);
            using Stream sheet = zip.GetEntry(ScheduleSheet)!.Open();
            using XmlReader reader = XmlReader.Create(sheet);
            string? dimension = null;
            string? lastCell = null;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                    continue;
                if (reader.LocalName == "dimension")
                    dimension = reader.GetAttribute("ref");
                else if (reader.LocalName == "c")
                    lastCell = reader.GetAttribute("r");
            }

            Assert.Equal("A1:EJU503", dimension);
            Assert.Equal("EJU503", lastCell);
        }

        [Theory]
        [InlineData("linked", "result.xlsx")]
        [InlineData("linked.xlsx", null)]
        public void SaveExcel_RejectsReparsePointsAtAnAncestorOrAtTheTarget(string linkName, string? child)
        {
            var (plan, rows) = Sample();
            string external = Directory.CreateDirectory(temp.PathFor("external")).FullName;
            string link = temp.PathFor(linkName);
            temp.CreateJunction(link, external);
            string output = child == null ? link : Path.Combine(link, child);

            Assert.Contains(link, Assert.Throws<IOException>(
                () => ScheduleExcelExporter.SaveExcel(plan, rows, output, compact: false)).Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(external));
            Assert.Empty(Directory.EnumerateFiles(temp.Root, ".schedule-*.tmp"));
        }

        private static (SchedulePlan Plan, ScheduledRow[] Rows) Sample()
        {
            var plan = new SchedulePlan { Name = "=项目 <一> & 二", Start = Date("2026-01-29"), SkipWeekends = true };
            plan.DaysOff.AddRange([Date("2026-01-30"), Date("2026-02-03")]);
            plan.WorkDays.Add(Date("2026-02-01"));
            DateTime firstStart = Date("2026-01-30");
            DateTime firstEnd = Date("2026-02-02");
            DateTime secondStart = Date("2026-01-28");
            DateTime secondEnd = Date("2026-02-04");
            ScheduledRow first = MakeRow("=SUM(1,2)", "#D45533", firstStart, firstEnd, [firstStart, firstEnd]);
            first.Row.Note = "=HYPERLINK(\"https://example.invalid\", \"点击\")";
            ScheduledRow second = MakeRow("+第二项", "#2255CC", secondStart, secondEnd,
                [secondStart, Date("2026-01-31"), secondEnd]);
            second.Row.Locked = true;
            return (plan, [first, second]);
        }

        private static DateTime Date(string value)
            => DateTime.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);

        private static ScheduledRow MakeRow(string name, string color, DateTime start, DateTime end, DateTime[] dates)
        {
            return new ScheduledRow
            {
                Row = new ScheduleRow { Name = name, Color = color, Days = dates.Length },
                Start = start,
                End = end,
                Dates = dates
            };
        }

        private static XElement ReadPart(ZipArchive zip, string path)
        {
            ZipArchiveEntry entry = Assert.IsType<ZipArchiveEntry>(zip.GetEntry(path));
            using Stream stream = entry.Open();
            return XElement.Load(stream);
        }

        private static XElement Cell(XElement sheet, string address)
            => Assert.Single(sheet.Descendants(Main + "c"), cell => (string?)cell.Attribute("r") == address);

        private static string? FillColor(XElement styles, XElement cell)
        {
            int index = (int)cell.Attribute("s")!;
            XElement xf = styles.Element(Main + "cellXfs")!.Elements(Main + "xf").ElementAt(index);
            int fillId = (int)xf.Attribute("fillId")!;
            XElement fill = styles.Element(Main + "fills")!.Elements(Main + "fill").ElementAt(fillId);
            return (string?)fill.Descendants(Main + "fgColor").Single().Attribute("rgb");
        }
    }
}
