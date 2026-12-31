using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Workbench.Schedule
{
    // The only visual in the scroll viewer paints the visible dates and rows.  The
    // name column and date header are painted in viewport coordinates, so they
    // remain fixed without creating a control for each cell.
    public sealed class ScheduleChart : UserControl
    {
        private readonly ChartSurface surface;

        public event Action<SchedulePlan> PlanEdited;
        public event Action<int[]> SelectionEdited;
        public event Action<string> StatusMessage;
        public event Action<int> EditRequested;
        public event Action<DateTime> AddRequested;
        public event Action<int> ContextRequested;
        public event Action<int> LockToggleRequested;

        public ScheduleChart()
        {
            surface = new ChartSurface(this);
            var scroll = new ScrollViewer();
            scroll.CanContentScroll = true;
            scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            scroll.Content = surface;
            Content = scroll;
            MinHeight = 160;
            AutomationProperties.SetName(surface, "项目排期甘特图。左右方向键移动选中项目，Shift 独立调整。");
        }

        public void SetPlan(SchedulePlan plan, ScheduledRow[] rows) { surface.SetPlan(plan, rows); }
        public void SetSelection(int[] indices) { surface.SetSelection(indices); }
        public void SetDark(bool dark) { surface.SetDark(dark); }
        public void Zoom(int direction) { surface.Zoom(direction, double.NaN); }
        public void GoToday() { surface.GoToday(); }

        private void RaisePlan(SchedulePlan value) { var handler = PlanEdited; if (handler != null) handler(value); }
        private void RaiseSelection(int[] value) { var handler = SelectionEdited; if (handler != null) handler(value); }
        private void RaiseStatus(string value) { var handler = StatusMessage; if (handler != null) handler(value); }
        private void RaiseEdit(int value) { var handler = EditRequested; if (handler != null) handler(value); }
        private void RaiseAdd(DateTime value) { var handler = AddRequested; if (handler != null) handler(value.Date); }
        private void RaiseContext(int value) { var handler = ContextRequested; if (handler != null) handler(value); }
        private void RaiseLockToggle(int value) { var handler = LockToggleRequested; if (handler != null) handler(value); }

        private sealed class ChartSurface : FrameworkElement, IScrollInfo
        {
            private const double NameWidth = 190;
            private const double HeaderHeight = 68;
            private const double RowHeight = 38;
            private const double MonthHeight = 25;
            private const double WeekHeight = 20;
            private const double EdgeSize = 28;
            private static readonly double[] ZoomLevels = { 18, 24, 32, 42, 56, 72 };
            private static readonly Typeface NormalFont = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            private static readonly Typeface BoldFont = new Typeface(new FontFamily("Microsoft YaHei UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");

            private readonly ScheduleChart owner;
            private readonly DispatcherTimer autoScroll;
            private readonly HashSet<int> selection = new HashSet<int>();
            private SchedulePlan plan;
            private ScheduledRow[] rows = new ScheduledRow[0];
            private HashSet<DateTime>[] workDates = new HashSet<DateTime>[0];
            private DateTime rangeStart = DateTime.Today.AddDays(-14);
            private DateTime rangeEnd = DateTime.Today.AddDays(90);
            private bool hasRange;
            private bool pendingInitialPosition;
            private DateTime lastPlanStart;
            private int zoomLevel = 2;
            private bool dark;
            private double extentWidth, extentHeight, viewportWidth, viewportHeight, hOffset, vOffset;
            private bool dragging, panning, moved, pendingToggle, pendingCollapse;
            private int hoverLockRow = -1;
            private int dragRow = -1;
            private int[] dragIndices = new int[0];
            private EditKind dragKind;
            private double dragStartDay;
            private Point downPoint, lastPoint;
            private double panH, panV;
            private int previewDelta = int.MinValue;
            private bool previewIndependent;
            private SchedulePlan previewPlan;
            private ScheduledRow[] previewRows;
            private HashSet<DateTime>[] previewDates;
            private string previewError;
            private ScrollViewer scrollOwner;
            private ModifierKeys gestureModifiers;

            private double DayWidth { get { return ZoomLevels[zoomLevel]; } }
            private double TimelineViewport { get { return Math.Max(0, viewportWidth - NameWidth); } }
            private double RowsViewport { get { return Math.Max(0, viewportHeight - HeaderHeight); } }

            public ChartSurface(ScheduleChart owner)
            {
                this.owner = owner;
                Focusable = true;
                FocusVisualStyle = null;
                ClipToBounds = true;
                SnapsToDevicePixels = true;
                autoScroll = new DispatcherTimer(DispatcherPriority.Input);
                autoScroll.Interval = TimeSpan.FromMilliseconds(40);
                autoScroll.Tick += OnAutoScroll;
            }

            public void SetPlan(SchedulePlan value, ScheduledRow[] calculated)
            {
                CancelInteraction();
                bool reset = !hasRange || (plan != null && value != null && !String.Equals(plan.Name, value.Name, StringComparison.Ordinal));
                bool startChanged = value != null && hasRange && value.Start.Date != lastPlanStart;
                plan = value;
                if (value != null) lastPlanStart = value.Start.Date;
                rows = calculated ?? new ScheduledRow[0];
                workDates = BuildDates(rows);
                selection.RemoveWhere(delegate(int index) { return index < 0 || index >= rows.Length; });
                DateTime first = value == null ? DateTime.Today : value.Start.Date;
                DateTime last = first;
                foreach (var row in rows)
                {
                    if (row == null) continue;
                    if (row.Start.Date < first) first = row.Start.Date;
                    if (row.End.Date > last) last = row.End.Date;
                }
                first = SafeAddDays(first, -14);
                last = SafeAddDays(last, 90);
                if (reset)
                {
                    rangeStart = first;
                    rangeEnd = last;
                    hOffset = 0;
                    vOffset = 0;
                    hasRange = true;
                    pendingInitialPosition = true;
                }
                else
                {
                    ExpandTo(first, last);
                }
                if (startChanged) pendingInitialPosition = true;
                UpdateMetrics();
                PositionAtStartWhenReady();
                InvalidateVisual();
            }

            public void SetSelection(int[] indices)
            {
                selection.Clear();
                if (indices != null)
                    foreach (int index in indices)
                        if (index >= 0 && index < rows.Length) selection.Add(index);
                InvalidateVisual();
            }

            public void SetDark(bool value) { dark = value; InvalidateVisual(); }

            public void Zoom(int direction, double anchorX)
            {
                int next = Math.Max(0, Math.Min(ZoomLevels.Length - 1, zoomLevel + Math.Sign(direction)));
                if (next == zoomLevel) return;
                if (Double.IsNaN(anchorX)) anchorX = NameWidth + TimelineViewport / 2;
                anchorX = Math.Max(NameWidth, Math.Min(viewportWidth, anchorX));
                double anchorDay = (hOffset + anchorX - NameWidth) / DayWidth;
                zoomLevel = next;
                UpdateMetrics();
                SetHorizontalOffset(anchorDay * DayWidth - (anchorX - NameWidth));
                if (dragging) UpdatePreview(true);
                InvalidateVisual();
            }

            public void GoToday()
            {
                DateTime today = DateTime.Today;
                ExpandTo(SafeAddDays(today, -14), SafeAddDays(today, 90));
                UpdateMetrics();
                pendingInitialPosition = false;
                SetHorizontalOffset((today - rangeStart).TotalDays * DayWidth - Math.Max(0, TimelineViewport / 2 - DayWidth / 2));
                InvalidateVisual();
            }

            private static DateTime SafeAddDays(DateTime value, int days)
            {
                long ticks = value.Date.Ticks + (long)days * TimeSpan.TicksPerDay;
                return new DateTime(Math.Max(DateTime.MinValue.Ticks, Math.Min(DateTime.MaxValue.Date.Ticks, ticks)));
            }

            private void ExpandTo(DateTime first, DateTime last)
            {
                if (first < rangeStart)
                {
                    double added = (rangeStart - first).TotalDays;
                    rangeStart = first;
                    hOffset += added * DayWidth;
                    if (dragging) dragStartDay += added;
                }
                if (last > rangeEnd) rangeEnd = last;
            }

            private static HashSet<DateTime>[] BuildDates(ScheduledRow[] source)
            {
                var result = new HashSet<DateTime>[source.Length];
                for (int i = 0; i < source.Length; i++)
                {
                    var row = source[i];
                    if (row == null || row.Dates == null) continue;
                    var dates = new HashSet<DateTime>();
                    foreach (DateTime date in row.Dates) dates.Add(date.Date);
                    result[i] = dates;
                }
                return result;
            }

            protected override Size MeasureOverride(Size availableSize)
            {
                double width = Double.IsInfinity(availableSize.Width) ? 800 : Math.Max(0, availableSize.Width);
                double height = Double.IsInfinity(availableSize.Height) ? 400 : Math.Max(0, availableSize.Height);
                viewportWidth = width;
                viewportHeight = height;
                UpdateMetrics();
                return new Size(width, height);
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                viewportWidth = finalSize.Width;
                viewportHeight = finalSize.Height;
                UpdateMetrics();
                PositionAtStartWhenReady();
                return finalSize;
            }

            private void PositionAtStartWhenReady()
            {
                if (!pendingInitialPosition || viewportWidth <= NameWidth) return;
                pendingInitialPosition = false;
                DateTime target = plan == null ? DateTime.Today : plan.Start.Date;
                SetHorizontalOffset((target - rangeStart).TotalDays * DayWidth - 3 * DayWidth);
            }

            private void UpdateMetrics()
            {
                extentWidth = Math.Max(viewportWidth, NameWidth + ((rangeEnd - rangeStart).TotalDays + 1) * DayWidth);
                extentHeight = Math.Max(viewportHeight, HeaderHeight + rows.Length * RowHeight);
                hOffset = Math.Max(0, Math.Min(hOffset, Math.Max(0, extentWidth - viewportWidth)));
                vOffset = Math.Max(0, Math.Min(vOffset, Math.Max(0, extentHeight - viewportHeight)));
                if (scrollOwner != null) scrollOwner.InvalidateScrollInfo();
            }

            private static SolidColorBrush Brush(string hex)
            {
                var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                brush.Freeze();
                return brush;
            }

            private static SolidColorBrush ColorBrush(string value, byte alpha)
            {
                Color color;
                try { color = (Color)ColorConverter.ConvertFromString(value); }
                catch { color = Color.FromRgb(65, 133, 221); }
                color.A = alpha;
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                return brush;
            }

            private static Pen Line(Brush brush, double thickness)
            {
                var pen = new Pen(brush, thickness);
                pen.Freeze();
                return pen;
            }

            // 紧凑矢量挂锁：锁定时锁梁闭合、锁体用强调色；未锁定时锁梁右侧抬起开口、用弱化色。图标整体约 10×13 DIP。
            private static void DrawLockIcon(DrawingContext dc, double cx, double cy, bool locked, Brush brush, Brush keyholeBrush)
            {
                const double r = 2.8;
                double arcY = cy - 3.8;
                double legBottom = cy - 0.2;
                var pen = new Pen(brush, 1.3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
                pen.Freeze();
                var shackle = new StreamGeometry();
                using (var ctx = shackle.Open())
                {
                    ctx.BeginFigure(new Point(cx - r, legBottom), false, false);
                    ctx.LineTo(new Point(cx - r, arcY), true, false);
                    ctx.ArcTo(new Point(cx + r, arcY), new Size(r, r), 0, true, SweepDirection.Clockwise, true, true);
                    ctx.LineTo(new Point(cx + r, locked ? legBottom : cy - 4.6), true, false);
                }
                shackle.Freeze();
                dc.DrawGeometry(null, pen, shackle);

                dc.DrawRoundedRectangle(brush, null, new Rect(cx - 5, cy - 0.8, 10, 7), 1.5, 1.5);
                dc.DrawRoundedRectangle(keyholeBrush, null, new Rect(cx - 0.55, cy + 1.6, 1.1, 2.6), 0.55, 0.55);
            }

            private void Text(DrawingContext dc, string value, Rect bounds, Brush brush, double size, bool bold, TextAlignment alignment)
            {
                if (String.IsNullOrEmpty(value) || bounds.Width <= 1 || bounds.Height <= 1) return;
                var text = new FormattedText(value, Chinese, FlowDirection.LeftToRight, bold ? BoldFont : NormalFont, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                text.MaxTextWidth = Math.Max(1, bounds.Width);
                text.MaxTextHeight = Math.Max(1, bounds.Height);
                text.Trimming = TextTrimming.CharacterEllipsis;
                text.TextAlignment = alignment;
                dc.DrawText(text, new Point(bounds.X, bounds.Y + Math.Max(0, (bounds.Height - text.Height) / 2)));
            }

            private double X(DateTime date) { return NameWidth + (date.Date - rangeStart).TotalDays * DayWidth - hOffset; }
            private double Y(int index) { return HeaderHeight + index * RowHeight - vOffset; }
            private int FirstVisibleDay { get { return Math.Max(0, (int)Math.Floor(hOffset / DayWidth)); } }
            private int LastVisibleDay { get { return Math.Min((int)(rangeEnd - rangeStart).TotalDays, (int)Math.Ceiling((hOffset + TimelineViewport) / DayWidth)); } }

            protected override void OnRender(DrawingContext dc)
            {
                base.OnRender(dc);
                double width = ActualWidth, height = ActualHeight;
                if (width <= 0 || height <= 0) return;
                Brush background = Brush(dark ? "#171D28" : "#FFFFFF");
                Brush header = Brush(dark ? "#222B39" : "#F4F7FB");
                Brush foreground = Brush(dark ? "#E8EDF5" : "#243348");
                Brush muted = Brush(dark ? "#A6B4C6" : "#6A7B91");
                Brush grid = Brush(dark ? "#354153" : "#E4EAF1");
                Brush weekend = Brush(dark ? "#202937" : "#F5F7FA");
                Brush today = Brush(dark ? "#344B68" : "#EAF4FF");
                Brush selected = Brush(dark ? "#253C58" : "#E9F2FF");
                Brush accent = Brush(dark ? "#65ACFF" : "#337ED5");
                Pen gridPen = Line(grid, 1);
                dc.DrawRectangle(background, null, new Rect(0, 0, width, height));

                // Date body, clipped to the scrolling viewport.
                dc.PushClip(new RectangleGeometry(new Rect(NameWidth, HeaderHeight, Math.Max(0, width - NameWidth), Math.Max(0, height - HeaderHeight))));
                int firstDay = FirstVisibleDay, lastDay = LastVisibleDay;
                for (int day = firstDay; day <= lastDay; day++)
                {
                    DateTime date = SafeAddDays(rangeStart, day);
                    double x = X(date);
                    if (date.DayOfWeek == DayOfWeek.Saturday || date.DayOfWeek == DayOfWeek.Sunday)
                        dc.DrawRectangle(weekend, null, new Rect(x, HeaderHeight, DayWidth, Math.Max(0, height - HeaderHeight)));
                    if (date == DateTime.Today)
                        dc.DrawRectangle(today, null, new Rect(x, HeaderHeight, DayWidth, Math.Max(0, height - HeaderHeight)));
                    dc.DrawLine(gridPen, new Point(x, HeaderHeight), new Point(x, height));
                }
                int firstRow = Math.Max(0, (int)Math.Floor(vOffset / RowHeight));
                int lastRow = Math.Min(rows.Length - 1, (int)Math.Ceiling((vOffset + RowsViewport) / RowHeight));
                for (int i = firstRow; i <= lastRow; i++)
                {
                    double y = Y(i);
                    if (selection.Contains(i)) dc.DrawRectangle(selected, null, new Rect(NameWidth, y, Math.Max(0, width - NameWidth), RowHeight));
                    dc.DrawLine(gridPen, new Point(NameWidth, y + RowHeight), new Point(width, y + RowHeight));
                    DrawBar(dc, i, rows[i], workDates[i], foreground, false);
                }
                if (previewRows != null)
                {
                    for (int i = firstRow; i <= lastRow && i < previewRows.Length; i++)
                    {
                        if (previewRows[i] == null || rows[i] == null) continue;
                        if (previewRows[i].Start != rows[i].Start || previewRows[i].End != rows[i].End || Array.IndexOf(dragIndices, i) >= 0)
                            DrawBar(dc, i, previewRows[i], previewDates[i], foreground, true);
                    }
                }
                dc.Pop();

                // Fixed left column and its rows.
                dc.PushClip(new RectangleGeometry(new Rect(0, HeaderHeight, Math.Min(NameWidth, width), Math.Max(0, height - HeaderHeight))));
                dc.DrawRectangle(background, null, new Rect(0, HeaderHeight, NameWidth, Math.Max(0, height - HeaderHeight)));
                for (int i = firstRow; i <= lastRow; i++)
                {
                    double y = Y(i);
                    if (selection.Contains(i)) dc.DrawRectangle(selected, null, new Rect(0, y, NameWidth, RowHeight));
                    dc.DrawLine(gridPen, new Point(0, y + RowHeight), new Point(NameWidth, y + RowHeight));
                    var row = rows[i];
                    if (row == null || row.Row == null) continue;
                    Text(dc, (i + 1).ToString(CultureInfo.InvariantCulture), new Rect(8, y, 28, RowHeight), muted, 11, false, TextAlignment.Center);
                    Text(dc, row.Row.Name, new Rect(42, y, NameWidth - 84, RowHeight), foreground, 12, selection.Contains(i), TextAlignment.Left);
                    if (hoverLockRow == i && !dragging)
                        dc.DrawRoundedRectangle(selected, null, new Rect(NameWidth - 32, y + 7, 24, RowHeight - 14), 4, 4);
                    DrawLockIcon(dc, NameWidth - 20, y + RowHeight / 2, row.Row.Locked, row.Row.Locked ? accent : muted, background);
                }
                dc.Pop();

                // Fixed month / weekday / date header.
                dc.PushClip(new RectangleGeometry(new Rect(NameWidth, 0, Math.Max(0, width - NameWidth), Math.Min(HeaderHeight, height))));
                dc.DrawRectangle(header, null, new Rect(NameWidth, 0, Math.Max(0, width - NameWidth), HeaderHeight));
                for (int day = firstDay; day <= lastDay; day++)
                {
                    DateTime date = SafeAddDays(rangeStart, day);
                    double x = X(date);
                    bool isWeekend = date.DayOfWeek == DayOfWeek.Saturday || date.DayOfWeek == DayOfWeek.Sunday;
                    if (isWeekend) dc.DrawRectangle(weekend, null, new Rect(x, MonthHeight, DayWidth, HeaderHeight - MonthHeight));
                    if (date == DateTime.Today) dc.DrawRectangle(today, null, new Rect(x, MonthHeight, DayWidth, HeaderHeight - MonthHeight));
                    dc.DrawLine(gridPen, new Point(x, MonthHeight), new Point(x, HeaderHeight));
                    string week = "日一二三四五六"[(int)date.DayOfWeek].ToString();
                    Text(dc, week, new Rect(x, MonthHeight, DayWidth, WeekHeight), date == DateTime.Today ? accent : muted, 10, false, TextAlignment.Center);
                    Text(dc, date.Day.ToString(CultureInfo.InvariantCulture), new Rect(x, MonthHeight + WeekHeight, DayWidth, HeaderHeight - MonthHeight - WeekHeight), date == DateTime.Today ? accent : foreground, 11, date == DateTime.Today, TextAlignment.Center);
                    if (day == firstDay || date.Day == 1)
                    {
                        DateTime next = date.Month == 12 && date.Year == 9999 ? DateTime.MaxValue.Date : new DateTime(date.Year, date.Month, 1).AddMonths(1);
                        double right = Math.Min(width, X(next));
                        if (next == DateTime.MaxValue.Date) right = width;
                        double left = Math.Max(NameWidth, x);
                        if (right > left) Text(dc, date.ToString("yyyy 年 M 月", Chinese), new Rect(left + 6, 0, Math.Max(0, right - left - 8), MonthHeight), foreground, 11, true, TextAlignment.Left);
                    }
                }
                dc.DrawLine(gridPen, new Point(NameWidth, MonthHeight), new Point(width, MonthHeight));
                dc.DrawLine(gridPen, new Point(NameWidth, MonthHeight + WeekHeight), new Point(width, MonthHeight + WeekHeight));
                dc.Pop();
                dc.DrawRectangle(header, null, new Rect(0, 0, Math.Min(NameWidth, width), Math.Min(HeaderHeight, height)));
                Text(dc, "项目名称", new Rect(14, 0, NameWidth - 52, HeaderHeight), foreground, 12, true, TextAlignment.Left);
                DrawLockIcon(dc, NameWidth - 20, HeaderHeight / 2, true, muted, header);
                dc.DrawLine(gridPen, new Point(NameWidth, 0), new Point(NameWidth, height));
                dc.DrawLine(gridPen, new Point(0, HeaderHeight), new Point(width, HeaderHeight));

                if (rows.Length == 0)
                    Text(dc, "双击空白日期添加项目", new Rect(NameWidth + 18, HeaderHeight + 12, Math.Max(0, width - NameWidth - 36), 28), muted, 12, false, TextAlignment.Left);
                if (dragging && moved && previewDelta != 0) DrawPreviewTip(dc, width, height, foreground, header, gridPen);
            }

            private void DrawBar(DrawingContext dc, int index, ScheduledRow scheduled, HashSet<DateTime> dates, Brush foreground, bool ghost)
            {
                if (scheduled == null || scheduled.Row == null || scheduled.End.Date < scheduled.Start.Date) return;
                double x = X(scheduled.Start), right = X(scheduled.End) + DayWidth;
                double y = Y(index) + 8;
                var rect = new Rect(x + 2, y, Math.Max(1, right - x - 4), RowHeight - 16);
                if (rect.Right < NameWidth || rect.Left > ActualWidth) return;
                var fill = ColorBrush(scheduled.Row.Color, ghost ? (byte)95 : (byte)105);
                var work = ColorBrush(scheduled.Row.Color, ghost ? (byte)150 : (byte)225);
                var border = ColorBrush(scheduled.Row.Color, ghost ? (byte)230 : (byte)255);
                dc.DrawRoundedRectangle(fill, Line(border, ghost ? 2 : 1), rect, 5, 5);
                dc.PushClip(new RectangleGeometry(rect, 5, 5));
                if (dates == null)
                    dc.DrawRectangle(work, null, rect);
                else
                {
                    int start = Math.Max(FirstVisibleDay, (int)(scheduled.Start.Date - rangeStart).TotalDays);
                    int end = Math.Min(LastVisibleDay, (int)(scheduled.End.Date - rangeStart).TotalDays);
                    for (int day = start; day <= end; day++)
                    {
                        DateTime date = SafeAddDays(rangeStart, day);
                        if (dates.Contains(date)) dc.DrawRectangle(work, null, new Rect(X(date), y, DayWidth, RowHeight - 16));
                    }
                }
                dc.Pop();
                if (ghost) dc.DrawRoundedRectangle(null, Line(border, 2), rect, 5, 5);
                if (rect.Width > 74)
                {
                    Color barColor;
                    try { barColor = (Color)ColorConverter.ConvertFromString(scheduled.Row.Color); }
                    catch { barColor = Color.FromRgb(65, 133, 221); }
                    double luminance = .299 * barColor.R + .587 * barColor.G + .114 * barColor.B;
                    Brush label = ghost ? foreground : (luminance > 170 ? Brush("#172434") : Brushes.White);
                    double left = Math.Max(rect.X + 6, NameWidth + 4);
                    double visibleRight = Math.Min(rect.Right - 6, ActualWidth - 4);
                    Text(dc, scheduled.Start.ToString("M/d") + " – " + scheduled.End.ToString("M/d"), new Rect(left, y, Math.Max(0, visibleRight - left), RowHeight - 16), label, 10, true, TextAlignment.Left);
                }
            }

            private void DrawPreviewTip(DrawingContext dc, double width, double height, Brush foreground, Brush background, Pen border)
            {
                string value = previewError;
                if (String.IsNullOrEmpty(value) && previewRows != null && dragRow >= 0 && dragRow < previewRows.Length && previewRows[dragRow] != null)
                {
                    var row = previewRows[dragRow];
                    value = row.Start.ToString("yyyy-MM-dd") + "  →  " + row.End.ToString("yyyy-MM-dd");
                    if (previewIndependent) value += "  独立";
                }
                if (String.IsNullOrEmpty(value)) return;
                double tipWidth = Math.Min(280, Math.Max(140, width - 12));
                double x = Math.Max(4, Math.Min(width - tipWidth - 4, lastPoint.X + 14));
                double y = Math.Max(4, Math.Min(height - 36, lastPoint.Y - 34));
                dc.DrawRoundedRectangle(background, border, new Rect(x, y, tipWidth, 28), 5, 5);
                Text(dc, value, new Rect(x + 8, y, tipWidth - 16, 28), foreground, 11, true, TextAlignment.Left);
            }

            private int RowAt(Point point)
            {
                if (point.Y < HeaderHeight) return -1;
                int row = (int)Math.Floor((point.Y - HeaderHeight + vOffset) / RowHeight);
                return row >= 0 && row < rows.Length ? row : -1;
            }

            private int LockRowAt(Point point)
            {
                if (point.X < NameWidth - 38 || point.X >= NameWidth) return -1;
                int row = RowAt(point);
                if (row < 0 || rows[row] == null || rows[row].Row == null) return -1;
                return row;
            }

            protected override void OnMouseLeave(MouseEventArgs e)
            {
                base.OnMouseLeave(e);
                if (hoverLockRow >= 0) { hoverLockRow = -1; InvalidateVisual(); }
                if (ToolTip != null) ToolTip = null;
            }

            private DateTime DateAt(Point point)
            {
                int day = (int)Math.Floor((point.X - NameWidth + hOffset) / DayWidth);
                return SafeAddDays(rangeStart, Math.Max(0, Math.Min((int)(rangeEnd - rangeStart).TotalDays, day)));
            }

            private bool InBar(int index, Point point)
            {
                if (index < 0 || index >= rows.Length || rows[index] == null || point.X < NameWidth) return false;
                return point.X >= X(rows[index].Start) + 1 && point.X <= X(rows[index].End) + DayWidth - 1 && point.Y >= Y(index) + 6 && point.Y <= Y(index) + RowHeight - 6;
            }

            private EditKind HitKind(int index, Point point)
            {
                double start = X(rows[index].Start) + 2;
                double end = X(rows[index].End) + DayWidth - 2;
                double handle = Math.Min(7, Math.Max(3, (end - start) / 3));
                if (point.X <= start + handle) return EditKind.ResizeStart;
                if (point.X >= end - handle) return EditKind.ResizeEnd;
                return EditKind.Move;
            }

            private int[] SelectedIndices()
            {
                var result = new int[selection.Count];
                selection.CopyTo(result);
                Array.Sort(result);
                return result;
            }

            private void SelectionChanged()
            {
                InvalidateVisual();
                owner.RaiseSelection(SelectedIndices());
            }

            protected override void OnMouseDown(MouseButtonEventArgs e)
            {
                base.OnMouseDown(e);
                Focus();
                bool handled = PointerDown(e.GetPosition(this), e.ChangedButton, e.ClickCount, Keyboard.Modifiers);
                if (dragging || panning)
                    if (!CaptureMouse()) CancelInteraction();
                e.Handled = handled;
            }

            private bool PointerDown(Point point, MouseButton button, int clicks, ModifierKeys modifiers)
            {
                gestureModifiers = modifiers;
                if (button == MouseButton.Right)
                {
                    int contextRow = RowAt(point);
                    if (contextRow >= 0)
                    {
                        if (!selection.Contains(contextRow))
                        {
                            selection.Clear();
                            selection.Add(contextRow);
                            SelectionChanged();
                        }
                        owner.RaiseContext(contextRow);
                        return true;
                    }
                    return false;
                }
                if (button == MouseButton.Middle)
                {
                    CancelInteraction();
                    panning = true;
                    downPoint = point;
                    panH = hOffset;
                    panV = vOffset;
                    Cursor = Cursors.ScrollAll;
                    return true;
                }
                if (button != MouseButton.Left || point.Y < HeaderHeight) return false;
                int lockRow = LockRowAt(point);
                if (lockRow >= 0)
                {
                    CancelInteraction();
                    pendingToggle = pendingCollapse = false;
                    if (!selection.Contains(lockRow) || selection.Count != 1)
                    {
                        selection.Clear();
                        selection.Add(lockRow);
                        SelectionChanged();
                    }
                    hoverLockRow = lockRow;
                    Cursor = Cursors.Hand;
                    // 连击第二次不重复翻转，避免双击后回到原状态；也不进入行编辑。
                    if (clicks <= 1) owner.RaiseLockToggle(lockRow);
                    return true;
                }
                int row = RowAt(point);
                bool bar = InBar(row, point);
                if (clicks >= 2)
                {
                    CancelInteraction();
                    if (row >= 0 && (point.X < NameWidth || bar)) owner.RaiseEdit(row);
                    else if (point.X >= NameWidth) owner.RaiseAdd(DateAt(point));
                    return true;
                }
                if (row < 0) return false;
                bool control = (modifiers & ModifierKeys.Control) != 0;
                pendingToggle = control && selection.Contains(row);
                pendingCollapse = !control && selection.Contains(row) && selection.Count > 1;
                if (!selection.Contains(row))
                {
                    if (!control) selection.Clear();
                    selection.Add(row);
                    SelectionChanged();
                }
                if (!bar) { FinishClick(row); return true; }
                if (rows[row] == null || rows[row].Row == null) return false;
                dragKind = HitKind(row, point);
                dragIndices = dragKind == EditKind.Move ? SelectedIndices() : new int[] { row };
                foreach (int index in dragIndices)
                    if (rows[index] != null && rows[index].Row != null && rows[index].Row.Locked)
                    {
                        owner.RaiseStatus("所选项目包含已锁定的项目，请先解锁。");
                        FinishClick(row);
                        return true;
                    }
                if (plan == null) return false;
                dragging = true;
                moved = false;
                dragRow = row;
                downPoint = lastPoint = point;
                dragStartDay = (hOffset + point.X - NameWidth) / DayWidth;
                previewDelta = int.MinValue;
                previewPlan = null;
                previewRows = null;
                previewError = null;
                return true;
            }

            private void FinishClick(int row)
            {
                if (pendingToggle) { selection.Remove(row); SelectionChanged(); }
                else if (pendingCollapse) { selection.Clear(); selection.Add(row); SelectionChanged(); }
                pendingToggle = pendingCollapse = false;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                e.Handled = PointerMove(e.GetPosition(this), Keyboard.Modifiers);
            }

            private bool PointerMove(Point point, ModifierKeys modifiers)
            {
                gestureModifiers = modifiers;
                if (panning)
                {
                    SetHorizontalOffset(panH - (point.X - downPoint.X));
                    SetVerticalOffset(panV - (point.Y - downPoint.Y));
                    return true;
                }
                if (dragging)
                {
                    lastPoint = point;
                    if (!moved && Math.Abs(point.X - downPoint.X) >= 3) { moved = true; autoScroll.Start(); }
                    if (moved) UpdatePreview(false);
                    return true;
                }
                int lockHover = LockRowAt(point);
                if (lockHover != hoverLockRow) { hoverLockRow = lockHover; InvalidateVisual(); }
                if (lockHover >= 0)
                {
                    Cursor = Cursors.Hand;
                    ToolTip = rows[lockHover].Row.Locked ? "已固定该项时间（锁定中），点击解锁" : "未固定该项时间（未锁定），点击锁定";
                    return false;
                }
                if (ToolTip != null) ToolTip = null;
                int row = RowAt(point);
                if (row >= 0 && InBar(row, point) && rows[row] != null && rows[row].Row != null && !rows[row].Row.Locked)
                    Cursor = HitKind(row, point) == EditKind.Move ? Cursors.SizeAll : Cursors.SizeWE;
                else Cursor = Cursors.Arrow;
                return false;
            }

            private void UpdatePreview(bool force)
            {
                if (!dragging || !moved) return;
                int delta = (int)Math.Round((hOffset + lastPoint.X - NameWidth) / DayWidth - dragStartDay, MidpointRounding.AwayFromZero);
                bool independent = (gestureModifiers & ModifierKeys.Shift) != 0;
                if (!force && delta == previewDelta && independent == previewIndependent) return;
                previewDelta = delta;
                previewIndependent = independent;
                previewPlan = null;
                previewRows = null;
                previewDates = null;
                previewError = null;
                if (delta != 0)
                {
                    try
                    {
                        previewPlan = ScheduleEngine.Edit(plan, dragIndices, dragKind, delta, independent);
                        previewRows = ScheduleEngine.Calculate(previewPlan);
                        previewDates = BuildDates(previewRows);
                    }
                    catch (Exception ex) { previewError = ex.Message; }
                }
                InvalidateVisual();
            }

            private void OnAutoScroll(object sender, EventArgs e)
            {
                if (!dragging || !moved) { autoScroll.Stop(); return; }
                double dx = 0, dy = 0;
                if (lastPoint.X < NameWidth + EdgeSize) dx = -Math.Min(24, Math.Max(4, (NameWidth + EdgeSize - lastPoint.X) * .6));
                else if (lastPoint.X > viewportWidth - EdgeSize) dx = Math.Min(24, Math.Max(4, (lastPoint.X - viewportWidth + EdgeSize) * .6));
                if (lastPoint.Y < HeaderHeight + EdgeSize) dy = -12;
                else if (lastPoint.Y > viewportHeight - EdgeSize) dy = 12;
                if (dx < 0 && hOffset < DayWidth * 2) ExpandTo(SafeAddDays(rangeStart, -60), rangeEnd);
                if (dx > 0 && hOffset >= extentWidth - viewportWidth - DayWidth * 2) ExpandTo(rangeStart, SafeAddDays(rangeEnd, 60));
                UpdateMetrics();
                if (dx != 0) SetHorizontalOffset(hOffset + dx);
                if (dy != 0) SetVerticalOffset(vOffset + dy);
                if (dx != 0 || dy != 0) UpdatePreview(false);
            }

            protected override void OnMouseUp(MouseButtonEventArgs e)
            {
                base.OnMouseUp(e);
                e.Handled = PointerUp(e.GetPosition(this), e.ChangedButton, Keyboard.Modifiers);
            }

            private bool PointerUp(Point point, MouseButton button, ModifierKeys modifiers)
            {
                gestureModifiers = modifiers;
                if (panning && button == MouseButton.Middle)
                {
                    panning = false;
                    Cursor = Cursors.Arrow;
                    if (IsMouseCaptured) ReleaseMouseCapture();
                    return true;
                }
                if (!dragging || button != MouseButton.Left) return false;
                lastPoint = point;
                if (moved) UpdatePreview(false);
                SchedulePlan edited = previewPlan;
                string error = previewError;
                int delta = previewDelta;
                int clicked = dragRow;
                bool wasMoved = moved;
                dragging = false;
                autoScroll.Stop();
                previewPlan = null;
                previewRows = null;
                previewDates = null;
                previewError = null;
                if (IsMouseCaptured) ReleaseMouseCapture();
                if (!wasMoved || delta == 0 || delta == int.MinValue) FinishClick(clicked);
                else
                {
                    pendingToggle = pendingCollapse = false;
                    if (error != null) owner.RaiseStatus(error);
                    else if (edited != null) owner.RaisePlan(edited);
                }
                InvalidateVisual();
                return true;
            }

            private void CancelInteraction()
            {
                bool captured = dragging || panning;
                dragging = panning = moved = false;
                pendingToggle = pendingCollapse = false;
                autoScroll.Stop();
                previewPlan = null;
                previewRows = null;
                previewDates = null;
                previewError = null;
                Cursor = Cursors.Arrow;
                if (captured && IsMouseCaptured) ReleaseMouseCapture();
                InvalidateVisual();
            }

            protected override void OnLostMouseCapture(MouseEventArgs e)
            {
                base.OnLostMouseCapture(e);
                if (dragging || panning) CancelInteraction();
            }

            protected override void OnMouseWheel(MouseWheelEventArgs e)
            {
                if (PointerWheel(e.Delta, e.GetPosition(this), Keyboard.Modifiers)) e.Handled = true;
                else base.OnMouseWheel(e);
            }

            private bool PointerWheel(int delta, Point point, ModifierKeys modifiers)
            {
                if ((modifiers & ModifierKeys.Control) != 0)
                {
                    Zoom(delta > 0 ? 1 : -1, point.X);
                    return true;
                }
                if ((modifiers & ModifierKeys.Shift) != 0)
                {
                    SetHorizontalOffset(hOffset - Math.Sign(delta) * DayWidth * 3);
                    return true;
                }
                return false;
            }

            protected override void OnKeyDown(KeyEventArgs e)
            {
                base.OnKeyDown(e);
                if (HandleKeyDown(e.Key, Keyboard.Modifiers)) e.Handled = true;
            }

            private bool HandleKeyDown(Key key, ModifierKeys modifiers)
            {
                gestureModifiers = modifiers;
                if (key == Key.Escape && (dragging || panning))
                {
                    CancelInteraction();
                    owner.RaiseStatus("已取消调整。");
                    return true;
                }
                if (dragging && (key == Key.LeftShift || key == Key.RightShift)) { UpdatePreview(true); return false; }
                if (dragging || panning || selection.Count == 0 || plan == null) return false;
                if (key == Key.Left || key == Key.Right)
                {
                    int[] chosen = SelectedIndices();
                    foreach (int index in chosen)
                        if (rows[index] != null && rows[index].Row != null && rows[index].Row.Locked)
                        {
                            owner.RaiseStatus("所选项目包含已锁定的项目，请先解锁。");
                            return true;
                        }
                    try
                    {
                        SchedulePlan edited = ScheduleEngine.Edit(plan, chosen, EditKind.Move, key == Key.Left ? -1 : 1, (modifiers & ModifierKeys.Shift) != 0);
                        owner.RaisePlan(edited);
                    }
                    catch (Exception ex) { owner.RaiseStatus(ex.Message); }
                    return true;
                }
                else if (key == Key.Up || key == Key.Down)
                {
                    int[] chosen = SelectedIndices();
                    int next = Math.Max(0, Math.Min(rows.Length - 1, chosen[0] + (key == Key.Up ? -1 : 1)));
                    selection.Clear(); selection.Add(next); SelectionChanged();
                    double y = next * RowHeight;
                    if (y < vOffset) SetVerticalOffset(y);
                    else if (y + RowHeight > vOffset + RowsViewport) SetVerticalOffset(y + RowHeight - RowsViewport);
                    return true;
                }
                else if (key == Key.Enter && selection.Count == 1)
                {
                    owner.RaiseEdit(SelectedIndices()[0]);
                    return true;
                }
                return false;
            }

            protected override void OnKeyUp(KeyEventArgs e)
            {
                base.OnKeyUp(e);
                gestureModifiers = Keyboard.Modifiers;
                if (dragging && (e.Key == Key.LeftShift || e.Key == Key.RightShift)) UpdatePreview(true);
            }

            public bool CanHorizontallyScroll { get; set; }
            public bool CanVerticallyScroll { get; set; }
            public double ExtentWidth { get { return extentWidth; } }
            public double ExtentHeight { get { return extentHeight; } }
            public double ViewportWidth { get { return viewportWidth; } }
            public double ViewportHeight { get { return viewportHeight; } }
            public double HorizontalOffset { get { return hOffset; } }
            public double VerticalOffset { get { return vOffset; } }
            public ScrollViewer ScrollOwner { get { return scrollOwner; } set { scrollOwner = value; UpdateMetrics(); } }
            public void LineLeft() { SetHorizontalOffset(hOffset - DayWidth); }
            public void LineRight() { SetHorizontalOffset(hOffset + DayWidth); }
            public void LineUp() { SetVerticalOffset(vOffset - RowHeight); }
            public void LineDown() { SetVerticalOffset(vOffset + RowHeight); }
            public void MouseWheelLeft() { SetHorizontalOffset(hOffset - DayWidth * 3); }
            public void MouseWheelRight() { SetHorizontalOffset(hOffset + DayWidth * 3); }
            public void MouseWheelUp() { SetVerticalOffset(vOffset - RowHeight * 3); }
            public void MouseWheelDown() { SetVerticalOffset(vOffset + RowHeight * 3); }
            public void PageLeft() { SetHorizontalOffset(hOffset - TimelineViewport); }
            public void PageRight() { SetHorizontalOffset(hOffset + TimelineViewport); }
            public void PageUp() { SetVerticalOffset(vOffset - RowsViewport); }
            public void PageDown() { SetVerticalOffset(vOffset + RowsViewport); }
            public Rect MakeVisible(Visual visual, Rect rectangle) { return rectangle; }
            public void SetHorizontalOffset(double offset)
            {
                if (Double.IsNaN(offset)) return;
                double next = Math.Max(0, Math.Min(offset, Math.Max(0, extentWidth - viewportWidth)));
                if (next == hOffset) return;
                hOffset = next;
                if (scrollOwner != null) scrollOwner.InvalidateScrollInfo();
                InvalidateVisual();
            }
            public void SetVerticalOffset(double offset)
            {
                if (Double.IsNaN(offset)) return;
                double next = Math.Max(0, Math.Min(offset, Math.Max(0, extentHeight - viewportHeight)));
                if (next == vOffset) return;
                vOffset = next;
                if (scrollOwner != null) scrollOwner.InvalidateScrollInfo();
                InvalidateVisual();
            }
        }
    }
}
