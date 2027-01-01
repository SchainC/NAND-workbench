using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Workbench.Core.Common;
using Workbench.Core.Contracts;
using Workbench.Core.Tasks;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Features;
using Workbench.Desktop.Features.Bake;
using Workbench.Desktop.Features.Dppm;
using Workbench.Desktop.Features.Links;
using Workbench.Desktop.Features.Nand;
using Workbench.Desktop.Features.Notifications;
using Workbench.Desktop.Features.Overview;
using Workbench.Desktop.Features.Schedule;
using Workbench.Desktop.Features.Settings;
using Workbench.Desktop.Features.Todo;
using Workbench.Desktop.Features.Usage;
using Workbench.Desktop.Features.UsedBlocks;
using Forms = System.Windows.Forms;

namespace Workbench.Desktop.Shell
{
    public partial class MainWindow : Window
    {
        private const double ExpandedSidebarWidth = 172.0;
        private const string LogCheckInProgress = "正在检查日志…";

        private readonly App? _app;
        private readonly WorkbenchServices _services;
        private readonly TaskUndoController _sharedUndo;
        private readonly DispatcherTimer _uiTimer;
        private readonly DispatcherTimer _dueReminderTimer;
        private readonly Dictionary<WorkbenchPageId, FrameworkElement> _pageCache = new Dictionary<WorkbenchPageId, FrameworkElement>();
        private readonly Dictionary<WorkbenchPageId, RadioButton> _navButtons;
        private readonly List<ReminderPopupWindow> _openPopups = new List<ReminderPopupWindow>();
        private readonly List<string> _reminderStripEntries = new List<string>();
        private readonly ObservableCollection<QuickJumpItem> _quickJumpItems = new ObservableCollection<QuickJumpItem>();
        private IInputElement? _quickJumpPrevFocus;

        private bool _uiTickPaused;
        private bool _manualBadgeOverride;
        private int _uiTickRunning;
        private bool _windowClosed;
        private DateTimeOffset _reminderRetryAt;
        private string? _reminderSaveStatus;
        private ReminderPopupWindow? _duePopup;
        private HwndSource? _hwndSource;
        private bool _closingForExit;
        private bool _closePromptActive;
        private bool _syncingNav;
        private bool _contentRenderedHandled;
        private double _firstFrameMs;
        private double _totalStartupMs;
        internal UsageTraeAutoCheck TraeAutoCheck { get; }
        private readonly DispatcherTimer _syncTimer;
        private DispatcherTimer? _startupSyncTimer;
        private CancellationTokenSource? _syncCts;
        private Task? _syncTask;
        private bool _syncRunning;
        private long _syncGeneration;
        private SyncCacheData _syncCache = new SyncCacheData();
        private string? _syncCacheScope;
        private DateTimeOffset _lastSyncSaveUtc = DateTimeOffset.MinValue;
        private bool _syncCacheLoaded;

        public MainWindow()
            : this((App?)null, WorkbenchServices.CreateDefault())
        {
        }

        public MainWindow(WorkbenchServices services)
            : this(null, services)
        {
        }

        public MainWindow(App app)
            : this(app, app != null && app.Services != null ? app.Services : WorkbenchServices.CreateDefault(app?.Options.StateDir))
        {
        }

        public MainWindow(App? app, WorkbenchServices services)
        {
            _app = app;
            _services = services ?? throw new ArgumentNullException(nameof(services));

            InitializeComponent();
            ThemeResources.Attach(this);
            RegisterName("ThemeToggleBtn", ThemeToggle);

            _navButtons = new Dictionary<WorkbenchPageId, RadioButton>
            {
                { WorkbenchPageId.Overview, NavOverview },
                { WorkbenchPageId.Nand, NavNand },
                { WorkbenchPageId.Bake, NavBake },
                { WorkbenchPageId.UsedBlocks, NavUsedBlocks },
                { WorkbenchPageId.Todo, NavTodo },
                { WorkbenchPageId.Schedule, NavSchedule },
                { WorkbenchPageId.Dppm, NavDppm },
                { WorkbenchPageId.Usage, NavUsage },
                { WorkbenchPageId.Links, NavLinks },
                { WorkbenchPageId.Settings, NavSettings }
            };

            foreach (KeyValuePair<WorkbenchPageId, RadioButton> pair in _navButtons)
            {
                WorkbenchPageId id = pair.Key;
                pair.Value.Checked += (_, _) =>
                {
                    if (!_syncingNav) NavigateTo(id);
                };
                pair.Value.Click += (_, _) =>
                {
                    if (!_syncingNav) NavigateTo(id);
                };
            }

            SidebarToggle.Click += (_, _) => ToggleSidebar();
            ThemeToggle.Click += (_, _) => ToggleTheme();
            WinMinimize.Click += (_, _) => WindowState = WindowState.Minimized;
            WinMaximize.Click += (_, _) => ToggleMaximize();
            WinClose.Click += (_, _) => Close();
            TitleBar.MouseLeftButtonDown += OnTitleBarMouseLeftButtonDown;

            QuickJumpList.ItemsSource = _quickJumpItems;
            QuickJumpOverlay.MouseLeftButtonDown += OnQuickJumpOverlayMouseLeftButtonDown;
            QuickJumpInput.TextChanged += (_, _) => UpdateQuickJumpResults(QuickJumpInput.Text);
            QuickJumpList.PreviewMouseLeftButtonUp += OnQuickJumpListPreviewMouseLeftButtonUp;

            NoTray = app?.Options.NoTray ?? false;
            WakeMessageId = app?.WakeMessageId ?? 0u;
            SyncCloseBehaviorFromSettings();

            UserPreferences prefs = LoadPreferencesSafe();
            SetSidebarCollapsed(prefs.SidebarCollapsed, persist: false);
            WorkbenchTheme startupTheme = (app != null && app.Options.ThemeExplicit)
                ? (app.Options.InitialTheme == Workbench.Core.Domain.PrototypeTheme.Dark ? WorkbenchTheme.Dark : WorkbenchTheme.Light)
                : prefs.Theme;
            ApplyTheme(startupTheme, persist: false);
            UpdateBadgeFromCoordinatorInternal();

            _sharedUndo = new TaskUndoController(_services.TaskCoordinator);
            StripView.Click += (_, _) =>
            {
                ClearReminderStrip();
                NavigateToTodo(TaskFilterBucket.Overdue);
            };
            StripOk.Click += (_, _) => ClearReminderStrip();
            IsVisibleChanged += (_, _) =>
            {
                if (!IsVisible) PauseUiTimer();
                else if (_uiTickPaused && WindowState != WindowState.Minimized) ResumeFromPause();
            };

            _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            _uiTimer.Tick += OnUiTimerTick;
            _uiTimer.Start();
            _dueReminderTimer = new DispatcherTimer(DispatcherPriority.Background);
            _dueReminderTimer.Tick += OnDueReminderTimerTick;

            SyncStateDir = ResolveDefaultSyncStateDir();
            TraeAutoCheck = new UsageTraeAutoCheck(_services.UsageStore, _services.TraeCredentialStore,
                _services.TraeSyncService, SyncStateDir, Dispatcher);
            _syncTimer = new DispatcherTimer { Interval = GetClampedSyncInterval() };
            _syncTimer.Tick += OnSyncTimerTick;
            _syncTimer.Start();

            NavigateTo(WorkbenchPageId.Overview);
            if (_app != null)
            {
                ContentRendered += OnMainWindowContentRendered;
            }
        }

        public WorkbenchPageId CurrentPageId { get; private set; } = WorkbenchPageId.Overview;
        public bool SidebarCollapsed { get; private set; }
        public WorkbenchTheme CurrentTheme { get; private set; }
        public uint WakeMessageId { get; set; }
        public bool ConfirmCloseOnExit { get; set; } = true;
        public bool CloseToTrayPreference { get; private set; } = true;
        public int RefreshCount { get; private set; }
        public bool IsTrayIconCreated => _trayIcon != null;
        public DispatcherTimer UiTimer => _uiTimer;
        public DispatcherTimer SyncTimer => _syncTimer;
        public string SyncStateDir { get; set; }
        public bool IsSyncRunning => _syncRunning;
        internal bool HasActiveBackgroundTimers => _syncTimer.IsEnabled || _startupSyncTimer?.IsEnabled == true ||
            _dueReminderTimer.IsEnabled || TraeAutoCheck.IsEnabled;
        public long SyncGeneration => _syncGeneration;
        public bool UiTimerPaused => _uiTickPaused;
        public int UiTimerTickCount { get; private set; }
        public int LastTickReminderCount { get; private set; }
        public TaskTickResult? LastTickResult { get; private set; }
        public IReadOnlyList<ReminderPopupWindow> OpenPopups => _openPopups;
        public Border StripPanelControl => StripPanel;
        public TextBlock StripTextControl => StripText;

        public Func<WorkbenchPageId, FrameworkElement>? PageFactory { get; set; }
        public Action<WorkbenchPageId>? PageRefreshedHook { get; set; }
        public Func<DialogCloseConfirmWindow, DialogCloseChoice>? CloseConfirmChooser { get; set; }

        public IReadOnlyDictionary<WorkbenchPageId, FrameworkElement> PageCache => _pageCache;
        public IReadOnlyDictionary<WorkbenchPageId, RadioButton> NavButtons => _navButtons;
        public FrameworkElement? ActivePageView => _pageCache.TryGetValue(CurrentPageId, out FrameworkElement? v) ? v : null;

        public ContentControl PageHostControl => PageHost;
        public ColumnDefinition SidebarColumnDefinition => SidebarColumn;
        public double SidebarWidth => SidebarColumn.Width.Value;
        public Button SidebarToggleButton => SidebarToggle;
        public StackPanel SidebarNavPanelControl => SidebarNavPanel;
        public StackPanel SidebarDailyGroupControl => SidebarDailyGroup;
        public StackPanel SidebarToolsGroupControl => SidebarToolsGroup;
        public TextBlock SidebarSectionLabelControl => SidebarSectionLabel;
        public TextBlock SidebarToolsLabelControl => SidebarToolsLabel;
        public StackPanel SidebarFooterPanelControl => SidebarFooterPanel;
        public bool IsQuickJumpOpen => QuickJumpOverlay.Visibility == Visibility.Visible;
        public Grid QuickJumpOverlayControl => QuickJumpOverlay;
        public Border QuickJumpCardControl => QuickJumpCard;
        public TextBox QuickJumpInputControl => QuickJumpInput;
        public TextBlock QuickJumpPlaceholderControl => QuickJumpPlaceholder;
        public ListBox QuickJumpListControl => QuickJumpList;
        public TextBlock QuickJumpEmptyControl => QuickJumpEmpty;
        public Border NavTodoBadgeControl => NavTodoBadge;
        public TextBlock NavTodoBadgeTextControl => NavTodoBadgeText;
        public Button ThemeToggleButton => ThemeToggle;
        public Border RootLayoutBorder => RootLayout;
        public TextBlock StatusTextBlock => StatusText;
        public TextBlock TitleBarHintText => TitleBarHint;
        public Button MinimizeButton => WinMinimize;
        public Button MaximizeButton => WinMaximize;
        public Button CloseButton => WinClose;

        public RadioButton GetNavButton(WorkbenchPageId pageId)
        {
            if (_navButtons.TryGetValue(pageId, out RadioButton? rb)) return rb;
            throw new ArgumentOutOfRangeException(nameof(pageId));
        }

        public void NavigateTo(WorkbenchPageId pageId)
        {
            if (!Enum.IsDefined(typeof(WorkbenchPageId), pageId))
            {
                throw new ArgumentOutOfRangeException(nameof(pageId));
            }

            if (IsQuickJumpOpen)
            {
                CloseQuickJump(restoreFocus: false);
            }

            if (CurrentPageId == WorkbenchPageId.Schedule && pageId != WorkbenchPageId.Schedule &&
                _pageCache.TryGetValue(WorkbenchPageId.Schedule, out FrameworkElement? cachedSchedule) &&
                cachedSchedule is ScheduleView scheduleView)
            {
                scheduleView.Flush();
            }

            if (!_pageCache.TryGetValue(pageId, out FrameworkElement? view) || view == null)
            {
                view = PageFactory?.Invoke(pageId) ?? CreateDefaultPage(pageId);
                if (view == null) throw new InvalidOperationException("PageFactory returned null for " + pageId);
                _pageCache[pageId] = view;
            }

            CurrentPageId = pageId;
            if (!ReferenceEquals(PageHost.Content, view))
            {
                PageHost.Content = view;
            }

            if (_pageCache.TryGetValue(WorkbenchPageId.Usage, out FrameworkElement? cachedUsage) && cachedUsage is UsageView usageView)
            {
                usageView.SetPageVisible(pageId == WorkbenchPageId.Usage);
            }

            _syncingNav = true;
            try
            {
                foreach (KeyValuePair<WorkbenchPageId, RadioButton> pair in _navButtons)
                {
                    pair.Value.IsChecked = pair.Key == pageId;
                }
            }
            finally
            {
                _syncingNav = false;
            }

            TitleBarHint.Text = GetPageTitle(pageId);
            StatusText.Text = "当前页面：" + GetPageTitle(pageId);
        }

        public void ToggleSidebar() => SetSidebarCollapsed(!SidebarCollapsed);

        public void SetSidebarCollapsed(bool collapsed, bool persist = true)
        {
            SidebarCollapsed = collapsed;
            SidebarColumn.Width = new GridLength(collapsed ? 0.0 : ExpandedSidebarWidth);
            SidebarNavPanel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            SidebarFooterPanel.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            SidebarHeaderRow.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            SidebarToolsHeader.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            SidebarToolsGroup.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            SidebarContainer.BorderThickness = collapsed ? new Thickness(0) : new Thickness(0, 0, 1, 0);
            SidebarToggle.ToolTip = collapsed ? "展开导航栏 (Ctrl+B)" : "收起导航栏 (Ctrl+B)";
            AutomationProperties.SetName(SidebarToggle, collapsed ? "展开导航栏" : "收起导航栏");
            SidebarToggle.Content = collapsed ? "\uE76C" : "\uE700";

            if (persist) SavePreferences();
        }

        public void ToggleTheme() =>
            ApplyTheme(CurrentTheme == WorkbenchTheme.Light ? WorkbenchTheme.Dark : WorkbenchTheme.Light);

        public void ApplyTheme(WorkbenchTheme theme) => ApplyTheme(theme, persist: true);

        public void ApplyTheme(WorkbenchTheme theme, bool persist)
        {
            CurrentTheme = theme;
            if (_app != null)
            {
                _app.ApplyTheme(theme);
            }
            else
            {
                ThemeResources.ApplyGlobalTheme(theme);
            }

            ThemeResources.Attach(this);
            ThemeResources.SwapThemeSlot(Resources, theme);
            ThemeToggle.Content = theme == WorkbenchTheme.Light ? "深色主题" : "浅色主题";
            ThemeToggle.ToolTip = theme == WorkbenchTheme.Light ? "切换到深色主题" : "切换到浅色主题";
            if (_pageCache.TryGetValue(WorkbenchPageId.Schedule, out FrameworkElement? cachedSchedule) &&
                cachedSchedule is ScheduleView scheduleView)
            {
                scheduleView.ApplyTheme(theme);
            }

            if (persist) SavePreferences();
        }

        public void NavigateToTodo(TaskFilterBucket bucket)
        {
            NavigateTo(WorkbenchPageId.Todo);
            if (_pageCache.TryGetValue(WorkbenchPageId.Todo, out FrameworkElement? view) && view is TodoView todo)
            {
                todo.SetFilter(bucket);
            }
        }

        public void NavigateToTodo(string bucket)
        {
            TaskFilterBucket parsed = Enum.TryParse(bucket, true, out TaskFilterBucket b) ? b : TaskFilterBucket.All;
            NavigateToTodo(parsed);
        }

        public void SyncCloseBehaviorFromSettings()
        {
            WorkbenchSettingsModel s = _services.TaskCoordinator.State.Settings;
            ConfirmCloseOnExit = s.ConfirmClose;
            CloseToTrayPreference = s.CloseToTray;
        }

        public void SetTodoBadgeCount(int count)
        {
            _manualBadgeOverride = true;
            if (count > 0)
            {
                NavTodoBadge.Visibility = Visibility.Visible;
                NavTodoBadgeText.Text = count > 99 ? "99+" : count.ToString();
            }
            else
            {
                NavTodoBadge.Visibility = Visibility.Collapsed;
                NavTodoBadgeText.Text = "0";
            }
        }

        public void SavePreferences()
        {
            try
            {
                _services.Preferences.Save(new UserPreferences
                {
                    Theme = CurrentTheme,
                    SidebarCollapsed = SidebarCollapsed
                });
            }
            catch (Exception ex)
            {
                StatusText.Text = "偏好保存失败：" + ex.Message;
            }
        }

        public void RefreshActivePage()
        {
            RefreshCount++;
            FrameworkElement? active = ActivePageView;
            if (active is IShellManualRefreshable manualRefreshable)
            {
                manualRefreshable.TriggerManualRefresh();
            }
            else if (active is IShellRefreshable refreshable)
            {
                refreshable.RefreshPage();
            }
            else if (active is LinksView linksView)
            {
                linksView.ViewModel.FlushSearch();
                linksView.ViewModel.ReloadFromStore();
            }

            if (!_manualBadgeOverride) UpdateBadgeFromCoordinatorInternal();
            StatusText.Text = "已刷新：" + GetPageTitle(CurrentPageId) + " · " + DateTime.Now.ToString("HH:mm:ss");
            PageRefreshedHook?.Invoke(CurrentPageId);
        }

        public void RefreshCurrentPage() => RefreshActivePage();

        public void OpenQuickJump()
        {
            _quickJumpPrevFocus = Keyboard.FocusedElement;
            QuickJumpOverlay.Visibility = Visibility.Visible;
            QuickJumpInput.Text = string.Empty;
            UpdateQuickJumpResults(string.Empty);
            QuickJumpInput.Focus();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
            {
                if (IsQuickJumpOpen)
                {
                    QuickJumpInput.Focus();
                    QuickJumpInput.SelectAll();
                }
            }));
        }

        public void CloseQuickJump(bool restoreFocus = false)
        {
            QuickJumpOverlay.Visibility = Visibility.Collapsed;
            IInputElement? prev = _quickJumpPrevFocus;
            _quickJumpPrevFocus = null;
            if (restoreFocus && prev != null)
            {
                try { prev.Focus(); } catch { }
            }
        }

        public void InvokeQuickJumpSelection()
        {
            QuickJumpItem? sel = QuickJumpList.SelectedItem as QuickJumpItem;
            if (sel == null && _quickJumpItems.Count > 0)
            {
                sel = _quickJumpItems[0];
            }

            if (sel != null)
            {
                CloseQuickJump(restoreFocus: false);
                NavigateTo(sel.PageId);
            }
        }

        private void UpdateQuickJumpResults(string? query)
        {
            IReadOnlyList<QuickJumpItem> hits = QuickJumpCatalog.Search(query);
            bool unchanged = _quickJumpItems.Count == hits.Count;
            if (unchanged)
            {
                for (int i = 0; i < hits.Count; i++)
                {
                    if (!ReferenceEquals(_quickJumpItems[i], hits[i]))
                    {
                        unchanged = false;
                        break;
                    }
                }
            }

            if (!unchanged)
            {
                int common = Math.Min(_quickJumpItems.Count, hits.Count);
                for (int i = 0; i < common; i++)
                {
                    if (!ReferenceEquals(_quickJumpItems[i], hits[i]))
                    {
                        _quickJumpItems[i] = hits[i];
                    }
                }

                while (_quickJumpItems.Count > hits.Count)
                {
                    _quickJumpItems.RemoveAt(_quickJumpItems.Count - 1);
                }

                for (int i = common; i < hits.Count; i++)
                {
                    _quickJumpItems.Add(hits[i]);
                }
            }

            QuickJumpPlaceholder.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;
            QuickJumpEmpty.Visibility = hits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (hits.Count > 0)
            {
                QuickJumpList.SelectedIndex = 0;
                QuickJumpList.ScrollIntoView(hits[0]);
            }
            else
            {
                QuickJumpList.SelectedIndex = -1;
            }
        }

        private void OnQuickJumpOverlayMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (ReferenceEquals(e.OriginalSource, QuickJumpOverlay))
            {
                CloseQuickJump(restoreFocus: true);
                e.Handled = true;
            }
        }

        private void OnQuickJumpListPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            DependencyObject? cur = e.OriginalSource as DependencyObject;
            while (cur != null && cur is not ListBoxItem)
            {
                if (cur is Visual || cur is System.Windows.Media.Media3D.Visual3D)
                {
                    cur = VisualTreeHelper.GetParent(cur);
                }
                else
                {
                    cur = LogicalTreeHelper.GetParent(cur);
                }
            }

            if (cur is ListBoxItem item)
            {
                QuickJumpList.SelectedItem = item.DataContext;
                InvokeQuickJumpSelection();
                e.Handled = true;
            }
        }

        public bool TryHandleShortcut(Key key, ModifierKeys modifiers) =>
            TryHandleShortcut(key, modifiers, isRepeat: false);

        internal bool TryHandleShortcut(Key key, ModifierKeys modifiers, bool isRepeat)
        {
            ModifierKeys mods = modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift);

            if (mods == ModifierKeys.Control && key == Key.K)
            {
                if (IsQuickJumpOpen) CloseQuickJump(restoreFocus: true);
                else OpenQuickJump();
                return true;
            }

            if (IsQuickJumpOpen && mods == ModifierKeys.None)
            {
                if (key == Key.Escape)
                {
                    CloseQuickJump(restoreFocus: true);
                    return true;
                }

                if (key == Key.Down || key == Key.Up)
                {
                    int cnt = _quickJumpItems.Count;
                    if (cnt > 0)
                    {
                        int curIdx = QuickJumpList.SelectedIndex;
                        int nextIdx;
                        if (curIdx < 0) nextIdx = 0;
                        else if (key == Key.Down) nextIdx = (curIdx + 1) % cnt;
                        else nextIdx = (curIdx - 1 + cnt) % cnt;
                        QuickJumpList.SelectedIndex = nextIdx;
                        QuickJumpList.ScrollIntoView(_quickJumpItems[nextIdx]);
                    }
                    return true;
                }

                if (key == Key.Return)
                {
                    InvokeQuickJumpSelection();
                    return true;
                }
            }

            if (mods == ModifierKeys.Control)
            {
                if (key == Key.N)
                {
                    if (!isRepeat) CreateTaskFromShortcut();
                    return true;
                }

                WorkbenchPageId? targetPage = key switch
                {
                    Key.D1 or Key.NumPad1 => WorkbenchPageId.Overview,
                    Key.D2 or Key.NumPad2 => WorkbenchPageId.Todo,
                    Key.D3 or Key.NumPad3 => WorkbenchPageId.Links,
                    Key.D4 or Key.NumPad4 => WorkbenchPageId.Usage,
                    Key.D5 or Key.NumPad5 => WorkbenchPageId.Nand,
                    Key.D6 or Key.NumPad6 => WorkbenchPageId.Bake,
                    Key.D7 or Key.NumPad7 => WorkbenchPageId.UsedBlocks,
                    Key.D8 or Key.NumPad8 => WorkbenchPageId.Schedule,
                    Key.D9 or Key.NumPad9 => WorkbenchPageId.Dppm,
                    Key.OemComma => WorkbenchPageId.Settings,
                    _ => null
                };

                if (targetPage.HasValue)
                {
                    NavigateTo(targetPage.Value);
                    return true;
                }

                if (key == Key.B)
                {
                    ToggleSidebar();
                    return true;
                }
            }

            if (mods == ModifierKeys.None && key == Key.F5 && !IsQuickJumpOpen)
            {
                RefreshActivePage();
                return true;
            }

            return false;
        }

        public void HideToTray() => Hide();

        public void RestoreFromTray()
        {
            try
            {
                if (!IsVisible) Show();
                WindowState = WindowState.Normal;
                Activate();
                Topmost = true;
                Topmost = false;
                Focus();
            }
            catch
            {
                // 窗口句柄尚未创建或正在关闭时忽略激活失败。
            }
        }

        public void HandleWakeMessage() => RestoreFromTray();

        public void RequestExit() => ForceClose();

        public void ForceClose()
        {
            _closingForExit = true;
            try
            {
                Close();
            }
            catch (InvalidOperationException)
            {
                // 窗口句柄已销毁时忽略重复关闭。
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            _hwndSource?.AddHook(WndProcHook);
            if (!NoTray) InitializeTrayIcon();
            WakeDueReminderTimer();
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            Key actualKey = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
            if (!e.Handled && TryHandleShortcut(actualKey, Keyboard.Modifiers, e.IsRepeat))
            {
                e.Handled = true;
            }
        }

        protected override void OnStateChanged(EventArgs e)
        {
            base.OnStateChanged(e);
            if (WinMaximize != null)
            {
                bool maximized = WindowState == WindowState.Maximized;
                WinMaximize.Content = maximized ? "\uE923" : "\uE922";
                WinMaximize.ToolTip = maximized ? "还原" : "最大化";
            }

            if (WindowState == WindowState.Minimized) PauseUiTimer();
            else if (IsVisible && _uiTickPaused) ResumeFromPause();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (_pageCache.TryGetValue(WorkbenchPageId.Schedule, out FrameworkElement? cachedSchedule) &&
                cachedSchedule is ScheduleView scheduleView)
            {
                scheduleView.Flush();
            }
            if (_closingForExit || Environment.HasShutdownStarted) return;

            if (!ConfirmCloseOnExit)
            {
                if (CloseToTrayPreference && IsTrayIconCreated)
                {
                    e.Cancel = true;
                    HideToTray();
                }
                return;
            }

            e.Cancel = true;
            if (_closePromptActive) return;
            _closePromptActive = true;
            try
            {
                var dlg = new DialogCloseConfirmWindow { TrayAvailable = IsTrayIconCreated };
                DialogCloseChoice choice;
                if (CloseConfirmChooser != null)
                {
                    choice = CloseConfirmChooser(dlg);
                }
                else
                {
                    choice = dlg.ShowModal(this);
                    if (dlg.Tag is DialogCloseConfirmWindow.DialogCloseDecision d) choice = d.Choice;
                }

                if (choice == DialogCloseChoice.Cancel) return;

                bool remember = CloseConfirmChooser != null
                    ? (dlg.RememberChoice || dlg.DontAsk)
                    : (dlg.Tag is DialogCloseConfirmWindow.DialogCloseDecision decision
                        ? decision.RememberChoice
                        : dlg.RememberChoice);
                bool effectiveTray = choice == DialogCloseChoice.MinimizeToTray && IsTrayIconCreated;
                if (remember)
                {
                    SaveTraySettings(settings =>
                    {
                        settings.ConfirmClose = false;
                        settings.CloseToTray = effectiveTray;
                    });
                }

                if (effectiveTray)
                {
                    e.Cancel = true;
                    HideToTray();
                }
                else
                {
                    _closingForExit = true;
                    e.Cancel = false;
                }
            }
            finally
            {
                _closePromptActive = false;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            _windowClosed = true;
            TraeAutoCheck.Dispose();
            _quickJumpPrevFocus = null;
            StopStartupLogCheck();
            _syncTimer.Stop();
            _syncTimer.Tick -= OnSyncTimerTick;
            _syncGeneration++;
            _syncRunning = false;
            try { _syncCts?.Cancel(); } catch { }
            _uiTimer.Stop();
            _uiTimer.Tick -= OnUiTimerTick;
            _dueReminderTimer.Stop();
            _dueReminderTimer.Tick -= OnDueReminderTimerTick;
            foreach (ReminderPopupWindow popup in _openPopups.ToList())
            {
                try { popup.ClosePopup(); } catch { }
            }
            _openPopups.Clear();

            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(WndProcHook);
                _hwndSource = null;
            }

            DisposeTrayIcon();
            foreach (FrameworkElement page in _pageCache.Values)
            {
                if (page is IDisposable disposable)
                {
                    try { disposable.Dispose(); } catch { }
                }
            }
            _pageCache.Clear();

            base.OnClosed(e);
            if (_closingForExit && _app != null)
            {
                _app.Shutdown();
            }
        }

        private async void OnMainWindowContentRendered(object? sender, EventArgs e)
        {
            if (_windowClosed || _contentRenderedHandled || _app == null) return;
            _contentRenderedHandled = true;

            double totalMs = _app.StartupWatch.Elapsed.TotalMilliseconds;
            _firstFrameMs = Math.Round(Math.Max(0.0, totalMs - _app.AppInitMs - _app.MainWindowBamlMs), 2);
            _totalStartupMs = Math.Round(totalMs, 2);

            if (!string.IsNullOrWhiteSpace(_app.Options.BenchOutPath))
            {
                await WaitNextRenderFrameAsync();
                PrototypeBenchmarkReport report = await RunSelfVerificationAsync();
                report.WriteToFile(_app.Options.BenchOutPath!);
                ForceClose();
                _app.Shutdown(0);
                return;
            }

            if (_app.Options.SmokeMode)
            {
                await WaitNextRenderFrameAsync();
                ForceClose();
                _app.Shutdown(0);
                return;
            }

            if (GetCurrentLogRoots().Count > 0)
            {
                _startupSyncTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(5.5) };
                _startupSyncTimer.Tick += OnStartupLogCheckTick;
                _startupSyncTimer.Start();
            }

            TraeAutoCheck.Start(initialDelay: TimeSpan.FromSeconds(7));

            if (_app.Options.AutoCloseMs > 0)
            {
                await Task.Delay(_app.Options.AutoCloseMs);
                ForceClose();
                _app.Shutdown(0);
            }
        }

        private async Task<PrototypeBenchmarkReport> RunSelfVerificationAsync()
        {
            var errors = new List<string>();
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            int tier = RenderCapability.Tier >> 16;

            (bool medOk, string medName) = VerifyDrawnFont(AppTitleText, 500);
            (bool regOk, string regName) = VerifyDrawnFont(StatusText, 400);
            if (!medOk) errors.Add($"Medium(500) 字体未命中 HarmonyOS Sans SC: {medName}");
            if (!regOk) errors.Add($"Regular(400) 字体未命中 HarmonyOS Sans SC: {regName}");

            var leakCounts = new List<int>(5);
            for (int i = 0; i < 5; i++)
            {
                int fired = 0;
                var tcs = new TaskCompletionSource<bool>();
                EventHandler? handler = null;
                handler = (_, _) =>
                {
                    fired++;
                    CompositionTarget.Rendering -= handler;
                    tcs.TrySetResult(true);
                };
                CompositionTarget.Rendering += handler;
                InvalidateVisual();
                await tcs.Task;
                leakCounts.Add(fired);
            }
            bool leakFree = leakCounts.All(c => c == 1);
            if (!leakFree) errors.Add("CompositionTarget.Rendering 退订计数异常: " + string.Join(",", leakCounts));

            NavigateTo(WorkbenchPageId.Overview);
            await WaitNextRenderFrameAsync();
            if (ActivePageView is not OverviewView overview)
            {
                throw new InvalidOperationException("Overview page is not OverviewView.");
            }

            var fullDesired = new List<TaskRowItem>(36);
            for (int i = 0; i < 36; i++)
            {
                fullDesired.Add(new TaskRowItem
                {
                    Id = "bench-" + i.ToString(),
                    Title = "基准任务 " + (i + 1).ToString(),
                    Kind = i % 2 == 0 ? "NAND" : "个人",
                    WorkStatusCode = "NotStarted",
                    WorkStatusText = "未开始",
                    DueBucket = i < 12 ? "Today" : "Normal",
                    Due = i < 12 ? "今日 18:00" : "明日 18:00",
                    DueState = i < 12 ? "今日 18:00" : "明日 18:00",
                    Stars = "—"
                });
            }
            _services.TaskRowSync.Sync(overview.PrimaryRows, fullDesired);
            await WaitNextRenderFrameAsync();

            object? sourceBefore = overview.PrimaryGrid.ItemsSource;
            bool zeroSourceSwap = true;
            var themeSamples = new List<double>(10);
            var sw = new Stopwatch();
            for (int i = 0; i < 12; i++)
            {
                WorkbenchTheme next = CurrentTheme == WorkbenchTheme.Light ? WorkbenchTheme.Dark : WorkbenchTheme.Light;
                sw.Restart();
                ApplyTheme(next, persist: false);
                await WaitNextRenderFrameAsync();
                sw.Stop();
                if (!ReferenceEquals(sourceBefore, overview.PrimaryGrid.ItemsSource)) zeroSourceSwap = false;
                if (i >= 2) themeSamples.Add(sw.Elapsed.TotalMilliseconds);
            }
            if (!zeroSourceSwap) errors.Add("切主题导致 Overview PrimaryGrid.ItemsSource 引用发生变化");

            List<TaskRowItem> filteredDesired = fullDesired
                .Where(r => string.Equals(r.DueBucket, "Today", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(r.DueBucket, "Overdue", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var filterSamples = new List<double>(20);
            for (int i = 0; i < 22; i++)
            {
                List<TaskRowItem> targetList = (i % 2 == 0) ? filteredDesired : fullDesired;
                sw.Restart();
                _services.TaskRowSync.Sync(overview.PrimaryRows, targetList);
                await WaitNextRenderFrameAsync();
                sw.Stop();
                if (!ReferenceEquals(sourceBefore, overview.PrimaryGrid.ItemsSource)) zeroSourceSwap = false;
                if (i >= 2) filterSamples.Add(sw.Elapsed.TotalMilliseconds);
            }
            _services.TaskRowSync.Sync(overview.PrimaryRows, fullDesired);
            await WaitNextRenderFrameAsync();

            double savedMaxHeight = overview.PrimaryGrid.MaxHeight;
            int realizedRows;
            try
            {
                overview.PrimaryGrid.MaxHeight = 320;
                overview.UpdateLayout();
                await WaitNextRenderFrameAsync();
                realizedRows = CountVisualDescendants<DataGridRow>(overview.PrimaryGrid);
            }
            finally
            {
                overview.PrimaryGrid.MaxHeight = savedMaxHeight;
            }
            if (realizedRows <= 0 || realizedRows >= overview.PrimaryRows.Count)
            {
                errors.Add($"Overview DataGrid 虚拟化异常: realized={realizedRows}, total={overview.PrimaryRows.Count}");
            }

            int totalLinkRows = _services.LinkStore.Load().Count;
            var monitors = new List<MonitorSnapshot>();
            foreach (Forms.Screen s in Forms.Screen.AllScreens)
            {
                monitors.Add(new MonitorSnapshot
                {
                    DeviceName = s.DeviceName,
                    Primary = s.Primary,
                    Bounds = $"{s.Bounds.X},{s.Bounds.Y},{s.Bounds.Width}x{s.Bounds.Height}",
                    WorkingArea = $"{s.WorkingArea.X},{s.WorkingArea.Y},{s.WorkingArea.Width}x{s.WorkingArea.Height}"
                });
            }

            return new PrototypeBenchmarkReport
            {
                OsVersion = Environment.OSVersion.VersionString,
                DotNetVersion = Environment.Version.ToString(),
                RenderMode = _app!.Options.RenderMode.ToString(),
                WpfRenderTier = tier,
                IsRemoteSession = SystemParameters.IsRemoteSession,
                DpiScale = $"{dpi.DpiScaleX:0.##}x ({dpi.DpiScaleY:0.##}y)",
                StateDir = _app.Options.StateDir,
                SingleInstanceSuffix = SingleInstanceIdentity.ComputeSuffix(_app.Options.StateDir),
                TrayInitialized = _trayIcon != null,
                FontMediumVerified = medOk,
                FontRegularVerified = regOk,
                FontMediumFamily = medName,
                FontRegularFamily = regName,
                RenderingLeakFree = leakFree,
                RenderingLeakCounts = string.Join(",", leakCounts),
                RealizedDataGridRows = realizedRows,
                TotalTaskRows = overview.PrimaryRows.Count,
                TotalLinkRows = totalLinkRows,
                ThemeSwitchZeroSourceSwap = zeroSourceSwap,
                AppInitMs = _app.AppInitMs,
                MainWindowBamlMs = _app.MainWindowBamlMs,
                FirstFrameMs = _firstFrameMs,
                TotalStartupMs = _totalStartupMs,
                ThemeSwitchMs = MetricSummary.FromSamples(themeSamples),
                FilterSwitchMs = MetricSummary.FromSamples(filterSamples),
                Monitors = monitors,
                Errors = errors
            };
        }

        private static (bool Ok, string Detail) VerifyDrawnFont(TextBlock textBlock, int expectedWeight)
        {
            var tf = new Typeface(textBlock.FontFamily, textBlock.FontStyle, textBlock.FontWeight, textBlock.FontStretch);
            if (!tf.TryGetGlyphTypeface(out GlyphTypeface? glyph) || glyph == null)
            {
                return (false, "TryGetGlyphTypeface=false");
            }

            string uri = glyph.FontUri?.ToString() ?? string.Empty;
            int weight = glyph.Weight.ToOpenTypeWeight();
            bool familyHit = uri.IndexOf("HarmonyOS_Sans_SC", StringComparison.OrdinalIgnoreCase) >= 0;
            bool weightHit = weight == expectedWeight;
            return (familyHit && weightHit, $"{Path.GetFileName(uri)} ({weight})");
        }

        private Task WaitNextRenderFrameAsync()
        {
            var tcs = new TaskCompletionSource<bool>();
            EventHandler? handler = null;
            handler = (_, _) =>
            {
                CompositionTarget.Rendering -= handler;
                tcs.TrySetResult(true);
            };
            CompositionTarget.Rendering += handler;
            InvalidateVisual();
            return tcs.Task;
        }

        private static int CountVisualDescendants<T>(DependencyObject root) where T : DependencyObject
        {
            int count = 0;
            int n = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < n; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is T) count++;
                count += CountVisualDescendants<T>(child);
            }
            return count;
        }

        private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (WakeMessageId != 0 && (uint)msg == WakeMessageId)
            {
                HandleWakeMessage();
                handled = true;
            }
            return IntPtr.Zero;
        }

        private UserPreferences LoadPreferencesSafe()
        {
            try
            {
                return _services.Preferences.Load() ?? new UserPreferences();
            }
            catch
            {
                return new UserPreferences();
            }
        }

        private void ToggleMaximize()
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            if (e.ClickCount == 2)
            {
                ToggleMaximize();
                e.Handled = true;
                return;
            }

            try { DragMove(); } catch (InvalidOperationException) { }
        }

        private FrameworkElement CreateDefaultPage(WorkbenchPageId pageId)
        {
            switch (pageId)
            {
                case WorkbenchPageId.Overview:
                {
                    var overview = new OverviewView(_services, _sharedUndo)
                    {
                        NavigateToTodoCallback = NavigateToTodo,
                        NavigatePageCallback = NavigateTo,
                        OpenBakeTaskCallback = OpenBakeInBakePage,
                        OpenNandTaskCallback = OpenTask,
                        CheckNowCallback = RunImmediateCheck,
                        TaskDialogService = _services.TaskDialogService
                    };
                    overview.TasksChanged += OnTasksChanged;
                    return overview;
                }
                case WorkbenchPageId.Todo:
                {
                    var todo = new TodoView(_services, _sharedUndo)
                    {
                        OpenBakePageCallback = () => NavigateTo(WorkbenchPageId.Bake),
                        OpenBakeTaskCallback = OpenBakeInBakePage,
                        OpenNandTaskCallback = OpenTask,
                        TaskDialogService = _services.TaskDialogService
                    };
                    todo.TasksChanged += OnTasksChanged;
                    return todo;
                }
                case WorkbenchPageId.Bake:
                    return new BakeView(_services.TaskCoordinator, _services.BakeEngine, taskId =>
                    {
                        NavigateToTodo(TaskFilterBucket.All);
                        if (!string.IsNullOrEmpty(taskId) && _pageCache[WorkbenchPageId.Todo] is TodoView todoView)
                        {
                            todoView.FocusTaskById(taskId);
                        }
                    });
                case WorkbenchPageId.Settings:
                {
                    var settings = new SettingsView(
                        _services.TaskCoordinator,
                        _services.PathProbe,
                        _services.FolderLauncher,
                        dataDir: _app?.Options.StateDir,
                        settingsChanged: UpdateSyncTimerInterval,
                        syncNowCallback: CheckRemindersAndRefreshPage,
                        testNotifyCallback: ShowTestReminder,
                        closeBehaviorChangedCallback: SyncCloseBehaviorFromSettings,
                        remoteSourceService: _services.RemoteSourceService);
                    settings.RequestSyncCheck = RequestLogCheck;
                    settings.SettingsSaved += (_, _) => UpdateSyncTimerInterval();
                    return settings;
                }
                case WorkbenchPageId.Links:
                    var vm = new LinksViewModel(
                        _services.LinkStore,
                        _services.LinkUrlValidator,
                        _services.LinkLauncher,
                        _services.LinkLayoutPlanner,
                        _services.DialogService ?? new LinkDialogService(),
                        Dispatcher)
                    {
                        OwnerWindow = this
                    };
                    return new LinksView(vm);
                case WorkbenchPageId.Nand:
                {
                    var nand = new NandView(_services);
                    nand.OpenBoundTaskCallback = task =>
                    {
                        if (task == null) return;
                        NavigateToTodo(TaskFilterBucket.All);
                        if (_pageCache.TryGetValue(WorkbenchPageId.Todo, out FrameworkElement? tv) && tv is TodoView todoView)
                            todoView.FocusTaskById(task.Id);
                    };
                    nand.TasksChanged += (_, _) =>
                    {
                        if (_pageCache.TryGetValue(WorkbenchPageId.Overview, out FrameworkElement? ov) && ov is IShellRefreshable overviewRefresh)
                            overviewRefresh.RefreshPage();
                        if (_pageCache.TryGetValue(WorkbenchPageId.Todo, out FrameworkElement? td) && td is IShellRefreshable todoRefresh)
                            todoRefresh.RefreshPage();
                        OnTasksChanged(null, EventArgs.Empty);
                    };
                    return nand;
                }
                case WorkbenchPageId.Dppm:
                    return new DppmView(_services);
                case WorkbenchPageId.Usage:
                    return new UsageView(
                        _services.UsageStore,
                        _services.ClaudeUsageScanner,
                        _services.TraeCredentialStore,
                        _services.TraeSyncService,
                        _services.UsagePresentationEngine,
                        SyncStateDir,
                        _services.UsageDialogs,
                        isAutomatedRun: _app == null || _app.Options.SmokeMode || !string.IsNullOrWhiteSpace(_app.Options.BenchOutPath),
                        traeAutoCheck: TraeAutoCheck);
                case WorkbenchPageId.Schedule:
                {
                    var schedule = new ScheduleView(_services.ScheduleStore);
                    schedule.SetDark(CurrentTheme == WorkbenchTheme.Dark);
                    return schedule;
                }
                case WorkbenchPageId.UsedBlocks:
                default:
                    return new UsedBlocksView(_services.UsedBlocksService, _services.UsedBlocksDialogs);
            }
        }

        private void OpenBakeInBakePage(TaskModel task)
        {
            if (task == null) return;
            NavigateTo(WorkbenchPageId.Bake);
            if (_pageCache[WorkbenchPageId.Bake] is BakeView bake) bake.LoadTask(task);
        }

        public void OpenTask(TaskModel task)
        {
            if (_windowClosed || task == null) return;
            if (string.Equals(task.Kind, TaskKind.NandEta, StringComparison.Ordinal) && task.Binding != null)
            {
                NavigateTo(WorkbenchPageId.Nand);
                if (_pageCache.TryGetValue(WorkbenchPageId.Nand, out FrameworkElement? nv) && nv is NandView nandView)
                    nandView.OpenBinding(task);
                return;
            }
            if (string.Equals(task.Kind, TaskKind.Bake, StringComparison.Ordinal))
            {
                OpenBakeInBakePage(task);
                return;
            }

            ITaskDialogService service = _services.TaskDialogService ?? new DefaultTaskDialogService();
            TaskModel? result = service.ShowEdit(this, task.Clone(), _services.TaskCoordinator.GetAllTags(true));
            if (result == null) return;
            var coordinator = _services.TaskCoordinator;
            bool saved = coordinator.TrySaveTaskChange(() =>
            {
                if (coordinator.State.Tasks.Any(t => t.Id == result.Id)) coordinator.UpdateTask(result);
                else coordinator.AddTask(result);
            }, out string message);
            StatusText.Text = string.IsNullOrEmpty(message) ? "待办已保存" : message;
            if (!saved) return;

            if (_pageCache.TryGetValue(WorkbenchPageId.Overview, out FrameworkElement? ov) && ov is IShellRefreshable overviewRefresh)
                overviewRefresh.RefreshPage();
            if (_pageCache.TryGetValue(WorkbenchPageId.Todo, out FrameworkElement? td) && td is IShellRefreshable todoRefresh)
                todoRefresh.RefreshPage();
            OnTasksChanged(this, EventArgs.Empty);
        }

        private string ResolveDefaultSyncStateDir()
        {
            string? fromApp = _app?.Options.StateDir;
            if (!string.IsNullOrWhiteSpace(fromApp)) return fromApp!;
            try
            {
                string? fromPrefs = Path.GetDirectoryName(_services.Preferences.FilePath);
                if (!string.IsNullOrWhiteSpace(fromPrefs)) return fromPrefs!;
            }
            catch
            {
            }
            return Path.Combine(Path.GetTempPath(), "wb-m3-sync");
        }

        private TimeSpan GetClampedSyncInterval()
        {
            int minutes = _services.TaskCoordinator.State.Settings.SyncMinutes;
            return TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 1440));
        }

        public void UpdateSyncTimerInterval()
        {
            if (_windowClosed) return;
            _syncTimer.Interval = GetClampedSyncInterval();
        }

        private void OnSyncTimerTick(object? sender, EventArgs e)
        {
            RequestLogCheck(manual: false);
        }

        private void OnStartupLogCheckTick(object? sender, EventArgs e)
        {
            StopStartupLogCheck();
            RequestLogCheck(manual: false);
        }

        private void StopStartupLogCheck()
        {
            if (_startupSyncTimer == null) return;

            _startupSyncTimer.Stop();
            _startupSyncTimer.Tick -= OnStartupLogCheckTick;
            _startupSyncTimer = null;
        }

        private void RequestLogCheck(bool manual)
        {
            if (_windowClosed) return;
            if (GetCurrentLogRoots().Count == 0)
            {
                if (manual) ReportLogCheckFailure("请先在设置中添加至少一个日志目录。");
                return;
            }

            if (manual && _reminderSaveStatus == null)
                StatusText.Text = LogCheckInProgress;

            _ = TriggerSyncAsync(manual);
        }

        public Task TriggerSyncAsync(bool manual)
        {
            if (_windowClosed) return Task.CompletedTask;
            if (!Dispatcher.CheckAccess())
                return (Task)Dispatcher.Invoke(new Func<Task>(() => TriggerSyncAsync(manual)));

            if (_syncRunning && _syncTask != null) return _syncTask;

            WorkbenchStateModel stateSnapshot = _services.TaskCoordinator.State.Clone();
            List<string> roots = GetCurrentLogRoots();
            string stateDir = SyncStateDir;

            if (!_syncCacheLoaded)
            {
                _syncCacheLoaded = true;
                try
                {
                    SyncCacheData? loaded = _services.SessionSyncService.LoadSyncCache(stateDir);
                    if (loaded != null)
                    {
                        _syncCache = loaded;
                        _syncCacheScope = loaded.Scope;
                    }
                }
                catch
                {
                }
            }

            SyncCacheData cacheSnapshot = _syncCache.Clone();
            string sourceFingerprint;
            try
            {
                sourceFingerprint = _services.SessionSyncService.ComputeInputFingerprint(stateSnapshot, roots, stateDir);
            }
            catch
            {
                sourceFingerprint = string.Empty;
            }

            try { _syncCts?.Dispose(); } catch { }
            var cts = new CancellationTokenSource();
            _syncCts = cts;
            long gen = ++_syncGeneration;
            _syncRunning = true;

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _syncTask = completion.Task;
            _ = RunSyncCoreAsync(completion, roots, stateDir, stateSnapshot, cacheSnapshot, sourceFingerprint, gen, cts);
            return completion.Task;
        }

        private List<string> GetCurrentLogRoots()
        {
            WorkbenchSettingsModel settings = _services.TaskCoordinator.State.Settings;
            var raw = new List<string>();
            if (settings.LogRoots != null) raw.AddRange(settings.LogRoots.Where(r => !string.IsNullOrWhiteSpace(r)));
            if (raw.Count == 0 && !string.IsNullOrWhiteSpace(settings.LogRoot)) raw.Add(settings.LogRoot!);
            try
            {
                return _services.TaskCoordinator.NormalizeLogRoots(raw) ?? new List<string>();
            }
            catch
            {
                return raw;
            }
        }

        private async Task RunSyncCoreAsync(
            TaskCompletionSource<bool> completion,
            List<string> roots,
            string stateDir,
            WorkbenchStateModel stateSnapshot,
            SyncCacheData cacheSnapshot,
            string sourceFingerprint,
            long gen,
            CancellationTokenSource cts)
        {
            SyncRoundResult? round = null;
            try
            {
                try
                {
                    round = await _services.SessionSyncService.RunSyncRoundAsync(
                        roots, stateDir, stateSnapshot, cacheSnapshot, DateTimeOffset.Now, sourceFingerprint, gen, cts.Token)
                        .ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    round = null;
                }
                catch (Exception ex)
                {
                    if (!_windowClosed)
                    {
                        InvokeOnUi(() =>
                        {
                            if (!_windowClosed) ReportLogCheckFailure("同步失败：" + ex.Message);
                        });
                    }
                    round = null;
                }

                if (round != null && !_windowClosed && gen == _syncGeneration)
                {
                    await Dispatcher.InvokeAsync(new Action(() =>
                    {
                        if (!_windowClosed && gen == _syncGeneration && round != null)
                            ApplyRoundOnUi(round);
                    }));
                }
            }
            finally
            {
                if (ReferenceEquals(_syncCts, cts))
                {
                    _syncRunning = false;
                    _syncCts = null;
                    _syncTask = null;
                }
                completion.TrySetResult(true);
                try { cts.Dispose(); } catch { }
            }
        }

        private void ApplyRoundOnUi(SyncRoundResult round)
        {
            if (_windowClosed) return;
            SyncApplyResult apply;
            try
            {
                string currentStateDir = SyncStateDir;
                List<string> currentRoots = GetCurrentLogRoots();
                string currentFingerprint;
                try
                {
                    currentFingerprint = _services.SessionSyncService.ComputeInputFingerprint(
                        _services.TaskCoordinator.State.Clone(), currentRoots, currentStateDir);
                }
                catch
                {
                    currentFingerprint = string.Empty;
                }

                apply = _services.SessionSyncService.ApplySyncRound(
                    _services.TaskCoordinator,
                    round,
                    currentRoots,
                    currentStateDir,
                    currentFingerprint,
                    _syncGeneration,
                    ref _syncCache,
                    ref _syncCacheScope,
                    ref _lastSyncSaveUtc);
            }
            catch (Exception ex)
            {
                ReportLogCheckFailure("同步应用失败：" + ex.Message);
                return;
            }

            if (apply == null || _windowClosed) return;
            if (apply.IgnoredStale)
            {
                if (StatusText.Text == LogCheckInProgress)
                    StatusText.Text = "同步设置或待办已变更，请重新检查日志。";
                return;
            }

            SettingsView? cachedSettings = _pageCache.TryGetValue(WorkbenchPageId.Settings, out FrameworkElement? cachedSettingsElement)
                ? cachedSettingsElement as SettingsView
                : null;

            if (apply.SaveFailed)
            {
                StatusText.Text = apply.ErrorMessage ?? "同步结果保存失败";
                cachedSettings?.UpdateSyncStatusInPlace();
                return;
            }

            if (!round.Ok)
                StatusText.Text = round.Message ?? round.Error ?? "日志检查失败";
            else if (StatusText.Text == LogCheckInProgress)
                StatusText.Text = $"已检查日志，更新 {apply.UpdatedTaskCount} 项待办。";

            if (apply.TaskStateChanged)
            {
                WakeDueReminderTimer();
                if (_pageCache.TryGetValue(WorkbenchPageId.Overview, out FrameworkElement? ov) && ov is IShellRefreshable overviewRefresh)
                    overviewRefresh.RefreshPage();
                if (_pageCache.TryGetValue(WorkbenchPageId.Todo, out FrameworkElement? td) && td is IShellRefreshable todoRefresh)
                    todoRefresh.RefreshPage();
                if (!_manualBadgeOverride) UpdateBadgeFromCoordinatorInternal();
            }

            cachedSettings?.UpdateSyncStatusInPlace();

            if (apply.CompletionNotifications != null)
            {
                foreach (ReminderNotificationItem item in apply.CompletionNotifications)
                {
                    if (_windowClosed) break;
                    DispatchReminder(item);
                }
            }
        }

        private void InvokeOnUi(Action action)
        {
            if (Dispatcher.CheckAccess()) action();
            else Dispatcher.Invoke(action);
        }

        private void RunImmediateCheck()
        {
            CheckRemindersAndRefreshPage();
            RequestLogCheck(manual: true);
        }

        private void CheckRemindersAndRefreshPage()
        {
            if (_windowClosed) return;
            CheckDueReminders(DateTimeOffset.Now);

            if (_uiTickPaused) return;
            if (ActivePageView is IShellRefreshable refreshable) refreshable.RefreshPage();
            if (!_manualBadgeOverride) UpdateBadgeFromCoordinatorInternal();
        }

        private void ReportLogCheckFailure(string message)
        {
            StatusText.Text = _reminderSaveStatus ?? message;
            if (_pageCache.TryGetValue(WorkbenchPageId.Settings, out FrameworkElement? page) && page is SettingsView settings)
            {
                settings.AppendMessage(message);
            }
        }

        public void ShowReminderPopup(ReminderNotificationItem item)
        {
            if (_windowClosed || item == null) return;
            ShowReminderWindow(new ReminderPopupWindow(item));
        }

        private void ShowReminderWindow(ReminderPopupWindow popup)
        {
            popup.LocateCallback = taskId =>
            {
                if (!string.IsNullOrEmpty(taskId))
                {
                    RestoreFromTray();
                    NavigateToTodo(TaskFilterBucket.All);
                    if (_pageCache.TryGetValue(WorkbenchPageId.Todo, out FrameworkElement? view) && view is TodoView todo)
                        todo.FocusTaskById(taskId);
                }
            };
            popup.Closed += (_, _) =>
            {
                _openPopups.Remove(popup);
                if (_duePopup == popup) _duePopup = null;
            };
            popup.ShowBottomRight();
            _openPopups.Add(popup);
        }

        private void WakeDueReminderTimer()
        {
            if (_windowClosed || _hwndSource == null) return;
            _dueReminderTimer.Interval = TimeSpan.FromMilliseconds(20);
            _dueReminderTimer.Start();
        }

        private void OnTasksChanged(object? sender, EventArgs e)
        {
            if (!_manualBadgeOverride) UpdateBadgeFromCoordinatorInternal();
            WakeDueReminderTimer();
        }

        private void OnDueReminderTimerTick(object? sender, EventArgs e)
        {
            if (_windowClosed) return;

            DateTimeOffset now = DateTimeOffset.Now;
            CheckDueReminders(now);

            // Recheck periodically for clock changes and tasks added while the timer was waiting.
            DateTimeOffset nextCheck = now.AddSeconds(5);
            if (_reminderRetryAt > now)
            {
                nextCheck = _reminderRetryAt;
            }
            else
            {
                foreach (TaskModel task in _services.TaskCoordinator.State.Tasks)
                {
                    if (task == null || task.Done) continue;
                    DateTimeOffset? due = ParseDueOrNull(task.Due);
                    if (due.HasValue && due.Value > now && due.Value < nextCheck)
                        nextCheck = due.Value;
                }
            }
            _dueReminderTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(20, (nextCheck - DateTimeOffset.Now).TotalMilliseconds));
        }

        private void CheckDueReminders(DateTimeOffset now)
        {
            if (now < _reminderRetryAt) return;
            List<TaskModel> dueReminders = _services.TaskCoordinator.GetDueReminders(now);
            if (_signalledPendingReminders.Count > 0)
                _signalledPendingReminders.IntersectWith(dueReminders.Select(task => (task.Id, task.Due)));
            HandleDueReminders(dueReminders, now);
        }

        private bool CanShowDuePopup() => !NotifyMuted && _services.TaskCoordinator.State.Settings.NotifyPopup;

        private void ClearReminderStrip()
        {
            _reminderStripEntries.Clear();
            StripPanel.Visibility = Visibility.Collapsed;
        }

        private void ShowReminderStrip()
        {
            if (_uiTickPaused || _reminderStripEntries.Count == 0) return;
            StripText.Text = "到期提醒（" + _reminderStripEntries.Count + "）：" + string.Join("、", _reminderStripEntries);
            StripText.ToolTip = StripText.Text;
            StripPanel.Visibility = Visibility.Visible;
        }

        private void OnUiTimerTick(object? sender, EventArgs e)
        {
            if (_uiTickPaused || WindowState == WindowState.Minimized || !IsVisible) return;
            RunUiTimerTick(DateTimeOffset.Now);
        }

        private void PauseUiTimer()
        {
            _uiTickPaused = true;
            _uiTimer.Stop();
            WakeDueReminderTimer();
        }

        private void ResumeFromPause()
        {
            if (_windowClosed) return;
            _uiTickPaused = false;
            RunUiTimerTick(DateTimeOffset.Now);
            ShowReminderStrip();
            if (_reminderSaveStatus != null) StatusText.Text = _reminderSaveStatus;
            if (!_uiTimer.IsEnabled) _uiTimer.Start();
        }

        public void RunUiTimerTick(DateTimeOffset now)
        {
            if (_windowClosed || _uiTickPaused || _uiTickRunning != 0) return;
            _uiTickRunning++;
            try
            {
                TaskTickResult? tick = _services.TaskCoordinator.EvaluateTimeTick(now);
                LastTickResult = tick;
                UiTimerTickCount++;
                LastTickReminderCount = tick?.DueReminders.Count ?? 0;

                _manualBadgeOverride = false;
                UpdateBadgeFromCoordinatorInternal();

                if (tick != null && tick.DueReminders.Count > 0)
                {
                    HandleDueReminders(tick.DueReminders, now);
                }

                if (tick != null && (tick.DateRolledOver || tick.DueBoundaryCrossed || tick.NandOverdueChanged))
                {
                    if (ActivePageView is IShellRefreshable refreshable) refreshable.RefreshPage();
                }
            }
            finally
            {
                _uiTickRunning--;
            }
        }

        private static DateTimeOffset? ParseDueOrNull(string? due)
        {
            if (string.IsNullOrWhiteSpace(due)) return null;
            return DateTimeOffset.TryParse(
                due,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out DateTimeOffset parsed)
                ? parsed
                : null;
        }

        private void HandleDueReminders(IReadOnlyList<TaskModel> dueReminders, DateTimeOffset now)
        {
            bool showPopup = CanShowDuePopup();
            if (dueReminders.Count == 0 || now < _reminderRetryAt) return;
            if (_uiTickPaused && !showPopup)
            {
                SignalPendingDueReminders(dueReminders);
                return;
            }

            ITaskStateCoordinator coordinator = _services.TaskCoordinator;
            Dictionary<string, string> shown = coordinator.State.Shown;
            var previous = new Dictionary<string, string>(shown, shown.Comparer);
            string? saveStatus = null;
            try
            {
                coordinator.RegisterShownReminders(dueReminders, now);
                coordinator.Save();
            }
            catch (Exception ex)
            {
                if (!TaskStateStore.WasPrimaryWritten(ex))
                {
                    // Registration also prunes old entries, so restore the entire dictionary on failure.
                    shown.Clear();
                    foreach (KeyValuePair<string, string> entry in previous) shown.Add(entry.Key, entry.Value);
                    _reminderRetryAt = now.AddSeconds(2);
                    SetReminderSaveStatus("到期提醒保存失败，将自动重试：" + ex.Message);
                    return;
                }
                saveStatus = ex.Message;
            }

            _reminderRetryAt = DateTimeOffset.MinValue;
            SetReminderSaveStatus(saveStatus);

            var popupItems = new List<ReminderNotificationItem>();
            foreach (TaskModel task in dueReminders)
            {
                DateTime displayDue = (ParseDueOrNull(task.Due) ?? now).LocalDateTime;
                _reminderStripEntries.Add(task.Title + "（" + displayDue.ToString("MM-dd HH:mm") + "）");
                if (showPopup)
                {
                    popupItems.Add(new ReminderNotificationItem
                    {
                        TaskId = task.Id,
                        Title = task.Title,
                        TaskTitle = task.Title,
                        Status = "到期",
                        Detail = "到期时间：" + displayDue.ToString("yyyy-MM-dd HH:mm")
                    });
                }
            }
            ShowReminderStrip();
            if (popupItems.Count > 0) ShowDuePopup(popupItems);

            TaskModel[] unsignalled = dueReminders.Where(task => !_signalledPendingReminders.Remove((task.Id, task.Due))).ToArray();
            if (unsignalled.Length > 0) SignalDueReminderBatch(unsignalled);
        }

        private void ShowDuePopup(IReadOnlyList<ReminderNotificationItem> popupItems)
        {
            if (_duePopup != null)
            {
                _duePopup.AppendDueReminders(popupItems);
                return;
            }

            var popup = new ReminderPopupWindow(popupItems[0]);
            if (popupItems.Count > 1) popup.AppendDueReminders(popupItems.Skip(1));
            ShowReminderWindow(popup);
            _duePopup = popup;
        }

        private void SetReminderSaveStatus(string? status)
        {
            if (!_uiTickPaused)
            {
                if (status != null) StatusText.Text = status;
                else if (_reminderSaveStatus != null && StatusText.Text == _reminderSaveStatus)
                    StatusText.Text = "到期提醒已保存";
            }
            _reminderSaveStatus = status;
        }

        private void UpdateBadgeFromCoordinatorInternal()
        {
            int count = _services.TaskCoordinator.State.Tasks.Count(t => t != null && !t.Done && t.Archived != true);
            if (count > 0)
            {
                NavTodoBadge.Visibility = Visibility.Visible;
                NavTodoBadgeText.Text = count > 99 ? "99+" : count.ToString();
            }
            else
            {
                NavTodoBadge.Visibility = Visibility.Collapsed;
                NavTodoBadgeText.Text = "0";
            }
        }

        private static string GetPageTitle(WorkbenchPageId pageId) => pageId switch
        {
            WorkbenchPageId.Overview => "总览",
            WorkbenchPageId.Nand => "NAND 计时",
            WorkbenchPageId.Bake => "Bake 取样",
            WorkbenchPageId.UsedBlocks => "Block 清单",
            WorkbenchPageId.Todo => "待办",
            WorkbenchPageId.Schedule => "项目排期",
            WorkbenchPageId.Dppm => "DPPM 计算",
            WorkbenchPageId.Usage => "AI 用量",
            WorkbenchPageId.Links => "常用网址",
            WorkbenchPageId.Settings => "设置",
            _ => pageId.ToString()
        };

        private System.Drawing.Icon? LoadTrayIcon()
        {
            try
            {
                var uri = new Uri("pack://application:,,,/Workbench.Desktop;component/Assets/app.ico", UriKind.Absolute);
                System.Windows.Resources.StreamResourceInfo? info = Application.GetResourceStream(uri);
                if (info?.Stream != null)
                {
                    using (info.Stream)
                    {
                        using (var ms = new MemoryStream())
                        {
                            info.Stream.CopyTo(ms);
                            ms.Position = 0;
                            _trayIconHandle = new System.Drawing.Icon(ms);
                            _ownsTrayIconHandle = true;
                            return _trayIconHandle;
                        }
                    }
                }
            }
            catch
            {
            }

            return System.Drawing.SystemIcons.Application;
        }
    }
}
