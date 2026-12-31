# Real WPF rendering and isolated interaction logic. Run with PowerShell 5.1 -STA.
param(
    [string]$Repo = (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)),
    [string]$TempRoot = (Join-Path $env:TEMP 'wb-schedule-chart')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ([Threading.Thread]::CurrentThread.ApartmentState -ne [Threading.ApartmentState]::STA) {
    throw 'Run this test with powershell.exe -NoProfile -STA -File tests\wpf\schedule-chart-test.ps1'
}
$run = Join-Path $TempRoot ([guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($run)
$sources = @('ScheduleModel.cs', 'ScheduleEngine.cs', 'ScheduleChart.cs') | ForEach-Object {
    Join-Path $Repo ('src\Workbench.Schedule\' + $_)
}
$assembly = Join-Path $run 'ScheduleChartTest.dll'
$refs = @('PresentationCore', 'PresentationFramework', 'WindowsBase', 'System.Xaml', 'System.Core')
Add-Type -Path $sources -ReferencedAssemblies $refs -OutputAssembly $assembly
Add-Type -Path $assembly

$harness = @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Workbench.Schedule;

public static class ScheduleChartHarness
{
    private const uint LeftDown = 2, LeftUp = 4, RightDown = 8, RightUp = 16, MiddleDown = 32, MiddleUp = 64;
    private const byte Control = 0x11, Shift = 0x10, Escape = 0x1B, Right = 0x27;
    private static int checks, edits, selections, contexts, doubleEdits, adds;
    private static int contextRow, editRow, lockToggles, lockRow;
    private static DateTime addDate;
    private static string status;
    private static int[] selected = new int[0];
    private static SchedulePlan current;
    private static ScheduleChart chart;
    private static FrameworkElement surface;
    private static ScrollViewer scroll;
    private static IScrollInfo info;
    private static Window window;
    private static Point position;
    private static ModifierKeys modifiers;

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        checks++;
    }
    private static void Pump(int milliseconds)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer();
        timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        timer.Tick += delegate { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        window.UpdateLayout();
    }
    private static void Position(double x, double y)
    {
        position = new Point(x, y);
        Invoke("PointerMove", position, modifiers);
        Pump(10);
    }
    private static object Invoke(string name, params object[] args)
    {
        return surface.GetType().GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(surface, args);
    }
    private static void Mouse(uint flag)
    {
        MouseButton button = (flag == RightDown || flag == RightUp) ? MouseButton.Right : (flag == MiddleDown || flag == MiddleUp) ? MouseButton.Middle : MouseButton.Left;
        if (flag == LeftDown || flag == RightDown || flag == MiddleDown) Invoke("PointerDown", position, button, 1, modifiers);
        else Invoke("PointerUp", position, button, modifiers);
        Pump(10);
    }
    private static void KeyDown(byte key)
    {
        if (key == Control) modifiers |= ModifierKeys.Control;
        else if (key == Shift) modifiers |= ModifierKeys.Shift;
        else Invoke("HandleKeyDown", key == Escape ? Key.Escape : Key.Right, modifiers);
        Pump(10);
    }
    private static void KeyUp(byte key)
    {
        if (key == Control) modifiers &= ~ModifierKeys.Control;
        else if (key == Shift) modifiers &= ~ModifierKeys.Shift;
        Pump(10);
    }
    private static void Click(double x, double y)
    {
        Position(x, y); Mouse(LeftDown); Mouse(LeftUp);
    }
    private static object Field(string name)
    {
        return surface.GetType().GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(surface);
    }
    private static double DateX(DateTime date)
    {
        DateTime start = (DateTime)Field("rangeStart");
        double[] zoom = { 18, 24, 32, 42, 56, 72 };
        double dayWidth = zoom[(int)Field("zoomLevel")];
        return 190 + (date.Date - start).TotalDays * dayWidth - info.HorizontalOffset;
    }
    private static void Reset()
    {
        var plan = new SchedulePlan();
        plan.Name = "Test";
        plan.Start = new DateTime(2026, 3, 2); // Monday
        plan.SkipWeekends = true;
        for (int i = 0; i < 40; i++)
        {
            var row = new ScheduleRow();
            row.Name = "Task " + i;
            row.StartMode = i == 1 ? StartMode.AfterPrevious : StartMode.Fixed;
            row.FixedDate = plan.Start.AddDays(i * 7);
            if (i == 0) row.FixedDate = plan.Start;
            row.Days = i == 0 ? 4 : 3;
            row.Color = i % 2 == 0 ? "#4185DD" : "#CF714B";
            plan.Rows.Add(row);
        }
        current = plan;
        chart.SetPlan(current, ScheduleEngine.Calculate(current));
        chart.SetSelection(new int[0]);
        selected = new int[0];
        info.SetVerticalOffset(0);
        info.SetHorizontalOffset((current.Start - (DateTime)Field("rangeStart")).TotalDays * 32 - 96);
        Pump(50);
    }
    private static byte[] Pixels()
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(chart.ActualWidth), (int)Math.Ceiling(chart.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(chart);
        int stride = bitmap.PixelWidth * 4;
        byte[] result = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(result, stride, 0);
        return result;
    }
    private static void Save(string path)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(chart.ActualWidth), (int)Math.Ceiling(chart.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(chart);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(path)) encoder.Save(stream);
    }
    private static int Difference(byte[] first, byte[] second, int x1, int x2, int y1, int y2)
    {
        int stride = (int)Math.Ceiling(chart.ActualWidth) * 4, changed = 0;
        for (int y = y1; y < y2; y++)
            for (int x = x1; x < x2; x++)
            {
                int p = y * stride + x * 4;
                if (first[p] != second[p] || first[p+1] != second[p+1] || first[p+2] != second[p+2]) changed++;
            }
        return changed;
    }
    private static int DarkPixels(byte[] image, int x1, int x2, int y1, int y2)
    {
        int stride = (int)Math.Ceiling(chart.ActualWidth) * 4, count = 0;
        for (int y = y1; y < y2; y++)
            for (int x = x1; x < x2; x++)
            {
                int p = y * stride + x * 4;
                if (image[p] < 130 && image[p+1] < 130 && image[p+2] < 130) count++;
            }
        return count;
    }
    public static string Run(string directory)
    {
        try
        {
            chart = new ScheduleChart();
            scroll = (ScrollViewer)chart.Content;
            surface = (FrameworkElement)scroll.Content;
            info = (IScrollInfo)surface;
            chart.PlanEdited += delegate(SchedulePlan plan) { edits++; current = plan; chart.SetPlan(current, ScheduleEngine.Calculate(current)); };
            chart.SelectionEdited += delegate(int[] indices) { selections++; selected = indices; };
            chart.StatusMessage += delegate(string value) { status = value; };
            chart.ContextRequested += delegate(int value) { contexts++; contextRow = value; };
            chart.EditRequested += delegate(int value) { doubleEdits++; editRow = value; };
            chart.AddRequested += delegate(DateTime value) { adds++; addDate = value; };
            chart.LockToggleRequested += delegate(int value) { lockToggles++; lockRow = value; };
            window = new Window { Width = 850, Height = 500, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false, Opacity = 0, Content = chart };
            window.Show(); Pump(100);
            Reset();
            Check(info.ScrollOwner == scroll && info.ExtentWidth > info.ViewportWidth && info.ExtentHeight > info.ViewportHeight, "real ScrollViewer did not attach or expose both extents");

            Save(Path.Combine(directory, "light.png"));
            byte[] original = Pixels();
            int dayCenter = (int)Math.Round(DateX(current.Start) + 16);
            Check(DarkPixels(original, dayCenter - 7, dayCenter + 7, 48, 65) > 4, "date label must be centered within its day cell");
            info.SetHorizontalOffset(info.HorizontalOffset + 96); Pump(50);
            byte[] shifted = Pixels();
            Check(Difference(original, shifted, 0, 185, 0, 420) == 0, "fixed name column moved when scrolling horizontally");
            Check(Difference(original, shifted, 195, 700, 0, 68) > 100, "date header did not scroll with timeline");
            info.SetVerticalOffset(100); Pump(50);
            byte[] vertical = Pixels();
            Check(Difference(shifted, vertical, 0, 700, 0, 68) == 0 && Difference(shifted, vertical, 0, 185, 68, 400) > 100, "date header must stay fixed while row names scroll vertically");
            info.SetVerticalOffset(0); Pump(30);
            chart.SetDark(true); Pump(50);
            byte[] dark = Pixels();
            Check(Difference(shifted, dark, 0, 700, 0, 400) > 100000, "theme did not update the rendered chart");
            Save(Path.Combine(directory, "dark.png"));
            chart.SetDark(false); Reset();

            double x = DateX(current.Start) + 64, y = 87;
            Position(x, y); Mouse(LeftDown); Position(x + 64, y);
            var preview = (ScheduledRow[])Field("previewRows");
            Check(edits == 0 && preview != null, "drag must show a preview without committing: edits=" + edits + " dragging=" + Field("dragging") + " moved=" + Field("moved") + " delta=" + Field("previewDelta") + " error=" + Field("previewError"));
            Check(preview[0].Start == new DateTime(2026, 3, 4) && preview[1].Start == new DateTime(2026, 3, 10), "preview must use calculated workdays and dependent dates");
            Save(Path.Combine(directory, "preview.png"));
            Mouse(LeftUp);
            Check(edits == 1 && ScheduleEngine.Calculate(current)[0].Start == new DateTime(2026, 3, 4), "move must commit once on release");

            Reset(); int before = edits;
            x = DateX(current.Start) + 4;
            Position(x, y); Mouse(LeftDown); Position(x + 32, y); Mouse(LeftUp);
            Check(edits == before + 1 && ScheduleEngine.Calculate(current)[0].Start == new DateTime(2026, 3, 3) && current.Rows[0].Days == 3, "left edge must resize the start");
            Reset(); before = edits;
            x = DateX(current.Start) + 4 * 32 - 4;
            Position(x, y); Mouse(LeftDown); Position(x + 32, y); Mouse(LeftUp);
            Check(edits == before + 1 && ScheduleEngine.Calculate(current)[0].End == new DateTime(2026, 3, 6) && current.Rows[0].Days == 5, "right edge must resize the end");

            Reset(); before = edits;
            x = DateX(current.Start) + 64;
            KeyDown(Shift); Position(x, y); Mouse(LeftDown); Position(x + 64, y);
            preview = (ScheduledRow[])Field("previewRows");
            Check(preview != null && preview[1].Start == new DateTime(2026, 3, 6), "Shift preview must freeze the dependent task");
            Mouse(LeftUp); KeyUp(Shift);
            Check(edits == before + 1 && ScheduleEngine.Calculate(current)[1].Start == new DateTime(2026, 3, 6), "Shift commit must freeze the dependent task");

            Reset(); before = edits;
            x = DateX(current.Start) + 64;
            Position(x, y); Mouse(LeftDown); Position(x + 64, y); KeyDown(Escape); KeyUp(Escape); Mouse(LeftUp);
            Check(edits == before && Field("previewRows") == null, "Escape must cancel without committing");
            Position(x, y); Mouse(LeftDown); Position(x + 64, y);
            var lost = new MouseEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0) { RoutedEvent = System.Windows.Input.Mouse.LostMouseCaptureEvent };
            surface.RaiseEvent(lost); Pump(25); Mouse(LeftUp);
            Check(edits == before && Field("previewRows") == null, "lost mouse capture must cancel without committing");

            Reset();
            x = DateX(current.Start) + 64;
            Click(x, y);
            double secondX = DateX(ScheduleEngine.Calculate(current)[1].Start) + 36;
            KeyDown(Control); Click(secondX, y + 38); KeyUp(Control);
            Check(selected.Length == 2 && selected[0] == 0 && selected[1] == 1, "Ctrl-click must retain multiple selected rows");
            before = edits;
            Position(x, y); Mouse(LeftDown); Position(x + 32, y); Mouse(LeftUp);
            var after = ScheduleEngine.Calculate(current);
            Check(edits == before + 1 && after[0].Start == new DateTime(2026, 3, 3) && after[1].Start == new DateTime(2026, 3, 9), "drag must move the selected rows as one transaction");

            Reset(); current.Rows[0].Locked = true; chart.SetPlan(current, ScheduleEngine.Calculate(current));
            before = edits; status = null;
            x = DateX(current.Start) + 64;
            Position(x, y); Mouse(LeftDown); Position(x + 64, y); Mouse(LeftUp);
            Check(edits == before && !String.IsNullOrEmpty(status), "locked drag must show a status and make no edit");

            Reset(); current.Rows[1].Locked = true; chart.SetPlan(current, ScheduleEngine.Calculate(current));
            before = edits; status = null; x = DateX(current.Start) + 64;
            Position(x, y); Mouse(LeftDown); Position(x + 64, y);
            Check(Field("previewError") != null && edits == before, "engine validation failure must appear in the preview without committing");
            Mouse(LeftUp);
            Check(edits == before && !String.IsNullOrEmpty(status), "engine validation failure must be reported on release");

            Reset(); before = edits; int doubleBefore = doubleEdits; int lockBefore = lockToggles;
            int lockX = 170, lockY = 68 + 19;
            Position(lockX, lockY);
            Check(surface.ToolTip != null && surface.Cursor == Cursors.Hand, "hovering lock icon must show hand cursor and tooltip");
            Click(lockX, lockY);
            Check(lockToggles == lockBefore + 1 && lockRow == 0 && selected.Length == 1 && selected[0] == 0, "clicking Gantt lock icon must request lock toggle for that row");
            Check(edits == before && doubleEdits == doubleBefore && !(bool)Field("dragging"), "lock icon click must not drag bars or open row editor");
            Position(lockX, lockY); Invoke("PointerDown", position, MouseButton.Left, 2, modifiers);
            Check(lockToggles == lockBefore + 1 && doubleEdits == doubleBefore, "double-click on lock icon must neither re-toggle nor open editor");

            current.Rows[0].Locked = false; chart.SetPlan(current, ScheduleEngine.Calculate(current)); Pump(30);
            byte[] unlockedIcon = Pixels();
            current.Rows[0].Locked = true; chart.SetPlan(current, ScheduleEngine.Calculate(current)); Pump(30);
            byte[] lockedIcon = Pixels();
            Check(Difference(unlockedIcon, lockedIcon, 160, 180, 76, 98) > 15, "locked and unlocked padlock icons must render distinct graphics");

            Reset(); x = DateX(current.Start) + 64; Click(x, y); before = edits;
            KeyDown(Right); KeyUp(Right);
            Check(edits == before + 1 && ScheduleEngine.Calculate(current)[0].Start == new DateTime(2026, 3, 3), "keyboard arrow must move the selection");
            double extent = info.ExtentWidth; Position(450, 200); KeyDown(Control);
            Invoke("PointerWheel", 120, position, modifiers); Pump(50); KeyUp(Control);
            Check(info.ExtentWidth > extent, "Ctrl wheel must zoom in");
            chart.Zoom(-1); Pump(25);
            info.SetHorizontalOffset(400); double panStart = info.HorizontalOffset;
            Position(500, 200); Mouse(MiddleDown); Position(430, 200); Mouse(MiddleUp);
            Check(info.HorizontalOffset > panStart + 30, "middle mouse must pan the chart");

            Reset();
            Position(60, 68 + 2 * 38 + 19); Mouse(RightDown); Mouse(RightUp);
            Check(contexts > 0 && contextRow == 2 && selected.Length == 1 && selected[0] == 2, "right-click must select and request the row menu");
            Position(60, y); Invoke("PointerDown", position, MouseButton.Left, 2, modifiers);
            Check(doubleEdits > 0 && editRow == 0, "double-clicking a row name must request edit");
            double emptyX = DateX(current.Start.AddDays(12)) + 10;
            Position(emptyX, y + 2 * 38); Invoke("PointerDown", position, MouseButton.Left, 2, modifiers);
            Check(adds > 0 && addDate == current.Start.AddDays(12), "double-clicking an empty date must request add at that date");

            Reset(); x = DateX(current.Start) + 64; before = edits;
            Position(x, y); Mouse(LeftDown); Position(surface.ActualWidth - 8, y);
            info.SetHorizontalOffset(info.ExtentWidth - info.ViewportWidth);
            double oldExtent = info.ExtentWidth; Pump(160);
            Check(info.ExtentWidth > oldExtent, "dragging at the edge must extend and scroll the timeline");
            KeyDown(Escape); KeyUp(Escape); Mouse(LeftUp);
            Check(edits == before, "cancelling edge scrolling must not commit");
            chart.GoToday(); Pump(30);
            double todayX = DateX(DateTime.Today);
            Check(todayX >= 190 && todayX < surface.ActualWidth, "GoToday must reveal today even outside the original range");
            current.Start = current.Start.AddDays(180);
            chart.SetPlan(current, ScheduleEngine.Calculate(current)); Pump(30);
            double startX = DateX(current.Start);
            Check(startX >= 190 && startX < surface.ActualWidth, "changing the plan start in place must reveal the new start");
            return checks + " real WPF chart checks passed; selection events=" + selections;
        }
        finally
        {
            if (window != null) window.Close();
        }
    }
}
'@
Add-Type -TypeDefinition $harness -ReferencedAssemblies ($refs + $assembly)
[ScheduleChartHarness]::Run($run)
Write-Host "Evidence: $run"
