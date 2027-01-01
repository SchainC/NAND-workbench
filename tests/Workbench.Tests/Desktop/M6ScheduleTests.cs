using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Workbench.Core.Contracts;
using Workbench.Core.Schedule;
using Workbench.Core.Shell;
using Workbench.Desktop.Features.Schedule;
using Workbench.Desktop.Shell;
using Workbench.Tests.Core.M6;
using Xunit;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class M6ScheduleTests
    {
        private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        [Fact]
        public void Chart_RendersFixedHeaders_ScrollsAndSwitchesDarkTheme()
        {
            StaRunner.Run(() =>
            {
                using var h = new ChartHarness();
                h.ShowAndReset();
                Assert.Same(h.Scroll, ((IScrollInfo)h.Surface).ScrollOwner);
                Assert.Same(h.Surface, h.Scroll.Content);
                Assert.Equal(0, VisualTreeHelper.GetChildrenCount(h.Surface));
                Assert.Empty(DescendantsOf(h.Surface).OfType<Control>());
                Assert.True(h.Info.ExtentWidth > h.Info.ViewportWidth && h.Info.ExtentHeight > h.Info.ViewportHeight);

                byte[] original = h.Pixels();
                int dayCenter = (int)Math.Round(h.DateX(h.Current.Start) + 16);
                Assert.True(h.DarkPixels(original, dayCenter - 7, dayCenter + 7, 48, 65) > 4, "date label centered in day cell");

                h.Info.SetHorizontalOffset(h.Info.HorizontalOffset + 96);
                StaRunner.Pump(50);
                byte[] shifted = h.Pixels();
                Assert.Equal(0, h.Difference(original, shifted, 0, 185, 0, 420));
                Assert.True(h.Difference(original, shifted, 195, 700, 0, 68) > 100, "date header scrolls horizontally");

                h.Info.SetVerticalOffset(100);
                StaRunner.Pump(50);
                byte[] vertical = h.Pixels();
                Assert.Equal(0, h.Difference(shifted, vertical, 0, 700, 0, 68));
                Assert.True(h.Difference(shifted, vertical, 0, 185, 68, 400) > 100, "name column scrolls vertically while header stays fixed");

                h.Info.SetVerticalOffset(0);
                StaRunner.Pump(30);
                h.Chart.SetDark(true);
                StaRunner.Pump(50);
                byte[] dark = h.Pixels();
                Assert.True(h.Difference(shifted, dark, 0, 700, 0, 400) > 100000, "dark theme changes rendered chart pixels");
                h.Chart.SetDark(false);
                StaRunner.Pump(30);

                // Hit-testing helpers on the single surface.
                Assert.Equal(0, h.Invoke("RowAt", new Point(60, 68 + 19)));
                Assert.Equal(-1, h.Invoke("RowAt", new Point(60, 10)));
                double startX = h.DateX(h.Current.Start);
                Assert.Equal(true, h.Invoke("InBar", 0, new Point(startX + 40, 87)));
                Assert.Equal(EditKind.ResizeStart, h.Invoke("HitKind", 0, new Point(startX + 4, 87)));
                Assert.Equal(EditKind.ResizeEnd, h.Invoke("HitKind", 0, new Point(startX + 4 * 32 - 4, 87)));
                Assert.Equal(EditKind.Move, h.Invoke("HitKind", 0, new Point(startX + 60, 87)));
            });
        }

        [Fact]
        public void Chart_DragMoveResizeShiftEscapeCaptureAndLockedGuards()
        {
            StaRunner.Run(() =>
            {
                using var h = new ChartHarness();
                h.ShowAndReset();

                double x = h.DateX(h.Current.Start) + 64, y = 87;
                h.Position(x, y); h.MouseDown(); h.Position(x + 64, y);
                var preview = (ScheduledRow[]?)h.Field("previewRows");
                Assert.True(preview != null && h.Edits == 0, "drag shows preview without committing");
                Assert.Equal(new DateTime(2026, 3, 4), preview![0].Start);
                Assert.Equal(new DateTime(2026, 3, 10), preview[1].Start);
                h.MouseUp();
                Assert.Equal(1, h.Edits);
                Assert.Equal(new DateTime(2026, 3, 4), ScheduleEngine.Calculate(h.Current)[0].Start);

                h.Reset(); int before = h.Edits;
                x = h.DateX(h.Current.Start) + 4;
                h.Position(x, y); h.MouseDown(); h.Position(x + 32, y); h.MouseUp();
                Assert.Equal(before + 1, h.Edits);
                Assert.Equal(new DateTime(2026, 3, 3), ScheduleEngine.Calculate(h.Current)[0].Start);
                Assert.Equal(3, h.Current.Rows[0].Days);

                h.Reset(); before = h.Edits;
                x = h.DateX(h.Current.Start) + 4 * 32 - 4;
                h.Position(x, y); h.MouseDown(); h.Position(x + 32, y); h.MouseUp();
                Assert.Equal(before + 1, h.Edits);
                Assert.Equal(new DateTime(2026, 3, 6), ScheduleEngine.Calculate(h.Current)[0].End);
                Assert.Equal(5, h.Current.Rows[0].Days);

                h.Reset(); before = h.Edits;
                x = h.DateX(h.Current.Start) + 64;
                h.KeyDown(0x10); h.Position(x, y); h.MouseDown(); h.Position(x + 64, y);
                preview = (ScheduledRow[]?)h.Field("previewRows");
                Assert.NotNull(preview);
                Assert.Equal(new DateTime(2026, 3, 6), preview![1].Start);
                h.MouseUp(); h.KeyUp(0x10);
                Assert.Equal(before + 1, h.Edits);
                Assert.Equal(new DateTime(2026, 3, 6), ScheduleEngine.Calculate(h.Current)[1].Start);

                h.Reset(); before = h.Edits;
                x = h.DateX(h.Current.Start) + 64;
                h.Position(x, y); h.MouseDown(); h.Position(x + 64, y); h.KeyDown(0x1B); h.KeyUp(0x1B); h.MouseUp();
                Assert.Equal(before, h.Edits);
                Assert.Null(h.Field("previewRows"));

                h.Position(x, y); h.MouseDown(); h.Position(x + 64, y);
                var lost = new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent };
                h.Surface.RaiseEvent(lost);
                StaRunner.Pump(25);
                h.MouseUp();
                Assert.Equal(before, h.Edits);
                Assert.Null(h.Field("previewRows"));

                h.Reset(); h.Current.Rows[0].Locked = true; h.Chart.SetPlan(h.Current, ScheduleEngine.Calculate(h.Current));
                before = h.Edits; h.Status = null;
                x = h.DateX(h.Current.Start) + 64;
                h.Position(x, y); h.MouseDown(); h.Position(x + 64, y); h.MouseUp();
                Assert.Equal(before, h.Edits);
                Assert.False(String.IsNullOrEmpty(h.Status));

                h.Reset(); h.Current.Rows[1].Locked = true; h.Chart.SetPlan(h.Current, ScheduleEngine.Calculate(h.Current));
                before = h.Edits; h.Status = null; x = h.DateX(h.Current.Start) + 64;
                h.Position(x, y); h.MouseDown(); h.Position(x + 64, y);
                Assert.NotNull(h.Field("previewError"));
                Assert.Equal(before, h.Edits);
                h.MouseUp();
                Assert.Equal(before, h.Edits);
                Assert.False(String.IsNullOrEmpty(h.Status));
            });
        }

        [Fact]
        public void Chart_MultiSelectZoomPanContextDoubleClickEdgeScrollAndNavigation()
        {
            StaRunner.Run(() =>
            {
                using var h = new ChartHarness();
                h.ShowAndReset();

                double x = h.DateX(h.Current.Start) + 64, y = 87;
                h.Click(x, y);
                double secondX = h.DateX(ScheduleEngine.Calculate(h.Current)[1].Start) + 36;
                h.KeyDown(0x11); h.Click(secondX, y + 38); h.KeyUp(0x11);
                Assert.Equal(new[] { 0, 1 }, h.Selected);
                Assert.True(h.Selections >= 2);
                int before = h.Edits;
                h.Position(x, y); h.MouseDown(); h.Position(x + 32, y); h.MouseUp();
                var after = ScheduleEngine.Calculate(h.Current);
                Assert.Equal(before + 1, h.Edits);
                Assert.Equal(new DateTime(2026, 3, 3), after[0].Start);
                Assert.Equal(new DateTime(2026, 3, 9), after[1].Start);

                h.Reset(); x = h.DateX(h.Current.Start) + 64; h.Click(x, y); before = h.Edits;
                h.KeyDown(0x27); h.KeyUp(0x27);
                Assert.Equal(before + 1, h.Edits);
                Assert.Equal(new DateTime(2026, 3, 3), ScheduleEngine.Calculate(h.Current)[0].Start);

                double extent = h.Info.ExtentWidth;
                h.Position(450, 200); h.KeyDown(0x11);
                h.Invoke("PointerWheel", 120, h.PositionValue, h.ModifiersValue);
                StaRunner.Pump(50); h.KeyUp(0x11);
                Assert.True(h.Info.ExtentWidth > extent, "Ctrl wheel zooms in");
                extent = h.Info.ExtentWidth;
                h.Invoke("PointerWheel", -120, h.PositionValue, ModifierKeys.Control);
                StaRunner.Pump(30);
                Assert.True(h.Info.ExtentWidth < extent, "Ctrl wheel down zooms out");

                h.Chart.Zoom(-1); StaRunner.Pump(25);
                h.Info.SetHorizontalOffset(400);
                double panStart = h.Info.HorizontalOffset;
                h.Position(500, 200); h.MouseDown(MouseButton.Middle); h.Position(430, 200); h.MouseUp(MouseButton.Middle);
                Assert.True(h.Info.HorizontalOffset > panStart + 30, "middle mouse pans horizontally");

                h.Reset();
                h.Position(60, 68 + 2 * 38 + 19); h.MouseDown(MouseButton.Right); h.MouseUp(MouseButton.Right);
                Assert.True(h.Contexts > 0 && h.ContextRow == 2 && h.Selected.Length == 1 && h.Selected[0] == 2);

                h.Position(60, y);
                h.Invoke("PointerDown", new Point(60, y), MouseButton.Left, 2, ModifierKeys.None);
                Assert.True(h.DoubleEdits > 0 && h.EditRow == 0, "double-click row name requests edit");

                double emptyX = h.DateX(h.Current.Start.AddDays(12)) + 10;
                h.Position(emptyX, y + 2 * 38);
                h.Invoke("PointerDown", new Point(emptyX, y + 2 * 38), MouseButton.Left, 2, ModifierKeys.None);
                Assert.True(h.Adds > 0 && h.AddDate == h.Current.Start.AddDays(12), "double-click empty date requests add at date");

                h.Reset(); x = h.DateX(h.Current.Start) + 64; before = h.Edits;
                h.Position(x, y); h.MouseDown(); h.Position(h.Surface.ActualWidth - 8, y);
                h.Info.SetHorizontalOffset(h.Info.ExtentWidth - h.Info.ViewportWidth);
                double oldExtent = h.Info.ExtentWidth;
                StaRunner.Pump(200);
                Assert.True(h.Info.ExtentWidth > oldExtent, "edge auto-scroll extends timeline");
                h.KeyDown(0x1B); h.KeyUp(0x1B); h.MouseUp();
                Assert.Equal(before, h.Edits);

                h.Chart.GoToday(); StaRunner.Pump(30);
                double todayX = h.DateX(DateTime.Today);
                Assert.True(todayX >= 190 && todayX < h.Surface.ActualWidth, "GoToday reveals today");

                h.Current.Start = h.Current.Start.AddDays(180);
                h.Chart.SetPlan(h.Current, ScheduleEngine.Calculate(h.Current)); StaRunner.Pump(30);
                double startX = h.DateX(h.Current.Start);
                Assert.True(startX >= 190 && startX < h.Surface.ActualWidth, "changed plan start is revealed");
            });
        }

        [Fact]
        public void Chart_LockIconHoverClickDoubleClickAndDistinctPixels()
        {
            StaRunner.Run(() =>
            {
                using var h = new ChartHarness();
                h.ShowAndReset();

                int lockToggles = 0, lockRow = -1;
                h.Chart.LockToggleRequested += value => { lockToggles++; lockRow = value; };

                int lockX = 170, lockY = 68 + 19;
                h.Position(lockX, lockY);
                Assert.NotNull(h.Surface.ToolTip);
                Assert.Equal(Cursors.Hand, h.Surface.Cursor);
                Assert.Equal(0, h.Field("hoverLockRow"));

                h.Position(60, lockY);
                Assert.Null(h.Surface.ToolTip);
                Assert.Equal(-1, h.Field("hoverLockRow"));

                h.Position(lockX, lockY);
                Assert.NotNull(h.Surface.ToolTip);
                Assert.Equal(0, h.Field("hoverLockRow"));
                var leave = new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent };
                h.Surface.RaiseEvent(leave);
                Assert.Null(h.Surface.ToolTip);
                Assert.Equal(-1, h.Field("hoverLockRow"));

                h.Position(lockX, lockY);
                Assert.Equal(0, h.Field("hoverLockRow"));
                Assert.NotNull(h.Surface.ToolTip);
                h.Chart.SetPlan(h.Current, ScheduleEngine.Calculate(h.Current));
                Assert.Equal(-1, h.Field("hoverLockRow"));
                Assert.Null(h.Surface.ToolTip);

                h.Position(lockX, lockY);
                Assert.Equal(0, h.Field("hoverLockRow"));
                Assert.NotNull(h.Surface.ToolTip);
                h.Invoke("CancelInteraction");
                Assert.Equal(-1, h.Field("hoverLockRow"));
                Assert.Null(h.Surface.ToolTip);

                int before = h.Edits, doubleBefore = h.DoubleEdits, lockBefore = lockToggles;
                h.Click(lockX, lockY);
                Assert.Equal(lockBefore + 1, lockToggles);
                Assert.Equal(0, lockRow);
                Assert.Equal(new[] { 0 }, h.Selected);
                Assert.Equal(before, h.Edits);
                Assert.Equal(doubleBefore, h.DoubleEdits);
                Assert.False((bool)h.Field("dragging")!);

                h.Invoke("PointerDown", new Point(lockX, lockY), MouseButton.Left, 2, ModifierKeys.None);
                Assert.Equal(lockBefore + 1, lockToggles);
                Assert.Equal(doubleBefore, h.DoubleEdits);
                Assert.False((bool)h.Field("dragging")!);

                h.Current.Rows[0].Locked = false;
                h.Chart.SetPlan(h.Current, ScheduleEngine.Calculate(h.Current));
                StaRunner.Pump(30);
                byte[] unlockedIcon = h.Pixels();
                h.Current.Rows[0].Locked = true;
                h.Chart.SetPlan(h.Current, ScheduleEngine.Calculate(h.Current));
                StaRunner.Pump(30);
                byte[] lockedIcon = h.Pixels();
                Assert.True(h.Difference(unlockedIcon, lockedIcon, 160, 180, 76, 98) > 15, "locked and unlocked padlock icons must render distinct graphics");
            });
        }

        [Fact]
        public void Ui_GanttLockIconClickTogglesLockSavesDraftAndSupportsUndoRedo()
        {
            using var temp = new ScheduleTestDirectory();
            string stateDir = Directory.CreateDirectory(temp.PathFor("state")).FullName;
            string draft = Path.Combine(stateDir, "schedules", "current.json");

            StaRunner.Run(() =>
            {
                var window = NewOffscreenWindow();
                window.Show();
                ScheduleView? view = null;
                try
                {
                    view = new ScheduleView(stateDir);
                    window.Content = view;
                    PumpWindow(window);
                    ClickButton(view, "ScheduleExample");
                    Assert.False(LineAt(view.ScheduleGridControl, 1).Locked);

                    object surface = ChartSurfaceOf(view.Chart);
                    Action clickRowTwoLock = () =>
                    {
                        ((IScrollInfo)surface).SetVerticalOffset(0);
                        PumpWindow(window);
                        double vOff = (double)GetPrivateField(surface, "vOffset")!;
                        var point = new Point(170.0, 68.0 + 38.0 + 19.5 - vOff);
                        InvokeSurface(surface, "PointerMove", point, ModifierKeys.None);
                        InvokeSurface(surface, "PointerDown", point, MouseButton.Left, 1, ModifierKeys.None);
                        InvokeSurface(surface, "PointerUp", point, MouseButton.Left, ModifierKeys.None);
                        PumpWindow(window);
                    };

                    clickRowTwoLock();
                    Assert.True(LineAt(view.ScheduleGridControl, 1).Locked);
                    Assert.Null(((FrameworkElement)surface).ToolTip);
                    Assert.Contains("已固定该项时间", Find<TextBlock>(view, "ScheduleHint").Text);
                    string lockedJson = File.ReadAllText(draft, Encoding.UTF8).Replace(" ", String.Empty);
                    Assert.Contains("\"Locked\":true", lockedJson);

                    ClickButton(view, "ScheduleUndo");
                    Assert.False(LineAt(view.ScheduleGridControl, 1).Locked);
                    ClickButton(view, "ScheduleRedo");
                    Assert.True(LineAt(view.ScheduleGridControl, 1).Locked);

                    clickRowTwoLock();
                    Assert.False(LineAt(view.ScheduleGridControl, 1).Locked);
                    Assert.Contains("已解除固定", Find<TextBlock>(view, "ScheduleHint").Text);

                    ClickButton(view, "ScheduleUndo");
                    Assert.True(LineAt(view.ScheduleGridControl, 1).Locked);
                    ClickButton(view, "ScheduleRedo");
                    Assert.False(LineAt(view.ScheduleGridControl, 1).Locked);

                    view.Dispose();
                }
                finally
                {
                    view?.Dispose();
                    window.Close();
                }
            });
        }

        [Fact]
        public void Ui_FullReferenceEditorFlow_Passes()
        {
            using var temp = new ScheduleTestDirectory();
            string stateDir = Directory.CreateDirectory(temp.PathFor("state")).FullName;
            string draft = Path.Combine(stateDir, "schedules", "current.json");
            string schedDir = Path.Combine(stateDir, "schedules");

            ScheduleView? viewToCheck = null;
            ScheduleView? reopenedToCheck = null;
            StaRunner.Run(() =>
            {
                var window = NewOffscreenWindow();
                window.Show();
                ScheduleView? reopened = null;
                try
                {
                    var view = new ScheduleView(stateDir);
                    viewToCheck = view;
                    window.Content = view;
                    PumpWindow(window);
                    DataGrid grid = view.ScheduleGridControl;
                    Assert.Empty(grid.Items);
                    Assert.False(File.Exists(draft));
                    Assert.Equal(DateTime.Today, Find<DatePicker>(view, "ScheduleStart").SelectedDate);

                    Find<DatePicker>(view, "ScheduleStart").SelectedDate = new DateTime(2026, 12, 25);
                    ClickButton(view, "ScheduleExample");
                    Assert.Equal(8, grid.Items.Count);
                    Assert.Equal("2026-12-28", LineAt(grid, 0).End);
                    Assert.Equal("2027-01-07", LineAt(grid, 1).End);
                    Assert.Equal("2026-12-29", LineAt(grid, 2).Start);
                    Assert.True(File.Exists(draft));

                    Assert.Same(view.Chart, Find<Grid>(view, "ScheduleChartHost").Children[0]);
                    object surface = ChartSurfaceOf(view.Chart);
                    var scroll = (ScrollViewer)((FrameworkElement)surface).Parent;
                    DateTime rangeStart = (DateTime)GetPrivateField(surface, "rangeStart")!;
                    double dayWidth = new[] { 18.0, 24.0, 32.0, 42.0, 56.0, 72.0 }[(int)GetPrivateField(surface, "zoomLevel")!];
                    double barX = 190.0 + (new DateTime(2026, 12, 25) - rangeStart).TotalDays * dayWidth - scroll.HorizontalOffset + dayWidth * 1.5;
                    double barY = 72.0 + 18.0 - scroll.VerticalOffset;
                    InvokeSurface(surface, "PointerMove", new Point(barX, barY), ModifierKeys.None);
                    InvokeSurface(surface, "PointerDown", new Point(barX, barY), MouseButton.Left, 1, ModifierKeys.None);
                    InvokeSurface(surface, "PointerMove", new Point(barX + dayWidth * 2, barY), ModifierKeys.None);
                    InvokeSurface(surface, "PointerUp", new Point(barX + dayWidth * 2, barY), MouseButton.Left, ModifierKeys.None);
                    PumpWindow(window);

                    Assert.Equal("2026-12-27", LineAt(grid, 0).Start);
                    Assert.Equal("2026-12-30", LineAt(grid, 0).End);
                    Assert.Equal(3, LineAt(grid, 0).Mode);
                    Assert.Equal("2026-12-31", LineAt(grid, 1).Start);
                    Assert.Contains("改为指定日期", Find<TextBlock>(view, "ScheduleHint").Text);
                    Assert.Contains("2026-12-27", File.ReadAllText(draft, Encoding.UTF8));

                    ClickButton(view, "ScheduleUndo");
                    string afterUndoJson = File.ReadAllText(draft, Encoding.UTF8);
                    Assert.Equal("2026-12-25", LineAt(grid, 0).Start);
                    Assert.Equal(0, LineAt(grid, 0).Mode);
                    Assert.Equal("2026-12-29", LineAt(grid, 1).Start);
                    Assert.Contains("2026-12-25", afterUndoJson);
                    Assert.DoesNotContain("2026-12-27", afterUndoJson);

                    SetScheduleText(grid, Find<TextBox>(view, "ScheduleName"), "测试 A");
                    SetScheduleText(grid, GetCell<TextBox>(grid, 0, "Name"), "PE Cycle A");
                    SetScheduleText(grid, GetCell<TextBox>(grid, 0, "Days"), "6");
                    Assert.Equal("PE Cycle A", LineAt(grid, 0).Name);
                    Assert.Equal("2026-12-31", LineAt(grid, 1).Start);

                    SetScheduleText(grid, GetCell<TextBox>(grid, 0, "Days"), "0");
                    Assert.Equal(6, LineAt(grid, 0).Days);
                    Assert.Equal("6", GetCell<TextBox>(grid, 0, "Days").Text);

                    SetScheduleOption(GetCell<ComboBox>(grid, 0, "Calendar"), 2);
                    Assert.Equal("2027-01-01", LineAt(grid, 0).End);
                    SetScheduleText(grid, GetCell<TextBox>(grid, 1, "Start"), "2027-01-09");
                    Assert.Equal("2027-01-11", LineAt(grid, 1).Start);
                    Assert.Equal(3, LineAt(grid, 1).Mode);
                    SetScheduleOption(GetCell<ComboBox>(grid, 1, "StartMode"), 1);
                    Assert.Equal("2027-01-04", LineAt(grid, 1).Start);

                    GetCell<CheckBox>(grid, 1, "Lock").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    PumpWindow(window);
                    Assert.True(LineAt(grid, 1).Locked);
                    SetScheduleText(grid, GetCell<TextBox>(grid, 0, "Days"), "2");
                    Assert.Equal(6, LineAt(grid, 0).Days);
                    ClickButton(view, "ScheduleUndo");
                    Assert.False(LineAt(grid, 1).Locked);
                    ClickButton(view, "ScheduleRedo");
                    Assert.True(LineAt(grid, 1).Locked);
                    ClickButton(view, "ScheduleUndo");
                    Assert.False(LineAt(grid, 1).Locked);

                    grid.SelectedIndex = 1;
                    ClickButton(view, "ScheduleDuplicate");
                    Assert.Equal(9, grid.Items.Count);
                    Assert.Equal(2, grid.SelectedIndex);
                    ClickButton(view, "ScheduleDown");
                    Assert.Equal(3, grid.SelectedIndex);
                    Assert.Equal("Read disturb", LineAt(grid, 3).Name);
                    ClickButton(view, "ScheduleUp");
                    ClickButton(view, "ScheduleRemove");
                    Assert.Equal(8, grid.Items.Count);
                    ClickButton(view, "ScheduleAdd");
                    Assert.Equal(9, grid.Items.Count);
                    ClickButton(view, "ScheduleUndo");
                    Assert.Equal(8, grid.Items.Count);

                    ClickButton(view, "ScheduleExpand");
                    Assert.Equal(Visibility.Collapsed, Find<Border>(view, "ScheduleListCard").Visibility);
                    ClickButton(view, "ScheduleExpand");
                    Assert.Equal(Visibility.Visible, Find<Border>(view, "ScheduleListCard").Visibility);
                    view.ApplyTheme(WorkbenchTheme.Dark);
                    view.ApplyTheme(WorkbenchTheme.Light);
                    Assert.Same(view.Chart, Find<Grid>(view, "ScheduleChartHost").Children[0]);

                    reopened = new ScheduleView(new ScheduleStore(stateDir));
                    reopenedToCheck = reopened;
                    window.Content = reopened;
                    PumpWindow(window);
                    Assert.False(view.IsDisposed, "replacing window content unloads but does not dispose previous view");
                    DataGrid grid2 = reopened.ScheduleGridControl;
                    Assert.Equal(8, grid2.Items.Count);
                    Assert.Equal("PE Cycle A", LineAt(grid2, 0).Name);
                    Assert.Equal("测试 A", Find<TextBox>(reopened, "ScheduleName").Text);

                    ClickButton(reopened, "ScheduleNew");
                    Assert.Empty(grid2.Items);
                    Assert.Single(Directory.GetFiles(schedDir, "plan-*.json"));
                    ClickButton(reopened, "ScheduleUndo");
                    Assert.Equal(8, grid2.Items.Count);

                    string planA = Directory.GetFiles(schedDir, "plan-*.json").Single();
                    InvokeView(reopened, "OpenSavedPlan", planA);
                    InvokeView(reopened, "OpenSavedPlan", planA);
                    InvokeView(reopened, "SaveCopy", false, false);
                    InvokeView(reopened, "SaveCopy", false, false);
                    Assert.Single(Directory.GetFiles(schedDir, "plan-*.json"));
                    PumpWindow(window);

                    InvokeView(reopened, "SaveCopy", false, true);
                    var planFiles = Directory.GetFiles(schedDir, "plan-*.json").OrderBy(File.GetLastWriteTimeUtc).ToArray();
                    string planB = planFiles.Single(p => !String.Equals(p, planA, StringComparison.OrdinalIgnoreCase));
                    Assert.Equal(2, planFiles.Length);

                    SetScheduleText(grid2, Find<TextBox>(reopened, "ScheduleName"), "测试 B");
                    InvokeView(reopened, "OpenSavedPlan", planA);
                    Assert.Equal(2, Directory.GetFiles(schedDir, "plan-*.json").Length);
                    Assert.Equal("测试 A", Find<TextBox>(reopened, "ScheduleName").Text);
                    InvokeView(reopened, "OpenSavedPlan", planB);
                    Assert.Equal(2, Directory.GetFiles(schedDir, "plan-*.json").Length);
                    Assert.Equal("测试 B", Find<TextBox>(reopened, "ScheduleName").Text);
                    ClickButton(reopened, "ScheduleUndo");
                    SetScheduleText(grid2, Find<TextBox>(reopened, "ScheduleName"), "测试 A2");
                    InvokeView(reopened, "SaveCopy", false, false);
                    Assert.Equal("测试 A2", reopened.Store.Read(planA).Name);
                    Assert.Equal("测试 B", reopened.Store.Read(planB).Name);

                    InvokeView(reopened, "SaveCopy", true, false);
                    InvokeView(reopened, "SaveCopy", true, false);
                    Assert.Single(Directory.GetFiles(schedDir, "template-*.json"));
                    reopened.Store.Delete(planB);
                    Assert.Single(Directory.GetFiles(schedDir, "plan-*.json"));

                    File.WriteAllText(draft, "{bad", Utf8NoBom);
                    var corruptView = new ScheduleView(stateDir);
                    try
                    {
                        window.Content = corruptView;
                        PumpWindow(window);
                        ClickButton(corruptView, "ScheduleAdd");
                        Assert.Equal("{bad", File.ReadAllText(draft, Encoding.UTF8));
                        Assert.Equal("未保存", Find<TextBlock>(corruptView, "ScheduleSaveStatus").Text);
                    }
                    finally { corruptView.Dispose(); }

                    view.Dispose();
                    Assert.True(view.IsDisposed);
                }
                finally
                {
                    if (reopened != null) reopened.Dispose();
                    window.Close();
                }
            });

            Assert.NotNull(viewToCheck);
            Assert.NotNull(reopenedToCheck);
            Assert.True(viewToCheck!.IsDisposed);
            Assert.True(reopenedToCheck!.IsDisposed);
        }

        [Fact]
        public void Ui_CorruptDraftBakRecovery_PasteUndoRedoSaveShortcutsFlushAndCalendar()
        {
            using var temp = new ScheduleTestDirectory();
            string state1 = Directory.CreateDirectory(temp.PathFor("s1")).FullName;
            string state2 = Directory.CreateDirectory(temp.PathFor("s2")).FullName;

            StaRunner.Run(() =>
            {
                var store1 = new ScheduleStore(state1);
                Directory.CreateDirectory(Path.GetDirectoryName(store1.Draft)!);
                File.WriteAllText(store1.Draft, "{bad", Utf8NoBom);
                var window = NewOffscreenWindow();
                window.Show();
                try
                {
                    var corrupt = new ScheduleView(state1);
                    window.Content = corrupt;
                    PumpWindow(window);
                    ClickButton(corrupt, "ScheduleAdd");
                    Assert.Equal("{bad", File.ReadAllText(store1.Draft, Encoding.UTF8));
                    Assert.Equal("未保存", Find<TextBlock>(corrupt, "ScheduleSaveStatus").Text);
                    corrupt.Dispose();
                    Assert.True(corrupt.IsDisposed);

                    // Save twice so .bak holds the previous valid draft, then corrupt current.json.
                    var view = new ScheduleView(state2);
                    window.Content = view;
                    PumpWindow(window);
                    Find<DatePicker>(view, "ScheduleStart").SelectedDate = new DateTime(2026, 12, 25);
                    ClickButton(view, "ScheduleExample");
                    SetScheduleText(view.ScheduleGridControl, Find<TextBox>(view, "ScheduleName"), "第二版草稿");
                    Assert.True(File.Exists(view.Store.Draft + ".bak"));
                    File.WriteAllText(view.Store.Draft, "{broken json", Utf8NoBom);

                    var recovered = new ScheduleView(view.Store);
                    window.Content = recovered;
                    PumpWindow(window);
                    Assert.Equal("NAND 可靠性测试", recovered.Document.Plan.Name);
                    Assert.Equal(8, recovered.Document.Plan.Rows.Count);
                    Assert.Equal("未保存", Find<TextBlock>(recovered, "ScheduleSaveStatus").Text);
                    Assert.Contains("已从备份恢复", Find<TextBlock>(recovered, "ScheduleHint").Text);
                    ClickButton(recovered, "ScheduleAdd");
                    Assert.Equal(9, recovered.ScheduleGridControl.Items.Count);
                    Assert.Equal("{broken json", File.ReadAllText(view.Store.Draft, Encoding.UTF8));
                    Assert.Equal("未保存", Find<TextBlock>(recovered, "ScheduleSaveStatus").Text);

                    // Batch paste through button hook and core atomic validation.
                    var pasteView = new ScheduleView(temp.PathFor("s3"));
                    window.Content = pasteView;
                    PumpWindow(window);
                    pasteView.PasteTextProvider = () => "PE Cycle\t4\r\n整合报告   3 天";
                    ClickButton(pasteView, "SchedulePaste");
                    Assert.Equal(2, pasteView.ScheduleGridControl.Items.Count);
                    Assert.Equal(3, LineAt(pasteView.ScheduleGridControl, 1).Days);
                    pasteView.PasteTextProvider = () => "OK 1\nbad";
                    ClickButton(pasteView, "SchedulePaste");
                    Assert.Equal(2, pasteView.ScheduleGridControl.Items.Count);

                    SchedulePlan basePlan = new SchedulePlan();
                    SchedulePlan batch = ScheduleDocument.Paste(basePlan, "PE Cycle\t4\r\n整合报告   3 天");
                    Assert.Equal(2, batch.Rows.Count);
                    Assert.Equal(3, batch.Rows[1].Days);
                    Assert.Throws<FormatException>(() => ScheduleDocument.Paste(basePlan, "OK 1\nbad"));
                    Assert.Empty(basePlan.Rows);
                    batch.Rows[1].StartMode = StartMode.Fixed;
                    batch.Rows[1].FixedDate = batch.Start.AddDays(6);
                    batch.DaysOff.Add(batch.Start.AddDays(1));
                    SchedulePlan shifted = ScheduleDocument.FromTemplate(batch, batch.Start.AddDays(2));
                    Assert.Equal(batch.Start.AddDays(8), shifted.Rows[1].FixedDate);
                    Assert.Equal(batch.Start.AddDays(1), shifted.DaysOff[0]);

                    // Ctrl+S / Ctrl+Z / Ctrl+Y dispatch.
                    int countBefore = pasteView.ScheduleGridControl.Items.Count;
                    ClickButton(pasteView, "ScheduleAdd");
                    Assert.Equal(countBefore + 1, pasteView.ScheduleGridControl.Items.Count);
                    InvokeView(pasteView, "HandleShortcut", Key.Z, ModifierKeys.Control, null);
                    Assert.Equal(countBefore, pasteView.ScheduleGridControl.Items.Count);
                    InvokeView(pasteView, "HandleShortcut", Key.Y, ModifierKeys.Control, null);
                    Assert.Equal(countBefore + 1, pasteView.ScheduleGridControl.Items.Count);
                    InvokeView(pasteView, "HandleShortcut", Key.S, ModifierKeys.Control, null);
                    Assert.NotEmpty(pasteView.Store.Files(false));

                    // Flush commits text without needing OS window activation.
                    TextBox nameBox = Find<TextBox>(pasteView, "ScheduleName");
                    nameBox.SetCurrentValue(TextBox.TextProperty, "Flush 标题");
                    nameBox.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, pasteView, nameBox)
                    {
                        RoutedEvent = Keyboard.GotKeyboardFocusEvent
                    });
                    pasteView.Flush();
                    Assert.Equal("Flush 标题", pasteView.Document.Plan.Name);
                    Assert.Equal("Flush 标题", nameBox.Text);

                    // Routed Enter key on title commits and marks handled.
                    SetScheduleText(pasteView.ScheduleGridControl, nameBox, "路由标题");
                    var enter = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(nameBox)!, 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    nameBox.RaiseEvent(enter);
                    PumpWindow(window);
                    Assert.True(enter.Handled);
                    Assert.Equal("路由标题", pasteView.Document.Plan.Name);

                    // Calendar override hook applies and cancels without modal UI.
                    var off = new DateTime(2027, 1, 5);
                    pasteView.CalendarOverrideProvider = _ => (new List<DateTime> { off }, new List<DateTime>());
                    ClickButton(pasteView, "ScheduleCalendar");
                    Assert.Contains(off, pasteView.Document.Plan.DaysOff);
                    pasteView.CalendarOverrideProvider = _ => null;
                    ClickButton(pasteView, "ScheduleCalendar");
                    Assert.Single(pasteView.Document.Plan.DaysOff);

                    // Message notification hook reports normal and error messages.
                    var notifications = new List<(string Text, bool Error)>();
                    pasteView.MessageNotification = (text, error) => notifications.Add((text, error));
                    ClickButton(pasteView, "ScheduleAdd");
                    Assert.NotEmpty(notifications);
                    notifications.Clear();
                    SetScheduleText(pasteView.ScheduleGridControl, GetCell<TextBox>(pasteView.ScheduleGridControl, 0, "Days"), "bad");
                    Assert.Contains(notifications, n => n.Error);

                    // Color palette menu updates the row color in place and closes itself.
                    GetCell<Button>(pasteView.ScheduleGridControl, 0, "Color").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    ContextMenu colorMenu = pasteView.ActiveMenu!;
                    Assert.True(colorMenu.IsOpen);
                    var palette = colorMenu.Items.OfType<MenuItem>().Select(m => m.Header).OfType<UniformGrid>().Single();
                    palette.Children.OfType<Button>().ElementAt(1).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    PumpWindow(window);
                    Assert.Equal(ScheduleDocument.Palette[1], pasteView.Document.Plan.Rows[0].Color);
                    Assert.False(colorMenu.IsOpen);

                    // Templates menu saves once (dedupes) and opens a template relative to current Start.
                    pasteView.Store.SaveCopy(pasteView.Document.Plan, false);
                    ClickButton(pasteView, "ScheduleTemplates");
                    ContextMenu templateMenu = pasteView.ActiveMenu!;
                    MenuItem saveTemplate = templateMenu.Items.OfType<MenuItem>().First(m => Equals(m.Header, "保存当前排期为模板"));
                    saveTemplate.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    int templateCount = pasteView.Store.Files(true).Count();
                    saveTemplate.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.Equal(templateCount, pasteView.Store.Files(true).Count());
                    templateMenu.IsOpen = false;

                    ClickButton(pasteView, "ScheduleTemplates");
                    templateMenu = pasteView.ActiveMenu!;
                    var openMenuItem = templateMenu.Items.OfType<MenuItem>().Single(m => m.Header is ScrollViewer);
                    var templateList = (StackPanel)((ScrollViewer)openMenuItem.Header).Content;
                    var openButton = ((DockPanel)templateList.Children[0]).Children.OfType<Button>().Last();
                    DateTime currentStart = pasteView.Document.Plan.Start;
                    openButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    PumpWindow(window);
                    Assert.False(templateMenu.IsOpen);
                    Assert.Equal(currentStart, pasteView.Document.Plan.Start);

                    // Local files menu delete respects ConfirmationPrompt without modal dialogs.
                    ClickButton(pasteView, "ScheduleFiles");
                    ContextMenu filesMenu = pasteView.ActiveMenu!;
                    var filesList = (StackPanel)((ScrollViewer)filesMenu.Items.OfType<MenuItem>().Single(m => m.Header is ScrollViewer).Header).Content;
                    int filesBefore = Directory.GetFiles(Path.Combine(temp.PathFor("s3"), "schedules"), "plan-*.json").Length;
                    var removeButton = ((DockPanel)filesList.Children[0]).Children.OfType<Button>().First(b => Equals(b.Content, "×"));
                    int confirmations = 0;
                    pasteView.ConfirmationPrompt = (_, _) => { confirmations++; return false; };
                    removeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(1, confirmations);
                    Assert.Equal(filesBefore, Directory.GetFiles(Path.Combine(temp.PathFor("s3"), "schedules"), "plan-*.json").Length);
                    pasteView.ConfirmationPrompt = (_, _) => { confirmations++; return true; };
                    removeButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(2, confirmations);
                    Assert.Equal(filesBefore - 1, Directory.GetFiles(Path.Combine(temp.PathFor("s3"), "schedules"), "plan-*.json").Length);
                    filesMenu.IsOpen = false;
                }
                finally { window.Close(); }
            });
        }

        [Fact]
        public void Ui_ItemsSourceIdentity_LineIdentity_NoReset_And_WindowClosedLifetime()
        {
            using var temp = new ScheduleTestDirectory();
            StaRunner.Run(() =>
            {
                var window = NewOffscreenWindow();
                window.Show();
                var view = new ScheduleView(temp.Root);
                try
                {
                    window.Content = view;
                    PumpWindow(window);
                    ClickButton(view, "ScheduleExample");
                    PumpWindow(window);

                    object itemsSource = view.ScheduleGridControl.ItemsSource!;
                    var collection = Assert.IsAssignableFrom<INotifyCollectionChanged>(itemsSource);
                    var actions = new List<NotifyCollectionChangedAction>();
                    NotifyCollectionChangedEventHandler handler = (_, e) => actions.Add(e.Action);
                    collection.CollectionChanged += handler;

                    var firstLines = view.Lines.ToArray();
                    view.ApplyTheme(WorkbenchTheme.Dark);
                    view.SetDark(true);
                    actions.Clear();
                    view.ApplyTheme(WorkbenchTheme.Light);
                    view.SetDark(false);
                    Assert.Empty(actions);

                    SetScheduleText(view.ScheduleGridControl, GetCell<TextBox>(view.ScheduleGridControl, 0, "Name"), "改名后");
                    ClickButton(view, "ScheduleAdd");
                    ClickButton(view, "ScheduleDuplicate");
                    ClickButton(view, "ScheduleRemove");
                    ClickButton(view, "ScheduleUndo");
                    ClickButton(view, "ScheduleRedo");
                    byte[] draftBeforePassive = File.ReadAllBytes(view.Store.Draft);
                    bool canUndoBeforePassive = view.Document.CanUndo;
                    view.RefreshPage();
                    Assert.Equal(draftBeforePassive, File.ReadAllBytes(view.Store.Draft));
                    Assert.Equal(canUndoBeforePassive, view.Document.CanUndo);
                    view.ApplyTheme(WorkbenchTheme.Dark);
                    view.ApplyTheme(WorkbenchTheme.Light);

                    collection.CollectionChanged -= handler;
                    Assert.Same(itemsSource, view.ScheduleGridControl.ItemsSource);
                    Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
                    Assert.Equal("改名后", view.Document.Plan.Rows[0].Name);
                    Assert.Same(firstLines[0], view.Lines[0]);
                    Assert.Same(view.Chart, Find<Grid>(view, "ScheduleChartHost").Children[0]);

                    // Detach from visual tree (Unloaded) -> stays alive; host Window.Closed even while detached -> disposed.
                    window.Content = new Grid();
                    PumpWindow(window);
                    Assert.False(view.IsDisposed);
                    view.ApplyTheme(WorkbenchTheme.Dark);
                    Assert.False(view.IsDisposed);
                    window.Content = view;
                    PumpWindow(window);
                    Assert.False(view.IsDisposed);
                    window.Content = new Grid();
                    PumpWindow(window);
                    Assert.False(view.IsDisposed);
                }
                finally
                {
                    window.Close();
                }
                Assert.True(view.IsDisposed, "host Window.Closed must dispose ScheduleView");
                view.Dispose();
                Assert.True(view.IsDisposed);
            });
        }

        [Fact]
        public void Png_Render_NormalCompactEmptyLongNamesAndPixels_MatchReference()
        {
            StaRunner.Run(() =>
            {
                using var temp = new ScheduleTestDirectory();
                BuildExportFixture(out SchedulePlan plan, out ScheduledRow[] rows, out ScheduledRow one);

                BitmapSource fullImage = SchedulePngExporter.Render(plan, rows, false);
                BitmapSource compactImage = SchedulePngExporter.Render(plan, rows, true);
                Assert.True(fullImage.IsFrozen);
                Assert.Equal(644, fullImage.PixelWidth);
                Assert.Equal(42, fullImage.PixelWidth - compactImage.PixelWidth);
                Assert.True(fullImage.PixelHeight > 140);

                byte[] corner = ReadPixel(fullImage, 0, 0);
                byte[] colored = ReadPixel(fullImage, 24 + 260 + 3 * 42 + 21, fullImage.PixelHeight - 24 - 17);
                Assert.Equal(new byte[] { 255, 255, 255, 255 }, corner);
                Assert.Equal(0xCC, colored[0]);
                Assert.Equal(0x55, colored[1]);
                Assert.Equal(0x22, colored[2]);

                string pngPath = temp.PathFor("chart.png");
                SchedulePngExporter.SavePng(plan, rows, pngPath, false);
                byte[] pngBytes = File.ReadAllBytes(pngPath);
                Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, pngBytes.Take(8).ToArray());
                using (var stream = File.OpenRead(pngPath))
                {
                    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    Assert.Equal(fullImage.PixelWidth, decoder.Frames[0].PixelWidth);
                    Assert.Equal(fullImage.PixelHeight, decoder.Frames[0].PixelHeight);
                }

                string compactPng = temp.PathFor("compact.png");
                SchedulePngExporter.SavePng(plan, rows, compactPng, true);
                using (var stream = File.OpenRead(compactPng))
                {
                    var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    Assert.Equal(compactImage.PixelWidth, decoder.Frames[0].PixelWidth);
                    Assert.Equal(compactImage.PixelHeight, decoder.Frames[0].PixelHeight);
                }

                string originalName = one.Row.Name;
                one.Row.Name = "特别长的测试项目名称，需要完整显示并自动换行，保证导出图片不会截断项目名称。";
                BitmapSource wrapped = SchedulePngExporter.Render(plan, rows, false);
                one.Row.Name = originalName;
                Assert.True(wrapped.PixelHeight > fullImage.PixelHeight, "long row name wraps and increases image height");

                var emptyPlan = new SchedulePlan { Start = new DateTime(2026, 1, 31) };
                BitmapSource emptyImage = SchedulePngExporter.Render(emptyPlan, Array.Empty<ScheduledRow>(), true);
                Assert.Equal(308, emptyImage.PixelWidth);
                string emptyPng = temp.PathFor("empty.png");
                SchedulePngExporter.SavePng(emptyPlan, Array.Empty<ScheduledRow>(), emptyPng, true);
                Assert.True(new FileInfo(emptyPng).Length > 0);

                Assert.Empty(Directory.GetFiles(temp.Root, ".schedule-*.tmp"));
            });
        }

        [Fact]
        public void Png_AtomicWriteFailureLimitsAndReparsePointRejection()
        {
            using var temp = new ScheduleTestDirectory();
            BuildExportFixture(out SchedulePlan plan, out ScheduledRow[] rows, out ScheduledRow one);

            ScheduledRow large = NewExportRow("超长", "#123456", new DateTime(2026, 1, 1), new DateTime(2028, 1, 1),
                new[] { new DateTime(2026, 1, 1), new DateTime(2028, 1, 1) });
            var largePlan = new SchedulePlan { Start = new DateTime(2026, 1, 1) };
            string existing = temp.PathFor("existing.png");
            File.WriteAllText(existing, "old content", Utf8NoBom);

            Exception tooBig = Assert.Throws<InvalidOperationException>(() =>
                SchedulePngExporter.SavePng(largePlan, new[] { large }, existing, false));
            Assert.Contains("图片过大", tooBig.Message);
            Assert.Equal("old content", File.ReadAllText(existing, Encoding.UTF8));

            string lockedPath = temp.PathFor("locked.png");
            File.WriteAllText(lockedPath, "original", Utf8NoBom);
            using (new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.ThrowsAny<Exception>(() => SchedulePngExporter.SavePng(plan, rows, lockedPath, false));
            }
            Assert.Equal("original", File.ReadAllText(lockedPath, Encoding.UTF8));
            Assert.Empty(Directory.GetFiles(temp.Root, ".schedule-*.tmp"));
            SchedulePngExporter.SavePng(plan, rows, lockedPath, false);
            Assert.True(new FileInfo(lockedPath).Length > 100);

            var excess = new ScheduledRow[501];
            for (int i = 0; i < excess.Length; i++) excess[i] = one;
            Exception rowLimit = Assert.Throws<ArgumentException>(() => SchedulePngExporter.Render(plan, excess, false));
            Assert.Contains("500 行", rowLimit.Message);

            ScheduledRow tooLong = NewExportRow("超过上限", "#123456", new DateTime(2026, 1, 1), new DateTime(2036, 1, 9),
                new[] { new DateTime(2026, 1, 1), new DateTime(2036, 1, 9) });
            string rangeTarget = temp.PathFor("range.png");
            Exception spanLimit = Assert.Throws<ArgumentException>(() =>
                SchedulePngExporter.SavePng(largePlan, new[] { tooLong }, rangeTarget, false));
            Assert.Contains("3660", spanLimit.Message);
            Assert.False(File.Exists(rangeTarget));

            // ReparsePointGuard rejects junction directories without touching real target.
            string realDir = Directory.CreateDirectory(temp.PathFor("real")).FullName;
            string junction = temp.PathFor("junction");
            temp.CreateJunction(junction, realDir);
            string realExisting = Path.Combine(realDir, "existing.png");
            File.WriteAllText(realExisting, "keep-me", Utf8NoBom);

            Exception reparseNew = Assert.Throws<IOException>(() =>
                SchedulePngExporter.SavePng(plan, rows, Path.Combine(junction, "out.png"), false));
            Assert.Contains("reparse point", reparseNew.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Throws<IOException>(() =>
                SchedulePngExporter.SavePng(plan, rows, Path.Combine(junction, "existing.png"), false));
            Assert.False(File.Exists(Path.Combine(realDir, "out.png")));
            Assert.Equal("keep-me", File.ReadAllText(realExisting, Encoding.UTF8));
            Assert.Empty(Directory.GetFiles(realDir, ".schedule-*.tmp"));
        }

        [Fact]
        public void Ui_ViewWiresPngExcelAndCopyImageExportsThroughHooks()
        {
            using var temp = new ScheduleTestDirectory();
            string pngPath = temp.PathFor("view-export.png");
            string xlsxPath = temp.PathFor("view-export.xlsx");
            BitmapSource? copied = null;

            StaRunner.Run(() =>
            {
                var window = NewOffscreenWindow();
                window.Show();
                try
                {
                    var view = new ScheduleView(temp.PathFor("state"));
                    window.Content = view;
                    PumpWindow(window);
                    ClickButton(view, "ScheduleExample");
                    Assert.True(Find<Button>(view, "SchedulePng").IsEnabled);

                    string? lastPickerName = null;
                    view.SaveFilePicker = (defaultName, _, _) =>
                    {
                        lastPickerName = defaultName;
                        return defaultName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? pngPath : xlsxPath;
                    };
                    int completed = 0;
                    view.ExportCompleted += () => completed++;
                    ClickButton(view, "SchedulePng");
                    WaitForExport(view);
                    Assert.Equal("view-export.png", Path.GetFileName(pngPath));
                    Assert.EndsWith(".png", lastPickerName, StringComparison.OrdinalIgnoreCase);
                    Assert.True(File.Exists(pngPath));
                    using (var fs = File.OpenRead(pngPath))
                    {
                        var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                        Assert.True(dec.Frames[0].PixelWidth > 300 && dec.Frames[0].PixelHeight > 140);
                    }

                    ClickButton(view, "ScheduleExcel");
                    WaitForExport(view);
                    Assert.EndsWith(".xlsx", lastPickerName, StringComparison.OrdinalIgnoreCase);
                    using (var zip = ZipFile.OpenRead(xlsxPath))
                    {
                        Assert.NotNull(zip.GetEntry("xl/workbook.xml"));
                    }

                    view.CopyImageHandler = bmp => copied = bmp;
                    ClickButton(view, "ScheduleCopyImage");
                    WaitForExport(view);
                    Assert.NotNull(copied);
                    Assert.True(copied!.IsFrozen && copied.PixelWidth >= 308);
                    Assert.Equal(3, completed);
                }
                finally { window.Close(); }
            });
        }

        // --- Helpers ---

        private static Window NewOffscreenWindow() => new Window
        {
            Width = 1000,
            Height = 720,
            Left = -12000,
            Top = -12000,
            ShowActivated = false,
            ShowInTaskbar = false
        };

        private static void PumpWindow(Window window)
        {
            window.UpdateLayout();
            StaRunner.Pump(20);
            window.UpdateLayout();
        }

        private static T Find<T>(DependencyObject root, string name) where T : DependencyObject
        {
            if (root is FrameworkElement fe && fe.FindName(name) is T named) return named;
            throw new InvalidOperationException("Missing named element " + name);
        }

        private static void ClickButton(ScheduleView view, string name)
        {
            Button button = Find<Button>(view, name);
            Assert.True(button.IsEnabled, "Button disabled: " + name);
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (Window.GetWindow(view) is Window w) PumpWindow(w);
        }

        private static ScheduleLine LineAt(DataGrid grid, int index) => (ScheduleLine)grid.Items[index];

        private static object? GetPrivateField(object instance, string name)
        {
            return instance.GetType().GetField(name, PrivateInstance)!.GetValue(instance);
        }

        private static object ChartSurfaceOf(ScheduleChart chart) => GetPrivateField(chart, "surface")!;

        private static void InvokeSurface(object surface, string name, params object?[] args)
        {
            surface.GetType().GetMethod(name, PrivateInstance)!.Invoke(surface, args);
        }

        private static void InvokeView(ScheduleView view, string name, params object?[] args)
        {
            view.GetType().GetMethod(name, PrivateInstance)!.Invoke(view, args);
        }

        private static void SetScheduleText(DataGrid grid, TextBox box, string value)
        {
            box.SetCurrentValue(TextBox.TextProperty, value);
            var args = new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, box, grid)
            {
                RoutedEvent = Keyboard.LostKeyboardFocusEvent
            };
            box.RaiseEvent(args);
            if (Window.GetWindow(grid) is Window w) PumpWindow(w);
        }

        private static void SetScheduleOption(ComboBox combo, int index)
        {
            combo.IsDropDownOpen = true;
            combo.SetCurrentValue(Selector.SelectedIndexProperty, index);
            combo.IsDropDownOpen = false;
            if (Window.GetWindow(combo) is Window w) PumpWindow(w);
        }

        private static T GetCell<T>(DataGrid grid, int index, string tag) where T : FrameworkElement
        {
            grid.ScrollIntoView(grid.Items[index]);
            if (Window.GetWindow(grid) is Window w) PumpWindow(w);
            DependencyObject container = grid.ItemContainerGenerator.ContainerFromIndex(index)
                ?? throw new InvalidOperationException("No row container at " + index);
            T? found = FindByTag<T>(container, tag);
            return found ?? throw new InvalidOperationException("Missing cell " + tag + " at row " + index);
        }

        private static T? FindByTag<T>(DependencyObject parent, string tag) where T : FrameworkElement
        {
            if (parent is T typed && Equals(typed.Tag, tag)) return typed;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                T? found = FindByTag<T>(VisualTreeHelper.GetChild(parent, i), tag);
                if (found != null) return found;
            }
            return null;
        }

        private static void WaitForExport(ScheduleView view)
        {
            var sw = Stopwatch.StartNew();
            while (view.IsExporting && sw.Elapsed.TotalSeconds < 30) StaRunner.Pump(50);
            Assert.False(view.IsExporting, "Export timed out.");
            StaRunner.Pump(40);
        }

        private static ScheduledRow NewExportRow(string name, string color, DateTime start, DateTime end, DateTime[] dates, string note = "")
        {
            var row = new ScheduleRow { Name = name, Color = color, Note = note, Days = dates.Length };
            return new ScheduledRow { Row = row, Start = start, End = end, Dates = dates };
        }

        private static void BuildExportFixture(out SchedulePlan plan, out ScheduledRow[] rows, out ScheduledRow one)
        {
            plan = new SchedulePlan { Name = "=项目 <一> & 二", Start = new DateTime(2026, 1, 29), SkipWeekends = true };
            plan.DaysOff.Add(new DateTime(2026, 1, 30));
            plan.DaysOff.Add(new DateTime(2026, 2, 3));
            plan.WorkDays.Add(new DateTime(2026, 2, 1));
            one = NewExportRow("=SUM(1,2)", "#D45533", new DateTime(2026, 1, 30), new DateTime(2026, 2, 2),
                new[] { new DateTime(2026, 1, 30), new DateTime(2026, 2, 2) }, "=HYPERLINK(\"https://example.invalid\", \"点击\")");
            ScheduledRow two = NewExportRow("+第二项", "#2255CC", new DateTime(2026, 1, 28), new DateTime(2026, 2, 4),
                new[] { new DateTime(2026, 1, 28), new DateTime(2026, 1, 31), new DateTime(2026, 2, 4) });
            two.Row.Locked = true;
            rows = new[] { one, two };
        }

        private static IEnumerable<DependencyObject> DescendantsOf(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                yield return child;
                foreach (DependencyObject descendant in DescendantsOf(child)) yield return descendant;
            }
        }

        private static byte[] ReadPixel(BitmapSource bitmap, int x, int y)
        {
            byte[] bytes = new byte[4];
            bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), bytes, 4, 0);
            return bytes;
        }

        private sealed class ChartHarness : IDisposable
        {
            private readonly Window window;
            private ModifierKeys modifiers;
            private Point position;

            public ScheduleChart Chart { get; }
            public ScrollViewer Scroll { get; }
            public FrameworkElement Surface { get; }
            public IScrollInfo Info { get; }
            public SchedulePlan Current { get; set; } = null!;
            public int Edits, Selections, Contexts, DoubleEdits, Adds;
            public int ContextRow, EditRow;
            public DateTime AddDate;
            public string? Status;
            public int[] Selected = Array.Empty<int>();
            public Point PositionValue => position;
            public ModifierKeys ModifiersValue => modifiers;

            public ChartHarness()
            {
                Chart = new ScheduleChart();
                Scroll = (ScrollViewer)Chart.Content;
                Surface = (FrameworkElement)Scroll.Content;
                Info = (IScrollInfo)Surface;
                Chart.PlanEdited += plan => { Edits++; Current = plan; Chart.SetPlan(Current, ScheduleEngine.Calculate(Current)); };
                Chart.SelectionEdited += indices => { Selections++; Selected = indices; };
                Chart.StatusMessage += value => Status = value;
                Chart.ContextRequested += value => { Contexts++; ContextRow = value; };
                Chart.EditRequested += value => { DoubleEdits++; EditRow = value; };
                Chart.AddRequested += value => { Adds++; AddDate = value; };
                window = new Window
                {
                    Width = 850,
                    Height = 500,
                    Left = -10000,
                    Top = -10000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    Opacity = 0,
                    Content = Chart
                };
            }

            public void ShowAndReset()
            {
                window.Show();
                Reset();
                Assert.True(Info.ScrollOwner == Scroll);
            }

            public void Reset()
            {
                var plan = new SchedulePlan { Name = "Test", Start = new DateTime(2026, 3, 2), SkipWeekends = true };
                for (int i = 0; i < 40; i++)
                {
                    var row = new ScheduleRow
                    {
                        Name = "Task " + i,
                        StartMode = i == 1 ? StartMode.AfterPrevious : StartMode.Fixed,
                        FixedDate = plan.Start.AddDays(i * 7),
                        Days = i == 0 ? 4 : 3,
                        Color = i % 2 == 0 ? "#4185DD" : "#CF714B"
                    };
                    if (i == 0) row.FixedDate = plan.Start;
                    plan.Rows.Add(row);
                }
                Current = plan;
                Chart.SetPlan(Current, ScheduleEngine.Calculate(Current));
                Chart.SetSelection(Array.Empty<int>());
                Selected = Array.Empty<int>();
                Info.SetVerticalOffset(0);
                Info.SetHorizontalOffset((Current.Start - (DateTime)GetPrivateField(Surface, "rangeStart")!).TotalDays * 32 - 96);
                StaRunner.Pump(50);
                window.UpdateLayout();
            }

            public object? Invoke(string name, params object?[] args)
            {
                return Surface.GetType().GetMethod(name, PrivateInstance)!.Invoke(Surface, args);
            }

            public object? Field(string name) => GetPrivateField(Surface, name);

            public void Position(double x, double y)
            {
                position = new Point(x, y);
                Invoke("PointerMove", position, modifiers);
                StaRunner.Pump(10);
            }

            public void MouseDown(MouseButton button = MouseButton.Left)
            {
                Invoke("PointerDown", position, button, 1, modifiers);
                StaRunner.Pump(10);
            }

            public void MouseUp(MouseButton button = MouseButton.Left)
            {
                Invoke("PointerUp", position, button, modifiers);
                StaRunner.Pump(10);
            }

            public void Click(double x, double y)
            {
                Position(x, y); MouseDown(); MouseUp();
            }

            public void KeyDown(byte key)
            {
                if (key == 0x11) modifiers |= ModifierKeys.Control;
                else if (key == 0x10) modifiers |= ModifierKeys.Shift;
                else Invoke("HandleKeyDown", key == 0x1B ? Key.Escape : Key.Right, modifiers);
                StaRunner.Pump(10);
            }

            public void KeyUp(byte key)
            {
                if (key == 0x11) modifiers &= ~ModifierKeys.Control;
                else if (key == 0x10) modifiers &= ~ModifierKeys.Shift;
                StaRunner.Pump(10);
            }

            public double DateX(DateTime date)
            {
                DateTime start = (DateTime)Field("rangeStart")!;
                double[] zoom = { 18, 24, 32, 42, 56, 72 };
                double dayWidth = zoom[(int)Field("zoomLevel")!];
                return 190 + (date.Date - start).TotalDays * dayWidth - Info.HorizontalOffset;
            }

            public byte[] Pixels()
            {
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(Chart.ActualWidth), (int)Math.Ceiling(Chart.ActualHeight), 96, 96, PixelFormats.Pbgra32);
                bitmap.Render(Chart);
                int stride = bitmap.PixelWidth * 4;
                byte[] result = new byte[stride * bitmap.PixelHeight];
                bitmap.CopyPixels(result, stride, 0);
                return result;
            }

            public int Difference(byte[] first, byte[] second, int x1, int x2, int y1, int y2)
            {
                int stride = (int)Math.Ceiling(Chart.ActualWidth) * 4, changed = 0;
                for (int y = y1; y < y2; y++)
                    for (int x = x1; x < x2; x++)
                    {
                        int p = y * stride + x * 4;
                        if (first[p] != second[p] || first[p + 1] != second[p + 1] || first[p + 2] != second[p + 2]) changed++;
                    }
                return changed;
            }

            public int DarkPixels(byte[] image, int x1, int x2, int y1, int y2)
            {
                int stride = (int)Math.Ceiling(Chart.ActualWidth) * 4, count = 0;
                for (int y = y1; y < y2; y++)
                    for (int x = x1; x < x2; x++)
                    {
                        int p = y * stride + x * 4;
                        if (image[p] < 130 && image[p + 1] < 130 && image[p + 2] < 130) count++;
                    }
                return count;
            }

            public void Dispose()
            {
                window.Close();
            }
        }
    }
}
