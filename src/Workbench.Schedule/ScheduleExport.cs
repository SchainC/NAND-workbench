using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;

namespace Workbench.Schedule
{
    /// <summary>Exports the calculated schedule without requiring Excel or Office.</summary>
    public static class ScheduleExport
    {
        private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        private const string RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");
        private const int MaxRows = 500;
        private const int MaxDays = 3660;
        private const int MaxImageSide = 16384;
        private const long MaxImagePixels = 40000000L;

        private sealed class ExportRow
        {
            internal ScheduledRow Value;
            internal HashSet<DateTime> Dates;
            internal string Color;
            internal int ColorStyle;
        }

        private sealed class ExportData
        {
            internal SchedulePlan Plan;
            internal readonly List<DateTime> Dates = new List<DateTime>();
            internal readonly List<ExportRow> Rows = new List<ExportRow>();
            internal readonly List<string> Colors = new List<string>();
            internal HashSet<DateTime> DaysOff;
            internal HashSet<DateTime> WorkDays;
        }

        /// <summary>Creates a two-sheet .xlsx workbook, replacing the destination only after a complete write.</summary>
        public static void SaveExcel(SchedulePlan plan, ScheduledRow[] rows, string path, bool compact)
        {
            ExportData data = Prepare(plan, rows, compact);
            WriteAtomically(path, delegate(FileStream stream)
            {
                using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
                {
                    WriteFixedParts(zip);
                    WriteStyles(zip, data);
                    WriteScheduleSheet(zip, data);
                    WriteDetailSheet(zip, data);
                }
            });
        }

        /// <summary>Saves the complete chart as a white-background PNG.</summary>
        public static void SavePng(SchedulePlan plan, ScheduledRow[] rows, string path, bool compact)
        {
            BitmapSource bitmap = Render(plan, rows, compact);
            WriteAtomically(path, delegate(FileStream stream)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(stream);
            });
        }

        /// <summary>Renders a frozen image suitable for saving or copying to the clipboard.</summary>
        public static BitmapSource Render(SchedulePlan plan, ScheduledRow[] rows, bool compact)
        {
            ExportData data = Prepare(plan, rows, compact);
            return RenderChart(data, compact);
        }

        private static ExportData Prepare(SchedulePlan plan, ScheduledRow[] rows, bool compact)
        {
            if (plan == null) { throw new ArgumentNullException("plan"); }
            if (rows == null) { throw new ArgumentNullException("rows"); }
            if (rows.Length > MaxRows) { throw new ArgumentException("排期最多支持 500 行。", "rows"); }
            CheckText(plan.Name, "项目名称");
            var data = new ExportData();
            data.Plan = plan;
            data.DaysOff = DateSet(plan.DaysOff);
            data.WorkDays = DateSet(plan.WorkDays);
            var used = new HashSet<DateTime>();
            var styles = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            DateTime first = plan.Start.Date;
            DateTime last = first;
            foreach (ScheduledRow scheduled in rows)
            {
                if (scheduled == null || scheduled.Row == null || scheduled.Dates == null)
                {
                    throw new ArgumentException("排期结果不完整，请先重新计算。", "rows");
                }
                CheckText(scheduled.Row.Name, "项目名称");
                CheckText(scheduled.Row.Note, "备注");
                string color = NormalizeColor(scheduled.Row.Color);
                int style;
                if (!styles.TryGetValue(color, out style))
                {
                    style = 10 + data.Colors.Count;
                    styles.Add(color, style);
                    data.Colors.Add(color);
                }
                var row = new ExportRow();
                row.Value = scheduled;
                row.Dates = new HashSet<DateTime>();
                row.Color = color;
                row.ColorStyle = style;
                IncludeDate(scheduled.Start.Date, ref first, ref last);
                IncludeDate(scheduled.End.Date, ref first, ref last);
                foreach (DateTime value in scheduled.Dates)
                {
                    DateTime date = value.Date;
                    row.Dates.Add(date);
                    used.Add(date);
                    IncludeDate(date, ref first, ref last);
                }
                data.Rows.Add(row);
            }
            long count = ((last.Ticks - first.Ticks) / TimeSpan.TicksPerDay) + 1;
            if (count > MaxDays) { throw new ArgumentException("排期日期范围不能超过 3660 天，请缩短排期后重试。", "rows"); }
            for (int i = 0; i < count; i++)
            {
                DateTime day = first.AddDays(i);
                if (!compact || used.Contains(day) || !IsRestDay(data, day)) { data.Dates.Add(day); }
            }
            return data;
        }

        private static HashSet<DateTime> DateSet(List<DateTime> dates)
        {
            var result = new HashSet<DateTime>();
            if (dates != null) { foreach (DateTime day in dates) { result.Add(day.Date); } }
            return result;
        }

        private static void IncludeDate(DateTime date, ref DateTime first, ref DateTime last)
        {
            if (date < first) { first = date; }
            if (date > last) { last = date; }
        }

        private static bool IsRestDay(ExportData data, DateTime date)
        {
            if (data.WorkDays.Contains(date)) { return false; }
            if (data.DaysOff.Contains(date)) { return true; }
            return data.Plan.SkipWeekends && (date.DayOfWeek == DayOfWeek.Saturday || date.DayOfWeek == DayOfWeek.Sunday);
        }

        private static void CheckText(string value, string label)
        {
            if (String.IsNullOrEmpty(value)) { return; }
            if (value.Length > 32767) { throw new ArgumentException(label + "超过 Excel 单元格的 32767 字符限制。"); }
            try { XmlConvert.VerifyXmlChars(value); }
            catch (XmlException ex) { throw new ArgumentException(label + "含有无法导出的控制字符。", ex); }
        }

        private static string NormalizeColor(string color)
        {
            if (color == null || color.Length != 7 || color[0] != '#') { throw new ArgumentException("排期颜色应为 #RRGGBB 格式。"); }
            for (int i = 1; i < 7; i++)
            {
                char c = color[i];
                if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f')))
                { throw new ArgumentException("排期颜色应为 #RRGGBB 格式。"); }
            }
            return color.Substring(1).ToUpperInvariant();
        }

        private static void WriteAtomically(string path, Action<FileStream> write)
        {
            if (String.IsNullOrWhiteSpace(path)) { throw new ArgumentException("请选择导出文件路径。", "path"); }
            string target = Path.GetFullPath(path);
            string directory = Path.GetDirectoryName(target);
            string temporary = Path.Combine(directory, ".schedule-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    write(stream);
                    stream.Flush(true);
                }
                if (File.Exists(target)) { File.Replace(temporary, target, null); }
                else { File.Move(temporary, target); }
                created = false;
            }
            finally
            {
                if (created)
                {
                    try { File.Delete(temporary); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        private static void PutText(ZipArchive zip, string path, string content)
        {
            ZipArchiveEntry entry = zip.CreateEntry(path, CompressionLevel.Optimal);
            using (var stream = entry.Open())
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false))) { writer.Write(content); }
        }

        private static XmlWriter CreateXml(ZipArchive zip, string path)
        {
            var settings = new XmlWriterSettings();
            settings.Encoding = new UTF8Encoding(false);
            settings.CloseOutput = true;
            return XmlWriter.Create(zip.CreateEntry(path, CompressionLevel.Optimal).Open(), settings);
        }

        private static void WriteFixedParts(ZipArchive zip)
        {
            PutText(zip, "[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"utf-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/xl/worksheets/sheet2.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            PutText(zip, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"utf-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            PutText(zip, "xl/_rels/workbook.xml.rels", "<?xml version=\"1.0\" encoding=\"utf-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet2.xml\"/><Relationship Id=\"rId3\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>");
            PutText(zip, "xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"utf-8\"?><workbook xmlns=\"" + MainNs + "\" xmlns:r=\"" + RelNs + "\"><bookViews><workbookView activeTab=\"0\"/></bookViews><sheets><sheet name=\"项目排期\" sheetId=\"1\" r:id=\"rId1\"/><sheet name=\"排期明细\" sheetId=\"2\" r:id=\"rId2\"/></sheets></workbook>");
        }

        private static void Start(XmlWriter x, string name) { x.WriteStartElement(name, MainNs); }
        private static void Attr(XmlWriter x, string name, object value) { x.WriteAttributeString(name, Convert.ToString(value, Invariant)); }
        private static void End(XmlWriter x) { x.WriteEndElement(); }

        private static void WriteStyles(ZipArchive zip, ExportData data)
        {
            using (XmlWriter x = CreateXml(zip, "xl/styles.xml"))
            {
                x.WriteStartDocument(); Start(x, "styleSheet");
                Start(x, "fonts"); Attr(x, "count", 4);
                WriteFont(x, false, 10, "FF263D31");
                WriteFont(x, true, 10, "FFFFFFFF");
                WriteFont(x, true, 10, "FF214D36");
                WriteFont(x, true, 12, "FFFFFFFF"); End(x);
                Start(x, "fills"); Attr(x, "count", 8 + data.Colors.Count);
                Start(x, "fill"); Start(x, "patternFill"); Attr(x, "patternType", "none"); End(x); End(x);
                Start(x, "fill"); Start(x, "patternFill"); Attr(x, "patternType", "gray125"); End(x); End(x);
                foreach (string color in new string[] { "1B5940", "258457", "DDEFE3", "F2F8F3", "FFFFFF", "EDF2EF" }) { WriteFill(x, color); }
                foreach (string color in data.Colors) { WriteFill(x, color); } End(x);
                Start(x, "borders"); Attr(x, "count", 2);
                Start(x, "border"); foreach (string side in new string[] { "left", "right", "top", "bottom", "diagonal" }) { Start(x, side); End(x); } End(x);
                Start(x, "border");
                foreach (string side in new string[] { "left", "right", "top", "bottom" })
                { Start(x, side); Attr(x, "style", "thin"); Start(x, "color"); Attr(x, "rgb", "FFD3E3D9"); End(x); End(x); }
                Start(x, "diagonal"); End(x); End(x); End(x);
                Start(x, "cellStyleXfs"); Attr(x, "count", 1); WriteXf(x, 0, 0, 0, null); End(x);
                Start(x, "cellXfs"); Attr(x, "count", 10 + data.Colors.Count);
                WriteXf(x, 0, 0, 0, null); WriteXf(x, 3, 2, 1, "left"); WriteXf(x, 1, 3, 1, "center");
                WriteXf(x, 2, 4, 1, "center"); WriteXf(x, 2, 5, 1, "left"); WriteXf(x, 0, 6, 1, "center");
                WriteXf(x, 0, 7, 1, "center"); WriteXf(x, 1, 3, 1, "center"); WriteXf(x, 0, 6, 1, "left"); WriteXf(x, 0, 6, 1, "center");
                for (int i = 0; i < data.Colors.Count; i++) { WriteXf(x, 0, 8 + i, 1, "center"); } End(x);
                Start(x, "cellStyles"); Attr(x, "count", 1); Start(x, "cellStyle"); Attr(x, "name", "Normal"); Attr(x, "xfId", 0); Attr(x, "builtinId", 0); End(x); End(x);
                End(x); x.WriteEndDocument();
            }
        }

        private static void WriteFont(XmlWriter x, bool bold, int size, string color)
        {
            Start(x, "font"); if (bold) { Start(x, "b"); End(x); }
            Start(x, "sz"); Attr(x, "val", size); End(x);
            Start(x, "color"); Attr(x, "rgb", color); End(x);
            Start(x, "name"); Attr(x, "val", "Microsoft YaHei"); End(x); End(x);
        }

        private static void WriteFill(XmlWriter x, string rgb)
        {
            Start(x, "fill"); Start(x, "patternFill"); Attr(x, "patternType", "solid");
            Start(x, "fgColor"); Attr(x, "rgb", "FF" + rgb); End(x);
            Start(x, "bgColor"); Attr(x, "indexed", 64); End(x); End(x); End(x);
        }

        private static void WriteXf(XmlWriter x, int font, int fill, int border, string horizontal)
        {
            Start(x, "xf"); Attr(x, "numFmtId", 0); Attr(x, "fontId", font); Attr(x, "fillId", fill); Attr(x, "borderId", border); Attr(x, "xfId", 0);
            if (font != 0) { Attr(x, "applyFont", 1); } if (fill != 0) { Attr(x, "applyFill", 1); } if (border != 0) { Attr(x, "applyBorder", 1); }
            if (horizontal != null) { Attr(x, "applyAlignment", 1); Start(x, "alignment"); Attr(x, "horizontal", horizontal); Attr(x, "vertical", "center"); Attr(x, "wrapText", 1); End(x); }
            End(x);
        }

        private static string Col(int oneBased)
        {
            string s = "";
            while (oneBased > 0) { oneBased--; s = (char)('A' + oneBased % 26) + s; oneBased /= 26; }
            return s;
        }

        private static void RowStart(XmlWriter x, int row, int height)
        {
            Start(x, "row"); Attr(x, "r", row); Attr(x, "ht", height); Attr(x, "customHeight", 1);
        }

        private static void Cell(XmlWriter x, string address, int style, string text)
        {
            Start(x, "c"); Attr(x, "r", address); Attr(x, "s", style);
            if (text != null)
            {
                // Inline strings remain literal even if they begin with =, +, -, or @.
                Attr(x, "t", "inlineStr"); Start(x, "is"); Start(x, "t"); x.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve"); x.WriteString(text); End(x); End(x);
            }
            End(x);
        }

        private static void FrozenView(XmlWriter x, int xSplit, int ySplit, string topLeft)
        {
            Start(x, "sheetViews"); Start(x, "sheetView"); Attr(x, "workbookViewId", 0); Attr(x, "showGridLines", 0);
            Start(x, "pane"); Attr(x, "xSplit", xSplit); Attr(x, "ySplit", ySplit); Attr(x, "topLeftCell", topLeft); Attr(x, "activePane", "bottomRight"); Attr(x, "state", "frozen"); End(x);
            Start(x, "selection"); Attr(x, "pane", "bottomRight"); Attr(x, "activeCell", topLeft); Attr(x, "sqref", topLeft); End(x); End(x); End(x);
        }

        private static void ColumnWidth(XmlWriter x, int min, int max, double width)
        {
            Start(x, "col"); Attr(x, "min", min); Attr(x, "max", max); Attr(x, "width", width); Attr(x, "customWidth", 1); End(x);
        }

        private static string Weekday(DateTime date)
        {
            return new string[] { "日", "一", "二", "三", "四", "五", "六" }[(int)date.DayOfWeek];
        }

        private static void WriteScheduleSheet(ZipArchive zip, ExportData data)
        {
            string[] cols = new string[data.Dates.Count];
            for (int i = 0; i < cols.Length; i++) { cols[i] = Col(i + 2); }
            using (XmlWriter x = CreateXml(zip, "xl/worksheets/sheet1.xml"))
            {
                x.WriteStartDocument(); Start(x, "worksheet");
                Start(x, "dimension"); Attr(x, "ref", "A1:" + Col(Math.Max(1, cols.Length + 1)) + Math.Max(3, 3 + data.Rows.Count)); End(x);
                FrozenView(x, 1, 3, "B4");
                Start(x, "sheetFormatPr"); Attr(x, "defaultRowHeight", 22); End(x);
                Start(x, "cols"); ColumnWidth(x, 1, 1, 29); if (cols.Length > 0) { ColumnWidth(x, 2, cols.Length + 1, 5.5); } End(x);
                Start(x, "sheetData");
                RowStart(x, 1, 28); Cell(x, "A1", 1, data.Plan.Name ?? "");
                for (int i = 0; i < cols.Length; i++)
                {
                    DateTime d = data.Dates[i];
                    bool newMonth = i == 0 || d.Year != data.Dates[i - 1].Year || d.Month != data.Dates[i - 1].Month;
                    Cell(x, cols[i] + "1", 2, newMonth ? d.ToString("yyyy年M月", Chinese) : null);
                }
                End(x);
                RowStart(x, 2, 22); for (int i = 0; i < cols.Length; i++) { Cell(x, cols[i] + "2", 3, "周" + Weekday(data.Dates[i])); } End(x);
                RowStart(x, 3, 22); for (int i = 0; i < cols.Length; i++) { Cell(x, cols[i] + "3", 3, data.Dates[i].Day.ToString(Invariant)); } End(x);
                for (int r = 0; r < data.Rows.Count; r++)
                {
                    ExportRow row = data.Rows[r]; int number = r + 4; string suffix = number.ToString(Invariant);
                    RowStart(x, number, 25); Cell(x, "A" + suffix, 4, row.Value.Row.Name ?? "");
                    for (int i = 0; i < cols.Length; i++)
                    {
                        DateTime date = data.Dates[i]; int style = row.Dates.Contains(date) ? row.ColorStyle : (IsRestDay(data, date) ? 6 : 5);
                        Cell(x, cols[i] + suffix, style, null);
                    }
                    End(x);
                }
                End(x);
                var merges = new List<string>(); merges.Add("A1:A3");
                int start = 0;
                while (start < cols.Length)
                {
                    int end = start + 1;
                    while (end < cols.Length && data.Dates[end].Year == data.Dates[start].Year && data.Dates[end].Month == data.Dates[start].Month) { end++; }
                    if (end - start > 1) { merges.Add(cols[start] + "1:" + cols[end - 1] + "1"); }
                    start = end;
                }
                Start(x, "mergeCells"); Attr(x, "count", merges.Count); foreach (string merge in merges) { Start(x, "mergeCell"); Attr(x, "ref", merge); End(x); } End(x);
                End(x); x.WriteEndDocument();
            }
        }

        private static string StartModeText(StartMode mode)
        {
            switch (mode) { case StartMode.Plan: return "项目开始"; case StartMode.AfterPrevious: return "前项结束后"; case StartMode.WithPrevious: return "与前项同时"; case StartMode.Fixed: return "固定日期"; default: return mode.ToString(); }
        }

        private static string CalendarText(CalendarMode mode)
        {
            switch (mode) { case CalendarMode.Inherit: return "继承项目日历"; case CalendarMode.Continuous: return "连续日"; case CalendarMode.Weekdays: return "工作日"; default: return mode.ToString(); }
        }

        private static void WriteDetailSheet(ZipArchive zip, ExportData data)
        {
            using (XmlWriter x = CreateXml(zip, "xl/worksheets/sheet2.xml"))
            {
                x.WriteStartDocument(); Start(x, "worksheet");
                Start(x, "dimension"); Attr(x, "ref", "A1:I" + (data.Rows.Count + 1)); End(x);
                FrozenView(x, 1, 1, "B2");
                Start(x, "sheetFormatPr"); Attr(x, "defaultRowHeight", 23); End(x);
                Start(x, "cols"); ColumnWidth(x, 1, 1, 29); ColumnWidth(x, 2, 3, 15); ColumnWidth(x, 4, 4, 11); ColumnWidth(x, 5, 6, 20); ColumnWidth(x, 7, 7, 13); ColumnWidth(x, 8, 8, 42); ColumnWidth(x, 9, 9, 10); End(x);
                Start(x, "sheetData"); RowStart(x, 1, 28);
                string[] titles = { "测试项目", "开始日期", "结束日期", "工期（天）", "起始方式", "日历", "颜色", "备注", "锁定" };
                for (int i = 0; i < titles.Length; i++) { Cell(x, Col(i + 1) + "1", 7, titles[i]); } End(x);
                for (int i = 0; i < data.Rows.Count; i++)
                {
                    ScheduledRow value = data.Rows[i].Value; ScheduleRow row = value.Row; string number = (i + 2).ToString(Invariant);
                    string[] values = { row.Name ?? "", value.Start.ToString("yyyy-MM-dd", Invariant), value.End.ToString("yyyy-MM-dd", Invariant), row.Days.ToString(Invariant), StartModeText(row.StartMode), CalendarText(row.Calendar), "#" + data.Rows[i].Color, row.Note ?? "", row.Locked ? "是" : "否" };
                    RowStart(x, i + 2, 25);
                    for (int c = 0; c < values.Length; c++) { Cell(x, Col(c + 1) + number, c == 0 || c == 7 ? 8 : 9, values[c]); } End(x);
                }
                End(x); End(x); x.WriteEndDocument();
            }
        }

        private static Brush BrushFor(string rgb)
        {
            var brush = new SolidColorBrush(Color.FromRgb(Byte.Parse(rgb.Substring(0, 2), NumberStyles.HexNumber, Invariant), Byte.Parse(rgb.Substring(2, 2), NumberStyles.HexNumber, Invariant), Byte.Parse(rgb.Substring(4, 2), NumberStyles.HexNumber, Invariant)));
            brush.Freeze(); return brush;
        }

        private static FormattedText Text(string value, double size, Brush foreground, bool bold, double maxWidth)
        {
            var typeface = new Typeface(new FontFamily("Microsoft YaHei"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
            var text = new FormattedText(value ?? "", Chinese, FlowDirection.LeftToRight, typeface, size, foreground, 1.0);
            text.MaxTextWidth = Math.Max(1, maxWidth); return text;
        }

        private static void Center(DrawingContext dc, FormattedText text, Rect rect)
        {
            dc.DrawText(text, new Point(rect.X + Math.Max(0, (rect.Width - text.Width) / 2), rect.Y + Math.Max(0, (rect.Height - text.Height) / 2)));
        }

        private static BitmapSource RenderChart(ExportData data, bool compact)
        {
            const double margin = 24, leftWidth = 260, dayWidth = 42, monthHeight = 30, dayHeight = 25;
            double tableWidth = leftWidth + data.Dates.Count * dayWidth;
            Brush dark = BrushFor("183D2B"), muted = BrushFor("657B6D"), white = Brushes.White;
            Brush titleGreen = BrushFor("1B5940"), monthGreen = BrushFor("258457"), headerGreen = BrushFor("DDEFE3");
            Brush labelFill = BrushFor("F2F8F3"), restFill = BrushFor("EDF2EF"), grid = BrushFor("D3E3D9");
            var pen = new Pen(grid, 1); pen.Freeze();
            FormattedText title = Text(String.IsNullOrEmpty(data.Plan.Name) ? "项目排期" : data.Plan.Name, 22, dark, true, tableWidth);
            string subtitleText = "项目开始 " + data.Plan.Start.ToString("yyyy-MM-dd", Invariant) + "  ·  " + data.Rows.Count.ToString(Invariant) + " 个项目" + (compact ? "  ·  紧凑视图" : "");
            FormattedText subtitle = Text(subtitleText, 12, muted, false, tableWidth);
            double tableTop = margin + title.Height + 8 + subtitle.Height + 18;
            double headers = monthHeight + dayHeight * 2;
            var labels = new List<FormattedText>();
            var heights = new List<double>();
            double contentHeight = 0;
            foreach (ExportRow row in data.Rows)
            {
                FormattedText label = Text(row.Value.Row.Name ?? "", 13, dark, true, leftWidth - 24);
                double height = Math.Max(34, Math.Ceiling(label.Height) + 16);
                labels.Add(label); heights.Add(height); contentHeight += height;
            }
            double width = Math.Ceiling(margin * 2 + tableWidth);
            double heightAll = Math.Ceiling(tableTop + headers + contentHeight + margin);
            if (width > MaxImageSide || heightAll > MaxImageSide || width * heightAll > MaxImagePixels)
            {
                throw new InvalidOperationException("排期图片过大，无法清晰生成。请缩短日期范围、减少行数，或改用 Excel 导出。");
            }
            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawRectangle(white, null, new Rect(0, 0, width, heightAll));
                dc.DrawText(title, new Point(margin, margin));
                dc.DrawText(subtitle, new Point(margin, margin + title.Height + 8));
                dc.DrawRectangle(titleGreen, pen, new Rect(margin, tableTop, leftWidth, headers));
                Center(dc, Text("测试项目", 15, white, true, leftWidth - 20), new Rect(margin, tableTop, leftWidth, headers));
                int first = 0;
                while (first < data.Dates.Count)
                {
                    int end = first + 1;
                    while (end < data.Dates.Count && data.Dates[end].Year == data.Dates[first].Year && data.Dates[end].Month == data.Dates[first].Month) { end++; }
                    Rect cell = new Rect(margin + leftWidth + first * dayWidth, tableTop, (end - first) * dayWidth, monthHeight);
                    dc.DrawRectangle(monthGreen, pen, cell);
                    Center(dc, Text(data.Dates[first].ToString("yyyy年M月", Chinese), 12, white, true, Math.Max(1, cell.Width - 4)), cell);
                    first = end;
                }
                for (int i = 0; i < data.Dates.Count; i++)
                {
                    double x = margin + leftWidth + i * dayWidth;
                    Rect weekday = new Rect(x, tableTop + monthHeight, dayWidth, dayHeight);
                    Rect date = new Rect(x, tableTop + monthHeight + dayHeight, dayWidth, dayHeight);
                    dc.DrawRectangle(headerGreen, pen, weekday); dc.DrawRectangle(headerGreen, pen, date);
                    Center(dc, Text("周" + Weekday(data.Dates[i]), 11, dark, true, dayWidth - 2), weekday);
                    Center(dc, Text(data.Dates[i].Day.ToString(Invariant), 11, dark, true, dayWidth - 2), date);
                }
                double y = tableTop + headers;
                foreach (int r in Indexes(data.Rows.Count))
                {
                    ExportRow row = data.Rows[r]; double rowHeight = heights[r];
                    dc.DrawRectangle(labelFill, pen, new Rect(margin, y, leftWidth, rowHeight));
                    dc.DrawText(labels[r], new Point(margin + 12, y + (rowHeight - labels[r].Height) / 2));
                    Brush rowBrush = BrushFor(row.Color);
                    for (int i = 0; i < data.Dates.Count; i++)
                    {
                        DateTime date = data.Dates[i]; Brush fill = row.Dates.Contains(date) ? rowBrush : (IsRestDay(data, date) ? restFill : white);
                        dc.DrawRectangle(fill, pen, new Rect(margin + leftWidth + i * dayWidth, y, dayWidth, rowHeight));
                    }
                    y += rowHeight;
                }
            }
            var bitmap = new RenderTargetBitmap((int)width, (int)heightAll, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual); bitmap.Freeze(); return bitmap;
        }

        private static IEnumerable<int> Indexes(int count)
        {
            for (int i = 0; i < count; i++) { yield return i; }
        }
    }
}
