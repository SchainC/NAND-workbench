using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Workbench.Core.Contracts;
using Workbench.Desktop;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Features;
using Workbench.Desktop.Features.Bake;
using Workbench.Desktop.Features.Notifications;
using Workbench.Desktop.Features.Overview;
using Workbench.Desktop.Features.Settings;
using Workbench.Desktop.Features.Todo;
using Workbench.Desktop.Shell;
using Xunit;
using Forms = System.Windows.Forms;

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class M2DesktopTests
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenThread(uint desiredAccess, bool inheritHandle, uint threadId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetThreadDescription(IntPtr hThread, out IntPtr ppszThreadDescription);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr hObject);

        private sealed class M2Deps
        {
            public M2Deps(string? stateDir = null, ITaskStateCoordinator? coordinator = null)
            {
                StateDir = stateDir ?? StaRunner.NewTempStateDir();
                Coordinator = coordinator ?? M2TestFactories.CreateRealCoordinator(StateDir);
            }

            public string StateDir { get; }
            public ITaskStateCoordinator Coordinator { get; }
            public FakePreferencesStore Preferences { get; } = new FakePreferencesStore();
            public FakeLinkStore Store { get; } = new FakeLinkStore(seedSamples: false);
            public FakeLinkUrlValidator Validator { get; } = new FakeLinkUrlValidator();
            public FakeLinkLauncher Launcher { get; } = new FakeLinkLauncher();
            public FakeLinkLayoutPlanner Planner { get; } = new FakeLinkLayoutPlanner();
            public ITaskRowSync RowSync { get; } = new Workbench.Core.TaskGrid.TaskRowSync();
            public FakeLinkDialogService Dialogs { get; } = new FakeLinkDialogService();
            public IBakeEngine BakeEngine { get; } = new Workbench.Core.Bake.BakeEngine();
            public FakePathProbeService Probe { get; } = new FakePathProbeService();
            public FakeShellFolderLauncher FolderLauncher { get; } = new FakeShellFolderLauncher();
            public FakeTaskDialogService TaskDialogs { get; } = new FakeTaskDialogService();

            public WorkbenchServices Services() => new WorkbenchServices(
                Preferences, Store, Validator, Launcher, Planner, RowSync, Dialogs,
                taskCoordinator: Coordinator,
                bakeEngine: BakeEngine,
                pathProbe: Probe,
                folderLauncher: FolderLauncher,
                taskDialogService: TaskDialogs);
        }

        private static void ResetToLight() => ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);

        private static void SafeClose(Window? window)
        {
            if (window == null) return;
            try { window.Close(); } catch (InvalidOperationException) { }
        }

        private static void SafeForceClose(MainWindow? window)
        {
            if (window == null) return;
            try { window.ForceClose(); } catch (InvalidOperationException) { }
        }

        private static void CleanupTempDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch
            {
            }
        }

        private static Color BrushColor(DependencyObject element, DependencyProperty property)
        {
            var brush = Assert.IsType<SolidColorBrush>(element.GetValue(property));
            return brush.Color;
        }

        private static Color ThemeBrushColor(WorkbenchTheme theme, string key)
        {
            string path = theme == WorkbenchTheme.Dark ? "Resources/Theme.Dark.xaml" : "Resources/Theme.Light.xaml";
            var dict = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Workbench.Desktop;component/" + path, UriKind.Absolute)
            };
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
                    int hr = GetThreadDescription(hThread, out IntPtr descPtr);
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

        private static void RaiseClick(object element) =>
            Assert.IsAssignableFrom<UIElement>(element).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        private static void RaiseLeftUp(FrameworkElement element) =>
            element.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            {
                RoutedEvent = UIElement.MouseLeftButtonUpEvent
            });

        [Fact]
        public void Overview_DualGrids_ZeroItemsSourceSwapOnRefreshAndTheme_AndNoCollectionReset()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                DateTimeOffset now = DateTimeOffset.Now;
                coord.CreateTask("NAND-A", now.AddHours(2), TaskKind.NandEta, binding: new TaskBindingModel { Die = "D0" });
                coord.CreateTask("Bake-B", now.AddHours(3), TaskKind.Bake);
                coord.CreateTask("个人-1", now.AddHours(4), TaskKind.Manual);
                coord.CreateTask("个人-2", now.AddHours(5), TaskKind.Manual);

                var view = new OverviewView(coord, new Workbench.Core.TaskGrid.TaskRowSync());
                try
                {
                    Assert.IsType<BatchObservableCollection<TaskRowItem>>(view.PrimaryGrid.ItemsSource);
                    Assert.IsType<BatchObservableCollection<TaskRowItem>>(view.SecondaryGrid.ItemsSource);
                    Assert.Same(view.PrimaryRows, view.PrimaryGrid.ItemsSource);
                    Assert.Same(view.TestRows, view.PrimaryGrid.ItemsSource);
                    Assert.Same(view.SecondaryRows, view.SecondaryGrid.ItemsSource);
                    Assert.Same(view.PersonalRows, view.SecondaryGrid.ItemsSource);
                    Assert.Equal(2, view.PrimaryRows.Count);
                    Assert.Equal(2, view.SecondaryRows.Count);
                    Assert.Equal(4, view.UnfinishedCount);

                    object primarySource = view.PrimaryGrid.ItemsSource!;
                    object secondarySource = view.SecondaryGrid.ItemsSource!;
                    int collectionEvents = 0;
                    int resetEvents = 0;
                    NotifyCollectionChangedEventHandler handler = (_, e) =>
                    {
                        collectionEvents++;
                        if (e.Action == NotifyCollectionChangedAction.Reset) resetEvents++;
                    };
                    view.TestRows.CollectionChanged += handler;
                    view.PersonalRows.CollectionChanged += handler;
                    try
                    {
                        view.RefreshPage();
                        Assert.Same(primarySource, view.PrimaryGrid.ItemsSource);
                        Assert.Same(secondarySource, view.SecondaryGrid.ItemsSource);

                        ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Dark);
                        view.UpdateLayout();
                        StaRunner.PumpLayout();
                        Assert.Same(primarySource, view.PrimaryGrid.ItemsSource);
                        Assert.Same(secondarySource, view.SecondaryGrid.ItemsSource);

                        ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                        view.UpdateLayout();
                        StaRunner.PumpLayout();
                        Assert.Same(primarySource, view.PrimaryGrid.ItemsSource);
                        Assert.Same(secondarySource, view.SecondaryGrid.ItemsSource);

                        coord.CreateTask("NAND-C", now.AddHours(6), TaskKind.NandEta, binding: new TaskBindingModel { Die = "D1" });
                        view.RefreshPage();
                        Assert.Same(primarySource, view.PrimaryGrid.ItemsSource);
                        Assert.Same(secondarySource, view.SecondaryGrid.ItemsSource);
                        Assert.Equal(3, view.TestRows.Count);
                        Assert.Equal(0, resetEvents);
                    }
                    finally
                    {
                        view.TestRows.CollectionChanged -= handler;
                        view.PersonalRows.CollectionChanged -= handler;
                    }
                }
                finally
                {
                    ResetToLight();
                }
            });
        }

        [Fact]
        public void Overview_KpiCards_ClickAndInvoke_NavigateToTodoWithMatchingBucket()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                var view = new OverviewView(coord, new Workbench.Core.TaskGrid.TaskRowSync());
                var buckets = new List<TaskFilterBucket>();
                view.NavigateToTodoCallback = b => buckets.Add(b);
                var invoked = new List<TaskFilterBucket>();
                view.KpiInvoked += b => invoked.Add(b);

                RaiseLeftUp(Assert.IsType<Border>(view.FindName("KpiTodayCard")));
                RaiseLeftUp(Assert.IsType<Border>(view.FindName("KpiWeekCard")));
                RaiseLeftUp(Assert.IsType<Border>(view.FindName("KpiOverdueCard")));

                Assert.Equal(
                    new[] { TaskFilterBucket.Today, TaskFilterBucket.Week, TaskFilterBucket.Overdue },
                    buckets);
                Assert.Equal(buckets, invoked);

                MainWindow? win = null;
                try
                {
                    win = new MainWindow(new M2Deps().Services()) { NoTray = true };
                    var ov = Assert.IsType<OverviewView>(win.ActivePageView);
                    RaiseLeftUp(Assert.IsType<Border>(ov.FindName("KpiWeekCard")));
                    Assert.Equal(WorkbenchPageId.Todo, win.CurrentPageId);
                    var todo = Assert.IsType<TodoView>(win.ActivePageView);
                    Assert.Equal(TaskFilterBucket.Week, todo.CurrentBucket);

                    win.NavigateTo(WorkbenchPageId.Overview);
                    Assert.Same(ov, win.ActivePageView);
                    ov.InvokeKpi(TaskFilterBucket.Overdue);
                    Assert.Equal(WorkbenchPageId.Todo, win.CurrentPageId);
                    Assert.Equal(TaskFilterBucket.Overdue, todo.CurrentBucket);

                    win.NavigateTo(WorkbenchPageId.Overview);
                    RaiseLeftUp(Assert.IsType<Border>(ov.FindName("KpiTodayCard")));
                    Assert.Equal(WorkbenchPageId.Todo, win.CurrentPageId);
                    Assert.Equal(TaskFilterBucket.Today, todo.CurrentBucket);
                }
                finally
                {
                    SafeForceClose(win);
                }
            });
        }

        [Fact]
        public void Overview_CheckboxToggle_Undo_QuickArchive_AndAutoArchiveOnDone()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                coord.State.Settings.AutoArchiveOnDone = false;
                TaskModel seeded = coord.CreateTask("个人任务", DateTimeOffset.Now.AddHours(3));
                string id = seeded.Id;
                var undo = new TaskUndoController(coord);
                var view = new OverviewView(coord, new Workbench.Core.TaskGrid.TaskRowSync(), undo);
                var undoBar = (Border)view.FindName("OvUndoBar")!;

                try
                {
                    Assert.Equal(Visibility.Collapsed, undoBar.Visibility);
                    view.ToggleTaskRow(id, expectedDone: true);

                    TaskModel current = coord.State.Tasks.Single(t => t.Id == id);
                    Assert.True(current.Done);
                    Assert.True(undo.HasUndo);
                    Assert.True(undo.CanQuickArchive);
                    Assert.Equal(Visibility.Visible, undoBar.Visibility);

                    RaiseClick(view.FindName("OvQuickArchiveBtn")!);
                    Assert.True(coord.State.Tasks.Single(t => t.Id == id).Archived);
                    Assert.False(undo.CanQuickArchive);
                    Assert.DoesNotContain(view.PersonalRows, r => r.Id == id);

                    undo.Undo();
                    view.RefreshPage();
                    current = coord.State.Tasks.Single(t => t.Id == id);
                    Assert.False(current.Done);
                    Assert.NotEqual(true, current.Archived);
                    Assert.False(undo.HasUndo);

                    coord.State.Settings.AutoArchiveOnDone = true;
                    view.ToggleTaskRow(id, expectedDone: true);
                    current = coord.State.Tasks.Single(t => t.Id == id);
                    Assert.True(current.Done);
                    Assert.True(current.Archived == true);
                    Assert.True(undo.HasUndo);
                    Assert.False(undo.CanQuickArchive);

                    RaiseClick(view.FindName("OvUndoBtn")!);
                    current = coord.State.Tasks.Single(t => t.Id == id);
                    Assert.False(current.Done);
                    Assert.NotEqual(true, current.Archived);
                    Assert.False(undo.HasUndo);
                    Assert.Equal(Visibility.Collapsed, undoBar.Visibility);
                }
                finally
                {
                    view.UndoController.Dismiss();
                }
            });
        }

        [Fact]
        public void Todo_BucketSearchStatusTagSortFilters_AndFilterButtons_Work()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                DateTimeOffset now = DateTimeOffset.Now;
                TaskModel overdue = coord.CreateTask(
                    "逾期机台样片", now.AddDays(-2), TaskKind.Manual,
                    status: TaskStatusNames.InProgress, priority: 5, tags: new[] { "机台" });
                DateTimeOffset endOfToday = new DateTimeOffset(DateTime.Today.AddDays(1).AddTicks(-1), TimeZoneInfo.Local.GetUtcOffset(DateTime.Today));
                TaskModel todayTask = coord.CreateTask(
                    "今日客户复盘", endOfToday, TaskKind.Manual,
                    status: TaskStatusNames.NotStarted, priority: 3, tags: new[] { "客户" });
                coord.CreateTask(
                    "未来实验计划", now.AddDays(2), TaskKind.Manual,
                    status: TaskStatusNames.InProgress, priority: 1, tags: new[] { "实验" });

                var todo = new TodoView(coord, new Workbench.Core.TaskGrid.TaskRowSync());
                try
                {
                    todo.SetFilter(TaskFilterBucket.All);
                    Assert.Equal(TaskFilterBucket.All, todo.CurrentBucket);
                    Assert.Equal(
                        coord.QueryTasks(new TaskFilterQuery { Bucket = TaskFilterBucket.All }, DateTimeOffset.Now).Select(t => t.Id).OrderBy(x => x),
                        todo.Rows.Select(r => r.Id).OrderBy(x => x));

                    foreach ((string name, TaskFilterBucket bucket) in new[]
                    {
                        ("TodoFilterToday", TaskFilterBucket.Today),
                        ("TodoFilterWeek", TaskFilterBucket.Week),
                        ("TodoFilterOverdue", TaskFilterBucket.Overdue),
                        ("TodoFilterAll", TaskFilterBucket.All)
                    })
                    {
                        RaiseClick(todo.FindName(name)!);
                        Assert.Equal(bucket, todo.CurrentBucket);
                        TaskViewsSnapshot views = coord.ComputeViews(DateTimeOffset.Now);
                        IEnumerable<TaskModel> expected = bucket switch
                        {
                            TaskFilterBucket.Today => views.Today,
                            TaskFilterBucket.Week => views.Week,
                            TaskFilterBucket.Overdue => views.Overdue,
                            _ => coord.State.Tasks.Where(t => t.Archived != true)
                        };
                        Assert.Equal(expected.Select(t => t.Id).OrderBy(x => x), todo.Rows.Select(r => r.Id).OrderBy(x => x));
                    }

                    todo.SetFilter(TaskFilterBucket.All);
                    todo.SetShowArchived(false);
                    Assert.Contains(overdue.Id, todo.Rows.Select(r => r.Id));
                    Assert.Contains(todayTask.Id, todo.Rows.Select(r => r.Id));

                    var search = Assert.IsType<TextBox>(todo.FindName("TodoSearch"));
                    search.Text = "客户复盘";
                    Assert.Single(todo.Rows);
                    Assert.Equal(todayTask.Id, todo.Rows[0].Id);
                    search.Text = string.Empty;
                    Assert.True(todo.Rows.Count >= 3);

                    var status = Assert.IsType<ComboBox>(todo.FindName("TodoStatusFilter"));
                    status.SelectedIndex = 2;
                    Assert.True(todo.Rows.Count >= 2);
                    Assert.All(todo.Rows, r => Assert.Equal(TaskStatusNames.InProgress, r.WorkStatusCode));
                    Assert.DoesNotContain(todo.Rows, r => r.Id == todayTask.Id);
                    status.SelectedIndex = 0;

                    var tagFilter = Assert.IsType<ComboBox>(todo.FindName("TodoTagFilter"));
                    int tagIdx = -1;
                    for (int i = 0; i < tagFilter.Items.Count; i++)
                    {
                        if (tagFilter.Items[i] is ComboBoxItem ci && Equals(ci.Tag, "机台")) { tagIdx = i; break; }
                    }
                    Assert.True(tagIdx > 0, "标签下拉框应包含「机台」标签");
                    tagFilter.SelectedIndex = tagIdx;
                    Assert.Single(todo.Rows);
                    Assert.Equal(overdue.Id, todo.Rows[0].Id);
                    tagFilter.SelectedIndex = 0;
                    Assert.True(todo.Rows.Count >= 3);

                    var sort = Assert.IsType<ComboBox>(todo.FindName("TodoSort"));
                    sort.SelectedIndex = 1;
                    Assert.Equal(TaskSortMode.PriorityDesc, todo.ViewModel.SortMode);
                    int[] priorities = todo.Rows
                        .Select(r => coord.State.Tasks.First(t => t.Id == r.Id).Priority)
                        .ToArray();
                    Assert.Equal(priorities.OrderByDescending(p => p).ToArray(), priorities);
                    Assert.Equal(5, priorities[0]);

                    sort.SelectedIndex = 3;
                    Assert.Equal(TaskSortMode.StatusOrder, todo.ViewModel.SortMode);
                    todo.SetFilter(TaskFilterBucket.Overdue);
                    Assert.True(todo.Rows.Count >= 1);
                    Assert.All(todo.Rows, r => Assert.Equal("Overdue", r.DueBucket));
                    Assert.Equal(
                        coord.QueryTasks(todo.ViewModel.BuildQuery(), DateTimeOffset.Now).Count,
                        todo.Rows.Count);
                }
                finally
                {
                    todo.UndoController.Dismiss();
                }
            });
        }

        [Fact]
        public void Todo_SelectAllDone_ArchiveToggleBanner_ContextualActionBar_AndUndoDelete()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                DateTimeOffset now = DateTimeOffset.Now;
                TaskModel done1 = coord.CreateTask("已完成1", now.AddHours(1), TaskKind.Manual, status: TaskStatusNames.Done);
                TaskModel done2 = coord.CreateTask("已完成2", now.AddHours(2), TaskKind.Manual, status: TaskStatusNames.Done);
                TaskModel active = coord.CreateTask("未完成1", now.AddHours(3), TaskKind.Manual);
                TaskModel archived = coord.CreateTask("已归档1", now.AddHours(4), TaskKind.Manual, status: TaskStatusNames.Done);
                coord.ArchiveTasks(new[] { archived.Id }, true);

                var todo = new TodoView(coord, new Workbench.Core.TaskGrid.TaskRowSync());
                var actionBar = (Border)todo.FindName("TodoActionBar")!;
                var editBtn = (Button)todo.FindName("TodoEdit")!;
                var deleteBtn = (Button)todo.FindName("TodoDelete")!;
                var archiveBtn = (Button)todo.FindName("TodoArchive")!;
                var unarchiveBtn = (Button)todo.FindName("TodoUnarchive")!;
                var archiveToggle = (Button)todo.FindName("TodoArchiveToggle")!;
                var archiveBanner = (Border)todo.FindName("TodoArchiveBanner")!;

                try
                {
                    todo.SetFilter(TaskFilterBucket.All);
                    Assert.Equal(3, todo.Rows.Count);
                    Assert.Equal(Visibility.Collapsed, actionBar.Visibility);
                    Assert.Equal(Visibility.Collapsed, archiveBanner.Visibility);

                    RaiseClick(todo.FindName("TodoSelectAllDone")!);
                    Assert.Equal(2, todo.PrimaryGrid.SelectedItems.Count);
                    Assert.All(todo.PrimaryGrid.SelectedItems.OfType<TaskRowItem>(), r => Assert.True(r.IsDone));
                    Assert.Equal(Visibility.Visible, actionBar.Visibility);
                    Assert.False(editBtn.IsEnabled);
                    Assert.True(archiveBtn.IsEnabled);

                    RaiseClick(archiveBtn);
                    Assert.True(coord.State.Tasks.First(t => t.Id == done1.Id).Archived == true);
                    Assert.True(coord.State.Tasks.First(t => t.Id == done2.Id).Archived == true);
                    Assert.Single(todo.Rows);
                    Assert.Equal(active.Id, todo.Rows[0].Id);
                    Assert.Equal(Visibility.Collapsed, actionBar.Visibility);

                    RaiseClick(archiveToggle);
                    Assert.True(todo.ShowArchived);
                    Assert.Equal(Visibility.Visible, archiveBanner.Visibility);
                    Assert.Equal(3, todo.Rows.Count);
                    Assert.All(todo.Rows, r => Assert.Equal("Archived", r.DueBucket));
                    Assert.Equal("返回待办", archiveToggle.Content);

                    todo.SelectRows(new[] { archived.Id });
                    Assert.True(editBtn.IsEnabled);
                    Assert.Equal("删除", deleteBtn.Content);
                    Assert.Equal(Visibility.Visible, unarchiveBtn.Visibility);
                    Assert.True(unarchiveBtn.IsEnabled);
                    Assert.Equal(Visibility.Collapsed, archiveBtn.Visibility);

                    RaiseClick(unarchiveBtn);
                    Assert.NotEqual(true, coord.State.Tasks.First(t => t.Id == archived.Id).Archived);

                    RaiseClick(archiveToggle);
                    Assert.False(todo.ShowArchived);
                    Assert.Equal(Visibility.Collapsed, archiveBanner.Visibility);
                    Assert.Equal(2, todo.Rows.Count);
                    Assert.Contains(todo.Rows, r => r.Id == active.Id);
                    Assert.Contains(todo.Rows, r => r.Id == archived.Id);

                    todo.SelectRows(new[] { active.Id });
                    Assert.True(editBtn.IsEnabled);
                    Assert.Equal("删除", deleteBtn.Content);
                    Assert.False(archiveBtn.IsEnabled);

                    todo.SelectRows(new[] { active.Id, archived.Id });
                    Assert.False(editBtn.IsEnabled);
                    Assert.Equal("删除 (2)", deleteBtn.Content);

                    RaiseClick(deleteBtn);
                    Assert.Equal(0, coord.State.Tasks.Count(t => t.Archived != true));
                    Assert.True(todo.UndoController.HasUndo);
                    todo.UndoController.Undo();
                    todo.RefreshPage();
                    Assert.Contains(coord.State.Tasks, t => t.Id == active.Id && t.Archived != true);
                    Assert.Contains(coord.State.Tasks, t => t.Id == archived.Id && t.Archived != true);
                }
                finally
                {
                    todo.UndoController.Dismiss();
                }
            });
        }

        [Fact]
        public void Todo_RefreshPage_RestoresSelectionAndAnchor_WithIncrementalRowSync()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                DateTimeOffset now = DateTimeOffset.Now;
                var seeded = new List<TaskModel>();
                for (int i = 0; i < 5; i++)
                {
                    seeded.Add(coord.CreateTask("任务-" + i, now.AddHours(i + 1)));
                }

                var todo = new TodoView(coord, new Workbench.Core.TaskGrid.TaskRowSync());
                try
                {
                    string idB = seeded[1].Id;
                    string idD = seeded[3].Id;
                    todo.SelectRows(new[] { idB, idD });
                    string? anchorBefore = todo.AnchorId;
                    int anchorIndexBefore = todo.AnchorIndex;
                    var selectedBefore = todo.PrimaryGrid.SelectedItems.OfType<TaskRowItem>().Select(r => r.Id).OrderBy(x => x).ToList();
                    Assert.Equal(2, selectedBefore.Count);
                    Assert.False(string.IsNullOrEmpty(anchorBefore));

                    TaskRowItem instanceB = todo.Rows.Single(r => r.Id == idB);
                    TaskRowItem instanceD = todo.Rows.Single(r => r.Id == idD);

                    TaskModel edit = coord.State.Tasks.First(t => t.Id == seeded[4].Id).Clone();
                    edit.Title = "任务-4-已改名";
                    coord.UpdateTask(edit);
                    todo.RefreshPage();

                    Assert.Equal(TaskRowSyncMode.Incremental, todo.LastSyncResult!.Mode);
                    Assert.Equal(selectedBefore, todo.PrimaryGrid.SelectedItems.OfType<TaskRowItem>().Select(r => r.Id).OrderBy(x => x).ToList());
                    Assert.Equal(anchorBefore, todo.AnchorId);
                    Assert.Equal(anchorIndexBefore, todo.AnchorIndex);
                    Assert.Same(instanceB, todo.Rows.Single(r => r.Id == idB));
                    Assert.Same(instanceD, todo.Rows.Single(r => r.Id == idD));
                    Assert.Equal("任务-4-已改名", todo.Rows.Single(r => r.Id == seeded[4].Id).Title);

                    Assert.True(todo.FocusTaskById(idD));
                    Assert.Single(todo.PrimaryGrid.SelectedItems);
                    Assert.Equal(idD, ((TaskRowItem)todo.PrimaryGrid.SelectedItem!).Id);
                    Assert.False(todo.FocusTaskById("non-existent-id"));
                }
                finally
                {
                    todo.UndoController.Dismiss();
                }
            });
        }

        [Fact]
        public void Todo_MixedFilterAndSort_PreservesSurvivingAnchorSelectionAndRows()
        {
            StaRunner.Run(() =>
            {
                var coord = M2TestFactories.CreateRealCoordinator();
                DateTimeOffset now = DateTimeOffset.Now;
                for (int i = 0; i < 120; i++)
                {
                    string id = i < 40 ? $"keep-{i:D3}" : $"drop-{i:D3}";
                    coord.AddTask(new TaskModel
                    {
                        Id = id,
                        Title = id,
                        Kind = TaskKind.Manual,
                        Status = TaskStatusNames.NotStarted,
                        Due = now.AddHours(i + 1).ToString("O"),
                        Priority = i / 8 % 5
                    }, now);
                }

                var todo = new TodoView(coord, new Workbench.Core.TaskGrid.TaskRowSync());
                var host = new Window { Width = 1100, Height = 760, Content = todo, ShowInTaskbar = false };
                try
                {
                    host.Show();
                    todo.SetFilter(TaskFilterBucket.All);
                    StaRunner.PumpLayout();
                    Assert.Equal(120, todo.Rows.Count);
                    var before = todo.Rows.ToDictionary(row => row.Id);
                    TaskRowItem anchor = before["keep-003"];
                    TaskRowItem current = before["keep-027"];
                    Assert.True(todo.FocusTaskById(anchor.Id));
                    todo.PrimaryGrid.SelectedItems.Add(current);
                    todo.PrimaryGrid.CurrentItem = current;
                    Assert.Equal(anchor.Id, todo.AnchorId);
                    Assert.Equal(3, todo.AnchorIndex);

                    int resets = 0;
                    todo.Rows.CollectionChanged += (_, e) =>
                    {
                        if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
                    };
                    todo.ViewModel.SortMode = TaskSortMode.PriorityDesc;
                    Assert.IsType<TextBox>(todo.FindName("TodoSearch")).Text = "keep-";
                    StaRunner.PumpLayout();

                    // Priority reverses five groups of eight while keeping due order inside each group.
                    string[] expectedOrder = Enumerable.Range(0, 5).Reverse()
                        .SelectMany(group => Enumerable.Range(group * 8, 8).Select(i => $"keep-{i:D3}"))
                        .ToArray();
                    Assert.Equal(expectedOrder, todo.Rows.Select(row => row.Id));
                    Assert.All(todo.Rows, row => Assert.Same(before[row.Id], row));
                    Assert.Equal(new[] { anchor.Id, current.Id },
                        todo.PrimaryGrid.SelectedItems.OfType<TaskRowItem>().Select(row => row.Id).OrderBy(id => id));
                    Assert.Same(current, todo.PrimaryGrid.CurrentItem);
                    Assert.Equal(anchor.Id, todo.AnchorId);
                    Assert.Equal(Array.IndexOf(expectedOrder, anchor.Id), todo.AnchorIndex);
                    Assert.Equal(0, resets);
                    TaskRowSyncResult result = Assert.IsType<TaskRowSyncResult>(todo.LastSyncResult);
                    Assert.Equal(TaskRowSyncMode.Incremental, result.Mode);
                    Assert.Equal(40 - 8, result.MinMoves);
                    Assert.Equal(32, result.MovedCount);
                    Assert.Equal(0, result.AddedCount);
                    Assert.Equal(80, result.RemovedCount);
                    Assert.Equal(40, result.CommonCount);
                    Assert.Equal(40, result.FinalCount);
                }
                finally
                {
                    SafeClose(host);
                    todo.UndoController.Dismiss();
                }
            });
        }

        [Fact]
        public void Todo_500Tasks_SearchFiltering_IncrementalAndVirtualizedWithZeroResets()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                DateTimeOffset now = DateTimeOffset.Now;
                string[] tags = { "压测", "回归", "日常", "机台" };
                for (int i = 0; i < 500; i++)
                {
                    string marker = (i % 5 == 0) ? "性能" : (i % 10 == 1) ? "Alpha" : "常规";
                    string kind = (i % 12 == 0) ? TaskKind.NandEta : (i % 12 == 6) ? TaskKind.Bake : TaskKind.Manual;
                    coord.CreateTask($"{marker} 基准任务 #{i + 1:D4}", now.AddHours((i % 48) + 1), kind,
                        status: (i % 3 == 0) ? TaskStatusNames.Done : TaskStatusNames.NotStarted,
                        priority: i % 5, tags: new[] { tags[i % tags.Length] });
                }

                var todo = new TodoView(coord, new Workbench.Core.TaskGrid.TaskRowSync());
                Window? host = null;
                try
                {
                    host = new Window { Width = 1100, Height = 760, Content = todo, ShowInTaskbar = false };
                    host.Show();
                    todo.SetFilter(TaskFilterBucket.All);
                    var search = Assert.IsType<TextBox>(todo.FindName("TodoSearch"));
                    search.Text = string.Empty;
                    todo.UpdateLayout();
                    StaRunner.PumpLayout();
                    todo.PrimaryGrid.UpdateLayout();

                    Assert.Equal(500, todo.Rows.Count);
                    object sourceBefore = todo.PrimaryGrid.ItemsSource!;
                    Assert.Same(todo.Rows, sourceBefore);
                    Assert.True(VirtualizingPanel.GetIsVirtualizing(todo.PrimaryGrid));
                    Assert.True(todo.PrimaryGrid.EnableRowVirtualization);
                    int initialRealized = FindVisualChildren<DataGridRow>(todo.PrimaryGrid).Count;
                    Assert.True(initialRealized > 0 && initialRealized < 60, $"initial realized rows={initialRealized}");

                    int resetCount = 0;
                    int nonResetCollectionEvents = 0;
                    NotifyCollectionChangedEventHandler handler = (_, e) =>
                    {
                        if (e.Action == NotifyCollectionChangedAction.Reset) resetCount++;
                        else nonResetCollectionEvents++;
                    };
                    todo.Rows.CollectionChanged += handler;
                    try
                    {
                        foreach (string query in new[] { "性能", "不存在关键词XYZ", string.Empty })
                        {
                            var beforeById = todo.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
                            resetCount = 0;
                            nonResetCollectionEvents = 0;
                            search.Text = query;
                            todo.UpdateLayout();
                            StaRunner.PumpLayout();
                            todo.PrimaryGrid.UpdateLayout();

                            Assert.Same(sourceBefore, todo.PrimaryGrid.ItemsSource);
                            Assert.Equal(0, resetCount);
                            Assert.Equal(TaskRowSyncMode.Incremental, todo.LastSyncResult?.Mode);
                            int expected = string.IsNullOrEmpty(query) ? 500 : query == "性能" ? 100 : 0;
                            Assert.Equal(expected, todo.Rows.Count);
                            Assert.Equal(expected, todo.LastSyncResult!.FinalCount);
                            Assert.Equal(expected - todo.LastSyncResult.AddedCount, todo.LastSyncResult.CommonCount);
                            Assert.Equal(0, todo.LastSyncResult.MovedCount);
                            Assert.Equal(0, todo.LastSyncResult.MinMoves);
                            foreach (TaskRowItem row in todo.Rows)
                            {
                                if (beforeById.TryGetValue(row.Id, out TaskRowItem? prior))
                                {
                                    Assert.Same(prior, row);
                                }
                            }
                            int realized = FindVisualChildren<DataGridRow>(todo.PrimaryGrid).Count;
                            Assert.True(realized < 60, $"query='{query}' realized rows={realized}");
                        }

                        resetCount = 0;
                        nonResetCollectionEvents = 0;
                        string targetId = todo.Rows[10].Id;
                        TaskRowItem targetInstance = todo.Rows[10];
                        bool nextDone = !targetInstance.IsDone;
                        todo.ToggleTaskRow(targetId, nextDone);
                        todo.UpdateLayout();
                        StaRunner.PumpLayout();

                        Assert.Same(sourceBefore, todo.PrimaryGrid.ItemsSource);
                        Assert.Equal(0, resetCount);
                        Assert.Equal(0, nonResetCollectionEvents);
                        Assert.Equal(500, todo.Rows.Count);
                        Assert.Same(targetInstance, todo.Rows.First(r => r.Id == targetId));
                        Assert.Equal(nextDone, coord.State.Tasks.First(t => t.Id == targetId).Done);
                    }
                    finally
                    {
                        todo.Rows.CollectionChanged -= handler;
                    }
                }
                finally
                {
                    SafeClose(host);
                    todo.UndoController.Dismiss();
                    ResetToLight();
                }
            });
        }

        [Fact]
        public void Bake_StageArrhenius_AndFixedPreset_LivePreview_AndOffHoursWarning()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                var bake = new BakeView(coord, new Workbench.Core.Bake.BakeEngine());
                var preview = (TextBlock)bake.FindName("BakePreview")!;
                var sample = (TextBox)bake.FindName("BakeSample")!;
                var putDate = (DatePicker)bake.FindName("BakePutDate")!;
                var putTime = (TextBox)bake.FindName("BakePutTime")!;
                var warningPanel = (Border)bake.FindName("BakeWarningPanel")!;

                sample.Text = "批次A";
                putDate.SelectedDate = new DateTime(2026, 12, 30);
                putTime.Text = "09:00";
                Assert.True(bake.Recalculate());
                Assert.Equal("Stage", bake.Mode);
                Assert.NotNull(bake.CurrentBake);
                Assert.Equal("Stage", bake.CurrentBake!.Mode);
                Assert.True(bake.CurrentBake.Minutes > 0);
                Assert.True(bake.CanSaveReminder);
                Assert.Matches(new Regex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}（周[一二三四五六日]）$"), bake.LastPreviewText);
                Assert.Equal(ColorEquals(ThemeBrushColor(WorkbenchTheme.Light, "Brush.Accent")), ColorEquals(BrushColor(preview, TextBlock.ForegroundProperty)));

                bake.SetMode("Fixed");
                Assert.Equal("Fixed", bake.Mode);
                var fixedTemp = (ComboBox)bake.FindName("BakeFixedTemp")!;
                var fixedCond = (ComboBox)bake.FindName("BakeFixedCondition")!;
                fixedTemp.SelectedItem = "125°C";
                fixedCond.SelectedItem = "40°C，1 年";
                Assert.True(bake.Recalculate());
                Assert.Equal("Fixed", bake.CurrentBake!.Mode);
                Assert.Equal(193, bake.CurrentBake.Minutes);
                Assert.Contains("3 小时 13 分钟", bake.LastLabel);
                Assert.True(bake.CanSaveReminder);

                putTime.Text = "21:30";
                Assert.True(bake.Recalculate());
                Assert.Equal(Visibility.Visible, warningPanel.Visibility);
                Assert.Equal(new TimeSpan(0, 43, 0), bake.CurrentDue!.Value.LocalDateTime.TimeOfDay);
            });
        }

        [Fact]
        public void Bake_ValidationErrors_ShowRedPreviewWithoutDialogs_AndRecover()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                var bake = new BakeView(coord, new Workbench.Core.Bake.BakeEngine());
                var preview = (TextBlock)bake.FindName("BakePreview")!;
                var stageTemp = (TextBox)bake.FindName("BakeStageTemp")!;
                var sample = (TextBox)bake.FindName("BakeSample")!;
                var putDate = (DatePicker)bake.FindName("BakePutDate")!;
                var putTime = (TextBox)bake.FindName("BakePutTime")!;
                var targetDuration = (TextBox)bake.FindName("BakeTargetDuration")!;
                Color red = ThemeBrushColor(WorkbenchTheme.Light, "Brush.Red");
                Color accent = ThemeBrushColor(WorkbenchTheme.Light, "Brush.Accent");

                sample.Text = "批次验证";
                putDate.SelectedDate = new DateTime(2026, 12, 30);
                putTime.Text = "09:00";
                targetDuration.Text = "1";
                Assert.True(bake.Recalculate());
                Assert.Equal(accent, BrushColor(preview, TextBlock.ForegroundProperty));

                stageTemp.Text = "abc";
                Assert.False(bake.Recalculate());
                Assert.False(string.IsNullOrWhiteSpace(bake.LastValidationError));
                Assert.Equal(bake.LastValidationError, bake.LastPreviewText);
                Assert.Equal(red, BrushColor(preview, TextBlock.ForegroundProperty));
                Assert.False(bake.CanSaveReminder);

                stageTemp.Text = "125";
                putDate.SelectedDate = null;
                Assert.False(bake.Recalculate());
                Assert.Equal("请选择日期。", bake.LastValidationError);
                Assert.Equal(red, BrushColor(preview, TextBlock.ForegroundProperty));

                putDate.SelectedDate = new DateTime(2026, 12, 30);
                putTime.Text = "25:99";
                Assert.False(bake.Recalculate());
                Assert.Equal("时间请使用 24 小时制 HH:mm。", bake.LastValidationError);
                Assert.False(bake.CanSaveReminder);

                putTime.Text = "10:00";
                targetDuration.Text = "0";
                Assert.False(bake.Recalculate());
                Assert.Equal("条件时长必须大于零。", bake.LastValidationError);
                Assert.False(bake.CanSaveReminder);

                targetDuration.Text = "1";
                Assert.True(bake.Recalculate());
                Assert.Null(bake.LastValidationError);
                Assert.True(bake.CanSaveReminder);
                Assert.Equal(accent, BrushColor(preview, TextBlock.ForegroundProperty));
            });
        }

        [Fact]
        public void Bake_SaveReminder_CreatesThenUpdatesBakeTaskInCoordinator_AndViewTodoCallback()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                string dir = StaRunner.NewTempStateDir();
                try
                {
                    var coord = M2TestFactories.CreateRealCoordinator(dir);
                    string? viewedTaskId = null;
                    var bake = new BakeView(coord, new Workbench.Core.Bake.BakeEngine(), id => viewedTaskId = id);
                    ((TextBox)bake.FindName("BakeSample")!).Text = "批次X";
                    ((DatePicker)bake.FindName("BakePutDate")!).SelectedDate = new DateTime(2026, 12, 30);
                    ((TextBox)bake.FindName("BakePutTime")!).Text = "09:00";
                    Assert.True(bake.Recalculate());
                    Assert.True(bake.CanSaveReminder);

                    TaskModel? saved = bake.SaveBakeReminder();
                    Assert.NotNull(saved);
                    Assert.Equal(TaskKind.Bake, saved!.Kind);
                    Assert.Equal("取样：批次X", saved.Title);
                    Assert.Equal("批次X", saved.Bake!.Sample);
                    Assert.Equal(saved.Id, bake.SavedTaskId);
                    Assert.Single(coord.State.Tasks);
                    Assert.Equal("提醒已保存", ((TextBlock)bake.FindName("BakeHeading")!).Text);
                    Assert.True(bake.ViewTodoButton.IsEnabled);
                    Assert.True(File.Exists(System.IO.Path.Combine(dir, "state.json")));

                    ((TextBox)bake.FindName("BakeSample")!).Text = "批次Y";
                    TaskModel? updated = bake.SaveBakeReminder();
                    Assert.NotNull(updated);
                    Assert.Equal(saved.Id, updated!.Id);
                    Assert.Equal("取样：批次Y", updated.Title);
                    Assert.Single(coord.State.Tasks);
                    Assert.Equal("批次Y", coord.State.Tasks[0].Bake!.Sample);

                    RaiseClick(bake.ViewTodoButton);
                    Assert.Equal(saved.Id, viewedTaskId);
                }
                finally
                {
                    CleanupTempDir(dir);
                }
            });
        }

        [Fact]
        public void Settings_FiveStateEllipseColors_TrackLightAndDarkTheme_AndClosedDisposes()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                coord.State.Settings.LogRoots = new List<string> { @"C:\wb-r1", @"C:\wb-r2", @"C:\wb-r3", @"C:\wb-r4", @"C:\wb-r5" };
                var probe = new FakePathProbeService { NextState = PathProbeState.Pending };
                var launcher = new FakeShellFolderLauncher();
                var view = new SettingsView(coord, probe, launcher, dataDir: StaRunner.NewTempStateDir());
                view.PollTimer.Stop();

                Window? host = null;
                try
                {
                    PathProbeState[] states =
                    {
                        PathProbeState.Pending,
                        PathProbeState.Accessible,
                        PathProbeState.Inaccessible,
                        PathProbeState.Timeout,
                        PathProbeState.Busy
                    };
                    string[] expectedTexts = { "检查中…", "可访问", "无法访问", "超时", "探测队列繁忙" };
                    string[] expectedKeys = { "Brush.TextMuted", "Brush.Green", "Brush.Orange", "Brush.Orange", "Brush.Orange" };
                    for (int i = 0; i < states.Length; i++) view.Rows[i].ProbeState = states[i];

                    host = new Window { Width = 960, Height = 760, Content = view };
                    host.Show();
                    StaRunner.PumpLayout();
                    var grid = (DataGrid)view.FindName("SettingsRootGrid")!;
                    grid.EnableRowVirtualization = false;
                    grid.MaxHeight = 400;
                    view.UpdateLayout();
                    StaRunner.PumpLayout();

                    void AssertColors(WorkbenchTheme theme)
                    {
                        view.UpdateLayout();
                        StaRunner.PumpLayout();
                        for (int i = 0; i < states.Length; i++)
                        {
                            grid.ScrollIntoView(view.Rows[i]);
                            grid.UpdateLayout();
                            StaRunner.PumpLayout();
                            var container = grid.ItemContainerGenerator.ContainerFromIndex(i) as DataGridRow;
                            Assert.NotNull(container);
                            Ellipse ellipse = FindVisualChildren<Ellipse>(container!)
                                .First(e => Math.Abs(e.Width - 6) < 0.1);
                            Assert.Equal(ThemeBrushColor(theme, expectedKeys[i]), BrushColor(ellipse, Shape.FillProperty));
                            Assert.Equal(expectedTexts[i], view.Rows[i].StatusText);
                        }
                    }

                    AssertColors(WorkbenchTheme.Light);
                    ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Dark);
                    AssertColors(WorkbenchTheme.Dark);
                    ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                    AssertColors(WorkbenchTheme.Light);

                    Assert.False(view.IsDisposed);
                    host.Close();
                    host = null;
                    StaRunner.Pump(20);
                    Assert.True(view.IsDisposed);
                    Assert.Equal(1, probe.DisposeCalls);
                    Assert.Equal(1, launcher.DisposeCalls);
                    Assert.False(view.PollTimer.IsEnabled);
                }
                finally
                {
                    SafeClose(host);
                    view.Dispose();
                    ResetToLight();
                }
            });
        }

        [Fact]
        public void Settings_SyncInterval_NoChangeShortCircuitsSaveProbeAndCallbacks_AndValidatesRange()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var inner = M2TestFactories.CreateRealCoordinator();
                inner.State.Settings.SyncMinutes = 30;
                inner.State.Settings.LogRoots = new List<string> { @"C:\wb-sync" };
                var coord = new RecordingTaskCoordinator(inner);
                var probe = new FakePathProbeService();
                var launcher = new FakeShellFolderLauncher();
                int settingsChanged = 0;
                var view = new SettingsView(coord, probe, launcher, dataDir: StaRunner.NewTempStateDir(),
                    settingsChanged: () => settingsChanged++);
                view.PollTimer.Stop();
                try
                {
                    var box = (TextBox)view.FindName("SettingsSyncMinutes")!;
                    int saves0 = coord.SaveCount;
                    int nextGen0 = probe.NextGenerationCalls;
                    int submits0 = probe.SubmitCalls;
                    int changed0 = settingsChanged;
                    int savedEventCount = 0;
                    view.SettingsSaved += (_, _) => savedEventCount++;

                    box.Text = "30";
                    Assert.True(view.CommitSyncMinutes());
                    box.Text = " 30 ";
                    Assert.True(view.CommitSyncMinutes());

                    Assert.Equal(saves0, coord.SaveCount);
                    Assert.Equal(nextGen0, probe.NextGenerationCalls);
                    Assert.Equal(submits0, probe.SubmitCalls);
                    Assert.Equal(changed0, settingsChanged);
                    Assert.Equal(0, savedEventCount);
                    Assert.Null(view.LastValidationError);
                    Assert.Equal("30", box.Text);

                    box.Text = "60";
                    Assert.True(view.CommitSyncMinutes());
                    Assert.Equal(saves0 + 1, coord.SaveCount);
                    Assert.Equal(60, coord.State.Settings.SyncMinutes);
                    Assert.Equal(changed0 + 1, settingsChanged);
                    Assert.Equal(1, savedEventCount);

                    foreach (string invalid in new[] { "0", "1441", "abc", "" })
                    {
                        box.Text = invalid;
                        Assert.False(view.CommitSyncMinutes());
                        Assert.Equal("同步间隔必须是 1–1440 之间的整数分钟。", view.LastValidationError);
                        Assert.Equal(saves0 + 1, coord.SaveCount);
                    }
                    Assert.Equal(60, coord.State.Settings.SyncMinutes);
                }
                finally
                {
                    view.Dispose();
                }
                Assert.Equal(1, probe.DisposeCalls);
            });
        }

        [Fact]
        public void Settings_TtlRevisit_PreservesUnsavedDraftsSelectionAndRows_AndFiltersDrainGeneration()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = new RecordingTaskCoordinator(M2TestFactories.CreateRealCoordinator());
                coord.State.Settings.LogRoots = new List<string> { @"C:\wb-t1", @"C:\wb-t2", @"C:\wb-t3" };
                coord.State.Settings.PlanRoot = @"D:\saved-plan";
                coord.State.Settings.SyncMinutes = 30;

                var probe = new FakePathProbeService
                {
                    NextState = PathProbeState.Accessible,
                    IsCacheExpiredResult = false
                };
                var launcher = new FakeShellFolderLauncher();
                var view = new SettingsView(coord, probe, launcher, dataDir: StaRunner.NewTempStateDir());
                view.PollTimer.Stop();
                try
                {
                    var planBox = (TextBox)view.FindName("SettingsPlanRoot")!;
                    var syncBox = (TextBox)view.FindName("SettingsSyncMinutes")!;
                    var grid = (DataGrid)view.FindName("SettingsRootGrid")!;

                    planBox.Text = @"D:\unsaved-plan-draft";
                    syncBox.Text = "45";
                    Assert.True(view.PlanRootDirty);
                    grid.SelectedItem = view.Rows[1];
                    var selectedRef = view.Rows[1];
                    SettingsRootRow row0Ref = view.Rows[0];
                    view.Rows[0].ProbeState = PathProbeState.Timeout;

                    int rowChanges = 0;
                    NotifyCollectionChangedEventHandler onRowsChanged = (_, _) => rowChanges++;
                    view.Rows.CollectionChanged += onRowsChanged;
                    try
                    {
                        int saves0 = coord.SaveCount;
                        int nextGen0 = probe.NextGenerationCalls;
                        int submits0 = probe.SubmitCalls;

                        probe.IsCacheExpiredResult = true;
                        view.RefreshPage();

                        Assert.Equal(nextGen0 + 1, probe.NextGenerationCalls);
                        Assert.Equal(submits0 + 3, probe.SubmitCalls);
                        Assert.Equal(@"D:\unsaved-plan-draft", planBox.Text);
                        Assert.Equal("45", syncBox.Text);
                        Assert.Equal(30, coord.State.Settings.SyncMinutes);
                        Assert.Equal(@"D:\saved-plan", coord.State.Settings.PlanRoot);
                        Assert.Equal(saves0, coord.SaveCount);
                        Assert.Equal(0, rowChanges);
                        Assert.Same(selectedRef, grid.SelectedItem);
                        Assert.Same(row0Ref, view.Rows[0]);
                        Assert.Equal(PathProbeState.Accessible, view.Rows[0].ProbeState);
                        Assert.Equal("可访问", view.Rows[0].StatusText);

                        probe.IsCacheExpiredResult = false;
                        int nextGen1 = probe.NextGenerationCalls;
                        int submits1 = probe.SubmitCalls;
                        view.Rows[1].ProbeState = PathProbeState.Timeout;
                        view.RefreshPage();

                        Assert.Equal(nextGen1, probe.NextGenerationCalls);
                        Assert.Equal(submits1, probe.SubmitCalls);
                        Assert.Equal(saves0, coord.SaveCount);
                        Assert.Equal(0, rowChanges);
                        Assert.Same(selectedRef, grid.SelectedItem);
                        Assert.Equal(@"D:\unsaved-plan-draft", planBox.Text);
                        Assert.Equal("45", syncBox.Text);

                        view.Rows[2].ProbeState = PathProbeState.Pending;
                        long currentGen = probe.LatestGeneration;
                        probe.EnqueueDrainResult(new PathProbeResult(
                            currentGen + 50, 9001, "LogRoot", view.Rows[2].Path,
                            SettingsRootRow.NormalizePathKey(view.Rows[2].Path),
                            PathProbeState.Busy, PathProbePoolKind.Local, false, true, 1.0, null));
                        probe.EnqueueDrainResult(new PathProbeResult(
                            currentGen, 9002, "LogRoot", view.Rows[2].Path,
                            SettingsRootRow.NormalizePathKey(view.Rows[2].Path),
                            PathProbeState.Accessible, PathProbePoolKind.Local, false, true, 1.0, null));
                        view.RefreshPage();
                        Assert.Equal(PathProbeState.Accessible, view.Rows[2].ProbeState);
                        Assert.Same(selectedRef, grid.SelectedItem);
                        Assert.Equal(0, rowChanges);
                    }
                    finally
                    {
                        view.Rows.CollectionChanged -= onRowsChanged;
                    }
                }
                finally
                {
                    view.Dispose();
                }
            });
        }

        [Fact]
        public void Settings_DisposeHappensOnlyOnHostClosed_NotClosing_AndIsIdempotent()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                coord.State.Settings.LogRoots = new List<string> { @"C:\wb-d1" };
                var probe = new FakePathProbeService { HasPendingWorkOverride = true };
                var launcher = new FakeShellFolderLauncher();
                var view = new SettingsView(coord, probe, launcher, dataDir: StaRunner.NewTempStateDir());
                var host = new Window { Width = 800, Height = 600, Content = view };

                bool cancelClose = true;
                CancelEventHandler onClosing = (_, e) => { if (cancelClose) e.Cancel = true; };
                host.Closing += onClosing;
                try
                {
                    host.Show();
                    StaRunner.PumpLayout();
                    view.UpdateLayout();
                    Assert.True(view.PollTimer.IsEnabled);

                    host.Close();
                    StaRunner.Pump(20);
                    Assert.False(view.IsDisposed);
                    Assert.Equal(0, probe.DisposeCalls);
                    Assert.Equal(0, launcher.DisposeCalls);
                    Assert.True(view.PollTimer.IsEnabled);
                    Assert.True(host.IsVisible);

                    cancelClose = false;
                    host.Closing -= onClosing;
                    host.Close();
                    StaRunner.Pump(20);
                    Assert.False(host.IsVisible);
                    Assert.True(view.IsDisposed);
                    Assert.Equal(1, probe.DisposeCalls);
                    Assert.Equal(1, launcher.DisposeCalls);
                    Assert.False(view.PollTimer.IsEnabled);

                    view.Dispose();
                    Assert.Equal(1, probe.DisposeCalls);
                    Assert.Equal(1, launcher.DisposeCalls);
                }
                finally
                {
                    host.Closing -= onClosing;
                    SafeClose(host);
                    view.Dispose();
                }

                MainWindow? win = null;
                try
                {
                    var deps = new M2Deps();
                    win = new MainWindow(deps.Services()) { NoTray = true };
                    win.NavigateTo(WorkbenchPageId.Settings);
                    var settingsPage = Assert.IsType<SettingsView>(win.ActivePageView);
                    win.Show();
                    StaRunner.PumpLayout();
                    Assert.False(settingsPage.IsDisposed);

                    win.ForceClose();
                    StaRunner.Pump(20);
                    Assert.True(settingsPage.IsDisposed);
                    Assert.Equal(1, deps.Probe.DisposeCalls);
                    Assert.Equal(1, deps.FolderLauncher.DisposeCalls);

                    win.ForceClose();
                    Assert.Equal(1, deps.Probe.DisposeCalls);
                    Assert.Equal(1, deps.FolderLauncher.DisposeCalls);
                }
                finally
                {
                    SafeForceClose(win);
                }
            });
        }

        [Fact]
        public void Settings_AddOpenRemoveRoots_AndImmediateCheck_UseCoordinatorAndLauncher()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                coord.State.Settings.LogRoots = new List<string> { @"C:\wb-a1" };
                var probe = new FakePathProbeService();
                var launcher = new FakeShellFolderLauncher();
                int syncNowCalls = 0;
                var view = new SettingsView(coord, probe, launcher, dataDir: StaRunner.NewTempStateDir(),
                    syncNowCallback: () => syncNowCalls++);
                view.PollTimer.Stop();
                try
                {
                    Assert.True(view.AddLogRoot(@"C:\wb-a2"));
                    Assert.True(view.AddLogRoot("c:/wb-a2/"));
                    Assert.Equal(2, view.Rows.Count);

                    view.Rows[1].ProbeState = PathProbeState.Inaccessible;
                    var grid = (DataGrid)view.FindName("SettingsRootGrid")!;
                    grid.SelectedItem = view.Rows[1];
                    view.OpenSelectedRoot();
                    Assert.Single(launcher.OpenedPaths);
                    Assert.Equal(view.Rows[1].Path, launcher.OpenedPaths[0].Path);
                    Assert.False(launcher.OpenedPaths[0].Create);

                    launcher.EnqueueError("打开目录失败：网络不可达");
                    view.RefreshPage();
                    Assert.Contains(view.Messages, m => m.Contains("打开目录失败：网络不可达"));

                    Assert.True(view.RemoveSelectedRoot());
                    Assert.Single(view.Rows);

                    int genBefore = probe.NextGenerationCalls;
                    view.RunImmediateCheck();
                    Assert.Equal(genBefore + 1, probe.NextGenerationCalls);
                    Assert.True(probe.SubmitBatchCalls >= 1);
                    Assert.Equal(1, syncNowCalls);
                    Assert.False(string.IsNullOrWhiteSpace(coord.State.LastSync));
                    Assert.True(coord.State.LastSyncOk);
                }
                finally
                {
                    view.Dispose();
                }
            });
        }

        [Fact]
        public void DialogTaskWindow_Validation_QuickDue_Stars_Tags_SaveAndCancel_AndTheme()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var dlg = new DialogTaskWindow();
                try
                {
                    Assert.Equal(WindowStyle.None, dlg.WindowStyle);
                    Assert.True(dlg.AllowsTransparency);
                    Assert.Null(dlg.DialogPanel.Effect);
                    Assert.NotNull(dlg.DialogPanel.Style);
                    Assert.Same(dlg.DialogPanel, dlg.FindName("DialogPanel"));

                    dlg.NameText = "";
                    Assert.False(dlg.ValidateInputs());
                    Assert.Equal("请填写标题。", dlg.ErrorText);

                    dlg.NameText = "  测试任务  ";
                    dlg.DueTimeText = "25:00";
                    Assert.False(dlg.ValidateInputs());
                    Assert.Equal("时间请使用 24 小时制 HH:mm。", dlg.ErrorText);

                    dlg.DueDateValue = null;
                    dlg.DueTimeText = "18:30";
                    Assert.False(dlg.ValidateInputs());
                    Assert.Equal("请选择日期。", dlg.ErrorText);

                    dlg.ApplyQuickDue("Tomorrow");
                    Assert.Equal(DateTime.Today.AddDays(1), dlg.DueDateValue);
                    Assert.Equal("18:00", dlg.DueTimeText);

                    RaiseClick(dlg.FindName("TaskQuickToday")!);
                    Assert.Equal(DateTime.Today, dlg.DueDateValue);
                    Assert.Equal("18:00", dlg.DueTimeText);

                    dlg.ApplyQuickDue("Week");
                    Assert.Equal(DayOfWeek.Sunday, dlg.DueDateValue!.Value.DayOfWeek);
                    Assert.True(dlg.DueDateValue.Value >= DateTime.Today);
                    Assert.Equal("18:00", dlg.DueTimeText);

                    dlg.SetPriority(4);
                    Assert.Equal(4, dlg.Priority);
                    Assert.Equal("4 / 5 星", ((TextBlock)dlg.FindName("TaskStarLabel")!).Text);
                    RaiseClick(dlg.FindName("TaskStarClear")!);
                    Assert.Equal(0, dlg.Priority);
                    Assert.Equal("未评分", ((TextBlock)dlg.FindName("TaskStarLabel")!).Text);
                    RaiseClick(dlg.FindName("TaskStar3")!);
                    Assert.Equal(3, dlg.Priority);
                    Assert.Equal("3 / 5 星", ((TextBlock)dlg.FindName("TaskStarLabel")!).Text);
                    Assert.Equal(ThemeBrushColor(WorkbenchTheme.Light, "Brush.Star"),
                        BrushColor((Button)dlg.FindName("TaskStar1")!, Control.ForegroundProperty));
                    Assert.Equal(ThemeBrushColor(WorkbenchTheme.Light, "Brush.StarMuted"),
                        BrushColor((Button)dlg.FindName("TaskStar4")!, Control.ForegroundProperty));

                    dlg.TagsText = "紧急, 机台";
                    dlg.ApplyTagSuggestion("机台");
                    dlg.ApplyTagSuggestion("客户");
                    Assert.Equal("紧急, 机台, 客户", dlg.TagsText);

                    dlg.DueDateValue = new DateTime(2026, 12, 31);
                    dlg.DueTimeText = "09:15";
                    dlg.NotesText = "备注内容";
                    dlg.SetStatus(TaskStatusNames.Done);

                    Assert.True(dlg.TrySave());
                    Assert.True(dlg.Confirmed);
                    Assert.True(dlg.DialogResultValue);
                    Assert.NotNull(dlg.SavedTask);
                    Assert.Same(dlg.SavedTask, dlg.ResultTask);
                    Assert.Equal("测试任务", dlg.SavedTask!.Title);
                    Assert.Equal(3, dlg.SavedTask.Priority);
                    Assert.Equal(new[] { "紧急", "机台", "客户" }, dlg.SavedTask.Tags);
                    Assert.Equal(TaskStatusNames.Done, dlg.SavedTask.Status);
                    Assert.True(dlg.SavedTask.Done);
                    Assert.Equal("备注内容", dlg.SavedTask.Notes);
                    DateTimeOffset due = DateTimeOffset.Parse(dlg.SavedTask.Due!);
                    Assert.Equal(new DateTime(2026, 12, 31, 9, 15, 0), due.LocalDateTime);

                    var cancelled = new DialogTaskWindow();
                    cancelled.NameText = "将被取消";
                    cancelled.CancelDialog();
                    Assert.False(cancelled.Confirmed);
                    Assert.Null(cancelled.SavedTask);
                    Assert.False(cancelled.DialogResultValue);

                    var existing = new TaskModel
                    {
                        Id = "prov-1",
                        Title = "临时ETA",
                        Due = null,
                        Kind = TaskKind.NandEta,
                        Binding = new TaskBindingModel { EtaKind = "provisional" }
                    };
                    var editDlg = new DialogTaskWindow(existing, new[] { "机台" });
                    Assert.True(editDlg.ValidateInputs());
                    editDlg.SetPriority(5);
                    Assert.True(editDlg.TrySave());
                    Assert.Equal("prov-1", editDlg.SavedTask!.Id);
                    Assert.Equal(TaskKind.NandEta, editDlg.SavedTask.Kind);
                }
                finally
                {
                    SafeClose(dlg);
                }
            });
        }

        [Fact]
        public void DialogTaskWindow_LiveThemeTracking_UpdatesDialogSurfaceColors()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var dlg = new DialogTaskWindow();
                try
                {
                    dlg.Show();
                    StaRunner.PumpLayout();
                    ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                    StaRunner.PumpLayout();
                    Assert.Equal(ThemeBrushColor(WorkbenchTheme.Light, "Brush.Surface"),
                        BrushColor(dlg.DialogPanel, Border.BackgroundProperty));

                    ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Dark);
                    StaRunner.PumpLayout();
                    Assert.Equal(ThemeBrushColor(WorkbenchTheme.Dark, "Brush.Surface"),
                        BrushColor(dlg.DialogPanel, Border.BackgroundProperty));

                    ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                    StaRunner.PumpLayout();
                    Assert.Equal(ThemeBrushColor(WorkbenchTheme.Light, "Brush.Surface"),
                        BrushColor(dlg.DialogPanel, Border.BackgroundProperty));
                }
                finally
                {
                    SafeClose(dlg);
                    ResetToLight();
                }
            });
        }

        [Fact]
        public void DialogTaskWindow_FiveParameterlessOpenCloseCycles_SpawnZeroThreads()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var warm = new DialogTaskWindow();
                warm.Show();
                StaRunner.Pump(30);
                warm.Close();
                StaRunner.Pump(50);

                int before = Process.GetCurrentProcess().Threads.Count;
                int launcherBefore = CountLauncherThreads();
                for (int i = 0; i < 5; i++)
                {
                    var dlg = new DialogTaskWindow();
                    Assert.Null(dlg.DialogPanel.Effect);
                    dlg.Show();
                    StaRunner.Pump(20);
                    Assert.True(dlg.IsVisible);
                    dlg.Close();
                    StaRunner.Pump(20);
                    Assert.False(dlg.IsVisible);
                }
                StaRunner.Pump(60);
                GC.Collect();

                int after = Process.GetCurrentProcess().Threads.Count;
                int launcherAfter = CountLauncherThreads();
                Assert.True(after <= before + 1, $"5 次开关 DialogTaskWindow 后线程数增长过多: before={before}, after={after}");
                Assert.Equal(launcherBefore, launcherAfter);
            });
        }

        [Fact]
        public void DefaultStubs_AndParameterlessViewConstructors_SpawnZeroThreads()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                void Cycle()
                {
                    using var probe = new FakePathProbeService();
                    using var launcher = new FakeShellFolderLauncher();
                    var coord = M2TestFactories.CreateRealCoordinator();
                    var engine = new Workbench.Core.Bake.BakeEngine();
                    var overview = new OverviewView();
                    var todo = new TodoView();
                    var bake = new BakeView();
                    var settings = new SettingsView();
                    var popup = new ReminderPopupWindow();
                    var dlg = new DialogTaskWindow();
                    Assert.NotNull(coord.State);
                    Assert.NotEmpty(engine.GetPresets());
                    overview.UndoController.Dismiss();
                    todo.UndoController.Dismiss();
                    settings.Dispose();
                    popup.ClosePopup();
                    dlg.Close();
                }

                Cycle();
                GC.Collect();
                int before = Process.GetCurrentProcess().Threads.Count;
                int launcherBefore = CountLauncherThreads();
                for (int i = 0; i < 5; i++) Cycle();
                GC.Collect();
                int after = Process.GetCurrentProcess().Threads.Count;
                int launcherAfter = CountLauncherThreads();

                Assert.True(after <= before + 1, $"无参 View 构造器泄漏线程: before={before}, after={after}");
                Assert.Equal(launcherBefore, launcherAfter);
            });
        }

        [Fact]
        public void ReminderPopupWindow_BottomRightPlacement_LiveThemeColors_AndLocateDismissCallbacks()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var item = new ReminderNotificationItem
                {
                    TaskId = "task-123",
                    Title = "烘烤取样提醒",
                    Detail = "批次A 已到期",
                    Status = "到期"
                };
                var popup = new ReminderPopupWindow(item);
                var dismissPopup = new ReminderPopupWindow(item);
                try
                {
                    Assert.Equal("烘烤取样提醒", popup.TitleText);
                    Assert.Equal("批次A 已到期", popup.DetailText);
                    Assert.False(popup.ShowActivated);
                    Assert.Equal(WindowStyle.None, popup.WindowStyle);
                    Assert.True(popup.AllowsTransparency);
                    Assert.True(popup.Topmost);
                    Assert.Null(popup.DialogPanel.Effect);
                    Assert.Same(popup.DialogPanel, popup.FindName("DialogPanel"));

                    popup.ShowBottomRight();
                    StaRunner.PumpLayout();
                    popup.UpdateLayout();
                    popup.PositionBottomRight();

                    Rect wa = SystemParameters.WorkArea;
                    double expectedLeft = Math.Max(wa.Left, wa.Right - popup.ActualWidth - 12);
                    double expectedTop = Math.Max(wa.Top, wa.Bottom - popup.ActualHeight - 12);
                    Assert.True(Math.Abs(popup.Left - expectedLeft) < 1.5, $"Left={popup.Left}, expected={expectedLeft}");
                    Assert.True(Math.Abs(popup.Top - expectedTop) < 1.5, $"Top={popup.Top}, expected={expectedTop}");
                    Assert.True(popup.Left >= wa.Left - 1);
                    Assert.True(popup.Top >= wa.Top - 1);
                    Assert.Equal(ThemeBrushColor(WorkbenchTheme.Light, "Brush.Surface"),
                        BrushColor(popup.DialogPanel, Border.BackgroundProperty));

                    ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Dark);
                    StaRunner.PumpLayout();
                    Assert.Equal(ThemeBrushColor(WorkbenchTheme.Dark, "Brush.Surface"),
                        BrushColor(popup.DialogPanel, Border.BackgroundProperty));

                    ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
                    StaRunner.PumpLayout();
                    Assert.Equal(ThemeBrushColor(WorkbenchTheme.Light, "Brush.Surface"),
                        BrushColor(popup.DialogPanel, Border.BackgroundProperty));

                    string? locatedEvent = null;
                    string? locatedCb = null;
                    popup.LocateRequested += id => locatedEvent = id;
                    popup.LocateCallback = id => locatedCb = id;
                    RaiseClick(popup.LocateButton);
                    Assert.Equal("task-123", locatedEvent);
                    Assert.Equal("task-123", locatedCb);
                    Assert.False(popup.IsVisible);

                    dismissPopup.ShowBottomRight();
                    StaRunner.Pump(20);
                    int dismissedEvents = 0;
                    int dismissedCallbacks = 0;
                    dismissPopup.Dismissed += () => dismissedEvents++;
                    dismissPopup.DismissCallback = () => dismissedCallbacks++;
                    RaiseClick(dismissPopup.DismissButton);
                    Assert.True(dismissPopup.IsDismissed);
                    Assert.Equal(1, dismissedEvents);
                    Assert.Equal(1, dismissedCallbacks);
                    Assert.False(dismissPopup.IsVisible);

                    dismissPopup.Dismiss();
                    Assert.Equal(1, dismissedEvents);
                    Assert.Equal(1, dismissedCallbacks);
                }
                finally
                {
                    popup.ClosePopup();
                    dismissPopup.ClosePopup();
                    ResetToLight();
                }
            });
        }

        [Fact]
        public void MainWindow_UiTimerTick_RolloverRefreshesActivePage_StripReminderAndBadgeUpdate_NoUnnecessaryRebuild()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                string dir = StaRunner.NewTempStateDir();
                MainWindow? win = null;
                try
                {
                    DateTimeOffset now = DateTimeOffset.Now;
                    var inner = M2TestFactories.CreateRealCoordinator(dir);
                    inner.State.Settings.NotifyPopup = false;
                    inner.CreateTask("逾期样片A", now.AddMinutes(-10));
                    inner.CreateTask("未来任务B", now.AddHours(3));
                    inner.CreateTask("已完成任务C", now.AddHours(2), TaskKind.Manual, status: TaskStatusNames.Done);
                    TaskModel arch = inner.CreateTask("归档任务D", now.AddHours(1));
                    inner.ArchiveTasks(new[] { arch.Id }, true);

                    var coord = new RecordingTaskCoordinator(inner);
                    var deps = new M2Deps(dir, coord);
                    win = new MainWindow(deps.Services()) { NoTray = true };

                    Assert.Equal(TimeSpan.FromSeconds(15), win.UiTimer.Interval);
                    Assert.True(win.UiTimer.IsEnabled);
                    Assert.False(win.UiTimerPaused);
                    var overview = Assert.IsType<OverviewView>(win.ActivePageView);
                    Assert.Equal("2", win.NavTodoBadgeTextControl.Text);

                    win.RunUiTimerTick(now);
                    Assert.Single(coord.EvaluateCalls);
                    Assert.Equal(now, coord.EvaluateCalls[0]);
                    Assert.Equal(1, win.UiTimerTickCount);
                    Assert.Equal(1, win.LastTickReminderCount);
                    Assert.Equal("2", win.NavTodoBadgeTextControl.Text);
                    Assert.Equal(Visibility.Visible, win.NavTodoBadgeControl.Visibility);
                    Assert.Equal(Visibility.Visible, win.StripPanelControl.Visibility);
                    Assert.StartsWith("到期提醒（1）：", win.StripTextControl.Text);
                    Assert.Contains("逾期样片A", win.StripTextControl.Text);
                    int ovRefreshAfterFirstTick = overview.RefreshCount;

                    win.RunUiTimerTick(now.AddSeconds(1));
                    Assert.Equal(ovRefreshAfterFirstTick, overview.RefreshCount);
                    Assert.Equal(2, coord.EvaluateCalls.Count);

                    coord.TickQueue.Enqueue(new TaskTickResult { DateRolledOver = true });
                    int winRefreshBefore = win.RefreshCount;
                    win.RunUiTimerTick(now.AddSeconds(2));
                    Assert.Equal(ovRefreshAfterFirstTick + 1, overview.RefreshCount);
                    Assert.Equal(winRefreshBefore, win.RefreshCount);

                    coord.TickQueue.Enqueue(new TaskTickResult { DueBoundaryCrossed = false, NandOverdueChanged = false });
                    win.RunUiTimerTick(now.AddSeconds(3));
                    Assert.Equal(ovRefreshAfterFirstTick + 1, overview.RefreshCount);

                    coord.TickQueue.Enqueue(new TaskTickResult { NandOverdueChanged = true });
                    win.RunUiTimerTick(now.AddSeconds(4));
                    Assert.Equal(ovRefreshAfterFirstTick + 2, overview.RefreshCount);

                    RaiseClick(win.FindName("StripView")!);
                    Assert.Equal(WorkbenchPageId.Todo, win.CurrentPageId);
                    Assert.Equal(TaskFilterBucket.Overdue, ((TodoView)win.ActivePageView).CurrentBucket);
                    Assert.Equal(Visibility.Collapsed, win.StripPanelControl.Visibility);

                    inner.State.Settings.NotifyPopup = true;
                    inner.CreateTask("弹窗提醒任务", now.AddMinutes(-1));
                    win.RunUiTimerTick(now.AddMinutes(1));
                    Assert.Single(win.OpenPopups);
                    ReminderPopupWindow popup = win.OpenPopups[0];
                    Assert.True(popup.IsVisible);
                    Assert.Contains("弹窗提醒任务", win.StripTextControl.Text);

                    popup.LocateTask();
                    StaRunner.Pump(20);
                    Assert.Equal(WorkbenchPageId.Todo, win.CurrentPageId);
                    Assert.Empty(win.OpenPopups);
                    Assert.False(popup.IsVisible);
                    var todoView = (TodoView)win.ActivePageView;
                    Assert.Contains(todoView.PrimaryGrid.SelectedItems.OfType<TaskRowItem>(),
                        r => r.Title == "弹窗提醒任务");

                    win.ForceClose();
                    Assert.False(win.UiTimer.IsEnabled);
                    Assert.Empty(win.OpenPopups);
                    int callsAtClose = coord.EvaluateCalls.Count;
                    StaRunner.Pump(60);
                    Assert.Equal(callsAtClose, coord.EvaluateCalls.Count);
                    win = null;
                }
                finally
                {
                    SafeForceClose(win);
                    CleanupTempDir(dir);
                }
            });
        }

        [Fact]
        public void MainWindow_MinimizeRestore_AndHideShow_PauseTimer_SingleNowTick_ZeroRebuildWhenUnchanged()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                string dir = StaRunner.NewTempStateDir();
                MainWindow? win = null;
                try
                {
                    var inner = M2TestFactories.CreateRealCoordinator(dir);
                    inner.State.Settings.NotifyPopup = false;
                    inner.CreateTask("普通未来任务", DateTimeOffset.Now.AddHours(3), TaskKind.Manual);
                    var coord = new RecordingTaskCoordinator(inner);
                    var deps = new M2Deps(dir, coord);
                    win = new MainWindow(deps.Services()) { NoTray = true };
                    win.WindowStartupLocation = WindowStartupLocation.Manual;
                    win.Left = 50;
                    win.Top = 50;
                    win.Show();
                    StaRunner.PumpLayout();
                    StaRunner.Pump(30);

                    Assert.True(win.IsVisible);
                    Assert.False(win.UiTimerPaused);
                    Assert.True(win.UiTimer.IsEnabled);
                    var overview = Assert.IsType<OverviewView>(win.ActivePageView);
                    int overviewRefreshBase = overview.RefreshCount;

                    coord.EvaluateCalls.Clear();
                    win.WindowState = WindowState.Minimized;
                    StaRunner.Pump(60);
                    Assert.Equal(WindowState.Minimized, win.WindowState);
                    Assert.True(win.UiTimerPaused);
                    Assert.False(win.UiTimer.IsEnabled);
                    Assert.Empty(coord.EvaluateCalls);

                    int tickCountAtMinimize = win.UiTimerTickCount;
                    win.WindowState = WindowState.Normal;
                    StaRunner.Pump(60);
                    Assert.False(win.UiTimerPaused);
                    Assert.True(win.UiTimer.IsEnabled);
                    Assert.Single(coord.EvaluateCalls);
                    Assert.Equal(tickCountAtMinimize + 1, win.UiTimerTickCount);
                    Assert.Equal(overviewRefreshBase, overview.RefreshCount);

                    coord.EvaluateCalls.Clear();
                    win.Hide();
                    StaRunner.Pump(40);
                    Assert.False(win.IsVisible);
                    Assert.True(win.UiTimerPaused);
                    Assert.False(win.UiTimer.IsEnabled);
                    Assert.Empty(coord.EvaluateCalls);

                    int tickCountBeforeShow = win.UiTimerTickCount;
                    win.Show();
                    StaRunner.Pump(40);
                    Assert.True(win.IsVisible);
                    Assert.False(win.UiTimerPaused);
                    Assert.True(win.UiTimer.IsEnabled);
                    Assert.Single(coord.EvaluateCalls);
                    Assert.Equal(tickCountBeforeShow + 1, win.UiTimerTickCount);
                    Assert.Equal(overviewRefreshBase, overview.RefreshCount);

                    win.ForceClose();
                    Assert.False(win.UiTimer.IsEnabled);
                    win = null;
                }
                finally
                {
                    SafeForceClose(win);
                    CleanupTempDir(dir);
                }
            });
        }

        [Fact]
        public void MainWindow_TrayMenu_FullFiveItems_AndNotifyMutedCheckedBinding()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var inner = M2TestFactories.CreateRealCoordinator();
                inner.State.Settings.NotifyMuted = false;
                var coord = new RecordingTaskCoordinator(inner);
                var deps = new M2Deps(coordinator: coord);
                MainWindow? win = null;
                Forms.ContextMenuStrip? menu = null;
                Forms.ContextMenuStrip? darkMenu = null;
                try
                {
                    win = new MainWindow(deps.Services()) { NoTray = true };
                    win.ApplyTheme(WorkbenchTheme.Light);
                    menu = win.BuildTrayMenu();

                    Assert.Equal(5, menu.Items.Count);
                    Assert.Equal("打开个人工作台", menu.Items[0].Text);
                    Assert.Equal("立即检查", menu.Items[1].Text);
                    Assert.Equal("深色主题", menu.Items[2].Text);
                    Assert.Equal("静音提醒", menu.Items[3].Text);
                    Assert.Equal("彻底退出", menu.Items[4].Text);

                    var muteItem = Assert.IsType<Forms.ToolStripMenuItem>(menu.Items[3]);
                    Assert.False(muteItem.Checked);
                    Assert.False(win.NotifyMuted);
                    int savesBefore = coord.SaveCount;

                    muteItem.PerformClick();
                    Assert.True(win.NotifyMuted);
                    Assert.True(muteItem.Checked);
                    Assert.True(inner.State.Settings.NotifyMuted);
                    Assert.Equal(savesBefore + 1, coord.SaveCount);

                    muteItem.PerformClick();
                    Assert.False(win.NotifyMuted);
                    Assert.False(muteItem.Checked);
                    Assert.False(inner.State.Settings.NotifyMuted);
                    Assert.Equal(savesBefore + 2, coord.SaveCount);

                    win.NotifyMuted = true;
                    Assert.True(muteItem.Checked);

                    win.ApplyTheme(WorkbenchTheme.Dark);
                    darkMenu = win.BuildTrayMenu();
                    Assert.Equal(5, darkMenu.Items.Count);
                    Assert.Equal("浅色主题", darkMenu.Items[2].Text);

                    win.NoTray = false;
                    win.InitializeTrayIcon();
                    win.DisposeTrayIcon();
                    Assert.False(win.IsTrayIconCreated);
                }
                finally
                {
                    darkMenu?.Dispose();
                    menu?.Dispose();
                    SafeForceClose(win);
                    Assert.False(win!.IsTrayIconCreated);
                }
            });
        }

        [Fact]
        public void MainWindow_CloseBehavior_SyncsWithSettings_AskTrayExit_ComboBoxAndCloseFlow()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();

                foreach ((bool confirm, bool tray, string tag, int selectedIndex) in new[]
                {
                    (true, true, "Ask", 0),
                    (false, true, "Tray", 1),
                    (false, false, "Exit", 2)
                })
                {
                    string dir = StaRunner.NewTempStateDir();
                    MainWindow? win = null;
                    try
                    {
                        var inner = M2TestFactories.CreateRealCoordinator(dir);
                        inner.State.Settings.ConfirmClose = confirm;
                        inner.State.Settings.CloseToTray = tray;
                        var deps = new M2Deps(dir, inner);
                        win = new MainWindow(deps.Services()) { NoTray = true };
                        Assert.Equal(confirm, win.ConfirmCloseOnExit);
                        Assert.Equal(tray, win.CloseToTrayPreference);

                        win.NavigateTo(WorkbenchPageId.Settings);
                        var sv = Assert.IsType<SettingsView>(win.ActivePageView);
                        var combo = (ComboBox)sv.FindName("SettingsCloseBehavior")!;
                        Assert.Equal(selectedIndex, combo.SelectedIndex);
                        Assert.Equal(tag, ((ComboBoxItem)combo.SelectedItem!).Tag);

                        string targetTag = tag == "Ask" ? "Exit" : "Ask";
                        combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().First(i => Equals(i.Tag, targetTag));
                        if (targetTag == "Ask")
                        {
                            Assert.True(win.ConfirmCloseOnExit);
                            Assert.True(win.CloseToTrayPreference);
                            Assert.True(inner.State.Settings.ConfirmClose);
                            Assert.True(inner.State.Settings.CloseToTray);
                        }
                        else
                        {
                            Assert.False(win.ConfirmCloseOnExit);
                            Assert.False(win.CloseToTrayPreference);
                            Assert.False(inner.State.Settings.ConfirmClose);
                            Assert.False(inner.State.Settings.CloseToTray);
                        }

                        if (targetTag == "Ask")
                        {
                            combo.SelectedItem = combo.Items.OfType<ComboBoxItem>().First(i => Equals(i.Tag, "Tray"));
                            Assert.False(win.ConfirmCloseOnExit);
                            Assert.True(win.CloseToTrayPreference);
                            Assert.False(inner.State.Settings.ConfirmClose);
                            Assert.True(inner.State.Settings.CloseToTray);
                        }
                    }
                    finally
                    {
                        SafeForceClose(win);
                        CleanupTempDir(dir);
                    }
                }

                MainWindow? cancelWin = null;
                MainWindow? rememberWin = null;
                MainWindow? exitWin = null;
                try
                {
                    var depsAsk = new M2Deps();
                    depsAsk.Coordinator.State.Settings.ConfirmClose = true;
                    depsAsk.Coordinator.State.Settings.CloseToTray = true;
                    cancelWin = new MainWindow(depsAsk.Services()) { NoTray = true, CloseConfirmChooser = dlg => { dlg.ChooseCancel(); return dlg.Choice; } };
                    cancelWin.Show();
                    StaRunner.PumpLayout();
                    cancelWin.Close();
                    StaRunner.Pump(20);
                    Assert.True(cancelWin.IsVisible);
                    Assert.True(depsAsk.Coordinator.State.Settings.ConfirmClose);
                    cancelWin.ForceClose();
                    Assert.False(cancelWin.IsVisible);
                    cancelWin = null;

                    var depsRemember = new M2Deps();
                    depsRemember.Coordinator.State.Settings.ConfirmClose = true;
                    depsRemember.Coordinator.State.Settings.CloseToTray = true;
                    rememberWin = new MainWindow(depsRemember.Services())
                    {
                        NoTray = true,
                        CloseConfirmChooser = dlg =>
                        {
                            dlg.RememberChoice = true;
                            dlg.ChooseMinimizeToTray();
                            return dlg.Choice;
                        }
                    };
                    rememberWin.Show();
                    StaRunner.PumpLayout();
                    rememberWin.Close();
                    StaRunner.Pump(20);
                    Assert.False(rememberWin.IsVisible);
                    Assert.False(rememberWin.ConfirmCloseOnExit);
                    Assert.False(rememberWin.CloseToTrayPreference);
                    Assert.False(depsRemember.Coordinator.State.Settings.ConfirmClose);
                    Assert.False(depsRemember.Coordinator.State.Settings.CloseToTray);
                    rememberWin = null;

                    var depsExit = new M2Deps();
                    depsExit.Coordinator.State.Settings.ConfirmClose = false;
                    depsExit.Coordinator.State.Settings.CloseToTray = false;
                    int chooserCalls = 0;
                    exitWin = new MainWindow(depsExit.Services())
                    {
                        NoTray = true,
                        CloseConfirmChooser = dlg => { chooserCalls++; dlg.ChooseCancel(); return dlg.Choice; }
                    };
                    exitWin.Show();
                    StaRunner.PumpLayout();
                    Assert.False(exitWin.ConfirmCloseOnExit);
                    Assert.False(exitWin.CloseToTrayPreference);
                    exitWin.Close();
                    StaRunner.Pump(20);
                    Assert.False(exitWin.IsVisible);
                    Assert.Equal(0, chooserCalls);
                    exitWin = null;
                }
                finally
                {
                    SafeForceClose(cancelWin);
                    SafeForceClose(rememberWin);
                    SafeForceClose(exitWin);
                }
            });
        }

        [Fact]
        public void MainWindow_WiresTaskDialogService_IntoOverviewAndTodoAddEdit()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var deps = new M2Deps();
                MainWindow? win = null;
                try
                {
                    win = new MainWindow(deps.Services()) { NoTray = true };
                    var ov = Assert.IsType<OverviewView>(win.ActivePageView);
                    var newTask = deps.Coordinator.CreateTask("来自对话框的新任务", DateTimeOffset.Now.AddHours(5));
                    deps.TaskDialogs.NextResult = newTask;

                    ov.OpenEditDialog(null);
                    Assert.Equal(1, deps.TaskDialogs.ShowAddCalls);
                    Assert.Contains(deps.Coordinator.State.Tasks, t => t.Title == "来自对话框的新任务");

                    win.NavigateTo(WorkbenchPageId.Todo);
                    var todo = Assert.IsType<TodoView>(win.ActivePageView);
                    TaskModel existing = deps.Coordinator.State.Tasks.First(t => t.Title == "来自对话框的新任务");
                    var edited = existing.Clone();
                    edited.Title = "编辑后的标题";
                    deps.TaskDialogs.NextResult = edited;
                    todo.OpenEditDialog(existing);
                    Assert.Equal(1, deps.TaskDialogs.ShowEditCalls);
                    Assert.Contains(deps.Coordinator.State.Tasks, t => t.Id == existing.Id && t.Title == "编辑后的标题");
                }
                finally
                {
                    SafeForceClose(win);
                }
            });
        }

        [Fact]
        public void OverviewAndTodo_RealAutomationCheckBoxToggle_FlipsTaskDoneBothWays()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                TaskModel ovTask = coord.CreateTask("总览勾选任务", DateTimeOffset.Now.AddHours(2));
                var ov = new OverviewView(coord, new Workbench.Core.TaskGrid.TaskRowSync());
                var todo = new TodoView(coord, new Workbench.Core.TaskGrid.TaskRowSync());
                Window? host = new Window { Width = 1000, Height = 700, Content = ov };
                try
                {
                    host.Show();
                    StaRunner.PumpLayout();
                    ov.UpdateLayout();

                    CheckBox ovCb = FindFirstDescendant<CheckBox>(ov.SecondaryGrid)!;
                    Assert.NotNull(ovCb);
                    var onClickMethod = typeof(ButtonBase).GetMethod(
                        "OnClick",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

                    // ToggleButton.OnClick() runs OnToggle() (flips IsChecked) BEFORE raising ButtonBase.ClickEvent.
                    onClickMethod.Invoke(ovCb, null);
                    StaRunner.PumpLayout();
                    Assert.True(coord.State.Tasks.First(t => t.Id == ovTask.Id).Done);

                    onClickMethod.Invoke(ovCb, null);
                    StaRunner.PumpLayout();
                    Assert.False(coord.State.Tasks.First(t => t.Id == ovTask.Id).Done);

                    host.Content = todo;
                    todo.RefreshPage();
                    StaRunner.PumpLayout();
                    todo.UpdateLayout();

                    CheckBox todoCb = FindFirstDescendant<CheckBox>(todo.PrimaryGrid)!;
                    Assert.NotNull(todoCb);

                    onClickMethod.Invoke(todoCb, null);
                    StaRunner.PumpLayout();
                    Assert.True(coord.State.Tasks.First(t => t.Id == ovTask.Id).Done);

                    onClickMethod.Invoke(todoCb, null);
                    StaRunner.PumpLayout();
                    Assert.False(coord.State.Tasks.First(t => t.Id == ovTask.Id).Done);
                }
                finally
                {
                    SafeClose(host);
                }
            });
        }

        [Fact]
        public void Settings_PollTimerStopsWhenIdle_AndRestartsWhenPendingWorkArrives()
        {
            StaRunner.Run(() =>
            {
                ResetToLight();
                var coord = M2TestFactories.CreateRealCoordinator();
                coord.State.Settings.LogRoots = new List<string> { @"C:\wb-idle" };
                var probe = new FakePathProbeService { HasPendingWorkOverride = false };
                var launcher = new FakeShellFolderLauncher { HasPendingWorkOverride = false };
                var view = new SettingsView(coord, probe, launcher, dataDir: StaRunner.NewTempStateDir());
                try
                {
                    Assert.False(view.PollTimer.IsEnabled);

                    probe.HasPendingWorkOverride = true;
                    view.RunImmediateCheck();
                    Assert.True(view.PollTimer.IsEnabled);

                    probe.HasPendingWorkOverride = false;
                    StaRunner.Pump(140);
                    Assert.False(view.PollTimer.IsEnabled);
                }
                finally
                {
                    view.Dispose();
                }
            });
        }

        private static T? FindFirstDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) return match;
                T? nested = FindFirstDescendant<T>(child);
                if (nested != null) return nested;
            }
            return null;
        }

        private static string ColorEquals(Color c) => c.ToString();
    }
}
