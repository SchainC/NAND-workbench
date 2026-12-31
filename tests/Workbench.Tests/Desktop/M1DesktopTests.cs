using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Workbench.Core.Contracts;
using Workbench.Core.Schedule;
using Workbench.Desktop;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Features.Bake;
using Workbench.Desktop.Features.Dppm;
using Workbench.Desktop.Features.Links;
using Workbench.Desktop.Features.Nand;
using Workbench.Desktop.Features.Overview;
using Workbench.Desktop.Features.Schedule;
using Workbench.Desktop.Features.Settings;
using Workbench.Desktop.Features.Todo;
using Workbench.Desktop.Features.Usage;
using Workbench.Desktop.Features.UsedBlocks;
using Workbench.Desktop.Shell;
using Xunit;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class M1DesktopTests
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        private sealed class TestDeps
        {
            public FakePreferencesStore Preferences { get; } = new FakePreferencesStore();
            public FakeLinkStore Store { get; } = new FakeLinkStore();
            public FakeLinkUrlValidator Validator { get; } = new FakeLinkUrlValidator();
            public FakeLinkLauncher Launcher { get; } = new FakeLinkLauncher();
            public FakeLinkLayoutPlanner Planner { get; } = new FakeLinkLayoutPlanner();
            public FakeTaskRowSync TaskSync { get; } = new FakeTaskRowSync();
            public FakeLinkDialogService Dialogs { get; } = new FakeLinkDialogService();
            public ITaskStateCoordinator TaskCoordinator { get; } = M2TestFactories.CreateRealCoordinator();

            public WorkbenchServices Services() => new WorkbenchServices(
                Preferences, Store, Validator, Launcher, Planner, TaskSync, Dialogs,
                taskCoordinator: TaskCoordinator);
        }

        private static LinksViewModel NewLinksViewModel(TestDeps deps) =>
            new LinksViewModel(deps.Store, deps.Validator, deps.Launcher, deps.Planner, deps.Dialogs, StaRunner.Dispatcher);

        private static void ResetToLight()
        {
            ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
        }

        private static void SafeCloseWindow(Window? window)
        {
            if (window == null) return;
            try { window.Close(); } catch (InvalidOperationException) { }
        }

        private static void SafeForceClose(MainWindow? window)
        {
            if (window == null) return;
            try { window.ForceClose(); } catch (InvalidOperationException) { }
        }

        private static Color BrushColor(DependencyObject element, DependencyProperty property)
        {
            var brush = Assert.IsType<SolidColorBrush>(element.GetValue(property));
            return brush.Color;
        }

        private static ResourceDictionary LoadResourceDictionary(string relativePackPath) =>
            new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Workbench.Desktop;component/" + relativePackPath, UriKind.Absolute)
            };

        private static Color ThemeBrushColor(WorkbenchTheme theme, string key)
        {
            ResourceDictionary dict = LoadResourceDictionary(theme == WorkbenchTheme.Dark ? "Resources/Theme.Dark.xaml" : "Resources/Theme.Light.xaml");
            return Assert.IsType<SolidColorBrush>(dict[key]).Color;
        }

        private static List<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
        {
            var result = new List<T>();
            void Walk(DependencyObject node)
            {
                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                {
                    DependencyObject child = VisualTreeHelper.GetChild(node, i);
                    if (child is T match) result.Add(match);
                    Walk(child);
                }
            }
            Walk(root);
            return result;
        }

        private static List<LinkRowView> LayoutRows(LinksViewModel vm) =>
            vm.LastLayout!.Columns.SelectMany(c => c.Cards).SelectMany(card => card.Rows).ToList();

        private static LinkRowView LayoutRowById(LinksViewModel vm, string id) =>
            LayoutRows(vm).First(r => string.Equals(r.Id, id, StringComparison.Ordinal));

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenThread(uint desiredAccess, bool inheritHandle, uint threadId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetThreadDescription(IntPtr hThread, out IntPtr ppszThreadDescription);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);

        private static int CountLauncherThreads()
        {
            using var process = Process.GetCurrentProcess();
            int count = 0;
            foreach (ProcessThread t in process.Threads)
            {
                IntPtr hThread = OpenThread(0x0040, false, (uint)t.Id);
                if (hThread == IntPtr.Zero) continue;
                try
                {
                    IntPtr descPtr;
                    int hr = GetThreadDescription(hThread, out descPtr);
                    string? name = descPtr != IntPtr.Zero ? Marshal.PtrToStringUni(descPtr) : null;
                    if (descPtr != IntPtr.Zero) LocalFree(descPtr);
                    if (hr >= 0 && !string.IsNullOrEmpty(name) &&
                        name.IndexOf("Launcher", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        count++;
                    }
                }
                finally
                {
                    CloseHandle(hThread);
                }
            }
            return count;
        }

        private static int CountProcessThreads() => Process.GetCurrentProcess().Threads.Count;

        [Fact]
        public void Shell_AllTenPages_ReachableByNavAndCtrlDigits_LazyKeepAliveAndTitles()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                MainWindow? win = null;
                MainWindow? win2 = null;
                try
                {
                    win = new MainWindow(deps.Services()) { NoTray = true };
                    Assert.Equal(WindowStyle.None, win.WindowStyle);
                    Assert.Equal("个人工作台", win.Title);
                    Assert.NotNull(System.Windows.Shell.WindowChrome.GetWindowChrome(win));
                    Assert.Equal(44.0, System.Windows.Shell.WindowChrome.GetWindowChrome(win)!.CaptionHeight);
                    Assert.Equal(WorkbenchPageId.Overview, win.CurrentPageId);
                    Assert.Single(win.PageCache);
                    Assert.Equal("收起导航栏 (Ctrl+B)", win.SidebarToggleButton.ToolTip);
                    Assert.False(win.IsTrayIconCreated);

                    var expected = new (WorkbenchPageId Id, Key PrimaryKey, Key? NumPadKey, string ShortcutLabel, string Label)[]
                    {
                        (WorkbenchPageId.Overview, Key.D1, Key.NumPad1, "Ctrl+1", "总览"),
                        (WorkbenchPageId.Todo, Key.D2, Key.NumPad2, "Ctrl+2", "待办"),
                        (WorkbenchPageId.Links, Key.D3, Key.NumPad3, "Ctrl+3", "常用网址"),
                        (WorkbenchPageId.Usage, Key.D4, Key.NumPad4, "Ctrl+4", "AI 用量"),
                        (WorkbenchPageId.Nand, Key.D5, Key.NumPad5, "Ctrl+5", "NAND 计时"),
                        (WorkbenchPageId.Bake, Key.D6, Key.NumPad6, "Ctrl+6", "Bake 取样"),
                        (WorkbenchPageId.UsedBlocks, Key.D7, Key.NumPad7, "Ctrl+7", "Block 清单"),
                        (WorkbenchPageId.Schedule, Key.D8, Key.NumPad8, "Ctrl+8", "项目排期"),
                        (WorkbenchPageId.Dppm, Key.D9, Key.NumPad9, "Ctrl+9", "DPPM 计算"),
                        (WorkbenchPageId.Settings, Key.OemComma, null, "Ctrl+,", "设置")
                    };

                    Assert.Equal("日常工作区", win.SidebarSectionLabelControl.Text);
                    Assert.Equal("工程工具", win.SidebarToolsLabelControl.Text);
                    Assert.Equal(
                        new[] { "Overview", "Todo", "Links", "Usage" },
                        win.SidebarDailyGroupControl.Children.OfType<RadioButton>().Select(rb => rb.Tag?.ToString()).ToArray());
                    Assert.Equal(
                        new[] { "Nand", "Bake", "UsedBlocks", "Schedule", "Dppm" },
                        win.SidebarToolsGroupControl.Children.OfType<RadioButton>().Select(rb => rb.Tag?.ToString()).ToArray());
                    Assert.Same(win.SidebarFooterPanelControl, win.GetNavButton(WorkbenchPageId.Settings).Parent);
                    Assert.Equal(
                        "Ctrl+K 快速跳转 · Ctrl+1..9/Ctrl+, 切换页面 · Ctrl+B 导航栏 · F5 刷新",
                        Assert.IsType<TextBlock>(win.FindName("StatusRightText")).Text);

                    var firstSeen = new Dictionary<WorkbenchPageId, FrameworkElement>();

                    for (int i = 0; i < expected.Length; i++)
                    {
                        var entry = expected[i];
                        Assert.True(win.TryHandleShortcut(entry.PrimaryKey, ModifierKeys.Control));
                        Assert.Equal(entry.Id, win.CurrentPageId);
                        Assert.True(win.GetNavButton(entry.Id).IsChecked == true);
                        Assert.Equal(entry.Label + " (" + entry.ShortcutLabel + ")", (string)win.GetNavButton(entry.Id).ToolTip!);
                        Assert.Equal(entry.Label, ((TextBlock)win.FindName("NavText" + entry.Id)!).Text);
                        Assert.Contains(entry.Label, win.TitleBarHintText.Text);

                        FrameworkElement view = win.ActivePageView!;
                        firstSeen[entry.Id] = view;
                        Assert.Same(view, win.PageCache[entry.Id]);
                        Assert.Same(view, win.PageHostControl.Content);

                        switch (entry.Id)
                        {
                            case WorkbenchPageId.Overview:
                                Assert.IsType<OverviewView>(view);
                                break;
                            case WorkbenchPageId.Todo:
                                Assert.IsType<TodoView>(view);
                                break;
                            case WorkbenchPageId.Bake:
                                Assert.IsType<BakeView>(view);
                                break;
                            case WorkbenchPageId.Settings:
                                Assert.IsType<SettingsView>(view);
                                break;
                            case WorkbenchPageId.Links:
                                Assert.IsType<LinksView>(view);
                                break;
                            case WorkbenchPageId.Nand:
                                Assert.IsType<NandView>(view);
                                break;
                            case WorkbenchPageId.Dppm:
                                Assert.IsType<DppmView>(view);
                                break;
                            case WorkbenchPageId.Usage:
                                Assert.IsType<UsageView>(view);
                                break;
                            case WorkbenchPageId.UsedBlocks:
                                Assert.IsType<UsedBlocksView>(view);
                                break;
                            case WorkbenchPageId.Schedule:
                                Assert.IsType<ScheduleView>(view);
                                break;
                            default:
                                var placeholder = Assert.IsType<PlaceholderPageView>(view);
                                Assert.Equal(entry.Label, placeholder.Heading);
                                break;
                        }

                        Assert.Equal(i + 1, win.PageCache.Count);
                    }

                    Assert.False(win.TryHandleShortcut(Key.D1, ModifierKeys.Control | ModifierKeys.Alt));
                    Assert.False(win.TryHandleShortcut(Key.D0, ModifierKeys.Control));
                    Assert.False(win.TryHandleShortcut(Key.NumPad0, ModifierKeys.Control));
                    Assert.Equal(WorkbenchPageId.Settings, win.CurrentPageId);

                    for (int i = expected.Length - 1; i >= 0; i--)
                    {
                        var entry = expected[i];
                        Key reverseKey = entry.NumPadKey ?? entry.PrimaryKey;
                        Assert.True(win.TryHandleShortcut(reverseKey, ModifierKeys.Control));
                        Assert.Equal(entry.Id, win.CurrentPageId);
                        Assert.Same(firstSeen[entry.Id], win.ActivePageView);
                        Assert.Same(firstSeen[entry.Id], win.PageHostControl.Content);
                    }
                    Assert.Equal(10, win.PageCache.Count);

                    win.NavigateTo(WorkbenchPageId.Overview);
                    win.GetNavButton(WorkbenchPageId.Nand).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(WorkbenchPageId.Nand, win.CurrentPageId);
                    Assert.True(win.GetNavButton(WorkbenchPageId.Nand).IsChecked == true);
                    Assert.False(win.GetNavButton(WorkbenchPageId.Overview).IsChecked == true);

                    Assert.True(win.TryHandleShortcut(Key.NumPad8, ModifierKeys.Control));
                    Assert.Equal(WorkbenchPageId.Schedule, win.CurrentPageId);
                    win.GetNavButton(WorkbenchPageId.Usage).IsChecked = true;
                    Assert.Equal(WorkbenchPageId.Usage, win.CurrentPageId);

                    win.NavigateTo(WorkbenchPageId.Links);
                    FrameworkElement linksInstance = win.ActivePageView!;
                    win.NavigateTo(WorkbenchPageId.Overview);
                    win.NavigateTo(WorkbenchPageId.Links);
                    Assert.Same(linksInstance, win.ActivePageView);

                    Assert.Equal(Visibility.Collapsed, win.NavTodoBadgeControl.Visibility);
                    win.SetTodoBadgeCount(7);
                    Assert.Equal(Visibility.Visible, win.NavTodoBadgeControl.Visibility);
                    Assert.Equal("7", win.NavTodoBadgeTextControl.Text);
                    win.SetTodoBadgeCount(120);
                    Assert.Equal("99+", win.NavTodoBadgeTextControl.Text);
                    win.SetTodoBadgeCount(0);
                    Assert.Equal(Visibility.Collapsed, win.NavTodoBadgeControl.Visibility);

                    win2 = new MainWindow(new TestDeps().Services()) { NoTray = true };
                    var factoryCounts = new Dictionary<WorkbenchPageId, int>();
                    win2.PageFactory = id =>
                    {
                        factoryCounts.TryGetValue(id, out int c);
                        factoryCounts[id] = c + 1;
                        return new PlaceholderPageView(id, "自定义 " + id, "自定义页面");
                    };
                    foreach (var entry in expected.Skip(1))
                    {
                        win2.NavigateTo(entry.Id);
                        win2.NavigateTo(entry.Id);
                    }
                    Assert.Equal(10, win2.PageCache.Count);
                    foreach (var id in factoryCounts.Keys)
                    {
                        Assert.Equal(1, factoryCounts[id]);
                    }
                }
                finally
                {
                    SafeForceClose(win);
                    SafeForceClose(win2);
                }
            });
        }

        [Fact]
        public void Shell_Schedule_FlushOnNavigateAwayAndClose_AndThemeSwitchZeroSwapZeroReset()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                string tempDir = StaRunner.NewTempStateDir();
                var scheduleStore = new ScheduleStore(tempDir);
                scheduleStore.SaveDraft(ScheduleDocument.Example(DateTime.Today));
                var deps = new TestDeps();
                var services = new WorkbenchServices(
                    deps.Preferences, deps.Store, deps.Validator, deps.Launcher, deps.Planner, deps.TaskSync, deps.Dialogs,
                    taskCoordinator: deps.TaskCoordinator,
                    scheduleStore: scheduleStore);

                MainWindow? win = null;
                try
                {
                    win = new MainWindow(services) { NoTray = true, ConfirmCloseOnExit = false };
                    win.Show();
                    StaRunner.PumpLayout();
                    Assert.False(win.PageCache.ContainsKey(WorkbenchPageId.Schedule));

                    Assert.True(win.TryHandleShortcut(Key.D8, ModifierKeys.Control));
                    var schedule = Assert.IsType<ScheduleView>(win.ActivePageView);
                    Assert.Same(scheduleStore, schedule.Store);
                    Assert.True(schedule.Lines.Count > 0);
                    StaRunner.PumpLayout();

                    TextBox nameBox = Assert.IsType<TextBox>(schedule.FindName("ScheduleName"));
                    void FocusNameBox()
                    {
                        nameBox.Focus();
                        Keyboard.Focus(nameBox);
                        if (!ReferenceEquals(Keyboard.FocusedElement, nameBox))
                        {
                            nameBox.RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, 0, null, nameBox)
                            {
                                RoutedEvent = Keyboard.GotKeyboardFocusEvent
                            });
                        }
                    }

                    // Flush on navigate-away
                    FocusNameBox();
                    nameBox.Text = "切页前自动提交";
                    win.NavigateTo(WorkbenchPageId.Overview);
                    Assert.Equal("切页前自动提交", scheduleStore.Read(scheduleStore.Draft).Name);
                    Assert.Same(schedule, win.PageCache[WorkbenchPageId.Schedule]);

                    // Keep-alive + theme switch zero ItemsSource swap and zero resets
                    object? scheduleSrcBefore = schedule.ScheduleGridControl.ItemsSource;
                    int resetCount = 0;
                    NotifyCollectionChangedEventHandler onReset = (_, e) =>
                    {
                        if (e.Action == NotifyCollectionChangedAction.Reset) resetCount++;
                    };
                    schedule.Lines.CollectionChanged += onReset;
                    ((INotifyCollectionChanged)schedule.ScheduleGridControl.Items).CollectionChanged += onReset;
                    try
                    {
                        win.ApplyTheme(WorkbenchTheme.Dark, persist: false);
                        StaRunner.PumpLayout();
                        win.ApplyTheme(WorkbenchTheme.Light, persist: false);
                        StaRunner.PumpLayout();
                        Assert.Same(scheduleSrcBefore, schedule.ScheduleGridControl.ItemsSource);
                        Assert.Equal(0, resetCount);
                    }
                    finally
                    {
                        schedule.Lines.CollectionChanged -= onReset;
                        ((INotifyCollectionChanged)schedule.ScheduleGridControl.Items).CollectionChanged -= onReset;
                    }

                    // Flush on OnClosing even before close confirmation / cancel
                    win.NavigateTo(WorkbenchPageId.Schedule);
                    StaRunner.PumpLayout();
                    win.ConfirmCloseOnExit = true;
                    win.CloseConfirmChooser = _ => DialogCloseChoice.Cancel;
                    FocusNameBox();
                    nameBox.Text = "关闭确认前自动提交";
                    SafeCloseWindow(win);
                    Assert.Equal("关闭确认前自动提交", scheduleStore.Read(scheduleStore.Draft).Name);

                    // Flush on ForceClose
                    FocusNameBox();
                    nameBox.Text = "强制退出前自动提交";
                    win.ForceClose();
                    win = null;
                    Assert.Equal("强制退出前自动提交", scheduleStore.Read(scheduleStore.Draft).Name);
                    Assert.True(schedule.IsDisposed);
                }
                finally
                {
                    SafeForceClose(win);
                    ResetToLight();
                    try
                    {
                        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
                    }
                    catch { }
                }
            });
        }

        [Fact]
        public void Shell_CtrlB_TogglesSidebarAndPersistsAcrossWindows()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var prefs = new FakePreferencesStore(new UserPreferences { Theme = WorkbenchTheme.Light, SidebarCollapsed = false });
                var deps1 = new TestDeps();
                var services1 = new WorkbenchServices(prefs, deps1.Store, deps1.Validator, deps1.Launcher, deps1.Planner, deps1.TaskSync, deps1.Dialogs);

                MainWindow? win = null;
                MainWindow? win2 = null;
                MainWindow? win3 = null;
                try
                {
                    win = new MainWindow(services1) { NoTray = true };
                    Assert.False(win.SidebarCollapsed);
                    Assert.Equal(172.0, win.SidebarWidth);
                    Assert.Equal("收起导航栏 (Ctrl+B)", win.SidebarToggleButton.ToolTip);
                    Assert.Equal(Visibility.Visible, win.SidebarNavPanelControl.Visibility);

                    Assert.True(win.TryHandleShortcut(Key.B, ModifierKeys.Control));
                    Assert.True(win.SidebarCollapsed);
                    Assert.Equal(0.0, win.SidebarWidth);
                    Assert.Equal(Visibility.Collapsed, win.SidebarNavPanelControl.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.SidebarToolsGroupControl.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.SidebarFooterPanelControl.Visibility);
                    Assert.Equal("展开导航栏 (Ctrl+B)", win.SidebarToggleButton.ToolTip);
                    Assert.True(prefs.Load().SidebarCollapsed);

                    var deps2 = new TestDeps();
                    win2 = new MainWindow(new WorkbenchServices(prefs, deps2.Store, deps2.Validator, deps2.Launcher, deps2.Planner, deps2.TaskSync, deps2.Dialogs)) { NoTray = true };
                    Assert.True(win2.SidebarCollapsed);
                    Assert.Equal(0.0, win2.SidebarWidth);
                    Assert.Equal(Visibility.Collapsed, win2.SidebarNavPanelControl.Visibility);
                    Assert.Equal(Visibility.Collapsed, win2.SidebarToolsGroupControl.Visibility);
                    Assert.Equal("展开导航栏 (Ctrl+B)", win2.SidebarToggleButton.ToolTip);

                    win2.SidebarToggleButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.False(win2.SidebarCollapsed);
                    Assert.Equal(172.0, win2.SidebarWidth);
                    Assert.Equal(Visibility.Visible, win2.SidebarNavPanelControl.Visibility);
                    Assert.Equal(Visibility.Visible, win2.SidebarToolsGroupControl.Visibility);
                    Assert.False(prefs.Load().SidebarCollapsed);

                    win2.SidebarToggleButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.True(prefs.Load().SidebarCollapsed);
                    var deps3 = new TestDeps();
                    win3 = new MainWindow(new WorkbenchServices(prefs, deps3.Store, deps3.Validator, deps3.Launcher, deps3.Planner, deps3.TaskSync, deps3.Dialogs)) { NoTray = true };
                    Assert.True(win3.SidebarCollapsed);

                    Assert.False(win.TryHandleShortcut(Key.B, ModifierKeys.Control | ModifierKeys.Shift));
                    Assert.True(win.TryHandleShortcut(Key.B, ModifierKeys.Control));
                    Assert.False(win.SidebarCollapsed);
                }
                finally
                {
                    SafeForceClose(win);
                    SafeForceClose(win2);
                    SafeForceClose(win3);
                }
            });
        }

        [Fact]
        public void Shell_F5_AndDualTableIncrementalSync()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                MainWindow? win = null;
                try
                {
                    DateTimeOffset seedNow = DateTimeOffset.Now;
                    var nandTasks = new List<TaskModel>();
                    for (int i = 0; i < 3; i++)
                    {
                        nandTasks.Add(deps.TaskCoordinator.CreateTask(
                            "NAND种子任务" + i, seedNow.AddHours(20 + i), TaskKind.NandEta,
                            binding: new TaskBindingModel { Die = "D" + i }, now: seedNow));
                    }
                    for (int i = 0; i < 2; i++)
                    {
                        deps.TaskCoordinator.CreateTask(
                            "个人种子任务" + i, seedNow.AddHours(22 + i), TaskKind.Manual, now: seedNow);
                    }

                    var sample = new TaskGridPageView(deps.TaskSync, WorkbenchPageId.Overview);
                    sample.MutateSampleTick();
                    Assert.Contains(sample.PrimaryRows, r => r.Id == "sample-extra-1");

                    win = new MainWindow(deps.Services()) { NoTray = true };
                    var ov = Assert.IsType<OverviewView>(win.ActivePageView);
                    Assert.IsType<BatchObservableCollection<TaskRowItem>>(ov.PrimaryGrid.ItemsSource);
                    Assert.Same(ov.PrimaryRows, ov.PrimaryGrid.ItemsSource);
                    Assert.Same(ov.SecondaryRows, ov.SecondaryGrid.ItemsSource);
                    Assert.True(ov.PrimaryRows.Count > 0);
                    Assert.True(ov.SecondaryRows.Count > 0);

                    TaskRowItem extraRow = ov.PrimaryRows.First(r => r.Id == nandTasks[0].Id);
                    TaskModel nandToEdit = nandTasks[0].Clone();
                    nandToEdit.Title = "手动改标题-F5验证";
                    deps.TaskCoordinator.UpdateTask(nandToEdit);

                    var primaryActions = new List<NotifyCollectionChangedAction>();
                    var secondaryActions = new List<NotifyCollectionChangedAction>();
                    NotifyCollectionChangedEventHandler onPrimary = (_, e) => primaryActions.Add(e.Action);
                    NotifyCollectionChangedEventHandler onSecondary = (_, e) => secondaryActions.Add(e.Action);
                    ov.PrimaryRows.CollectionChanged += onPrimary;
                    ov.SecondaryRows.CollectionChanged += onSecondary;

                    int refreshBefore = win.RefreshCount;
                    try
                    {
                        Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                        Assert.Equal(refreshBefore + 1, win.RefreshCount);
                        Assert.Same(ov.PrimaryRows, ov.PrimaryGrid.ItemsSource);
                        Assert.Same(ov.SecondaryRows, ov.SecondaryGrid.ItemsSource);
                        Assert.Same(extraRow, ov.PrimaryRows.First(r => r.Id == nandTasks[0].Id));
                        Assert.Equal("手动改标题-F5验证", extraRow.Title);
                        Assert.Equal(TaskRowSyncMode.Incremental, ov.LastSyncResult!.Mode);
                        Assert.True(ov.LastSyncResult.UpdatedItemCount >= 1);
                        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, primaryActions);
                        Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, secondaryActions);
                        Assert.Equal(0, deps.TaskSync.ReplaceAllCalls);

                        primaryActions.Clear();
                        secondaryActions.Clear();
                        Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                        Assert.Equal(TaskRowSyncMode.NoOp, ov.LastSyncResult!.Mode);
                        Assert.Empty(primaryActions);
                        Assert.Empty(secondaryActions);
                        Assert.Equal(0, deps.TaskSync.ReplaceAllCalls);
                    }
                    finally
                    {
                        ov.PrimaryRows.CollectionChanged -= onPrimary;
                        ov.SecondaryRows.CollectionChanged -= onSecondary;
                    }

                    Assert.True(win.TryHandleShortcut(Key.D2, ModifierKeys.Control));
                    Assert.Equal(WorkbenchPageId.Todo, win.CurrentPageId);
                    var todo = Assert.IsType<TodoView>(win.ActivePageView);
                    Assert.Equal(deps.TaskCoordinator.State.Tasks.Count(t => t.Archived != true), todo.PrimaryRows.Count);
                    Assert.IsType<BatchObservableCollection<TaskRowItem>>(todo.PrimaryGrid.ItemsSource);
                    Assert.Same(todo.PrimaryRows, todo.PrimaryGrid.ItemsSource);

                    TaskRowItem todoFirstBefore = todo.PrimaryRows[0];
                    string todoEditId = todoFirstBefore.Id;
                    TaskModel todoTarget = deps.TaskCoordinator.State.Tasks.First(t => t.Id == todoEditId).Clone();
                    todoTarget.Title = "Todo-F5增量标题";
                    deps.TaskCoordinator.UpdateTask(todoTarget);
                    int todoRefreshBefore = todo.RefreshCount;
                    Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                    Assert.Equal(todoRefreshBefore + 1, todo.RefreshCount);
                    Assert.Same(todoFirstBefore, todo.PrimaryRows.First(r => r.Id == todoEditId));
                    Assert.Equal("Todo-F5增量标题", todo.PrimaryRows.First(r => r.Id == todoEditId).Title);
                    Assert.Equal(TaskRowSyncMode.Incremental, todo.LastSyncResult!.Mode);

                    Assert.True(win.TryHandleShortcut(Key.D3, ModifierKeys.Control));
                    var linksView = Assert.IsType<LinksView>(win.ActivePageView);
                    deps.Store.Upsert(new LinkItem { Name = "F5新增链接", Url = "https://f5-added.example.com", Group = LinkItem.DefaultGroup });
                    Assert.DoesNotContain(linksView.ViewModel.Items, i => i.Name == "F5新增链接");
                    int beforeLinksRefresh = win.RefreshCount;
                    Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                    Assert.Equal(beforeLinksRefresh + 1, win.RefreshCount);
                    Assert.Contains(linksView.ViewModel.Items, i => i.Name == "F5新增链接");

                    Assert.True(win.TryHandleShortcut(Key.D7, ModifierKeys.Control));
                    var ub = Assert.IsType<UsedBlocksView>(win.ActivePageView);
                    int beforeUbRefresh = win.RefreshCount;
                    Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                    Assert.Equal(beforeUbRefresh + 1, win.RefreshCount);

                    string stillHere = todo.PrimaryRows[0].Title!;
                    Assert.Equal("Todo-F5增量标题", todo.PrimaryRows.First(r => r.Id == todoEditId).Title);
                    Assert.False(win.TryHandleShortcut(Key.F5, ModifierKeys.Control));
                    Assert.Equal(stillHere, todo.PrimaryRows[0].Title);
                }
                finally
                {
                    SafeForceClose(win);
                }
            });
        }

        [Fact]
        public void Theme_AtomicSwap_LightDarkLight_ZeroItemsSourceReset_LiveColorsOnWindowContextMenuAndDialog()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                Assert.Equal(1, App.ThemeSlotIndex);
                Assert.NotNull(typeof(App).GetMethod("ApplyTheme", new[] { typeof(WorkbenchTheme) }));
                var deps = new TestDeps();
                MainWindow? win = null;
                DialogLinkWindow? dlg = null;
                DialogLinkRenameWindow? renameDlg = null;
                DialogCloseConfirmWindow? closeDlg = null;
                try
                {
                    win = new MainWindow(deps.Services()) { NoTray = true };
                    win.ApplyTheme(WorkbenchTheme.Light, persist: false);
                    win.Show();
                    StaRunner.PumpLayout();

                    var ov = Assert.IsType<OverviewView>(win.PageCache[WorkbenchPageId.Overview]);
                    win.NavigateTo(WorkbenchPageId.Links);
                    var lv = Assert.IsType<LinksView>(win.ActivePageView);
                    StaRunner.PumpLayout();

                    dlg = new DialogLinkWindow(deps.Store, deps.Validator);
                    dlg.Show();
                    renameDlg = new DialogLinkRenameWindow("研发工具");
                    closeDlg = new DialogCloseConfirmWindow();
                    StaRunner.PumpLayout();

                    LinkRowView row = LayoutRowById(lv.ViewModel, "l-dev-1");
                    lv.OpenContextMenuForRow(row);
                    StaRunner.Pump(30);
                    Assert.True(lv.SharedMenu.IsOpen);

                    var merged = win.Resources.MergedDictionaries;
                    int mergedCountBefore = merged.Count;
                    ResourceDictionary slot0Before = merged[0];
                    ResourceDictionary slot1Before = merged[App.ThemeSlotIndex];

                    object primaryItemsSource = ov.PrimaryGrid.ItemsSource!;
                    object secondaryItemsSource = ov.SecondaryGrid.ItemsSource!;
                    object linksItemsSource = lv.ColumnsHost.ItemsSource!;
                    BatchObservableCollection<TaskRowItem> primaryRows = ov.PrimaryRows;
                    BatchObservableCollection<TaskRowItem> secondaryRows = ov.SecondaryRows;

                    int collectionChanges = 0;
                    int resetEvents = 0;
                    NotifyCollectionChangedEventHandler onCollection = (_, e) =>
                    {
                        collectionChanges++;
                        if (e.Action == NotifyCollectionChangedAction.Reset) resetEvents++;
                    };
                    primaryRows.CollectionChanged += onCollection;
                    secondaryRows.CollectionChanged += onCollection;
                    ((INotifyCollectionChanged)ov.PrimaryGrid.Items).CollectionChanged += onCollection;
                    ((INotifyCollectionChanged)ov.SecondaryGrid.Items).CollectionChanged += onCollection;
                    ((INotifyCollectionChanged)lv.ColumnsHost.Items).CollectionChanged += onCollection;

                    int itemContainerChanges = 0;
                    System.Windows.Controls.Primitives.ItemsChangedEventHandler onItemsChanged = (_, _) => itemContainerChanges++;
                    ov.PrimaryGrid.ItemContainerGenerator.ItemsChanged += onItemsChanged;
                    ov.SecondaryGrid.ItemContainerGenerator.ItemsChanged += onItemsChanged;
                    lv.ColumnsHost.ItemContainerGenerator.ItemsChanged += onItemsChanged;

                    DependencyObject? linksContainer0 = lv.ColumnsHost.ItemContainerGenerator.ContainerFromIndex(0);
                    Assert.NotNull(linksContainer0);

                    Color lightCanvas = ThemeBrushColor(WorkbenchTheme.Light, "Brush.Canvas");
                    Color darkCanvas = ThemeBrushColor(WorkbenchTheme.Dark, "Brush.Canvas");
                    Color lightSurface = ThemeBrushColor(WorkbenchTheme.Light, "Brush.Surface");
                    Color darkSurface = ThemeBrushColor(WorkbenchTheme.Dark, "Brush.Surface");
                    Assert.NotEqual(lightCanvas, darkCanvas);

                    try
                    {
                        Assert.Equal(lightCanvas, BrushColor(win.RootLayoutBorder, Border.BackgroundProperty));
                        Assert.Equal(lightCanvas, BrushColor(win, Control.BackgroundProperty));
                        Assert.Equal(lightSurface, BrushColor(lv.SharedMenu, Control.BackgroundProperty));
                        Assert.Equal(lightSurface, BrushColor(dlg.DialogPanel, Border.BackgroundProperty));

                        win.ApplyTheme(WorkbenchTheme.Dark);
                        StaRunner.PumpLayout();

                        Assert.Equal(WorkbenchTheme.Dark, win.CurrentTheme);
                        Assert.Equal(WorkbenchTheme.Dark, deps.Preferences.Load().Theme);
                        Assert.Equal(mergedCountBefore, merged.Count);
                        Assert.Same(slot0Before, merged[0]);
                        Assert.NotSame(slot1Before, merged[App.ThemeSlotIndex]);

                        Assert.Equal(darkCanvas, BrushColor(win.RootLayoutBorder, Border.BackgroundProperty));
                        Assert.Equal(darkCanvas, BrushColor(win, Control.BackgroundProperty));
                        Assert.Equal(darkSurface, BrushColor(lv.SharedMenu, Control.BackgroundProperty));
                        Assert.Equal(darkSurface, BrushColor(dlg.DialogPanel, Border.BackgroundProperty));
                        Assert.Equal(darkSurface, BrushColor(renameDlg.DialogPanel, Border.BackgroundProperty));
                        Assert.Equal(darkSurface, BrushColor(closeDlg.DialogPanel, Border.BackgroundProperty));
                        Assert.Equal("浅色主题", win.ThemeToggleButton.Content);
                        Assert.True(lv.SharedMenu.IsOpen);

                        win.ThemeToggleButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        StaRunner.PumpLayout();

                        Assert.Equal(WorkbenchTheme.Light, win.CurrentTheme);
                        Assert.Equal(WorkbenchTheme.Light, deps.Preferences.Load().Theme);
                        Assert.Equal(mergedCountBefore, merged.Count);
                        Assert.Same(slot0Before, merged[0]);
                        Assert.Equal(lightCanvas, BrushColor(win.RootLayoutBorder, Border.BackgroundProperty));
                        Assert.Equal(lightCanvas, BrushColor(win, Control.BackgroundProperty));
                        Assert.Equal(lightSurface, BrushColor(lv.SharedMenu, Control.BackgroundProperty));
                        Assert.Equal(lightSurface, BrushColor(dlg.DialogPanel, Border.BackgroundProperty));
                        Assert.Equal(lightSurface, BrushColor(renameDlg.DialogPanel, Border.BackgroundProperty));
                        Assert.Equal(lightSurface, BrushColor(closeDlg.DialogPanel, Border.BackgroundProperty));
                        Assert.Equal("深色主题", win.ThemeToggleButton.Content);

                        Assert.Equal(0, collectionChanges);
                        Assert.Equal(0, resetEvents);
                        Assert.Equal(0, itemContainerChanges);
                        Assert.Same(primaryItemsSource, ov.PrimaryGrid.ItemsSource);
                        Assert.Same(secondaryItemsSource, ov.SecondaryGrid.ItemsSource);
                        Assert.Same(linksItemsSource, lv.ColumnsHost.ItemsSource);
                        Assert.Same(linksContainer0, lv.ColumnsHost.ItemContainerGenerator.ContainerFromIndex(0));
                    }
                    finally
                    {
                        primaryRows.CollectionChanged -= onCollection;
                        secondaryRows.CollectionChanged -= onCollection;
                        ((INotifyCollectionChanged)ov.PrimaryGrid.Items).CollectionChanged -= onCollection;
                        ((INotifyCollectionChanged)ov.SecondaryGrid.Items).CollectionChanged -= onCollection;
                        ((INotifyCollectionChanged)lv.ColumnsHost.Items).CollectionChanged -= onCollection;
                        ov.PrimaryGrid.ItemContainerGenerator.ItemsChanged -= onItemsChanged;
                        ov.SecondaryGrid.ItemContainerGenerator.ItemsChanged -= onItemsChanged;
                        lv.ColumnsHost.ItemContainerGenerator.ItemsChanged -= onItemsChanged;
                        lv.ViewModel.InvalidateContextMenu();
                    }
                }
                finally
                {
                    SafeCloseWindow(closeDlg);
                    SafeCloseWindow(renameDlg);
                    SafeCloseWindow(dlg);
                    SafeForceClose(win);
                    ResetToLight();
                }
            });
        }

        [Fact]
        public void Links_DataTemplateRendersCardsRowsHoverSwapAndActionButtons()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                LinksView? view = null;
                Window? host = null;
                try
                {
                    var vm = NewLinksViewModel(deps);
                    string? copied = null;
                    vm.ClipboardWriter = s => copied = s;
                    view = new LinksView(vm);
                    host = new Window { Width = 1200, Height = 800, Content = view, WindowStyle = WindowStyle.None };
                    host.Show();
                    StaRunner.Pump(50);
                    view.ColumnsHost.UpdateLayout();
                    StaRunner.PumpLayout();

                    Assert.Equal(2, vm.LastLayout!.GroupCount);

                    List<Border> rowBorders = FindVisualChildren<Border>(view.ColumnsHost)
                        .Where(b => b.Name == "LinkRowCard")
                        .ToList();
                    Assert.Equal(vm.LastLayout.ShownCount, rowBorders.Count);
                    Assert.Equal(6, rowBorders.Count);

                    Border devRowBorder = rowBorders.First(b => ((LinkRowView)b.DataContext).Id == "l-dev-1");
                    Assert.Equal("CI 构建看板", ((LinkRowView)devRowBorder.DataContext).Name);
                    Assert.Contains(FindVisualChildren<TextBlock>(devRowBorder), tb => tb.Text == "CI" || tb.Text == ((LinkRowView)devRowBorder.DataContext).Monogram);
                    Assert.Contains(FindVisualChildren<TextBlock>(devRowBorder), tb => tb.Text == "ci.example.com/pipelines");
                    Assert.Contains(FindVisualChildren<TextBlock>(devRowBorder), tb => tb.Text == "备注" && tb.Visibility == Visibility.Visible);
                    Border defaultRowBorder = rowBorders.First(b => ((LinkRowView)b.DataContext).Id == "l-default-2");
                    Assert.DoesNotContain(FindVisualChildren<TextBlock>(defaultRowBorder), tb => tb.Text == "备注" && tb.Visibility == Visibility.Visible);

                    Border hostPill = Assert.Single(FindVisualChildren<Border>(devRowBorder), b => b.Name == "HostPill");
                    StackPanel opsPanel = Assert.Single(FindVisualChildren<StackPanel>(devRowBorder), p => p.Name == "OpsPanel");
                    Assert.Equal(Visibility.Visible, hostPill.Visibility);
                    Assert.Equal(Visibility.Collapsed, opsPanel.Visibility);

                    var rowVm = (LinkRowView)devRowBorder.DataContext;
                    rowVm.IsContextMenuActive = true;
                    StaRunner.PumpLayout();
                    Assert.Equal(Visibility.Collapsed, hostPill.Visibility);
                    Assert.Equal(Visibility.Visible, opsPanel.Visibility);

                    rowVm.IsContextMenuActive = false;
                    StaRunner.PumpLayout();
                    Assert.Equal(Visibility.Visible, hostPill.Visibility);
                    Assert.Equal(Visibility.Collapsed, opsPanel.Visibility);

                    Button copyBtn = FindVisualChildren<Button>(devRowBorder).Single(b => Equals(b.Tag, "Copy"));
                    Button openBtn = FindVisualChildren<Button>(devRowBorder).Single(b => Equals(b.Tag, "Open"));
                    copyBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal("https://ci.example.com/pipelines", copied);
                    openBtn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(1, deps.Launcher.EnqueueCalls);
                    Assert.Equal("https://ci.example.com/pipelines", deps.Launcher.LastEnqueuedUrl);

                    List<Button> renameButtons = FindVisualChildren<Button>(view.ColumnsHost).Where(b => Equals(b.Tag, "RenameGroup")).ToList();
                    Assert.Equal(2, renameButtons.Count);
                    Button defaultRename = renameButtons.Single(b => ((LinkGroupCardView)b.DataContext).GroupName == LinkItem.DefaultGroup);
                    Button devRename = renameButtons.Single(b => ((LinkGroupCardView)b.DataContext).GroupName == "研发工具");
                    Assert.Equal(Visibility.Collapsed, defaultRename.Visibility);
                    Assert.False(((LinkGroupCardView)defaultRename.DataContext).CanRename);
                    Assert.Equal(Visibility.Visible, devRename.Visibility);
                    Assert.True(((LinkGroupCardView)devRename.DataContext).CanRename);

                    deps.Dialogs.NextRenameResult = "平台工程";
                    devRename.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(1, deps.Dialogs.RenameCalls);
                    Assert.Equal("研发工具", deps.Dialogs.LastOldGroupName);
                    Assert.Equal(1, deps.Store.RenameCalls);
                    Assert.Contains("平台工程", deps.Store.GetGroupNames(null));
                    Assert.DoesNotContain("研发工具", deps.Store.GetGroupNames(null));

                    object? columnsBefore = vm.ColumnsItemsSource;
                    vm.UpdateViewportWidth(500);
                    Assert.Equal(1, vm.LastAvailableColumns);
                    Assert.Equal(1, vm.ActualColumns);
                    object? oneColSource = vm.ColumnsItemsSource;
                    Assert.NotSame(columnsBefore, oneColSource);

                    vm.UpdateViewportWidth(700);
                    Assert.Equal(2, vm.LastAvailableColumns);
                    Assert.Equal(2, vm.ActualColumns);
                    object? twoColSource = vm.ColumnsItemsSource;

                    vm.UpdateViewportWidth(750);
                    Assert.Equal(2, vm.LastAvailableColumns);
                    Assert.Same(twoColSource, vm.ColumnsItemsSource);

                    vm.UpdateViewportWidth(1200);
                    Assert.Equal(3, vm.LastAvailableColumns);
                    Assert.Equal(2, vm.ActualColumns);
                }
                finally
                {
                    SafeCloseWindow(host);
                    view?.Dispose();
                }
            });
        }

        [Fact]
        public void Links_SearchDebounce120ms_FlushBeforeActions_Toggleable()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                LinksView? view = null;
                try
                {
                    var vm = NewLinksViewModel(deps);
                    view = new LinksView(vm);
                    Assert.Equal(TimeSpan.FromMilliseconds(120), vm.SearchDebounceTimer.Interval);
                    Assert.Equal(TimeSpan.FromMilliseconds(50), vm.LaunchTimer.Interval);
                    Assert.True(vm.SearchDebounceEnabled);

                    TextBox searchBox = view.SearchBox;
                    Assert.Equal(Visibility.Visible, ((TextBlock)view.FindName("LinksSearchPlaceholder")!).Visibility);
                    searchBox.Text = "CI";
                    Assert.True(vm.SearchDebouncePending);
                    Assert.False(vm.LastLayout!.IsFiltered);
                    Assert.Equal(Visibility.Collapsed, ((TextBlock)view.FindName("LinksSearchPlaceholder")!).Visibility);
                    Assert.Equal(Visibility.Visible, ((Button)view.FindName("LinksSearchClear")!).Visibility);

                    long genBeforeFlush = vm.LayoutGeneration;
                    vm.FlushSearch();
                    Assert.False(vm.SearchDebouncePending);
                    Assert.True(vm.LastLayout!.IsFiltered);
                    Assert.True(vm.LayoutGeneration > genBeforeFlush);
                    Assert.Contains("l-dev-1", vm.VisibleRowIds);
                    Assert.DoesNotContain("l-default-2", vm.VisibleRowIds);
                    long genAfterFlush = vm.LayoutGeneration;
                    StaRunner.Pump(180);
                    Assert.Equal(genAfterFlush, vm.LayoutGeneration);

                    view.SearchBox.Text = "github";
                    Assert.True(vm.SearchDebouncePending);
                    StaRunner.Pump(260);
                    Assert.False(vm.SearchDebouncePending);
                    Assert.True(vm.LastLayout!.IsFiltered);
                    Assert.Contains("l-default-2", vm.VisibleRowIds);
                    Assert.DoesNotContain("l-dev-1", vm.VisibleRowIds);

                    vm.SearchDebounceEnabled = false;
                    Assert.False(vm.SearchDebounceEnabled);
                    view.SearchBox.Text = "制品库";
                    Assert.False(vm.SearchDebouncePending);
                    Assert.False(vm.SearchDebounceTimer.IsEnabled);
                    Assert.True(vm.LastLayout!.IsFiltered);
                    Assert.Contains("l-dev-3", vm.VisibleRowIds);

                    vm.SearchDebounceEnabled = true;
                    Assert.True(vm.SearchDebounceEnabled);
                    view.SearchBox.Text = "研发工具";
                    Assert.True(vm.SearchDebouncePending);
                    Assert.True(vm.LastLayout!.IsFiltered);
                    Assert.Contains("l-dev-3", vm.VisibleRowIds);
                    vm.FlushSearch();
                    Assert.False(vm.SearchDebouncePending);
                    Assert.True(vm.LastLayout!.IsFiltered);

                    vm.SetSearchImmediate(string.Empty);
                    Assert.Equal(string.Empty, vm.SearchText);
                    Assert.False(vm.LastLayout!.IsFiltered);

                    deps.Dialogs.NextAddEditResult = null;
                    vm.OnSearchTextChanged("CI");
                    Assert.True(vm.SearchDebouncePending);
                    int addEditBefore = deps.Dialogs.AddEditCalls;
                    vm.EditLink("l-dev-1");
                    Assert.False(vm.SearchDebouncePending);
                    Assert.True(vm.LastLayout!.IsFiltered);
                    Assert.Equal(addEditBefore + 1, deps.Dialogs.AddEditCalls);
                    Assert.Equal("l-dev-1", deps.Dialogs.LastExistingItem!.Id);

                    vm.OnSearchTextChanged("docs");
                    Assert.True(vm.SearchDebouncePending);
                    int addBefore = deps.Dialogs.AddEditCalls;
                    vm.AddLink();
                    Assert.False(vm.SearchDebouncePending);
                    Assert.True(vm.LastLayout!.IsFiltered);
                    Assert.Equal(addBefore + 1, deps.Dialogs.AddEditCalls);
                    Assert.Null(deps.Dialogs.LastExistingItem);

                    vm.OnSearchTextChanged("issues");
                    Assert.True(vm.SearchDebouncePending);
                    vm.ConfirmDeleteOverride = _ => true;
                    int deleteBefore = deps.Store.DeleteCalls;
                    try
                    {
                        Assert.True(vm.DeleteLink("l-dev-2"));
                    }
                    finally
                    {
                        vm.ConfirmDeleteOverride = null;
                    }
                    Assert.False(vm.SearchDebouncePending);
                    Assert.Equal(deleteBefore + 1, deps.Store.DeleteCalls);
                    Assert.Null(vm.FindById("l-dev-2"));

                    view.SearchBox.Text = "github";
                    Assert.True(vm.SearchDebouncePending);
                    var cmArgs = (ContextMenuEventArgs)Activator.CreateInstance(
                        typeof(ContextMenuEventArgs),
                        BindingFlags.Instance | BindingFlags.NonPublic,
                        binder: null,
                        args: new object[] { view.ColumnsHost, false },
                        culture: null)!;
                    cmArgs.RoutedEvent = ContextMenu.ContextMenuOpeningEvent;
                    view.ColumnsHost.RaiseEvent(cmArgs);
                    Assert.False(vm.SearchDebouncePending);
                    Assert.True(vm.LastLayout!.IsFiltered);
                    Assert.True(cmArgs.Handled);
                    Assert.False(view.SharedMenu.IsOpen);

                    view.SearchBox.Text = "docs";
                    Assert.True(vm.SearchDebouncePending);
                    ((Button)view.FindName("LinksSearchClear")!).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(string.Empty, vm.SearchText);
                    Assert.False(vm.SearchDebouncePending);
                    Assert.False(vm.LastLayout!.IsFiltered);

                    vm.OnSearchTextChanged("制品库");
                    Assert.True(vm.SearchDebouncePending);
                    LinkRowView ciRow = LayoutRowById(vm, "l-dev-3");
                    view.OpenContextMenuForRow(ciRow);
                    Assert.False(vm.SearchDebouncePending);
                    Assert.True(view.SharedMenu.IsOpen);
                    view.ViewModel.InvalidateContextMenu();
                }
                finally
                {
                    view?.Dispose();
                }
            });
        }

        [Fact]
        public void Links_NoMatchAndEmptyCardsAndResetButtons()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                LinksView? view = null;
                LinksView? view2 = null;
                try
                {
                    var vm = NewLinksViewModel(deps);
                    view = new LinksView(vm);
                    var noMatchCard = (Border)view.FindName("LinksNoMatchCard")!;
                    var emptyCard = (Border)view.FindName("LinksEmptyCard")!;
                    Assert.Equal(Visibility.Collapsed, noMatchCard.Visibility);
                    Assert.Equal(Visibility.Collapsed, emptyCard.Visibility);

                    vm.SetSearchImmediate("zzz-no-such-xyz");
                    Assert.True(vm.ShowNoMatchCard);
                    Assert.False(vm.ShowEmptyCard);
                    Assert.False(vm.ShowColumnsHost);
                    Assert.Equal(Visibility.Visible, noMatchCard.Visibility);
                    Assert.Equal(Visibility.Collapsed, view.ColumnsHost.Visibility);
                    Assert.Equal("0 / 6 项", vm.CountText);

                    ((Button)view.FindName("LinksResetSearch")!).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(string.Empty, vm.SearchText);
                    Assert.Equal(string.Empty, view.SearchBox.Text);
                    Assert.False(vm.ShowNoMatchCard);
                    Assert.True(vm.ShowColumnsHost);
                    Assert.Equal(Visibility.Collapsed, noMatchCard.Visibility);
                    Assert.Equal(Visibility.Visible, view.ColumnsHost.Visibility);
                    Assert.Equal("6 项", vm.CountText);

                    var emptyStore = new FakeLinkStore(seedSamples: false);
                    var emptyDeps = new TestDeps();
                    var vm2 = new LinksViewModel(emptyStore, emptyDeps.Validator, emptyDeps.Launcher, emptyDeps.Planner, emptyDeps.Dialogs, StaRunner.Dispatcher);
                    view2 = new LinksView(vm2);
                    var emptyCard2 = (Border)view2.FindName("LinksEmptyCard")!;
                    Assert.True(vm2.ShowEmptyCard);
                    Assert.False(vm2.ShowColumnsHost);
                    Assert.Equal(Visibility.Visible, emptyCard2.Visibility);
                    Assert.Equal(Visibility.Collapsed, view2.ColumnsHost.Visibility);
                    Assert.Equal("0 项", vm2.CountText);

                    emptyDeps.Dialogs.NextAddEditResult = new LinkItem { Name = "内部门户", Url = "portal.example.com", Group = "", Note = "首条网址" };
                    ((Button)view2.FindName("LinksEmptyAdd")!).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.Equal(1, emptyStore.UpsertCalls);
                    Assert.Single(vm2.Items);
                    Assert.False(vm2.ShowEmptyCard);
                    Assert.True(vm2.ShowColumnsHost);
                    Assert.Equal(Visibility.Collapsed, emptyCard2.Visibility);
                    Assert.Equal(LinkItem.DefaultGroup, vm2.Items[0].DisplayGroup);
                    Assert.StartsWith("https://portal.example.com", vm2.Items[0].Url);
                    Assert.Equal("1 项", vm2.CountText);

                    view2.Dispose();
                    view2 = null;
                }
                finally
                {
                    view?.Dispose();
                    view2?.Dispose();
                }
            });
        }

        [Fact]
        public void Links_SharedContextMenu_SixItems_OpenClose_IsContextMenuActive_UpDownEnablement_AndEscape()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                LinksView? view = null;
                Window? host = null;
                try
                {
                    var vm = NewLinksViewModel(deps);
                    view = new LinksView(vm);
                    host = new Window { Width = 1200, Height = 800, WindowStyle = WindowStyle.None, Content = view };
                    host.Show();
                    StaRunner.Pump(40);
                    StaRunner.PumpLayout();

                    Assert.Same(view.SharedMenu, view.ColumnsHost.ContextMenu);
                    Assert.False(view.SharedMenu.HasDropShadow);
                    Assert.Equal(6, view.SharedMenu.Items.Count);
                    string[] expectedHeaders = { "打开", "复制网址", "编辑…", "同组上移", "同组下移", "删除" };
                    string[] expectedTags = { "Open", "Copy", "Edit", "Up", "Down", "Delete" };
                    for (int i = 0; i < 6; i++)
                    {
                        var mi = Assert.IsType<MenuItem>(view.SharedMenu.Items[i]);
                        Assert.Equal(expectedHeaders[i], (string)mi.Header);
                        Assert.Equal(expectedTags[i], (string)mi.Tag);
                    }

                    Assert.DoesNotContain(FindVisualChildren<FrameworkElement>(view.ColumnsHost), fe => fe.ContextMenu != null && !ReferenceEquals(fe, view.ColumnsHost));
                    Assert.DoesNotContain(FindVisualChildren<Border>(view.ColumnsHost), b => b.Name == "LinkRowCard" && b.ContextMenu != null);

                    LinkRowView dev1 = LayoutRowById(vm, "l-dev-1");
                    Assert.False(dev1.CanMoveUp);
                    Assert.True(dev1.CanMoveDown);
                    view.OpenContextMenuForRow(dev1);
                    StaRunner.Pump(30);

                    Assert.True(view.SharedMenu.IsOpen);
                    Assert.True(dev1.IsContextMenuActive);
                    Assert.Same(dev1, vm.ContextMenuRow);
                    Assert.Equal("l-dev-1", vm.ContextMenuTargetId);
                    Assert.Equal(vm.LayoutGeneration, vm.ContextMenuOpenGeneration);
                    Assert.NotNull(vm.ContextMenuMeta);
                    Assert.Equal("l-dev-1", vm.ContextMenuMeta!.Id);
                    Assert.Equal(vm.LayoutGeneration, vm.ContextMenuMeta.Gen);
                    Assert.IsType<LinksContextMenuMeta>(view.SharedMenu.Tag);

                    Assert.True(((MenuItem)view.SharedMenu.Items[0]).IsEnabled);
                    Assert.True(((MenuItem)view.SharedMenu.Items[1]).IsEnabled);
                    Assert.True(((MenuItem)view.SharedMenu.Items[2]).IsEnabled);
                    Assert.False(((MenuItem)view.SharedMenu.Items[3]).IsEnabled);
                    Assert.True(((MenuItem)view.SharedMenu.Items[4]).IsEnabled);
                    Assert.True(((MenuItem)view.SharedMenu.Items[5]).IsEnabled);

                    Border activeCardBorder = FindVisualChildren<Border>(view.ColumnsHost).First(b => b.Name == "LinkRowCard" && ReferenceEquals(b.DataContext, dev1));
                    Assert.Equal(ThemeBrushColor(WorkbenchTheme.Light, "Brush.AccentSoft"), ((SolidColorBrush)activeCardBorder.Background).Color);

                    view.SharedMenu.IsOpen = false;
                    StaRunner.Pump(60);
                    Assert.False(view.SharedMenu.IsOpen);
                    Assert.False(dev1.IsContextMenuActive);
                    Assert.Null(vm.ContextMenuRow);

                    LinkRowView dev2 = LayoutRowById(vm, "l-dev-2");
                    view.OpenContextMenuForRow(dev2);
                    StaRunner.Pump(20);
                    Assert.True(view.SharedMenu.IsOpen);
                    Assert.False(dev1.IsContextMenuActive);
                    Assert.True(dev2.IsContextMenuActive);
                    Assert.True(((MenuItem)view.SharedMenu.Items[3]).IsEnabled);
                    Assert.True(((MenuItem)view.SharedMenu.Items[4]).IsEnabled);

                    PresentationSource source = PresentationSource.FromVisual(view)!;
                    var escArgs = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    view.RaiseEvent(escArgs);
                    StaRunner.Pump(30);
                    Assert.False(view.SharedMenu.IsOpen);
                    Assert.False(dev2.IsContextMenuActive);
                    Assert.Null(vm.ContextMenuRow);

                    LinkRowView defaultLast = LayoutRowById(vm, "l-default-3");
                    Assert.True(defaultLast.CanMoveUp);
                    Assert.False(defaultLast.CanMoveDown);
                    view.OpenContextMenuForRow(defaultLast);
                    StaRunner.Pump(20);
                    Assert.True(((MenuItem)view.SharedMenu.Items[3]).IsEnabled);
                    Assert.False(((MenuItem)view.SharedMenu.Items[4]).IsEnabled);
                    vm.InvalidateContextMenu();

                    vm.SetSearchImmediate("CI");
                    LinkRowView filteredRow = LayoutRowById(vm, "l-dev-1");
                    Assert.False(filteredRow.CanMoveUp);
                    Assert.False(filteredRow.CanMoveDown);
                    view.OpenContextMenuForRow(filteredRow);
                    StaRunner.Pump(20);
                    Assert.True(view.SharedMenu.IsOpen);
                    Assert.False(((MenuItem)view.SharedMenu.Items[3]).IsEnabled);
                    Assert.False(((MenuItem)view.SharedMenu.Items[4]).IsEnabled);
                    Assert.True(((MenuItem)view.SharedMenu.Items[0]).IsEnabled);

                    vm.InvalidateContextMenu();
                    view.ColumnsHost.UpdateLayout();
                    StaRunner.PumpLayout();
                    LinkRowView ciCurrent = LayoutRowById(vm, "l-dev-1");
                    Border cardForKey = FindVisualChildren<Border>(view.ColumnsHost).First(b => b.Name == "LinkRowCard" && ReferenceEquals(b.DataContext, ciCurrent));
                    var enterArgs = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    cardForKey.RaiseEvent(enterArgs);
                    Assert.True(enterArgs.Handled);
                    Assert.True(deps.Launcher.EnqueueCalls >= 1);
                }
                finally
                {
                    SafeCloseWindow(host);
                    view?.Dispose();
                }
            });
        }

        [Fact]
        public void Links_StaleLayoutGenerationOrInvisibleId_ClickIgnored()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                LinksView? view = null;
                try
                {
                    var vm = NewLinksViewModel(deps);
                    view = new LinksView(vm);
                    string copiedUrl = string.Empty;
                    vm.ClipboardWriter = s => copiedUrl = s;

                    LinkRowView staleRowInstance = LayoutRowById(vm, "l-default-2");
                    long staleGen = vm.LayoutGeneration;
                    Assert.True(vm.TryPrepareContextMenu(staleRowInstance));
                    Assert.Equal(staleGen, vm.ContextMenuOpenGeneration);

                    vm.UpdateViewportWidth(500);
                    Assert.True(vm.LayoutGeneration > staleGen);
                    Assert.Contains("l-default-2", vm.VisibleRowIds);
                    Assert.Equal(-1, vm.ContextMenuOpenGeneration);

                    Assert.False(vm.ExecuteContextMenuAction("Open", "l-default-2", staleGen));
                    Assert.False(vm.ExecuteContextMenuAction("Open", "l-default-2", null));
                    Assert.False(vm.ExecuteContextMenuAction("Copy", "l-default-2", staleGen));
                    Assert.Equal(0, deps.Launcher.EnqueueCalls);
                    Assert.Equal(string.Empty, copiedUrl);
                    Assert.False(vm.TryPrepareContextMenu(staleRowInstance));

                    view.SharedMenu.Tag = new LinksContextMenuMeta("l-default-2", staleGen);
                    ((MenuItem)view.SharedMenu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.Equal(0, deps.Launcher.EnqueueCalls);

                    long currentGen = vm.LayoutGeneration;
                    Assert.True(vm.ExecuteContextMenuAction("Open", "l-default-2", currentGen));
                    Assert.Equal(1, deps.Launcher.EnqueueCalls);

                    vm.SetSearchImmediate("制品库");
                    Assert.DoesNotContain("l-default-2", vm.VisibleRowIds);
                    Assert.False(vm.ExecuteContextMenuAction("Open", "l-default-2", vm.LayoutGeneration));
                    Assert.False(vm.ExecuteContextMenuAction("Copy", "l-default-2", vm.LayoutGeneration));
                    Assert.Equal(1, deps.Launcher.EnqueueCalls);
                    Assert.Equal(string.Empty, copiedUrl);

                    LinkRowView visibleNow = LayoutRowById(vm, "l-dev-3");
                    Assert.True(vm.ExecuteContextMenuAction("Copy", visibleNow.Id, vm.LayoutGeneration));
                    Assert.Equal("https://artifacts.example.com/", copiedUrl);
                    Assert.False(vm.ExecuteContextMenuAction("UnknownAction", visibleNow.Id, vm.LayoutGeneration));
                }
                finally
                {
                    view?.Dispose();
                }
            });
        }

        [Fact]
        public void Links_OpenCopyEditMoveDeleteRenameGroup_ActionsFlowThroughStoreAndLauncher()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                LinksViewModel? vm = null;
                try
                {
                    vm = NewLinksViewModel(deps);
                    string? clipboard = null;
                    vm.ClipboardWriter = s => clipboard = s;

                    Assert.True(vm.ExecuteContextMenuAction("Open", "l-default-2", vm.LayoutGeneration));
                    Assert.Equal(1, deps.Launcher.EnqueueCalls);
                    Assert.Equal("https://github.com/", deps.Launcher.LastEnqueuedUrl);

                    Assert.True(vm.ExecuteContextMenuAction("Copy", "l-default-2", vm.LayoutGeneration));
                    Assert.Equal("https://github.com/", clipboard);
                    Assert.Contains("已复制", vm.NoticeText);

                    LinkItem? capturedExisting = null;
                    LinkItem editResult = deps.Store.Snapshot().First(i => i.Id == "l-dev-1");
                    editResult.Name = "CI 构建看板（已编辑）";
                    editResult.Note = "更新后的备注";
                    deps.Dialogs.NextAddEditResult = editResult;
                    Assert.True(vm.ExecuteContextMenuAction("Edit", "l-dev-1", vm.LayoutGeneration));
                    capturedExisting = deps.Dialogs.LastExistingItem;
                    Assert.NotNull(capturedExisting);
                    Assert.Equal("l-dev-1", capturedExisting!.Id);
                    Assert.Equal(1, deps.Store.UpsertCalls);
                    Assert.Equal("CI 构建看板（已编辑）", vm.FindById("l-dev-1")!.Name);

                    deps.Dialogs.NextAddEditResult = null;
                    vm.EditLink("l-dev-1");
                    Assert.Equal(1, deps.Store.UpsertCalls);
                    Assert.Equal("CI 构建看板（已编辑）", vm.FindById("l-dev-1")!.Name);

                    deps.Dialogs.NextAddEditResult = new LinkItem { Name = "新增站点", Url = "newsite.example.com", Group = "研发工具" };
                    vm.AddLink();
                    Assert.Equal(2, deps.Store.UpsertCalls);
                    Assert.Equal(7, vm.Items.Count);
                    LinkItem added = vm.Items.First(i => i.Name == "新增站点");
                    Assert.StartsWith("https://newsite.example.com", added.Url);

                    List<string> beforeMove = deps.Store.GetGroupItemIdsInOrder("研发工具");
                    Assert.Equal("l-dev-2", beforeMove[1]);
                    Assert.True(vm.ExecuteContextMenuAction("Up", "l-dev-2", vm.LayoutGeneration));
                    Assert.Equal(1, deps.Store.MoveCalls);
                    List<string> afterUp = deps.Store.GetGroupItemIdsInOrder("研发工具");
                    Assert.Equal("l-dev-2", afterUp[0]);
                    Assert.Equal(beforeMove[0], afterUp[1]);

                    Assert.True(vm.ExecuteContextMenuAction("Down", "l-dev-2", vm.LayoutGeneration));
                    Assert.Equal(2, deps.Store.MoveCalls);
                    Assert.Equal("l-dev-2", deps.Store.GetGroupItemIdsInOrder("研发工具")[1]);

                    Assert.True(vm.MoveLink("l-dev-2", -1));
                    Assert.Equal("l-dev-2", deps.Store.GetGroupItemIdsInOrder("研发工具")[0]);
                    int movesBeforeBoundary = deps.Store.MoveCalls;
                    Assert.False(vm.MoveLink("l-dev-2", -1));
                    Assert.Equal(movesBeforeBoundary + 1, deps.Store.MoveCalls);
                    Assert.Equal("l-dev-2", deps.Store.GetGroupItemIdsInOrder("研发工具")[0]);

                    vm.SetSearchImmediate("研发");
                    int movesBeforeFiltered = deps.Store.MoveCalls;
                    Assert.False(vm.MoveLink("l-dev-3", -1));
                    Assert.Equal(movesBeforeFiltered, deps.Store.MoveCalls);
                    vm.ExecuteContextMenuAction("Down", "l-dev-3", vm.LayoutGeneration);
                    Assert.Equal(movesBeforeFiltered, deps.Store.MoveCalls);
                    vm.SetSearchImmediate(string.Empty);

                    vm.ConfirmDeleteOverride = _ => false;
                    int deletesBeforeCancel = deps.Store.DeleteCalls;
                    vm.DeleteLink("l-default-3");
                    Assert.Equal(deletesBeforeCancel, deps.Store.DeleteCalls);
                    Assert.NotNull(vm.FindById("l-default-3"));

                    vm.ConfirmDeleteOverride = null;
                    deps.Dialogs.ConfirmDeleteResult = false;
                    Assert.False(vm.DeleteLink("l-default-3"));
                    Assert.Equal(1, deps.Dialogs.DeleteConfirmCalls);
                    Assert.Equal(deletesBeforeCancel, deps.Store.DeleteCalls);

                    deps.Dialogs.ConfirmDeleteResult = true;
                    Assert.True(vm.DeleteLink("l-default-3"));
                    Assert.Equal(2, deps.Dialogs.DeleteConfirmCalls);
                    Assert.Equal(deletesBeforeCancel + 1, deps.Store.DeleteCalls);
                    Assert.Null(vm.FindById("l-default-3"));

                    List<LinkGroupCardView> cards = vm.LastLayout!.Columns.SelectMany(c => c.Cards).ToList();
                    Assert.False(cards.Single(c => c.GroupName == LinkItem.DefaultGroup).CanRename);
                    Assert.True(cards.Single(c => c.GroupName == "研发工具").CanRename);

                    Assert.Equal("平台工程", vm.RenameGroup("研发工具", "平台工程"));
                    Assert.Equal(1, deps.Store.RenameCalls);
                    Assert.Contains("平台工程", deps.Store.GetGroupNames(null));

                    int storeRenames = deps.Store.RenameCalls;
                    Assert.Null(vm.RenameGroup(LinkItem.DefaultGroup, "任意名称"));
                    Assert.Null(vm.RenameGroup("平台工程", LinkItem.DefaultGroup));
                    Assert.Null(vm.RenameGroup("平台工程", "   "));
                    Assert.Equal(storeRenames, deps.Store.RenameCalls);

                    deps.Dialogs.NextRenameResult = "效率工具";
                    Assert.Equal("效率工具", vm.RenameGroup("平台工程"));
                    Assert.Equal("平台工程", deps.Dialogs.LastOldGroupName);
                    Assert.Equal(1, deps.Dialogs.RenameCalls);

                    deps.Dialogs.NextRenameResult = null;
                    int storeRenamesBeforeCancel = deps.Store.RenameCalls;
                    Assert.Null(vm.RenameGroup("效率工具"));
                    Assert.Equal(2, deps.Dialogs.RenameCalls);
                    Assert.Equal(storeRenamesBeforeCancel, deps.Store.RenameCalls);
                    Assert.Contains("效率工具", deps.Store.GetGroupNames(null));
                }
                finally
                {
                    vm?.Dispose();
                }
            });
        }

        [Fact]
        public void Links_LaunchDrain50ms_StickyFailure_LifecycleAndDisposeOnHostClosed()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                var launcher = new FakeLinkLauncher();
                LinksView? view = null;
                Window? host = null;
                try
                {
                    var vm = new LinksViewModel(deps.Store, deps.Validator, launcher, deps.Planner, deps.Dialogs, StaRunner.Dispatcher);
                    view = new LinksView(vm);
                    host = new Window { Width = 1200, Height = 800, WindowStyle = WindowStyle.None, Content = view };
                    host.Show();
                    StaRunner.PumpLayout();

                    Assert.Equal(TimeSpan.FromMilliseconds(50), vm.LaunchTimer.Interval);
                    Assert.True(vm.LaunchTimer.IsEnabled);
                    var noticeBar = (Border)view.FindName("LinksNoticeBar")!;
                    var noticeTextBlock = (TextBlock)view.FindName("LinksNoticeText")!;
                    vm.ClipboardWriter = _ => { };

                    vm.OpenLink("l-default-1");
                    Assert.Equal(1, launcher.EnqueueCalls);
                    Assert.StartsWith("正在打开：工作台文档中心", vm.StatusMessage);
                    long firstSeq = launcher.LastRequestSeq;

                    launcher.PushResult(new LinkLaunchResult
                    {
                        RequestSeq = firstSeq,
                        Kind = LinkLaunchKind.Url,
                        DisplayName = "工作台文档中心",
                        SanitizedTarget = "https://docs.example.com",
                        Status = LinkLaunchStatus.Failed,
                        Message = "默认浏览器启动失败：权限不足"
                    });
                    int drainsBefore = launcher.DrainCalls;
                    StaRunner.Pump(TimeSpan.FromMilliseconds(180));
                    Assert.True(launcher.DrainCalls > drainsBefore);
                    Assert.True(vm.LaunchFailureNoticeActive);
                    Assert.Equal(NoticeTone.Error, vm.NoticeTone);
                    Assert.True(vm.NoticeVisible);
                    Assert.Contains("权限不足", vm.NoticeText);
                    Assert.Equal(Visibility.Visible, noticeBar.Visibility);
                    Assert.Equal(vm.NoticeText, noticeTextBlock.Text);

                    string stickyText = vm.NoticeText;
                    vm.CopyLink("l-default-2");
                    Assert.True(vm.LaunchFailureNoticeActive);
                    Assert.Equal(stickyText, vm.NoticeText);
                    Assert.Equal(NoticeTone.Error, vm.NoticeTone);
                    vm.ShowNotice("普通信息提示", NoticeTone.Success);
                    Assert.Equal(stickyText, vm.NoticeText);
                    Assert.Equal(NoticeTone.Error, vm.NoticeTone);
                    Assert.True(vm.LaunchFailureNoticeActive);

                    launcher.PushResult(new LinkLaunchResult
                    {
                        RequestSeq = firstSeq + 1,
                        Kind = LinkLaunchKind.DataFolder,
                        Status = LinkLaunchStatus.InfoMissingFile,
                        Message = "目录信息不应覆盖启动失败"
                    });
                    StaRunner.Pump(120);
                    Assert.True(vm.LaunchFailureNoticeActive);
                    Assert.Equal(stickyText, vm.NoticeText);
                    Assert.Equal(NoticeTone.Error, vm.NoticeTone);

                    vm.OpenLink("l-default-2");
                    Assert.False(vm.LaunchFailureNoticeActive);
                    Assert.StartsWith("正在打开：代码仓库", vm.StatusMessage);
                    long secondSeq = launcher.LastRequestSeq;
                    Assert.True(secondSeq > firstSeq);

                    launcher.PushResult(new LinkLaunchResult
                    {
                        RequestSeq = secondSeq,
                        Kind = LinkLaunchKind.Url,
                        DisplayName = "代码仓库",
                        SanitizedTarget = "https://github.com",
                        Status = LinkLaunchStatus.Failed,
                        Message = "第二次失败详情：超时"
                    });
                    StaRunner.Pump(150);
                    Assert.True(vm.LaunchFailureNoticeActive);
                    Assert.Contains("第二次失败详情", vm.NoticeText);
                    Assert.Equal(NoticeTone.Error, vm.NoticeTone);

                    launcher.PushResult(new LinkLaunchResult
                    {
                        RequestSeq = firstSeq,
                        Kind = LinkLaunchKind.Url,
                        Status = LinkLaunchStatus.Failed,
                        Message = "过期错误不应覆盖新提示"
                    });
                    launcher.PushResult(new LinkLaunchResult
                    {
                        RequestSeq = secondSeq,
                        Kind = LinkLaunchKind.Url,
                        Status = LinkLaunchStatus.Failed,
                        Message = "同序号重复错误不应覆盖"
                    });
                    StaRunner.Pump(120);
                    Assert.Contains("第二次失败详情", vm.NoticeText);
                    Assert.DoesNotContain("过期错误", vm.NoticeText);
                    Assert.DoesNotContain("重复错误", vm.NoticeText);

                    ((Button)view.FindName("LinksNoticeClose")!).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.False(vm.LaunchFailureNoticeActive);
                    Assert.False(vm.NoticeVisible);
                    Assert.Equal(Visibility.Collapsed, noticeBar.Visibility);

                    vm.OpenDataFolder();
                    launcher.PushResult(new LinkLaunchResult
                    {
                        RequestSeq = launcher.LastRequestSeq,
                        Kind = LinkLaunchKind.DataFolder,
                        Status = LinkLaunchStatus.InfoMissingFile,
                        Message = "未找到 links.json，已定位数据目录"
                    });
                    StaRunner.Pump(120);
                    Assert.False(vm.LaunchFailureNoticeActive);
                    Assert.Equal(NoticeTone.Info, vm.NoticeTone);
                    Assert.Contains("未找到 links.json", vm.NoticeText);

                    launcher.EnqueueAccepted = false;
                    launcher.EnqueueRejectReason = "启动队列已满（测试）";
                    vm.OpenLink("l-default-1");
                    Assert.True(vm.LaunchFailureNoticeActive);
                    Assert.Equal(NoticeTone.Warning, vm.NoticeTone);
                    Assert.Contains("启动队列已满（测试）", vm.NoticeText);

                    launcher.EnqueueAccepted = true;
                    launcher.EnqueueRejectReason = string.Empty;
                    vm.DismissNotice();
                    launcher.EnqueueThrows = true;
                    vm.OpenLink("l-default-1");
                    Assert.True(vm.LaunchFailureNoticeActive);
                    Assert.Equal(NoticeTone.Error, vm.NoticeTone);
                    launcher.EnqueueThrows = false;

                    launcher.EnqueueAccepted = false;
                    launcher.EnqueueRejectReason = "队列满时数据目录降级警告";
                    vm.OpenDataFolder();
                    Assert.True(vm.LaunchFailureNoticeActive);
                    Assert.Equal(NoticeTone.Warning, vm.NoticeTone);
                    launcher.EnqueueAccepted = true;
                    vm.DismissNotice();

                    CancelEventHandler cancelHandler = (_, e) => e.Cancel = true;
                    host.Closing += cancelHandler;
                    host.Close();
                    Assert.True(host.IsVisible);
                    Assert.Equal(0, launcher.DisposeCount);
                    Assert.True(vm.LaunchTimer.IsEnabled);
                    Assert.True(vm.CanMutate);
                    host.Closing -= cancelHandler;

                    host.Close();
                    StaRunner.Pump(30);
                    Assert.False(host.IsVisible);
                    Assert.Equal(1, launcher.DisposeCount);
                    Assert.False(vm.LaunchTimer.IsEnabled);
                    Assert.False(vm.SearchDebounceTimer.IsEnabled);
                    Assert.False(vm.CanMutate);

                    view.Dispose();
                    Assert.Equal(1, launcher.DisposeCount);
                }
                finally
                {
                    SafeCloseWindow(host);
                    view?.Dispose();
                }
            });
        }

        [Fact]
        public void Links_RecoveryRequired_ReadOnlyMode_BlocksAllWrites()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                LinksView? view = null;
                try
                {
                    var vm = NewLinksViewModel(deps);
                    string? copied = null;
                    vm.ClipboardWriter = s => copied = s;
                    view = new LinksView(vm);

                    deps.Store.RecoveryRequired = true;
                    deps.Store.LastLoadError = "主文件 CRC 校验失败";
                    deps.Store.LastLoadErrorKind = LinkLoadErrorKind.CorruptJson;
                    int loadsBeforeProtectedReload = deps.Store.LoadCalls;
                    vm.ReloadFromStore();
                    Assert.Equal(loadsBeforeProtectedReload, deps.Store.LoadCalls);

                    Assert.True(vm.RecoveryRequired);
                    Assert.False(vm.CanMutate);
                    Assert.Equal(Visibility.Visible, ((Border)view.FindName("LinksRecoveryBanner")!).Visibility);
                    Assert.Contains("主文件 CRC 校验失败", ((TextBlock)view.FindName("LinksRecoveryText")!).Text);
                    Assert.Equal(Visibility.Visible, ((Border)view.FindName("LinksRecoveryBanner")!).Visibility);
                    Assert.False(((Button)view.FindName("LinksAdd")!).IsEnabled);
                    Assert.False(((Button)view.FindName("LinksEmptyAdd")!).IsEnabled);

                    int upserts = deps.Store.UpsertCalls;
                    int deletes = deps.Store.DeleteCalls;
                    int renames = deps.Store.RenameCalls;
                    int moves = deps.Store.MoveCalls;
                    int saves = deps.Store.SaveCalls;
                    int dlgAddEdit = deps.Dialogs.AddEditCalls;
                    int dlgRename = deps.Dialogs.RenameCalls;
                    int dlgDelete = deps.Dialogs.DeleteConfirmCalls;

                    vm.AddLink();
                    vm.EditLink("l-dev-1");
                    vm.DeleteLink("l-dev-1");
                    vm.MoveLink("l-dev-1", 1);
                    vm.RenameGroup("研发工具", "新组名");
                    vm.RenameGroup("研发工具");
                    Assert.False(vm.SaveLink(new LinkItem { Name = "x", Url = "https://x.example.com" }));
                    ((Button)view.FindName("LinksAdd")!).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                    Assert.False(vm.ExecuteContextMenuAction("Edit", "l-dev-1", vm.LayoutGeneration));
                    Assert.False(vm.ExecuteContextMenuAction("Up", "l-dev-1", vm.LayoutGeneration));
                    Assert.False(vm.ExecuteContextMenuAction("Down", "l-dev-1", vm.LayoutGeneration));
                    Assert.False(vm.ExecuteContextMenuAction("Delete", "l-dev-1", vm.LayoutGeneration));

                    Assert.Equal(upserts, deps.Store.UpsertCalls);
                    Assert.Equal(deletes, deps.Store.DeleteCalls);
                    Assert.Equal(renames, deps.Store.RenameCalls);
                    Assert.Equal(moves, deps.Store.MoveCalls);
                    Assert.Equal(saves, deps.Store.SaveCalls);
                    Assert.Equal(dlgAddEdit, deps.Dialogs.AddEditCalls);
                    Assert.Equal(dlgRename, deps.Dialogs.RenameCalls);
                    Assert.Equal(dlgDelete, deps.Dialogs.DeleteConfirmCalls);

                    LinkRowView dev2 = LayoutRowById(vm, "l-dev-2");
                    view.OpenContextMenuForRow(dev2);
                    Assert.True(view.SharedMenu.IsOpen);
                    Assert.True(((MenuItem)view.SharedMenu.Items[0]).IsEnabled);
                    Assert.True(((MenuItem)view.SharedMenu.Items[1]).IsEnabled);
                    Assert.False(((MenuItem)view.SharedMenu.Items[2]).IsEnabled);
                    Assert.False(((MenuItem)view.SharedMenu.Items[3]).IsEnabled);
                    Assert.False(((MenuItem)view.SharedMenu.Items[4]).IsEnabled);
                    Assert.False(((MenuItem)view.SharedMenu.Items[5]).IsEnabled);

                    ((MenuItem)view.SharedMenu.Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    Assert.Equal(dev2.Url, copied);
                    Assert.Equal(0, deps.Launcher.EnqueueCalls);
                    vm.OpenLink("l-default-1");
                    Assert.Equal(1, deps.Launcher.EnqueueCalls);

                    deps.Store.RecoveryRequired = false;
                    deps.Store.RecoveredFromBackup = false;
                    vm.ReloadFromStore();
                    Assert.False(vm.RecoveryRequired);
                    Assert.True(vm.CanMutate);
                    Assert.Equal(Visibility.Collapsed, ((Border)view.FindName("LinksRecoveryBanner")!).Visibility);
                    Assert.True(((Button)view.FindName("LinksAdd")!).IsEnabled);
                    Assert.True(((Button)view.FindName("LinksEmptyAdd")!).IsEnabled);
                }
                finally
                {
                    view?.Dispose();
                }
            });
        }

        [Fact]
        public void Dialogs_DialogLinkWindow_LiveValidation_Save_Cancel_Prefill()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var store = new FakeLinkStore();
                var validator = new FakeLinkUrlValidator();
                DialogLinkWindow? dlg = null;
                DialogLinkWindow? editDlg = null;
                try
                {
                    dlg = new DialogLinkWindow(store, validator);
                    Assert.Equal(WindowStyle.None, dlg.WindowStyle);
                    Assert.True(dlg.AllowsTransparency);
                    Assert.Null(dlg.DialogPanel.Effect);
                    Assert.Equal(new CornerRadius(12), dlg.DialogPanel.CornerRadius);
                    Assert.Equal(new Thickness(24), dlg.DialogPanel.Padding);
                    Assert.Same(dlg.DialogPanel, dlg.FindName("DialogPanel"));
                    Assert.NotNull(dlg.FindName("LinkGroupInput"));

                    var items = dlg.FindName("LinkGroupCombo") as ComboBox ?? (ComboBox)dlg.FindName("LinkGroupInput")!;
                    var groupItems = items.Items.Cast<object>().Select(o => o.ToString()).ToList();
                    Assert.Contains(LinkItem.DefaultGroup, groupItems);
                    Assert.Contains("研发工具", groupItems);

                    dlg.NameText = "测试链接";
                    dlg.UrlText = "javascript:alert(1)";
                    Assert.False(dlg.IsUrlValid);
                    Assert.NotEqual(string.Empty, dlg.ErrorText);
                    Assert.False(dlg.ValidateInputs());

                    dlg.UrlText = "ftp://example.com";
                    Assert.False(dlg.IsUrlValid);
                    dlg.UrlText = "not a url";
                    Assert.False(dlg.IsUrlValid);
                    Assert.NotEqual(string.Empty, dlg.ErrorText);
                    Assert.False(dlg.TrySave());
                    Assert.False(dlg.Confirmed);
                    Assert.Null(dlg.SavedLink);

                    dlg.UrlText = "example.com/docs";
                    Assert.True(dlg.IsUrlValid);
                    Assert.Equal(string.Empty, dlg.ErrorText);

                    dlg.NameText = "   ";
                    Assert.False(dlg.TrySave());
                    Assert.NotEqual(string.Empty, dlg.ErrorText);

                    dlg.NameText = "  内部文档  ";
                    dlg.GroupText = "";
                    dlg.NoteText = "  备注内容  ";
                    dlg.Show();
                    StaRunner.PumpLayout();
                    Color lightSurface = ThemeBrushColor(WorkbenchTheme.Light, "Brush.Surface");
                    Assert.Equal(lightSurface, BrushColor(dlg.DialogPanel, Border.BackgroundProperty));

                    ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Dark);
                    StaRunner.PumpLayout();
                    Assert.Equal(ThemeBrushColor(WorkbenchTheme.Dark, "Brush.Surface"), BrushColor(dlg.DialogPanel, Border.BackgroundProperty));
                    ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                    StaRunner.PumpLayout();
                    Assert.Equal(lightSurface, BrushColor(dlg.DialogPanel, Border.BackgroundProperty));

                    Assert.True(dlg.TrySave());
                    Assert.True(dlg.Confirmed);
                    Assert.True(dlg.DialogResultValue);
                    Assert.NotNull(dlg.SavedLink);
                    Assert.False(dlg.IsVisible);
                    Assert.Equal("内部文档", dlg.SavedLink!.Name);
                    Assert.Equal("备注内容", dlg.SavedLink.Note);
                    Assert.Equal(LinkItem.DefaultGroup, dlg.SavedLink.Group);
                    Assert.StartsWith("https://example.com/docs", dlg.SavedLink.Url);
                    Assert.Same(dlg.SavedLink, dlg.ResultItem);

                    dlg.CancelDialog();
                    Assert.False(dlg.Confirmed);
                    Assert.Null(dlg.SavedLink);

                    LinkItem existing = store.Snapshot().First(i => i.Id == "l-dev-1");
                    editDlg = new DialogLinkWindow(store, validator, existing);
                    Assert.Equal(existing.Name, editDlg.NameText);
                    Assert.Equal(existing.Url, editDlg.UrlText);
                    Assert.Equal("研发工具", editDlg.GroupText);
                    Assert.Equal(existing.Note, editDlg.NoteText);
                    Assert.True(editDlg.IsUrlValid);

                    editDlg.GroupText = "新分组名";
                    Assert.Equal("新分组名", editDlg.GroupText);
                    editDlg.UrlText = "http://ci-new.example.com/build";
                    Assert.True(editDlg.TrySave());
                    Assert.True(editDlg.Confirmed);
                    Assert.Equal(existing.Id, editDlg.SavedLink!.Id);
                    Assert.Equal("新分组名", editDlg.SavedLink.Group);
                    Assert.Equal("http://ci-new.example.com/build", editDlg.SavedLink.Url);

                    var cancelDlg = new DialogLinkWindow(store, validator);
                    try
                    {
                        cancelDlg.Show();
                        cancelDlg.CancelDialog();
                        Assert.False(cancelDlg.IsVisible);
                        Assert.False(cancelDlg.Confirmed);
                        Assert.False(cancelDlg.DialogResultValue);
                        Assert.Null(cancelDlg.SavedLink);
                    }
                    finally
                    {
                        SafeCloseWindow(cancelDlg);
                    }

                    var badGroupDlg = new DialogLinkWindow(store, validator);
                    try
                    {
                        badGroupDlg.NameText = "x";
                        badGroupDlg.UrlText = "https://ok.example.com";
                        badGroupDlg.GroupText = new string('长', 41);
                        Assert.False(badGroupDlg.TrySave());
                        Assert.NotEqual(string.Empty, badGroupDlg.ErrorText);
                    }
                    finally
                    {
                        SafeCloseWindow(badGroupDlg);
                    }
                }
                finally
                {
                    ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                    SafeCloseWindow(editDlg);
                    SafeCloseWindow(dlg);
                }
            });
        }

        [Fact]
        public void Dialogs_DialogLinkRenameWindow_Validation_Save_Cancel()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                DialogLinkRenameWindow? dlg = null;
                DialogLinkRenameWindow? defDlg = null;
                DialogLinkRenameWindow? cancelDlg = null;
                try
                {
                    dlg = new DialogLinkRenameWindow(" 研发工具 ");
                    Assert.Equal("研发工具", dlg.OldGroupName);
                    Assert.Equal("研发工具", dlg.NewGroupName);
                    Assert.Equal(WindowStyle.None, dlg.WindowStyle);
                    Assert.True(dlg.AllowsTransparency);
                    Assert.Null(dlg.DialogPanel.Effect);
                    Assert.Equal(new CornerRadius(12), dlg.DialogPanel.CornerRadius);
                    Assert.Equal(new Thickness(24), dlg.DialogPanel.Padding);

                    dlg.NewGroupName = "   ";
                    Assert.False(dlg.ValidateInputs());
                    Assert.NotEqual(string.Empty, dlg.ErrorText);
                    Assert.False(dlg.TrySave());

                    dlg.NewGroupName = LinkItem.DefaultGroup;
                    Assert.False(dlg.ValidateInputs());
                    Assert.NotEqual(string.Empty, dlg.ErrorText);

                    dlg.NewGroupName = new string('组', 41);
                    Assert.False(dlg.ValidateInputs());

                    dlg.NewGroupName = "  平台工具  ";
                    Assert.Equal("平台工具", dlg.NewGroupName);
                    Assert.True(dlg.ValidateInputs());
                    Assert.Equal(string.Empty, dlg.ErrorText);
                    Assert.True(dlg.TrySave());
                    Assert.True(dlg.Confirmed);
                    Assert.True(dlg.DialogResultValue);
                    Assert.Equal("平台工具", dlg.Tag);

                    defDlg = new DialogLinkRenameWindow(LinkItem.DefaultGroup);
                    defDlg.NewGroupName = "别的名字";
                    Assert.False(defDlg.ValidateInputs());
                    Assert.False(defDlg.TrySave());
                    Assert.False(defDlg.Confirmed);

                    cancelDlg = new DialogLinkRenameWindow("研发工具");
                    cancelDlg.Show();
                    cancelDlg.NewGroupName = "临时名字";
                    cancelDlg.CancelDialog();
                    Assert.False(cancelDlg.IsVisible);
                    Assert.False(cancelDlg.Confirmed);
                    Assert.False(cancelDlg.DialogResultValue);
                    Assert.Null(cancelDlg.Tag);
                }
                finally
                {
                    SafeCloseWindow(cancelDlg);
                    SafeCloseWindow(defDlg);
                    SafeCloseWindow(dlg);
                }
            });
        }

        [Fact]
        public void Dialogs_DialogCloseConfirmWindow_Choices_Remember_TrayAvailability()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var dialogs = new List<DialogCloseConfirmWindow>();
                try
                {
                    var d1 = new DialogCloseConfirmWindow();
                    dialogs.Add(d1);
                    Assert.Equal(WindowStyle.None, d1.WindowStyle);
                    Assert.True(d1.AllowsTransparency);
                    Assert.Null(d1.DialogPanel.Effect);
                    Assert.Equal(new CornerRadius(12), d1.DialogPanel.CornerRadius);
                    Assert.Equal(new Thickness(24), d1.DialogPanel.Padding);
                    Assert.Equal(DialogCloseChoice.Cancel, d1.Choice);
                    Assert.Equal("Cancel", d1.ChoiceName);
                    Assert.False(d1.Confirmed);
                    Assert.True(d1.TrayAvailable);

                    d1.RememberChoice = true;
                    d1.ChooseMinimizeToTray();
                    Assert.Equal(DialogCloseChoice.MinimizeToTray, d1.Choice);
                    Assert.Equal("Tray", d1.ChoiceName);
                    Assert.True(d1.Confirmed);
                    Assert.True(d1.DialogResultValue);
                    Assert.True(d1.RememberChoice);
                    var dec1 = Assert.IsType<DialogCloseConfirmWindow.DialogCloseDecision>(d1.Tag);
                    Assert.Equal(DialogCloseChoice.MinimizeToTray, dec1.Choice);
                    Assert.True(dec1.RememberChoice);

                    var d2 = new DialogCloseConfirmWindow { DontAsk = false };
                    dialogs.Add(d2);
                    d2.ChooseExit();
                    Assert.Equal(DialogCloseChoice.Exit, d2.Choice);
                    Assert.Equal("Exit", d2.ChoiceName);
                    Assert.True(d2.Confirmed);
                    var dec2 = Assert.IsType<DialogCloseConfirmWindow.DialogCloseDecision>(d2.Tag);
                    Assert.False(dec2.RememberChoice);

                    var d3 = new DialogCloseConfirmWindow();
                    dialogs.Add(d3);
                    d3.ChooseExit();
                    d3.ChooseCancel();
                    Assert.Equal(DialogCloseChoice.Cancel, d3.Choice);
                    Assert.False(d3.Confirmed);
                    Assert.False(d3.DialogResultValue);

                    var d4 = new DialogCloseConfirmWindow { TrayAvailable = false, RememberChoice = true };
                    dialogs.Add(d4);
                    Assert.False(((Button)d4.FindName("CloseConfirmTray")!).IsEnabled);
                    d4.ChooseMinimizeToTray();
                    Assert.Equal(DialogCloseChoice.Exit, d4.Choice);
                    Assert.True(d4.Confirmed);

                    var d5 = new DialogCloseConfirmWindow();
                    dialogs.Add(d5);
                    d5.Show();
                    d5.RememberChoice = true;
                    ((Button)d5.FindName("CloseConfirmExit")!).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.False(d5.IsVisible);
                    Assert.Equal(DialogCloseChoice.Exit, d5.Choice);
                    Assert.True(d5.Confirmed);

                    var d6 = new DialogCloseConfirmWindow();
                    dialogs.Add(d6);
                    d6.Show();
                    ((Button)d6.FindName("CloseConfirmCancel")!).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    Assert.False(d6.IsVisible);
                    Assert.Equal(DialogCloseChoice.Cancel, d6.Choice);
                }
                finally
                {
                    foreach (var d in dialogs) SafeCloseWindow(d);
                }
            });
        }

        [Fact]
        public void MainWindow_CloseConfirm_TrayExitCancelRemember_TrayIconAndWakeRestore()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                MainWindow? wCancel = null;
                MainWindow? wTray = null;
                MainWindow? wExit = null;
                MainWindow? wNoTray = null;
                MainWindow? wTrayIcon = null;
                try
                {
                    wCancel = new MainWindow(new TestDeps().Services()) { NoTray = true, ConfirmCloseOnExit = true };
                    wCancel.Show();
                    Assert.True(wCancel.IsVisible);
                    int cancelClosedCount = 0;
                    wCancel.Closed += (_, _) => cancelClosedCount++;
                    int chooserCalls = 0;
                    wCancel.CloseConfirmChooser = dlg =>
                    {
                        chooserCalls++;
                        Assert.True(dlg.TrayAvailable == !wCancel.NoTray);
                        dlg.RememberChoice = true;
                        dlg.DontAsk = true;
                        dlg.ChooseCancel();
                        return dlg.Choice;
                    };
                    wCancel.Close();
                    StaRunner.Pump(20);
                    Assert.Equal(1, chooserCalls);
                    Assert.True(wCancel.IsVisible);
                    Assert.Equal(0, cancelClosedCount);
                    Assert.True(wCancel.ConfirmCloseOnExit);
                    Assert.True(wCancel.CloseToTrayPreference);

                    wCancel.NoTray = false;
                    wCancel.CloseConfirmChooser = dlg =>
                    {
                        chooserCalls++;
                        Assert.True(dlg.TrayAvailable);
                        dlg.RememberChoice = true;
                        dlg.ChooseMinimizeToTray();
                        return dlg.Choice;
                    };
                    wCancel.Close();
                    StaRunner.Pump(20);
                    Assert.False(wCancel.IsVisible);
                    Assert.Equal(0, cancelClosedCount);
                    Assert.False(wCancel.ConfirmCloseOnExit);
                    Assert.True(wCancel.CloseToTrayPreference);
                    Assert.Equal(2, chooserCalls);

                    wCancel.Close();
                    StaRunner.Pump(20);
                    Assert.False(wCancel.IsVisible);
                    Assert.Equal(0, cancelClosedCount);
                    Assert.Equal(2, chooserCalls);
                    SafeForceClose(wCancel);
                    Assert.True(wCancel.IsVisible == false);
                    Assert.Equal(1, cancelClosedCount);
                    SafeForceClose(wCancel);
                    Assert.Equal(1, cancelClosedCount);

                    wTray = new MainWindow(new TestDeps().Services()) { NoTray = false, ConfirmCloseOnExit = true };
                    wTray.Show();
                    bool trayClosedFired = false;
                    wTray.Closed += (_, _) => trayClosedFired = true;
                    wTray.CloseConfirmChooser = dlg =>
                    {
                        dlg.RememberChoice = false;
                        dlg.ChooseMinimizeToTray();
                        return dlg.Choice;
                    };
                    wTray.Close();
                    StaRunner.Pump(20);
                    Assert.True(wTray.ConfirmCloseOnExit);
                    Assert.False(wTray.IsVisible);
                    Assert.False(trayClosedFired);

                    wExit = new MainWindow(new TestDeps().Services()) { NoTray = true, ConfirmCloseOnExit = true };
                    wExit.Show();
                    int exitClosedCount = 0;
                    wExit.Closed += (_, _) => exitClosedCount++;
                    bool chooserSawNoTrayDisabled = false;
                    wExit.CloseConfirmChooser = dlg =>
                    {
                        chooserSawNoTrayDisabled = !dlg.TrayAvailable;
                        dlg.RememberChoice = true;
                        dlg.ChooseMinimizeToTray();
                        return dlg.Choice;
                    };
                    wExit.Close();
                    StaRunner.Pump(20);
                    Assert.True(chooserSawNoTrayDisabled);
                    Assert.False(wExit.IsVisible);
                    Assert.Equal(1, exitClosedCount);
                    Assert.False(wExit.ConfirmCloseOnExit);
                    Assert.False(wExit.CloseToTrayPreference);
                    SafeForceClose(wExit);
                    Assert.Equal(1, exitClosedCount);

                    var wExitDirect = new MainWindow(new TestDeps().Services()) { NoTray = false, ConfirmCloseOnExit = true };
                    try
                    {
                        wExitDirect.Show();
                        int directClosedCount = 0;
                        wExitDirect.Closed += (_, _) => directClosedCount++;
                        wExitDirect.CloseConfirmChooser = dlg =>
                        {
                            dlg.RememberChoice = false;
                            dlg.ChooseExit();
                            return dlg.Choice;
                        };
                        wExitDirect.Close();
                        StaRunner.Pump(20);
                        Assert.False(wExitDirect.IsVisible);
                        Assert.Equal(1, directClosedCount);
                        Assert.True(wExitDirect.ConfirmCloseOnExit);
                        Assert.True(wExitDirect.CloseToTrayPreference);
                    }
                    finally
                    {
                        SafeForceClose(wExitDirect);
                    }

                    wNoTray = new MainWindow(new TestDeps().Services()) { NoTray = true };
                    wNoTray.Show();
                    Assert.True(wNoTray.IsVisible);
                    Assert.False(wNoTray.IsTrayIconCreated);
                    wNoTray.WindowState = WindowState.Minimized;
                    wNoTray.HideToTray();
                    Assert.False(wNoTray.IsVisible);

                    uint wakeMsg = RegisterWindowMessage("Workbench.M1DesktopTests.Wake." + Guid.NewGuid().ToString("N"));
                    Assert.NotEqual(0u, wakeMsg);
                    wNoTray.WakeMessageId = wakeMsg;
                    IntPtr hwnd = new WindowInteropHelper(wNoTray).Handle;
                    Assert.NotEqual(IntPtr.Zero, hwnd);
                    Assert.True(PostMessage(hwnd, wakeMsg, IntPtr.Zero, IntPtr.Zero));
                    StaRunner.Pump(150);
                    Assert.True(wNoTray.IsVisible);
                    Assert.Equal(WindowState.Normal, wNoTray.WindowState);
                    wNoTray.HideToTray();
                    wNoTray.HandleWakeMessage();
                    Assert.True(wNoTray.IsVisible);
                    SafeForceClose(wNoTray);
                    wNoTray = null;

                    wTrayIcon = new MainWindow(new TestDeps().Services()) { NoTray = true };
                    wTrayIcon.InitializeTrayIcon();
                    Assert.False(wTrayIcon.IsTrayIconCreated);
                    wTrayIcon.NoTray = false;
                    wTrayIcon.InitializeTrayIcon();
                    Assert.True(wTrayIcon.IsTrayIconCreated);
                    wTrayIcon.DisposeTrayIcon();
                    Assert.False(wTrayIcon.IsTrayIconCreated);
                }
                finally
                {
                    SafeForceClose(wTrayIcon);
                    SafeForceClose(wNoTray);
                    SafeForceClose(wExit);
                    SafeForceClose(wTray);
                    SafeForceClose(wCancel);
                }
            });
        }

        [Fact]
        public void Fonts_HarmonyOsSansSc_Medium500AndRegular400ResolveFromControlsAndStyles()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                ResourceDictionary controls = LoadResourceDictionary("Resources/Controls.xaml");
                FontFamily fontUi = Assert.IsType<FontFamily>(controls["Font.UI"]);
                Assert.Contains("pack://application:,,,/Workbench.Desktop;component/Assets/Fonts/", fontUi.Source, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("HarmonyOS Sans SC", fontUi.Source, StringComparison.OrdinalIgnoreCase);

                Assert.True(new Typeface(fontUi, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal).TryGetGlyphTypeface(out GlyphTypeface? med));
                Assert.NotNull(med);
                Assert.Equal(500, med!.Weight.ToOpenTypeWeight());
                Assert.Contains("HarmonyOS_Sans_SC_Medium", Path.GetFileName(med.FontUri.ToString()), StringComparison.OrdinalIgnoreCase);

                Assert.True(new Typeface(fontUi, FontStyles.Normal, FontWeights.Regular, FontStretches.Normal).TryGetGlyphTypeface(out GlyphTypeface? reg));
                Assert.NotNull(reg);
                Assert.Equal(400, reg!.Weight.ToOpenTypeWeight());
                Assert.Contains("HarmonyOS_Sans_SC_Regular", Path.GetFileName(reg.FontUri.ToString()), StringComparison.OrdinalIgnoreCase);

                var h1 = new TextBlock { Style = (Style)controls["Text.H1"] };
                Assert.Equal(FontWeights.Medium, h1.FontWeight);
                Assert.Equal(500, h1.FontWeight.ToOpenTypeWeight());
                Assert.Contains("HarmonyOS Sans SC", h1.FontFamily.Source, StringComparison.OrdinalIgnoreCase);
                Assert.True(new Typeface(h1.FontFamily, h1.FontStyle, h1.FontWeight, h1.FontStretch).TryGetGlyphTypeface(out GlyphTypeface? h1Glyph));
                Assert.Equal(500, h1Glyph!.Weight.ToOpenTypeWeight());
                Assert.Contains("HarmonyOS_Sans_SC_Medium", Path.GetFileName(h1Glyph.FontUri.ToString()), StringComparison.OrdinalIgnoreCase);

                var body = new TextBlock { Style = (Style)controls["Text.Body"] };
                Assert.Equal(FontWeights.Regular, body.FontWeight);
                Assert.Equal(400, body.FontWeight.ToOpenTypeWeight());
                Assert.True(new Typeface(body.FontFamily, body.FontStyle, body.FontWeight, body.FontStretch).TryGetGlyphTypeface(out GlyphTypeface? bodyGlyph));
                Assert.Equal(400, bodyGlyph!.Weight.ToOpenTypeWeight());
                Assert.Contains("HarmonyOS_Sans_SC_Regular", Path.GetFileName(bodyGlyph.FontUri.ToString()), StringComparison.OrdinalIgnoreCase);

                var mainWindow = new MainWindow(new TestDeps().Services()) { NoTray = true };
                try
                {
                    Assert.Contains("HarmonyOS Sans SC", mainWindow.FontFamily.Source, StringComparison.OrdinalIgnoreCase);
                    Assert.True(mainWindow.FontFamily.FamilyNames.Count > 0);
                }
                finally
                {
                    SafeForceClose(mainWindow);
                }
            });
        }

        [Fact]
        public void MainWindow_OverviewF5_BeforeTodoLoaded_KeepsInitialTodoBadgeUnchanged()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                MainWindow? win = null;
                try
                {
                    DateTimeOffset seedNow = DateTimeOffset.Now;
                    var seeded = new List<TaskModel>();
                    for (int i = 0; i < 3; i++)
                    {
                        seeded.Add(deps.TaskCoordinator.CreateTask(
                            "角标种子任务" + i, seedNow.AddDays(1).AddHours(i), TaskKind.Manual, now: seedNow));
                    }

                    win = new MainWindow(deps.Services()) { NoTray = true };
                    int initialTodoCount = 3;
                    var overview = Assert.IsType<OverviewView>(win.ActivePageView);
                    Assert.True(overview.UnfinishedCount > 0);
                    Assert.Equal(WorkbenchPageId.Overview, win.CurrentPageId);
                    Assert.False(win.PageCache.ContainsKey(WorkbenchPageId.Todo));

                    win.RunUiTimerTick(seedNow);
                    Assert.Equal(initialTodoCount.ToString(), win.NavTodoBadgeTextControl.Text);
                    Assert.Equal(Visibility.Visible, win.NavTodoBadgeControl.Visibility);
                    Assert.False(win.PageCache.ContainsKey(WorkbenchPageId.Todo));

                    for (int i = 0; i < 3; i++)
                    {
                        Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                        StaRunner.PumpLayout();
                        Assert.Equal(initialTodoCount.ToString(), win.NavTodoBadgeTextControl.Text);
                        Assert.False(win.PageCache.ContainsKey(WorkbenchPageId.Todo));
                    }

                    win.SetTodoBadgeCount(7);
                    Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                    Assert.Equal("7", win.NavTodoBadgeTextControl.Text);
                    Assert.False(win.PageCache.ContainsKey(WorkbenchPageId.Todo));

                    win.RunUiTimerTick(seedNow);
                    Assert.Equal(initialTodoCount.ToString(), win.NavTodoBadgeTextControl.Text);

                    win.NavigateTo(WorkbenchPageId.Nand);
                    Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                    Assert.Equal(initialTodoCount.ToString(), win.NavTodoBadgeTextControl.Text);

                    win.NavigateTo(WorkbenchPageId.Todo);
                    var todo = Assert.IsType<TodoView>(win.ActivePageView);
                    Assert.True(win.PageCache.ContainsKey(WorkbenchPageId.Todo));
                    Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                    Assert.Equal(initialTodoCount.ToString(), win.NavTodoBadgeTextControl.Text);

                    deps.TaskCoordinator.SetTaskStatus(seeded[0].Id, TaskStatusNames.Done, seedNow);
                    Assert.True(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                    Assert.Equal((initialTodoCount - 1).ToString(), win.NavTodoBadgeTextControl.Text);
                }
                finally
                {
                    SafeForceClose(win);
                }
            });
        }

        [Fact]
        public void Links_WriteConflict_SyncsProtectionState_SkipsLoadInvalidatesContextMenuAndBlocksWrites()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                LinksView? view = null;
                Window? host = null;
                try
                {
                    var vm = NewLinksViewModel(deps);
                    view = new LinksView(vm);
                    host = new Window { Width = 1200, Height = 800, WindowStyle = WindowStyle.None, Content = view };
                    host.Show();
                    StaRunner.Pump(30);
                    StaRunner.PumpLayout();

                    var changed = new List<string>();
                    vm.PropertyChanged += (_, e) => { if (e.PropertyName != null) changed.Add(e.PropertyName); };
                    int menuInvalidations = 0;
                    vm.ContextMenuInvalidated += () => menuInvalidations++;

                    void RecoverStore()
                    {
                        deps.Store.BeforeWriteHook = null;
                        deps.Store.AfterWriteHook = null;
                        deps.Store.RecoveryRequired = false;
                        deps.Store.RecoveredFromBackup = false;
                        deps.Store.LastLoadError = string.Empty;
                        vm.ReloadFromStore();
                        Assert.True(vm.CanMutate);
                    }

                    LinkRowView row = LayoutRowById(vm, "l-dev-1");
                    view.OpenContextMenuForRow(row);
                    StaRunner.Pump(20);
                    Assert.True(view.SharedMenu.IsOpen);
                    Assert.NotNull(vm.ContextMenuRow);

                    deps.Store.BeforeWriteHook = op =>
                    {
                        if (op == "Upsert")
                        {
                            deps.Store.RecoveryRequired = true;
                            deps.Store.RecoveredFromBackup = false;
                            deps.Store.LastLoadError = "外部并发写入冲突：links.json 已被外部改写";
                            deps.Store.LastLoadErrorKind = LinkLoadErrorKind.FutureVersion;
                            throw new InvalidOperationException("保存时检测到外部修改");
                        }
                    };

                    int loadsBefore = deps.Store.LoadCalls;
                    int invalidatedBefore = menuInvalidations;
                    changed.Clear();

                    bool saved = vm.SaveLink(new LinkItem { Id = "l-dev-1", Name = "冲突编辑", Url = "https://ci.example.com/pipelines", Group = "研发工具" });
                    Assert.False(saved);
                    Assert.True(vm.RecoveryRequired);
                    Assert.False(vm.CanMutate);
                    Assert.Contains("外部并发写入冲突", vm.RecoveryNoticeText);
                    Assert.False(string.IsNullOrWhiteSpace(vm.LastDialogError));
                    Assert.Contains("保存失败", vm.NoticeText);
                    Assert.Equal(loadsBefore, deps.Store.LoadCalls);
                    Assert.True(menuInvalidations > invalidatedBefore);
                    Assert.Null(vm.ContextMenuRow);
                    Assert.False(view.SharedMenu.IsOpen);
                    Assert.Contains(nameof(vm.RecoveryRequired), changed);
                    Assert.Contains("RecoveredFromBackup", changed);
                    Assert.Contains(nameof(vm.RecoveryNoticeText), changed);
                    Assert.Contains(nameof(vm.CanMutate), changed);
                    Assert.Equal("CI 构建看板", vm.FindById("l-dev-1")!.Name);

                    deps.Store.BeforeWriteHook = null;
                    int upserts = deps.Store.UpsertCalls;
                    int deletes = deps.Store.DeleteCalls;
                    int moves = deps.Store.MoveCalls;
                    int renames = deps.Store.RenameCalls;
                    int loads = deps.Store.LoadCalls;
                    int confirmCalls = deps.Dialogs.DeleteConfirmCalls;

                    Assert.False(vm.SaveLink(new LinkItem { Name = "后续", Url = "https://later.example.com" }));
                    Assert.False(vm.DeleteLink("l-dev-2"));
                    Assert.False(vm.MoveLink("l-dev-2", -1));
                    Assert.Null(vm.RenameGroup("研发工具", "被阻止的新组名"));
                    vm.AddLink();
                    vm.EditLink("l-dev-1");

                    Assert.Equal(upserts, deps.Store.UpsertCalls);
                    Assert.Equal(deletes, deps.Store.DeleteCalls);
                    Assert.Equal(moves, deps.Store.MoveCalls);
                    Assert.Equal(renames, deps.Store.RenameCalls);
                    Assert.Equal(loads, deps.Store.LoadCalls);
                    Assert.Equal(confirmCalls, deps.Dialogs.DeleteConfirmCalls);

                    RecoverStore();
                    deps.Store.BeforeWriteHook = op =>
                    {
                        if (op == "Delete")
                        {
                            deps.Store.RecoveryRequired = true;
                            deps.Store.LastLoadError = "删除时外部版本冲突";
                            throw new InvalidOperationException("delete conflict");
                        }
                    };
                    loadsBefore = deps.Store.LoadCalls;
                    Assert.False(vm.DeleteLink("l-dev-2"));
                    Assert.True(vm.RecoveryRequired);
                    Assert.False(vm.CanMutate);
                    Assert.Equal(loadsBefore, deps.Store.LoadCalls);

                    RecoverStore();
                    deps.Store.BeforeWriteHook = op =>
                    {
                        if (op == "MoveInGroup")
                        {
                            deps.Store.RecoveryRequired = true;
                            deps.Store.LastLoadError = "排序时外部版本冲突";
                            throw new InvalidOperationException("move conflict");
                        }
                    };
                    loadsBefore = deps.Store.LoadCalls;
                    Assert.False(vm.MoveLink("l-dev-2", -1));
                    Assert.True(vm.RecoveryRequired);
                    Assert.False(vm.CanMutate);
                    Assert.Equal(loadsBefore, deps.Store.LoadCalls);

                    RecoverStore();
                    deps.Store.BeforeWriteHook = op =>
                    {
                        if (op == "RenameGroup")
                        {
                            deps.Store.RecoveryRequired = true;
                            deps.Store.LastLoadError = "重命名时外部版本冲突";
                            throw new InvalidOperationException("rename conflict");
                        }
                    };
                    loadsBefore = deps.Store.LoadCalls;
                    Assert.Null(vm.RenameGroup("研发工具", "冲突组名"));
                    Assert.True(vm.RecoveryRequired);
                    Assert.False(vm.CanMutate);
                    Assert.Equal(loadsBefore, deps.Store.LoadCalls);

                    RecoverStore();
                    int itemsCountBefore = vm.Items.Count;
                    deps.Store.AfterWriteHook = op =>
                    {
                        if (op == "Upsert")
                        {
                            deps.Store.RecoveryRequired = true;
                            deps.Store.LastLoadError = "收尾复核备份不可读，进入只读保护";
                        }
                    };
                    loadsBefore = deps.Store.LoadCalls;
                    Assert.True(vm.SaveLink(new LinkItem { Name = "静默保护项", Url = "https://silent.example.com", Group = "研发工具" }));
                    Assert.True(vm.RecoveryRequired);
                    Assert.False(vm.CanMutate);
                    Assert.Equal(loadsBefore, deps.Store.LoadCalls);
                    Assert.Equal(itemsCountBefore, vm.Items.Count);
                    Assert.Contains(deps.Store.Snapshot(), i => i.Name == "静默保护项");
                    Assert.Contains("收尾复核备份不可读", vm.RecoveryNoticeText);

                    RecoverStore();
                    deps.Store.AfterWriteHook = op =>
                    {
                        if (op == "Delete")
                        {
                            deps.Store.RecoveryRequired = true;
                            deps.Store.LastLoadError = "删除后复核进入只读保护";
                        }
                    };
                    loadsBefore = deps.Store.LoadCalls;
                    Assert.True(vm.DeleteLink("l-default-3"));
                    Assert.True(vm.RecoveryRequired);
                    Assert.False(vm.CanMutate);
                    Assert.Equal(loadsBefore, deps.Store.LoadCalls);
                    Assert.DoesNotContain(deps.Store.Snapshot(), i => i.Id == "l-default-3");

                    deps.Store.AfterWriteHook = null;
                    deps.Store.RecoveredFromBackup = true;
                    deps.Store.RecoveryRequired = false;
                    deps.Store.LastLoadError = "主文件损坏已从备份恢复";
                    changed.Clear();
                    vm.ReloadFromStore();
                    Assert.False(vm.RecoveryRequired);
                    Assert.True(vm.CanMutate);
                    Assert.Contains("RecoveredFromBackup", changed);
                    Assert.Contains("RecoveryRequired", changed);
                    Assert.Contains("RecoveryNoticeText", changed);
                    Assert.Contains("CanMutate", changed);
                    Assert.Contains("主文件损坏已从备份恢复", vm.RecoveryNoticeText);
                }
                finally
                {
                    SafeCloseWindow(host);
                    view?.Dispose();
                }
            });
        }

        [Fact]
        public void Links_ReadOnlyMode_DisablesRenderedRowEditAndGroupRenameButtons()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                LinksView? view = null;
                Window? host = null;
                try
                {
                    var vm = NewLinksViewModel(deps);
                    view = new LinksView(vm);
                    host = new Window { Width = 1200, Height = 800, WindowStyle = WindowStyle.None, Content = view };
                    host.Show();
                    StaRunner.Pump(50);
                    view.ColumnsHost.UpdateLayout();
                    StaRunner.PumpLayout();

                    Assert.True(vm.CanMutate);
                    Border devRowBorder = FindVisualChildren<Border>(view.ColumnsHost)
                        .First(b => b.Name == "LinkRowCard" && ((LinkRowView)b.DataContext).Id == "l-dev-1");
                    Button editButton = FindVisualChildren<Button>(devRowBorder).Single(b => Equals(b.Tag, "Edit"));
                    Assert.True(editButton.IsEnabled);

                    List<Button> renameButtons = FindVisualChildren<Button>(view.ColumnsHost).Where(b => Equals(b.Tag, "RenameGroup")).ToList();
                    Button devRename = renameButtons.Single(b => ((LinkGroupCardView)b.DataContext).GroupName == "研发工具");
                    Button defaultRename = renameButtons.Single(b => ((LinkGroupCardView)b.DataContext).GroupName == LinkItem.DefaultGroup);
                    Assert.True(devRename.IsEnabled);
                    Assert.Equal(Visibility.Visible, devRename.Visibility);
                    Assert.Equal(Visibility.Collapsed, defaultRename.Visibility);

                    deps.Store.RecoveryRequired = true;
                    deps.Store.LastLoadError = "写入冲突触发只读保护";
                    deps.Store.RecoveredFromBackup = false;
                    vm.RefreshRecoveryState();
                    StaRunner.PumpLayout();
                    view.ColumnsHost.UpdateLayout();

                    Assert.False(vm.CanMutate);
                    Assert.False(editButton.IsEnabled);
                    Assert.False(devRename.IsEnabled);
                    Assert.False(defaultRename.IsEnabled);
                    Assert.Equal(Visibility.Visible, devRename.Visibility);
                    Assert.Equal(Visibility.Collapsed, defaultRename.Visibility);

                    LinkRowView dev2 = LayoutRowById(vm, "l-dev-2");
                    view.OpenContextMenuForRow(dev2);
                    StaRunner.Pump(20);
                    Assert.True(view.SharedMenu.IsOpen);
                    Assert.True(((MenuItem)view.SharedMenu.Items[0]).IsEnabled);
                    Assert.True(((MenuItem)view.SharedMenu.Items[1]).IsEnabled);
                    for (int i = 2; i <= 5; i++)
                    {
                        Assert.False(((MenuItem)view.SharedMenu.Items[i]).IsEnabled);
                    }
                    vm.InvalidateContextMenu();

                    deps.Store.RecoveryRequired = false;
                    deps.Store.LastLoadError = string.Empty;
                    vm.RefreshRecoveryState();
                    StaRunner.PumpLayout();
                    Assert.True(vm.CanMutate);
                    Assert.True(editButton.IsEnabled);
                    Assert.True(devRename.IsEnabled);
                }
                finally
                {
                    SafeCloseWindow(host);
                    view?.Dispose();
                }
            });
        }

        [Fact]
        public void Links_ContextMenuDelete_FlushesPendingSearchBeforeGenerationAndVisibilityCheck()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                LinksView? view = null;
                try
                {
                    var vm = NewLinksViewModel(deps);
                    view = new LinksView(vm);
                    vm.ConfirmDeleteOverride = _ => true;

                    LinkRowView target = LayoutRowById(vm, "l-default-2");
                    Assert.True(vm.TryPrepareContextMenu(target));
                    long oldGen = vm.LayoutGeneration;
                    Assert.Equal(oldGen, vm.ContextMenuOpenGeneration);

                    vm.OnSearchTextChanged("CI");
                    Assert.True(vm.SearchDebouncePending);
                    Assert.Contains("l-default-2", vm.VisibleRowIds);

                    int deletesBefore = deps.Store.DeleteCalls;
                    Assert.False(vm.ExecuteContextMenuAction("Delete", "l-default-2", oldGen));
                    Assert.False(vm.SearchDebouncePending);
                    Assert.DoesNotContain("l-default-2", vm.VisibleRowIds);
                    Assert.True(vm.LayoutGeneration > oldGen);
                    Assert.Equal(deletesBefore, deps.Store.DeleteCalls);
                    Assert.NotNull(vm.FindById("l-default-2"));
                    Assert.NotNull(deps.Store.Snapshot().FirstOrDefault(i => i.Id == "l-default-2"));
                    Assert.Equal(0, deps.Dialogs.DeleteConfirmCalls);

                    vm.SetSearchImmediate(string.Empty);
                    LinkRowView target2 = LayoutRowById(vm, "l-default-2");
                    Assert.True(vm.TryPrepareContextMenu(target2));
                    vm.OnSearchTextChanged("制品库");
                    Assert.True(vm.SearchDebouncePending);
                    Assert.False(vm.ExecuteContextMenuAction("Delete"));
                    Assert.Equal(deletesBefore, deps.Store.DeleteCalls);
                    Assert.NotNull(deps.Store.Snapshot().FirstOrDefault(i => i.Id == "l-default-2"));

                    vm.SetSearchImmediate(string.Empty);
                    long genOpen = vm.LayoutGeneration;
                    vm.OnSearchTextChanged("CI");
                    Assert.False(vm.ExecuteContextMenuAction("Open", "l-default-2", genOpen));
                    Assert.False(vm.ExecuteContextMenuAction("Copy", "l-default-2", genOpen));
                    Assert.Equal(0, deps.Launcher.EnqueueCalls);
                    Assert.Equal(0, deps.Store.DeleteCalls);

                    vm.SetSearchImmediate(string.Empty);
                    LinkRowView visibleTarget = LayoutRowById(vm, "l-default-2");
                    Assert.True(vm.TryPrepareContextMenu(visibleTarget));
                    Assert.True(vm.ExecuteContextMenuAction("Delete", visibleTarget.Id, vm.LayoutGeneration));
                    Assert.Equal(1, deps.Store.DeleteCalls);
                    Assert.Null(deps.Store.Snapshot().FirstOrDefault(i => i.Id == "l-default-2"));
                }
                finally
                {
                    view?.Dispose();
                }
            });
        }

        [Fact]
        public void Links_DrainLaunchResults_RejectedQueueFull_SurfacesWarningWithoutOverwritingNewerFailure()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                LinksViewModel? vm = null;
                try
                {
                    vm = NewLinksViewModel(deps);
                    vm.OpenLink("l-default-1");
                    long seq1 = deps.Launcher.LastRequestSeq;
                    Assert.Equal(seq1, vm.LastLaunchSeq);

                    deps.Launcher.PushResult(new LinkLaunchResult
                    {
                        RequestSeq = seq1,
                        Kind = LinkLaunchKind.Url,
                        Status = LinkLaunchStatus.RejectedQueueFull,
                        Message = string.Empty
                    });
                    vm.DrainLaunchResults();
                    Assert.True(vm.LaunchFailureNoticeActive);
                    Assert.True(vm.NoticeVisible);
                    Assert.Equal(NoticeTone.Warning, vm.NoticeTone);
                    Assert.Contains("队列", vm.NoticeText);
                    Assert.Equal(seq1, vm.LastFailureSeq);

                    vm.OpenLink("l-default-2");
                    long seq2 = deps.Launcher.LastRequestSeq;
                    Assert.True(seq2 > seq1);
                    Assert.False(vm.LaunchFailureNoticeActive);

                    deps.Launcher.PushResult(new LinkLaunchResult
                    {
                        RequestSeq = seq2,
                        Kind = LinkLaunchKind.Url,
                        Status = LinkLaunchStatus.Failed,
                        Message = "较新的浏览器启动失败"
                    });
                    vm.DrainLaunchResults();
                    Assert.True(vm.LaunchFailureNoticeActive);
                    Assert.Equal(NoticeTone.Error, vm.NoticeTone);
                    Assert.Contains("较新的浏览器启动失败", vm.NoticeText);
                    Assert.Equal(seq2, vm.LastFailureSeq);

                    deps.Launcher.PushResult(new LinkLaunchResult
                    {
                        RequestSeq = seq1,
                        Kind = LinkLaunchKind.Url,
                        Status = LinkLaunchStatus.RejectedQueueFull,
                        Message = "旧的队列满提示不应覆盖新失败"
                    });
                    deps.Launcher.PushResult(new LinkLaunchResult
                    {
                        RequestSeq = seq2,
                        Kind = LinkLaunchKind.Url,
                        Status = LinkLaunchStatus.RejectedQueueFull,
                        Message = "同序号队列满提示不应覆盖新失败"
                    });
                    vm.DrainLaunchResults();
                    StaRunner.Pump(80);
                    Assert.True(vm.LaunchFailureNoticeActive);
                    Assert.Equal(NoticeTone.Error, vm.NoticeTone);
                    Assert.Contains("较新的浏览器启动失败", vm.NoticeText);
                    Assert.Equal(seq2, vm.LastFailureSeq);

                    vm.DismissNotice();
                    deps.Launcher.EnqueueAccepted = false;
                    deps.Launcher.EnqueueRejectReason = "同步队列已满，请稍候";
                    vm.OpenLink("l-default-3");
                    long seq3 = deps.Launcher.LastRequestSeq;
                    Assert.True(vm.LaunchFailureNoticeActive);
                    Assert.Equal(NoticeTone.Warning, vm.NoticeTone);
                    Assert.Contains("同步队列已满，请稍候", vm.NoticeText);

                    deps.Launcher.PushResult(new LinkLaunchResult
                    {
                        RequestSeq = seq3,
                        Kind = LinkLaunchKind.Url,
                        Status = LinkLaunchStatus.RejectedQueueFull,
                        Message = "排重时不应替换的异步重复队列满提示"
                    });
                    vm.DrainLaunchResults();
                    Assert.Contains("同步队列已满，请稍候", vm.NoticeText);
                    Assert.DoesNotContain("异步重复队列满提示", vm.NoticeText);
                }
                finally
                {
                    vm?.Dispose();
                }
            });
        }

        [Fact]
        public void Dialogs_DialogLinkWindow_ParameterlessConstructor_DoesNotLeakLauncherThreads()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var warm = new DialogLinkWindow();
                try
                {
                    warm.Show();
                    StaRunner.PumpLayout();
                    Assert.True(warm.IsVisible);
                }
                finally
                {
                    SafeCloseWindow(warm);
                }
                StaRunner.Pump(100);

                int launcherThreadsBefore = CountLauncherThreads();
                int totalThreadsBefore = CountProcessThreads();

                for (int i = 0; i < 5; i++)
                {
                    var dlg = new DialogLinkWindow();
                    try
                    {
                        Assert.Equal("新增网址", dlg.Title);
                        dlg.NameText = "回归链接" + i;
                        dlg.UrlText = "https://example.com/thread-test/" + i;
                        Assert.True(dlg.ValidateInputs());
                        Assert.True(dlg.IsUrlValid);
                        dlg.Show();
                        StaRunner.PumpLayout();
                        Assert.True(dlg.IsVisible);
                    }
                    finally
                    {
                        SafeCloseWindow(dlg);
                    }
                    Assert.False(dlg.IsVisible);
                    StaRunner.Pump(20);
                }

                StaRunner.Pump(200);
                int launcherThreadsAfter = CountLauncherThreads();
                int totalThreadsAfter = CountProcessThreads();
                Assert.Equal(launcherThreadsBefore, launcherThreadsAfter);
                Assert.True(totalThreadsAfter - totalThreadsBefore < 5,
                    $"Process thread count grew from {totalThreadsBefore} to {totalThreadsAfter} (delta {totalThreadsAfter - totalThreadsBefore}).");
            });
        }

        [Fact]
        public void QuickJumpCatalog_SearchMatchesAllCasesAndGroupQueries()
        {
            IReadOnlyList<QuickJumpItem> all = QuickJumpCatalog.Search(string.Empty);
            Assert.Equal(10, all.Count);
            Assert.Equal(WorkbenchPageId.Overview, all[0].PageId);
            Assert.Equal(WorkbenchPageId.Settings, all[9].PageId);
            Assert.Equal(10, QuickJumpCatalog.Search(null).Count);
            Assert.Equal(10, QuickJumpCatalog.Search("   \t  ").Count);

            var cases = new (string Query, WorkbenchPageId Expected)[]
            {
                ("排期", WorkbenchPageId.Schedule),
                ("项期", WorkbenchPageId.Schedule),
                ("pq", WorkbenchPageId.Schedule),
                ("xmpq", WorkbenchPageId.Schedule),
                ("gantt", WorkbenchPageId.Schedule),
                ("甘特图", WorkbenchPageId.Schedule),
                ("设置", WorkbenchPageId.Settings),
                ("sz", WorkbenchPageId.Settings),
                ("cfg", WorkbenchPageId.Settings),
                ("常用网址", WorkbenchPageId.Links),
                ("常址", WorkbenchPageId.Links),
                ("cywz", WorkbenchPageId.Links),
                ("url", WorkbenchPageId.Links),
                ("待办", WorkbenchPageId.Todo),
                ("db", WorkbenchPageId.Todo),
                ("todo", WorkbenchPageId.Todo),
                ("AI 用量", WorkbenchPageId.Usage),
                ("aiyl", WorkbenchPageId.Usage),
                ("trae", WorkbenchPageId.Usage),
                ("总览", WorkbenchPageId.Overview),
                ("zl", WorkbenchPageId.Overview),
                ("nand", WorkbenchPageId.Nand),
                ("ndjs", WorkbenchPageId.Nand),
                ("烘烤", WorkbenchPageId.Bake),
                ("qy", WorkbenchPageId.Bake),
                ("blk", WorkbenchPageId.UsedBlocks),
                ("bqd", WorkbenchPageId.UsedBlocks),
                ("dppm", WorkbenchPageId.Dppm),
                ("dpjs", WorkbenchPageId.Dppm),
                ("工程 排期", WorkbenchPageId.Schedule)
            };

            foreach (var c in cases)
            {
                IReadOnlyList<QuickJumpItem> hits = QuickJumpCatalog.Search(c.Query);
                Assert.True(hits.Count > 0, $"Query '{c.Query}' returned no matches.");
                Assert.True(hits[0].PageId == c.Expected, $"Query '{c.Query}' expected {c.Expected} first, got {hits[0].PageId}.");
            }

            IReadOnlyList<QuickJumpItem> dailyHits = QuickJumpCatalog.Search("日常");
            Assert.Equal(
                new[] { WorkbenchPageId.Overview, WorkbenchPageId.Todo, WorkbenchPageId.Links, WorkbenchPageId.Usage },
                dailyHits.Select(i => i.PageId).ToArray());

            IReadOnlyList<QuickJumpItem> toolsHits = QuickJumpCatalog.Search("工程");
            Assert.Equal(
                new[] { WorkbenchPageId.Nand, WorkbenchPageId.Bake, WorkbenchPageId.UsedBlocks, WorkbenchPageId.Schedule, WorkbenchPageId.Dppm },
                toolsHits.Select(i => i.PageId).ToArray());

            Assert.Empty(QuickJumpCatalog.Search("zzzzzz"));
            IReadOnlyList<QuickJumpItem> softHyphenAll = QuickJumpCatalog.Search("\u00AD");
            Assert.Equal(
                QuickJumpCatalog.All.Select(i => i.PageId).ToArray(),
                softHyphenAll.Select(i => i.PageId).ToArray());
            IReadOnlyList<QuickJumpItem> softHyphenPq = QuickJumpCatalog.Search("p\u00ADq");
            Assert.Equal(new[] { WorkbenchPageId.Schedule }, softHyphenPq.Select(i => i.PageId).ToArray());
            Assert.Equal(105, QuickJumpCatalog.GetTokenScore(QuickJumpCatalog.All[0], string.Empty));
            Assert.Equal(0, QuickJumpCatalog.TestSubsequence("abcd", string.Empty));
            Assert.Equal(-1, QuickJumpCatalog.TestSubsequence("ab", "abc"));
            Assert.Equal(3, QuickJumpCatalog.TestSubsequence("xaxb", "ab"));
        }

        [Fact]
        public void Shell_QuickJumpOverlay_KeyboardMouseThemeAndNoShadow()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new TestDeps();
                MainWindow? win = null;
                try
                {
                    win = new MainWindow(deps.Services()) { NoTray = true, ConfirmCloseOnExit = false };
                    win.Show();
                    StaRunner.PumpLayout();

                    Assert.False(win.IsQuickJumpOpen);
                    Assert.Equal(Visibility.Collapsed, win.QuickJumpOverlayControl.Visibility);
                    object? itemsSourceBefore = win.QuickJumpListControl.ItemsSource;
                    Assert.NotNull(itemsSourceBefore);

                    // No DropShadowEffect anywhere inside QuickJumpOverlay
                    Assert.Null(win.QuickJumpCardControl.Effect);
                    Assert.All(
                        FindVisualChildren<FrameworkElement>(win.QuickJumpOverlayControl),
                        el => Assert.IsNotType<System.Windows.Media.Effects.DropShadowEffect>(el.Effect));

                    // Focus ThemeToggle before opening to verify focus restoration
                    win.ThemeToggleButton.Focus();
                    StaRunner.PumpLayout();

                    // Ctrl+K opens with 10 items & placeholder visible
                    Assert.True(win.TryHandleShortcut(Key.K, ModifierKeys.Control));
                    StaRunner.PumpLayout();
                    Assert.True(win.IsQuickJumpOpen);
                    Assert.Equal(Visibility.Visible, win.QuickJumpOverlayControl.Visibility);
                    Assert.Equal(10, win.QuickJumpListControl.Items.Count);
                    Assert.Equal(Visibility.Visible, win.QuickJumpPlaceholderControl.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.QuickJumpEmptyControl.Visibility);
                    Assert.Same(itemsSourceBefore, win.QuickJumpListControl.ItemsSource);

                    // Filter 'pq' selects Schedule and hides placeholder
                    win.QuickJumpInputControl.Text = "pq";
                    StaRunner.PumpLayout();
                    Assert.Equal(Visibility.Collapsed, win.QuickJumpPlaceholderControl.Visibility);
                    Assert.Equal(WorkbenchPageId.Schedule, Assert.IsType<QuickJumpItem>(win.QuickJumpListControl.SelectedItem).PageId);

                    // No-match shows empty hint
                    win.QuickJumpInputControl.Text = "zzzzzz";
                    StaRunner.PumpLayout();
                    Assert.Equal(Visibility.Visible, win.QuickJumpEmptyControl.Visibility);
                    Assert.Empty(win.QuickJumpListControl.Items);

                    // Wrap-around Up/Down on '日常' (4 items)
                    win.QuickJumpInputControl.Text = "日常";
                    StaRunner.PumpLayout();
                    Assert.Equal(4, win.QuickJumpListControl.Items.Count);
                    Assert.Equal(0, win.QuickJumpListControl.SelectedIndex);
                    Assert.True(win.TryHandleShortcut(Key.Up, ModifierKeys.None));
                    Assert.Equal(3, win.QuickJumpListControl.SelectedIndex);
                    Assert.True(win.TryHandleShortcut(Key.Down, ModifierKeys.None));
                    Assert.Equal(0, win.QuickJumpListControl.SelectedIndex);
                    Assert.True(win.TryHandleShortcut(Key.Down, ModifierKeys.None));
                    Assert.Equal(1, win.QuickJumpListControl.SelectedIndex);

                    // F5 ignored while quick jump is open
                    int refreshBefore = win.RefreshCount;
                    Assert.False(win.TryHandleShortcut(Key.F5, ModifierKeys.None));
                    Assert.Equal(refreshBefore, win.RefreshCount);

                    // Enter navigates to selected item (Todo) and closes
                    Assert.True(win.TryHandleShortcut(Key.Return, ModifierKeys.None));
                    Assert.False(win.IsQuickJumpOpen);
                    Assert.Equal(WorkbenchPageId.Todo, win.CurrentPageId);

                    // Ctrl+K toggles closed and restores focus
                    win.ThemeToggleButton.Focus();
                    StaRunner.PumpLayout();
                    Assert.True(win.TryHandleShortcut(Key.K, ModifierKeys.Control));
                    Assert.True(win.IsQuickJumpOpen);
                    Assert.True(win.TryHandleShortcut(Key.K, ModifierKeys.Control));
                    Assert.False(win.IsQuickJumpOpen);
                    Assert.Same(win.ThemeToggleButton, Keyboard.FocusedElement);

                    // Esc closes and restores focus
                    win.ThemeToggleButton.Focus();
                    StaRunner.PumpLayout();
                    win.OpenQuickJump();
                    Assert.True(win.IsQuickJumpOpen);
                    Assert.True(win.TryHandleShortcut(Key.Escape, ModifierKeys.None));
                    Assert.False(win.IsQuickJumpOpen);
                    Assert.Same(win.ThemeToggleButton, Keyboard.FocusedElement);

                    // Clicking overlay backdrop closes and restores focus
                    win.ThemeToggleButton.Focus();
                    StaRunner.PumpLayout();
                    win.OpenQuickJump();
                    StaRunner.PumpLayout();
                    var mouseDown = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    {
                        RoutedEvent = UIElement.MouseLeftButtonDownEvent,
                        Source = win.QuickJumpOverlayControl
                    };
                    win.QuickJumpOverlayControl.RaiseEvent(mouseDown);
                    Assert.True(mouseDown.Handled);
                    Assert.False(win.IsQuickJumpOpen);
                    Assert.Same(win.ThemeToggleButton, Keyboard.FocusedElement);

                    // Clicking a visual child inside a ListBoxItem navigates and closes
                    win.OpenQuickJump();
                    win.QuickJumpInputControl.Text = "sz";
                    StaRunner.PumpLayout();
                    var firstContainer = Assert.IsType<ListBoxItem>(
                        win.QuickJumpListControl.ItemContainerGenerator.ContainerFromIndex(0));
                    TextBlock itemChild = FindVisualChildren<TextBlock>(firstContainer).First();
                    var clickArgs = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                    {
                        RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent,
                        Source = itemChild
                    };
                    win.QuickJumpListControl.RaiseEvent(clickArgs);
                    Assert.True(clickArgs.Handled);
                    Assert.False(win.IsQuickJumpOpen);
                    Assert.Equal(WorkbenchPageId.Settings, win.CurrentPageId);

                    // PreviewKeyDown routing handles Escape and unwraps Key.ImeProcessed safely
                    PresentationSource src = PresentationSource.FromVisual(win)
                        ?? throw new InvalidOperationException("MainWindow has no presentation source.");
                    win.OpenQuickJump();
                    Assert.True(win.IsQuickJumpOpen);
                    var imeArgs = new KeyEventArgs(Keyboard.PrimaryDevice, src, 0, Key.ImeProcessed)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent
                    };
                    win.RaiseEvent(imeArgs);
                    Assert.False(imeArgs.Handled);
                    Assert.True(win.IsQuickJumpOpen);
                    var escArgs = new KeyEventArgs(Keyboard.PrimaryDevice, src, 0, Key.Escape)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent
                    };
                    win.RaiseEvent(escArgs);
                    Assert.True(escArgs.Handled);
                    Assert.False(win.IsQuickJumpOpen);

                    // Theme switch Light -> Dark -> Light preserves ItemsSource reference and zero resets
                    win.OpenQuickJump();
                    StaRunner.PumpLayout();
                    int resets = 0;
                    NotifyCollectionChangedEventHandler onReset = (_, e) =>
                    {
                        if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
                    };
                    ((INotifyCollectionChanged)win.QuickJumpListControl.Items).CollectionChanged += onReset;
                    try
                    {
                        win.ApplyTheme(WorkbenchTheme.Dark, persist: false);
                        StaRunner.PumpLayout();
                        win.ApplyTheme(WorkbenchTheme.Light, persist: false);
                        StaRunner.PumpLayout();
                    }
                    finally
                    {
                        ((INotifyCollectionChanged)win.QuickJumpListControl.Items).CollectionChanged -= onReset;
                    }
                    Assert.Same(itemsSourceBefore, win.QuickJumpListControl.ItemsSource);
                    Assert.Equal(0, resets);
                    Assert.All(
                        FindVisualChildren<FrameworkElement>(win.QuickJumpOverlayControl),
                        el => Assert.IsNotType<System.Windows.Media.Effects.DropShadowEffect>(el.Effect));

                    // Navigating programmatically closes quick jump
                    win.NavigateTo(WorkbenchPageId.Overview);
                    Assert.False(win.IsQuickJumpOpen);
                }
                finally
                {
                    SafeForceClose(win);
                    ResetToLight();
                }
            });
        }
    }
}
