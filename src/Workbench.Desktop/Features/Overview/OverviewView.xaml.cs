using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Overview
{
    public partial class OverviewView : UserControl, IShellRefreshable
    {
        private readonly ITaskStateCoordinator _coordinator;
        private bool _initializing;

        public OverviewView()
            : this(
                new Workbench.Core.Tasks.TaskStateCoordinator(
                    new Workbench.Core.Tasks.TaskStateStore(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "wb-overview-temp"))),
                new Workbench.Core.TaskGrid.TaskRowSync())
        {
        }

        public OverviewView(WorkbenchServices services, TaskUndoController? sharedUndo = null)
            : this(
                services?.TaskCoordinator ?? throw new ArgumentNullException(nameof(services)),
                services.TaskRowSync,
                sharedUndo,
                taskDialogService: services.TaskDialogService)
        {
        }

        public OverviewView(
            ITaskStateCoordinator coordinator,
            ITaskRowSync rowSync,
            TaskUndoController? sharedUndo = null,
            Action<TaskFilterBucket>? navigateToTodo = null,
            Action<WorkbenchPageId>? navigatePage = null,
            Action<TaskModel>? openBakeTask = null,
            Action? checkNow = null,
            ITaskDialogService? taskDialogService = null)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            UndoController = sharedUndo ?? new TaskUndoController(coordinator);
            ViewModel = new OverviewViewModel(coordinator, rowSync ?? throw new ArgumentNullException(nameof(rowSync)));
            NavigateToTodoCallback = navigateToTodo;
            NavigatePageCallback = navigatePage;
            OpenBakeTaskCallback = openBakeTask;
            CheckNowCallback = checkNow;
            TaskDialogService = taskDialogService;

            InitializeComponent();
            ThemeResources.Attach(this);

            OverviewTestGrid.ItemsSource = ViewModel.TestRows;
            OverviewGrid.ItemsSource = ViewModel.PersonalRows;

            KpiTodayCard.MouseLeftButtonUp += (_, _) => InvokeKpi(TaskFilterBucket.Today);
            KpiWeekCard.MouseLeftButtonUp += (_, _) => InvokeKpi(TaskFilterBucket.Week);
            KpiOverdueCard.MouseLeftButtonUp += (_, _) => InvokeKpi(TaskFilterBucket.Overdue);

            _initializing = true;
            OverviewSort.SelectedIndex = 0;
            _initializing = false;
            OverviewSort.SelectionChanged += OnOverviewSortChanged;
            OvUndoBtn.Click += (_, _) => { if (UndoController.Undo()) NotifyTasksChanged(); };
            OvQuickArchiveBtn.Click += (_, _) => { if (UndoController.QuickArchive()) NotifyTasksChanged(); };
            OvUndoClose.Click += (_, _) => { UndoController.Dismiss(); UpdateUndoBar(); };
            UndoController.Changed += (_, _) => UpdateUndoBar();

            OvNand.Click += (_, _) => NavigatePageCallback?.Invoke(WorkbenchPageId.Nand);
            OvBake.Click += (_, _) => NavigatePageCallback?.Invoke(WorkbenchPageId.Bake);
            OvCheck.Click += (_, _) => { if (CheckNowCallback != null) CheckNowCallback(); else RefreshPage(); };
            OvNew.Click += (_, _) => OpenEditDialog(null);

            OverviewTestGrid.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnGridCheckClick), true);
            OverviewGrid.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnGridCheckClick), true);
            OverviewTestGrid.MouseDoubleClick += OnGridDoubleClick;
            OverviewGrid.MouseDoubleClick += OnGridDoubleClick;

            RefreshPage();
        }

        public OverviewViewModel ViewModel { get; }
        public TaskUndoController UndoController { get; }
        public ITaskStateCoordinator Coordinator => _coordinator;
        public BatchObservableCollection<TaskRowItem> PrimaryRows => ViewModel.TestRows;
        public BatchObservableCollection<TaskRowItem> TestRows => ViewModel.TestRows;
        public BatchObservableCollection<TaskRowItem> PersonalRows => ViewModel.PersonalRows;
        public BatchObservableCollection<TaskRowItem> SecondaryRows => ViewModel.PersonalRows;
        public DataGrid PrimaryGrid => OverviewTestGrid;
        public DataGrid SecondaryGrid => OverviewGrid;
        public DataGrid PersonalGrid => OverviewGrid;
        public DataGrid TestGrid => OverviewTestGrid;
        public TaskRowSyncResult? LastSyncResult => ViewModel.LastSyncResult;
        public TaskRowSyncResult? LastSecondarySyncResult => ViewModel.LastPersonalSyncResult;
        public int RefreshCount => ViewModel.RefreshCount;
        public int UnfinishedCount => ViewModel.LastViews.ActiveCount;
        public TaskSortMode SortMode => ViewModel.SortMode;

        public Func<TaskModel?, TaskModel?>? TaskDialogHook { get; set; }
        public ITaskDialogService? TaskDialogService { get; set; }
        public Action<TaskFilterBucket>? NavigateToTodoCallback { get; set; }
        public Action<WorkbenchPageId>? NavigatePageCallback { get; set; }
        public Action<TaskModel>? OpenBakeTaskCallback { get; set; }
        public Action<TaskModel>? OpenNandTaskCallback { get; set; }
        public Action? CheckNowCallback { get; set; }

        public event EventHandler? TasksChanged;
        public event Action<TaskFilterBucket>? KpiInvoked;

        public void RefreshPage() => RefreshData();

        public void RefreshData()
        {
            TaskViewsSnapshot views = ViewModel.Refresh(DateTimeOffset.Now);
            KpiToday.Text = views.TodayCount.ToString();
            KpiWeek.Text = views.WeekCount.ToString();
            KpiOverdue.Text = views.OverdueCount.ToString();
            KpiOverdueBar.SetResourceReference(BackgroundProperty, views.OverdueCount > 0 ? "Brush.Red" : "Brush.TextMuted");

            OvTestTitle.Text = $"测试项目 ({PrimaryRows.Count})";
            OvPersonalTitle.Text = $"个人待办 ({PersonalRows.Count})";
            OverviewTestEmpty.Visibility = PrimaryRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            OverviewEmpty.Visibility = PersonalRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateUndoBar();
        }

        public void InvokeKpi(TaskFilterBucket bucket)
        {
            KpiInvoked?.Invoke(bucket);
            NavigateToTodoCallback?.Invoke(bucket);
        }

        public void OpenEditDialog(TaskModel? existing = null)
        {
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
            UpsertTask(result);
        }

        public void EditTask(TaskModel? task) => OpenEditDialog(task);

        public void UpsertTask(TaskModel task)
        {
            if (task == null) return;
            bool exists = _coordinator.State.Tasks.Any(t => string.Equals(t.Id, task.Id, StringComparison.Ordinal));
            if (UndoController.TrySaveChange(() =>
            {
                if (exists) _coordinator.UpdateTask(task);
                else _coordinator.AddTask(task);
            })) NotifyTasksChanged();
        }

        public void ToggleTaskRow(string taskId, bool? expectedDone = null)
        {
            TaskModel? task = _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));
            if (task == null) return;
            if (expectedDone.HasValue && task.Done == expectedDone.Value) return;
            if (UndoController.ToggleDone(taskId)) NotifyTasksChanged();
        }

        public void UpdateUndoBar()
        {
            if (OvUndoBar == null || UndoController == null) return;
            OvUndoBar.Visibility = UndoController.HasUndo ? Visibility.Visible : Visibility.Collapsed;
            OvUndoText.Text = UndoController.Message ?? string.Empty;
            OvQuickArchiveBtn.Visibility = UndoController.CanQuickArchive ? Visibility.Visible : Visibility.Collapsed;
            OvSaveMessageText.Text = UndoController.SaveMessage;
            OvSaveMessageBar.Visibility = UndoController.SaveMessage.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private TaskModel? ResolveTask(TaskRowItem? row)
        {
            if (row == null) return null;
            return _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, row.Id, StringComparison.Ordinal))
                   ?? row.Task as TaskModel;
        }

        private void OnOverviewSortChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_initializing) return;
            string? tag = (OverviewSort.SelectedItem as ComboBoxItem)?.Tag?.ToString();
            if (Enum.TryParse(tag, out TaskSortMode mode))
            {
                ViewModel.SortMode = mode;
                RefreshPage();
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
            while (source != null && !(source is DataGridRow))
            {
                source = System.Windows.Media.VisualTreeHelper.GetParent(source);
            }

            if (source is DataGridRow dgr)
            {
                TaskModel? task = ResolveTask(dgr.Item as TaskRowItem);
                if (task == null) return;
                if (task.Kind == TaskKind.Bake && OpenBakeTaskCallback != null)
                {
                    OpenBakeTaskCallback(task);
                }
                else if (task.Kind == TaskKind.NandEta && task.Binding != null && OpenNandTaskCallback != null)
                {
                    OpenNandTaskCallback(task);
                }
                else
                {
                    OpenEditDialog(task);
                }
                e.Handled = true;
            }
        }

        private void NotifyTasksChanged()
        {
            RefreshPage();
            TasksChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
