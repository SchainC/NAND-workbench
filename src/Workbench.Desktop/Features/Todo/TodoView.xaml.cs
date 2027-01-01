using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Todo
{
    public partial class TodoView : UserControl, IShellRefreshable
    {
        private readonly ITaskStateCoordinator _coordinator;
        private readonly ITaskRowSync _rowSync;
        private bool _initializing;
        private bool _restoringSelection;
        private string _tagSignature = string.Empty;
        private readonly Dictionary<Button, bool> _filterButtonVisuals = new Dictionary<Button, bool>();

        public TodoView()
            : this(
                new Workbench.Core.Tasks.TaskStateCoordinator(
                    new Workbench.Core.Tasks.TaskStateStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wb-todo-temp"))),
                new Workbench.Core.TaskGrid.TaskRowSync())
        {
        }

        public TodoView(WorkbenchServices services, TaskUndoController? sharedUndo = null)
            : this(
                services?.TaskCoordinator ?? throw new ArgumentNullException(nameof(services)),
                services.TaskRowSync,
                sharedUndo,
                taskDialogService: services.TaskDialogService)
        {
        }

        public TodoView(
            ITaskStateCoordinator coordinator,
            ITaskRowSync rowSync,
            TaskUndoController? sharedUndo = null,
            Action? openBakePage = null,
            ITaskDialogService? taskDialogService = null)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            _rowSync = rowSync ?? throw new ArgumentNullException(nameof(rowSync));
            UndoController = sharedUndo ?? new TaskUndoController(coordinator);
            ViewModel = new TodoViewModel(coordinator, rowSync);
            OpenBakePageCallback = openBakePage;
            TaskDialogService = taskDialogService;

            InitializeComponent();
            ThemeResources.Attach(this);
            TodoGrid.ItemsSource = ViewModel.Rows;

            _initializing = true;
            TodoTagFilter.SelectedIndex = 0;
            _initializing = false;

            TodoFilterAll.Click += (_, _) => SetFilter(TaskFilterBucket.All);
            TodoFilterToday.Click += (_, _) => SetFilter(TaskFilterBucket.Today);
            TodoFilterWeek.Click += (_, _) => SetFilter(TaskFilterBucket.Week);
            TodoFilterOverdue.Click += (_, _) => SetFilter(TaskFilterBucket.Overdue);
            TodoArchiveToggle.Click += (_, _) => SetShowArchived(!ViewModel.ShowArchived);
            TodoNew.Click += (_, _) => OpenEditDialog(null);
            TodoBakeNew.Click += (_, _) => OpenBakePageCallback?.Invoke();
            TodoSelectAllDone.Click += (_, _) => SelectAllDone();

            TodoSearch.TextChanged += (_, _) =>
            {
                if (_initializing) return;
                ViewModel.SearchText = TodoSearch.Text;
                RefreshPage(refreshTags: false);
            };
            TodoStatusFilter.SelectionChanged += (_, _) =>
            {
                if (_initializing) return;
                ViewModel.StatusFilter = (TodoStatusFilter.SelectedItem as ComboBoxItem)?.Tag?.ToString();
                RefreshPage();
            };
            TodoTagFilter.SelectionChanged += (_, _) =>
            {
                if (_initializing) return;
                ViewModel.TagFilter = (TodoTagFilter.SelectedItem as ComboBoxItem)?.Tag?.ToString();
                RefreshPage();
            };
            TodoSort.SelectionChanged += (_, _) =>
            {
                if (_initializing) return;
                string? tag = (TodoSort.SelectedItem as ComboBoxItem)?.Tag?.ToString();
                if (Enum.TryParse(tag, out TaskSortMode mode))
                {
                    ViewModel.SortMode = mode;
                    RefreshPage();
                }
            };

            TodoEdit.Click += (_, _) => EditSelectedTask();
            TodoNand.Click += (_, _) =>
            {
                var selected = GetSelectedTasks();
                if (selected.Count == 1) OpenBoundNandTask(selected[0]);
            };
            TodoSetInProgress.Click += (_, _) => SetSelectedStatus(TaskStatusNames.InProgress);
            TodoSetNotStarted.Click += (_, _) => SetSelectedStatus(TaskStatusNames.NotStarted);
            TodoArchive.Click += (_, _) => ArchiveSelectedTasks();
            TodoUnarchive.Click += (_, _) => UnarchiveSelectedTasks();
            TodoDelete.Click += (_, _) => DeleteSelectedTasks();

            TodoUndoBtn.Click += (_, _) => { if (UndoController.Undo()) NotifyTasksChanged(); };
            TodoQuickArchiveBtn.Click += (_, _) => { if (UndoController.QuickArchive()) NotifyTasksChanged(); };
            TodoUndoClose.Click += (_, _) => { UndoController.Dismiss(); UpdateUndoBar(); };
            UndoController.Changed += (_, _) => UpdateUndoBar();

            TodoGrid.SelectionChanged += (_, _) =>
            {
                if (_restoringSelection) return;
                UpdateAnchorFromCurrent();
                UpdateActionBar();
            };
            TodoGrid.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnGridCheckClick), true);
            TodoGrid.MouseDoubleClick += OnGridDoubleClick;

            RefreshPage();
        }

        public TodoViewModel ViewModel { get; }
        public TaskUndoController UndoController { get; }
        public ITaskStateCoordinator Coordinator => _coordinator;
        public BatchObservableCollection<TaskRowItem> Rows => ViewModel.Rows;
        public BatchObservableCollection<TaskRowItem> PrimaryRows => ViewModel.Rows;
        public DataGrid PrimaryGrid => TodoGrid;
        public DataGrid TodoGridControl => TodoGrid;
        public TaskRowSyncResult? LastSyncResult => ViewModel.LastSyncResult;
        public int RefreshCount => ViewModel.RefreshCount;
        public string? AnchorId { get; private set; }
        public int AnchorIndex { get; private set; } = -1;
        public TaskFilterBucket CurrentBucket => ViewModel.Bucket;
        public bool ShowArchived => ViewModel.ShowArchived;

        public Func<TaskModel?, TaskModel?>? TaskDialogHook { get; set; }
        public ITaskDialogService? TaskDialogService { get; set; }
        public Action? OpenBakePageCallback { get; set; }
        public Action<TaskModel>? OpenBakeTaskCallback { get; set; }
        public Action<TaskModel>? OpenNandTaskCallback { get; set; }

        public event EventHandler? TasksChanged;
        public event EventHandler? FilterChanged;

        public void RefreshPage() => RefreshPage(refreshTags: true);

        private void RefreshPage(bool refreshTags)
        {
            var prevIds = TodoGrid.SelectedItems.OfType<TaskRowItem>().Select(r => r.Id).ToList();
            string? prevCurrentId = (TodoGrid.CurrentItem as TaskRowItem)?.Id ?? (TodoGrid.SelectedItem as TaskRowItem)?.Id;
            string? prevAnchorId = AnchorId;
            int prevAnchorIndex = AnchorIndex;
            try
            {
                _restoringSelection = true;
                ViewModel.Refresh(DateTimeOffset.Now);
                SelectionRestoreResult restore = _rowSync.ResolveSelectionAfterSync(
                    ViewModel.Rows, prevIds, prevCurrentId, prevAnchorId, prevAnchorIndex);

                var rowsById = ViewModel.Rows.ToDictionary(row => row.Id, StringComparer.Ordinal);
                if (TodoGrid.SelectedItems.Count > 0) TodoGrid.SelectedItems.Clear();
                foreach (TaskRowItem row in restore.SelectedRows)
                {
                    if (rowsById.TryGetValue(row.Id, out TaskRowItem? match)) TodoGrid.SelectedItems.Add(match);
                }

                if (restore.CurrentRow != null && rowsById.TryGetValue(restore.CurrentRow.Id, out TaskRowItem? current))
                {
                    try { TodoGrid.CurrentItem = current; } catch (InvalidOperationException) { }
                }

                if (restore.AnchorRow != null)
                {
                    AnchorId = rowsById.TryGetValue(restore.AnchorRow.Id, out TaskRowItem? anchor) ? anchor.Id : null;
                    AnchorIndex = restore.AnchorIndex;
                }
                else if (prevIds.Count == 0)
                {
                    AnchorId = null;
                    AnchorIndex = -1;
                }
            }
            finally
            {
                _restoringSelection = false;
            }

            UpdateFilterVisuals();
            if (refreshTags) RefreshTagItems();
            UpdateHeaderAndBanners();
            UpdateUndoBar();
            UpdateActionBar();
        }

        public void SetFilter(TaskFilterBucket bucket)
        {
            ViewModel.SetFilter(bucket);
            RefreshPage();
            FilterChanged?.Invoke(this, EventArgs.Empty);
        }

        public void SetShowArchived(bool show)
        {
            ViewModel.ShowArchived = show;
            RefreshPage();
            FilterChanged?.Invoke(this, EventArgs.Empty);
        }

        public void ToggleArchiveView() => SetShowArchived(!ViewModel.ShowArchived);

        public void SelectAllDone()
        {
            _restoringSelection = true;
            try
            {
                TodoGrid.SelectedItems.Clear();
                foreach (TaskRowItem row in ViewModel.Rows)
                {
                    if (row.IsDone) TodoGrid.SelectedItems.Add(row);
                }
            }
            finally
            {
                _restoringSelection = false;
            }
            UpdateActionBar();
        }

        public void SelectRows(IEnumerable<string> taskIds)
        {
            var ids = new HashSet<string>(taskIds ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
            _restoringSelection = true;
            try
            {
                TodoGrid.SelectedItems.Clear();
                foreach (TaskRowItem row in ViewModel.Rows)
                {
                    if (ids.Contains(row.Id)) TodoGrid.SelectedItems.Add(row);
                }
            }
            finally
            {
                _restoringSelection = false;
            }
            UpdateAnchorFromCurrent();
            UpdateActionBar();
        }

        public bool FocusTaskById(string taskId)
        {
            if (string.IsNullOrWhiteSpace(taskId)) return false;
            TaskModel? task = _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));
            if (task == null) return false;

            _initializing = true;
            try
            {
                ViewModel.SetFilter(TaskFilterBucket.All);
                ViewModel.SearchText = string.Empty;
                ViewModel.StatusFilter = null;
                ViewModel.TagFilter = null;
                ViewModel.ShowArchived = task.Archived == true;
                TodoSearch.Text = string.Empty;
                TodoStatusFilter.SelectedIndex = 0;
                TodoTagFilter.SelectedIndex = 0;
                TodoSort.SelectedIndex = 0;
                ViewModel.SortMode = TaskSortMode.DueAsc;
            }
            finally
            {
                _initializing = false;
            }

            RefreshPage();
            TaskRowItem? row = ViewModel.Rows.FirstOrDefault(r => string.Equals(r.Id, taskId, StringComparison.Ordinal));
            if (row == null) return false;

            _restoringSelection = true;
            try
            {
                TodoGrid.SelectedItems.Clear();
                TodoGrid.SelectedItems.Add(row);
                TodoGrid.CurrentItem = row;
                AnchorId = row.Id;
                AnchorIndex = ViewModel.Rows.IndexOf(row);
                TodoGrid.ScrollIntoView(row);
            }
            finally
            {
                _restoringSelection = false;
            }
            UpdateActionBar();
            return true;
        }

        public void OpenEditDialog(TaskModel? existing = null)
        {
            if (existing != null && existing.Kind == TaskKind.Bake && OpenBakeTaskCallback != null)
            {
                OpenBakeTaskCallback(existing);
                return;
            }

            TaskModel? result;
            if (TaskDialogHook != null)
            {
                result = TaskDialogHook(existing?.Clone());
            }
            else
            {
                ITaskDialogService service = TaskDialogService ?? new DefaultTaskDialogService();
                Window? owner = Window.GetWindow(this);
                var tags = _coordinator.GetAllTags(includeArchived: true);
                result = existing == null
                    ? service.ShowAdd(owner, tags)
                    : service.ShowEdit(owner, existing.Clone(), tags);
            }

            if (result == null) return;
            bool exists = _coordinator.State.Tasks.Any(t => string.Equals(t.Id, result.Id, StringComparison.Ordinal));
            if (UndoController.TrySaveChange(() =>
            {
                if (exists) _coordinator.UpdateTask(result);
                else _coordinator.AddTask(result);
            })) NotifyTasksChanged();
        }

        public void EditSelectedTask()
        {
            var selected = GetSelectedTasks();
            if (selected.Count == 1) OpenEditDialog(selected[0]);
        }

        public void DeleteSelectedTasks()
        {
            var selected = GetSelectedTasks();
            if (selected.Count == 0) return;
            var ids = selected.Select(t => t.Id).ToList();
            if (!UndoController.TrySaveChange(() => _coordinator.DeleteTasks(ids))) return;

            UndoController.RecordDeletion(selected);
            NotifyTasksChanged();
        }

        public void ToggleTaskRow(string taskId, bool? expectedDone = null)
        {
            TaskModel? task = _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));
            if (task == null) return;
            if (expectedDone.HasValue && task.Done == expectedDone.Value) return;
            if (UndoController.ToggleDone(taskId)) NotifyTasksChanged();
        }

        private List<TaskModel> GetSelectedTasks()
        {
            var result = new List<TaskModel>();
            foreach (TaskRowItem row in TodoGrid.SelectedItems.OfType<TaskRowItem>().ToList())
            {
                TaskModel? t = _coordinator.State.Tasks.FirstOrDefault(x => string.Equals(x.Id, row.Id, StringComparison.Ordinal));
                if (t != null) result.Add(t);
            }
            return result;
        }

        private void SetSelectedStatus(string status)
        {
            var selected = GetSelectedTasks();
            if (selected.Count == 0) return;
            var before = selected.Select(t => t.Clone()).ToList();
            if (!UndoController.TrySaveChange(() =>
            {
                foreach (TaskModel t in selected) _coordinator.SetTaskStatus(t.Id, status);
            })) return;

            string label = TaskStatusNames.GetLabel(status);
            UndoController.RecordSnapshots(before, selected.Count == 1 ? $"已将「{before[0].Title}」设为{label}" : $"已将 {selected.Count} 项待办设为{label}");
            NotifyTasksChanged();
        }

        private void ArchiveSelectedTasks()
        {
            var selected = GetSelectedTasks().Where(t => t.Done && t.Archived != true).ToList();
            if (selected.Count == 0) return;
            var before = selected.Select(t => t.Clone()).ToList();
            if (!UndoController.TrySaveChange(() => _coordinator.ArchiveTasks(selected.Select(t => t.Id), true))) return;

            UndoController.RecordSnapshots(before, selected.Count == 1 ? $"已归档「{before[0].Title}」" : $"已归档 {selected.Count} 项待办");
            NotifyTasksChanged();
        }

        private void UnarchiveSelectedTasks()
        {
            var selected = GetSelectedTasks().Where(t => t.Archived == true).ToList();
            if (selected.Count == 0) return;
            if (!UndoController.TrySaveChange(() => _coordinator.ArchiveTasks(selected.Select(t => t.Id), false))) return;

            UndoController.Dismiss();
            NotifyTasksChanged();
        }

        private void UpdateActionBar()
        {
            if (TodoActionBar == null) return;
            var selected = GetSelectedTasks();
            int n = selected.Count;
            TodoActionBar.Visibility = n > 0 ? Visibility.Visible : Visibility.Collapsed;
            TodoSelectionHint.Text = $"已选 {n} 项";
            TodoEdit.IsEnabled = n == 1;
            TodoNand.IsEnabled = n == 1 && IsBoundNandTask(selected[0]) && OpenNandTaskCallback != null;
            int doneCount = selected.Count(t => t.Done && t.Archived != true);
            int archCount = selected.Count(t => t.Archived == true);
            TodoArchive.Visibility = ViewModel.ShowArchived ? Visibility.Collapsed : Visibility.Visible;
            TodoArchive.IsEnabled = doneCount > 0;
            TodoUnarchive.Visibility = ViewModel.ShowArchived ? Visibility.Visible : Visibility.Collapsed;
            TodoUnarchive.IsEnabled = archCount > 0;
            TodoSetInProgress.IsEnabled = n > 0 && !ViewModel.ShowArchived;
            TodoSetNotStarted.IsEnabled = n > 0 && !ViewModel.ShowArchived;
            TodoDelete.IsEnabled = n > 0;
            TodoDelete.Content = n > 1 ? $"删除 ({n})" : "删除";
        }

        private void UpdateFilterVisuals()
        {
            PaintFilterButton(TodoFilterAll, !ViewModel.ShowArchived && ViewModel.Bucket == TaskFilterBucket.All);
            PaintFilterButton(TodoFilterToday, !ViewModel.ShowArchived && ViewModel.Bucket == TaskFilterBucket.Today);
            PaintFilterButton(TodoFilterWeek, !ViewModel.ShowArchived && ViewModel.Bucket == TaskFilterBucket.Week);
            PaintFilterButton(TodoFilterOverdue, !ViewModel.ShowArchived && ViewModel.Bucket == TaskFilterBucket.Overdue);
        }

        private void PaintFilterButton(Button button, bool active)
        {
            if (_filterButtonVisuals.TryGetValue(button, out bool previous) && previous == active) return;
            _filterButtonVisuals[button] = active;

            if (active)
            {
                button.SetResourceReference(Control.BackgroundProperty, "Brush.AccentSoft");
                button.SetResourceReference(Control.BorderBrushProperty, "Brush.Accent");
            }
            else
            {
                button.ClearValue(Control.BackgroundProperty);
                button.ClearValue(Control.BorderBrushProperty);
            }
        }

        private void RefreshTagItems()
        {
            var tags = _coordinator.GetAllTags(includeArchived: false);
            string sig = string.Join("\n", tags);
            if (string.Equals(sig, _tagSignature, StringComparison.Ordinal) && TodoTagFilter.Items.Count == tags.Count + 1) return;

            _tagSignature = sig;
            string? currentTag = ViewModel.TagFilter;
            _initializing = true;
            try
            {
                TodoTagFilter.Items.Clear();
                TodoTagFilter.Items.Add(new ComboBoxItem { Tag = "", Content = "全部标签" });
                foreach (string tag in tags)
                {
                    TodoTagFilter.Items.Add(new ComboBoxItem { Tag = tag, Content = tag });
                }

                int idx = 0;
                if (!string.IsNullOrWhiteSpace(currentTag))
                {
                    for (int i = 0; i < TodoTagFilter.Items.Count; i++)
                    {
                        if (string.Equals((TodoTagFilter.Items[i] as ComboBoxItem)?.Tag?.ToString(), currentTag, StringComparison.OrdinalIgnoreCase))
                        {
                            idx = i;
                            break;
                        }
                    }
                }
                TodoTagFilter.SelectedIndex = idx;
                ViewModel.TagFilter = idx == 0 ? null : currentTag;
            }
            finally
            {
                _initializing = false;
            }
        }

        private void UpdateHeaderAndBanners()
        {
            string title = ViewModel.ShowArchived
                ? "已归档待办"
                : ViewModel.Bucket switch
                {
                    TaskFilterBucket.Today => "本日待办",
                    TaskFilterBucket.Week => "本周待办",
                    TaskFilterBucket.Overdue => "逾期待办",
                    _ => "全部待办"
                };
            TodoListTitle.Text = $"{title} ({ViewModel.Rows.Count})";
            int archCount = _coordinator.State.Tasks.Count(t => t.Archived == true);
            TodoArchiveToggle.Content = ViewModel.ShowArchived
                ? "返回待办"
                : (archCount > 0 ? $"查看归档 ({archCount})" : "查看归档");
            TodoArchiveBanner.Visibility = ViewModel.ShowArchived ? Visibility.Visible : Visibility.Collapsed;
            TodoEmpty.Visibility = ViewModel.Rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateUndoBar()
        {
            if (TodoUndoBar == null || UndoController == null) return;
            TodoUndoBar.Visibility = UndoController.HasUndo ? Visibility.Visible : Visibility.Collapsed;
            TodoUndoText.Text = UndoController.Message ?? string.Empty;
            TodoQuickArchiveBtn.Visibility = UndoController.CanQuickArchive ? Visibility.Visible : Visibility.Collapsed;
            TodoSaveMessageText.Text = UndoController.SaveMessage;
            TodoSaveMessageBar.Visibility = UndoController.SaveMessage.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void UpdateAnchorFromCurrent()
        {
            if (TodoGrid.SelectedItem is TaskRowItem sel)
            {
                AnchorId = sel.Id;
                AnchorIndex = ViewModel.Rows.IndexOf(sel);
            }
            else if (TodoGrid.CurrentItem is TaskRowItem cur)
            {
                AnchorId = cur.Id;
                AnchorIndex = ViewModel.Rows.IndexOf(cur);
            }
        }

        private void OnGridCheckClick(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is CheckBox cb && cb.DataContext is TaskRowItem row)
            {
                ToggleTaskRow(row.Id, !row.Done);
                cb.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
                e.Handled = true;
            }
        }

        private void OnGridDoubleClick(object sender, MouseButtonEventArgs e)
        {
            DependencyObject? source = e.OriginalSource as DependencyObject;
            while (source != null && !(source is DataGridRow)) source = VisualTreeHelper.GetParent(source);
            if (source is DataGridRow dgr && dgr.Item is TaskRowItem row)
            {
                TaskModel? task = _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, row.Id, StringComparison.Ordinal));
                if (task == null) return;
                if (!OpenBoundNandTask(task)) OpenEditDialog(task);
                e.Handled = true;
            }
        }

        private bool OpenBoundNandTask(TaskModel task)
        {
            if (!IsBoundNandTask(task) || OpenNandTaskCallback == null) return false;

            OpenNandTaskCallback(task);
            return true;
        }

        private static bool IsBoundNandTask(TaskModel task) =>
            task.Kind == TaskKind.NandEta && task.Binding != null;

        private void NotifyTasksChanged()
        {
            RefreshPage();
            TasksChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
