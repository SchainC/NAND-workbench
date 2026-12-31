using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using Workbench.Core.Schedule;
using Workbench.Core.Shell;

namespace Workbench.Desktop.Features.Schedule
{
    /// <summary>Renders the full schedule Gantt chart to a frozen bitmap or an atomically written PNG.</summary>
    public static class SchedulePngExporter
    {
        private const int MaxRows = 500;
        private const int MaxDays = 3660;
        private const int MaxImageSide = 16384;
        private const long MaxImagePixels = 40_000_000L;
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");

        private sealed class ExportRow
        {
            internal ScheduledRow Value = null!;
            internal HashSet<DateTime> Dates = null!;
            internal string Color = "";
        }

        private sealed class ExportData
        {
            internal SchedulePlan Plan = null!;
            internal readonly List<DateTime> Dates = new List<DateTime>();
            internal readonly List<ExportRow> Rows = new List<ExportRow>();
            internal HashSet<DateTime> DaysOff = new HashSet<DateTime>();
            internal HashSet<DateTime> WorkDays = new HashSet<DateTime>();
        }

        /// <summary>Saves the complete chart as a white-background PNG via Core atomic replacement.</summary>
        public static void SavePng(SchedulePlan plan, ScheduledRow[] rows, string path, bool compact)
        {
            if (String.IsNullOrWhiteSpace(path)) { throw new ArgumentException("请选择导出文件路径。", nameof(path)); }
            string target = Path.GetFullPath(path);
            ReparsePointGuard.ValidatePath(target);
            string? directory = Path.GetDirectoryName(target);
            if (String.IsNullOrEmpty(directory)) { throw new ArgumentException("请选择导出文件路径。", nameof(path)); }
            BitmapSource bitmap = Render(plan, rows, compact);
            ScheduleFileWriter.WriteAtomically(target, stream =>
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
            if (plan == null) { throw new ArgumentNullException(nameof(plan)); }
            if (rows == null) { throw new ArgumentNullException(nameof(rows)); }
            if (rows.Length > MaxRows) { throw new ArgumentException("排期最多支持 500 行。", nameof(rows)); }
            CheckText(plan.Name, "项目名称");
            var data = new ExportData
            {
                Plan = plan,
                DaysOff = DateSet(plan.DaysOff),
                WorkDays = DateSet(plan.WorkDays)
            };
            var used = new HashSet<DateTime>();
            DateTime first = plan.Start.Date;
            DateTime last = first;
            foreach (ScheduledRow scheduled in rows)
            {
                if (scheduled == null || scheduled.Row == null || scheduled.Dates == null)
                {
                    throw new ArgumentException("排期结果不完整，请先重新计算。", nameof(rows));
                }
                CheckText(scheduled.Row.Name, "项目名称");
                CheckText(scheduled.Row.Note, "备注");
                string color = NormalizeColor(scheduled.Row.Color);
                var row = new ExportRow
                {
                    Value = scheduled,
                    Dates = new HashSet<DateTime>(),
                    Color = color
                };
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
            if (count > MaxDays) { throw new ArgumentException("排期日期范围不能超过 3660 天，请缩短排期后重试。", nameof(rows)); }
            for (int i = 0; i < count; i++)
            {
                DateTime day = first.AddDays(i);
                if (!compact || used.Contains(day) || !IsRestDay(data, day)) { data.Dates.Add(day); }
            }
            return data;
        }

        private static HashSet<DateTime> DateSet(List<DateTime>? dates)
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

        private static void CheckText(string? value, string label)
        {
            if (String.IsNullOrEmpty(value)) { return; }
            if (value.Length > 32767) { throw new ArgumentException(label + "超过 Excel 单元格的 32767 字符限制。"); }
            try { XmlConvert.VerifyXmlChars(value); }
            catch (XmlException ex) { throw new ArgumentException(label + "含有无法导出的控制字符。", ex); }
        }

        private static string NormalizeColor(string? color)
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

        private static string Weekday(DateTime date) => new[] { "日", "一", "二", "三", "四", "五", "六" }[(int)date.DayOfWeek];

        private static Brush BrushFor(string rgb)
        {
            var brush = new SolidColorBrush(Color.FromRgb(
                Byte.Parse(rgb.Substring(0, 2), NumberStyles.HexNumber, Invariant),
                Byte.Parse(rgb.Substring(2, 2), NumberStyles.HexNumber, Invariant),
                Byte.Parse(rgb.Substring(4, 2), NumberStyles.HexNumber, Invariant)));
            brush.Freeze();
            return brush;
        }

        private static FormattedText Text(string? value, double size, Brush foreground, bool bold, double maxWidth)
        {
            var typeface = new Typeface(new FontFamily("Microsoft YaHei"), FontStyles.Normal, bold ? FontWeights.SemiBold : FontWeights.Normal, FontStretches.Normal);
            var text = new FormattedText(value ?? "", Chinese, FlowDirection.LeftToRight, typeface, size, foreground, 1.0)
            {
                MaxTextWidth = Math.Max(1, maxWidth)
            };
            return text;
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
                FormattedText label = Text(row.Value.Row.Name, 13, dark, true, leftWidth - 24);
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
                for (int r = 0; r < data.Rows.Count; r++)
                {
                    ExportRow row = data.Rows[r]; double rowHeight = heights[r];
                    dc.DrawRectangle(labelFill, pen, new Rect(margin, y, leftWidth, rowHeight));
                    dc.DrawText(labels[r], new Point(margin + 12, y + (rowHeight - labels[r].Height) / 2));
                    Brush rowBrush = BrushFor(row.Color);
                    for (int i = 0; i < data.Dates.Count; i++)
                    {
                        DateTime date = data.Dates[i];
                        Brush fill = row.Dates.Contains(date) ? rowBrush : (IsRestDay(data, date) ? restFill : white);
                        dc.DrawRectangle(fill, pen, new Rect(margin + leftWidth + i * dayWidth, y, dayWidth, rowHeight));
                    }
                    y += rowHeight;
                }
            }
            var bitmap = new RenderTargetBitmap((int)width, (int)heightAll, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.Freeze();
            return bitmap;
        }
    }
}
