using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Workbench.Core.Common;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Features.Links;
using Forms = System.Windows.Forms;

namespace Workbench.Desktop.Shell
{
    public partial class MainWindow : Window
    {
        private const double ExpandedSidebarWidth = 172.0;

        private readonly App? _app;
        private readonly WorkbenchServices _services;
        private readonly Dictionary<WorkbenchPageId, FrameworkElement> _pageCache = new Dictionary<WorkbenchPageId, FrameworkElement>();
        private readonly Dictionary<WorkbenchPageId, RadioButton> _navButtons;

        private Forms.NotifyIcon? _trayIcon;
        private System.Drawing.Icon? _trayIconHandle;
        private bool _ownsTrayIconHandle;
        private HwndSource? _hwndSource;
        private bool _closingForExit;
        private bool _closePromptActive;
        private bool _syncingNav;
        private bool _contentRenderedHandled;
        private double _firstFrameMs;
        private double _totalStartupMs;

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
                { WorkbenchPageId.Todo, NavTodo },
                { WorkbenchPageId.Dppm, NavDppm },
                { WorkbenchPageId.Usage, NavUsage },
                { WorkbenchPageId.Links, NavLinks },
                { WorkbenchPageId.Settings, NavSettings },
                { WorkbenchPageId.UsedBlocks, NavUsedBlocks }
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

            NoTray = app?.Options.NoTray ?? false;
            WakeMessageId = app?.WakeMessageId ?? 0u;

            UserPreferences prefs = LoadPreferencesSafe();
            SetSidebarCollapsed(prefs.SidebarCollapsed, persist: false);
            WorkbenchTheme startupTheme = (app != null && app.Options.ThemeExplicit)
                ? (app.Options.InitialTheme == Workbench.Core.Domain.PrototypeTheme.Dark ? WorkbenchTheme.Dark : WorkbenchTheme.Light)
                : prefs.Theme;
            ApplyTheme(startupTheme, persist: false);
            SetTodoBadgeCount(TaskGridPageView.CreateSampleDesired(WorkbenchPageId.Todo).Count(r => !r.IsDone));

            NavigateTo(WorkbenchPageId.Overview);
            if (_app != null)
            {
                ContentRendered += OnMainWindowContentRendered;
            }
        }

        public WorkbenchPageId CurrentPageId { get; private set; } = WorkbenchPageId.Overview;
        public bool SidebarCollapsed { get; private set; }
        public WorkbenchTheme CurrentTheme { get; private set; }
        public bool NoTray { get; set; }
        public uint WakeMessageId { get; set; }
        public bool ConfirmCloseOnExit { get; set; } = true;
        public bool CloseToTrayPreference { get; private set; } = true;
        public int RefreshCount { get; private set; }
        public bool IsTrayIconCreated => _trayIcon != null;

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
        public StackPanel SidebarFooterPanelControl => SidebarFooterPanel;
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

            if (persist) SavePreferences();
        }

        public void SetTodoBadgeCount(int count)
        {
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
            if (active is IShellRefreshable refreshable)
            {
                refreshable.RefreshPage();
            }
            else if (active is LinksView linksView)
            {
                linksView.ViewModel.FlushSearch();
                linksView.ViewModel.ReloadFromStore();
            }

            UpdateTodoBadgeFromCachedPages();
            StatusText.Text = "已刷新：" + GetPageTitle(CurrentPageId) + " · " + DateTime.Now.ToString("HH:mm:ss");
            PageRefreshedHook?.Invoke(CurrentPageId);
        }

        public void RefreshCurrentPage() => RefreshActivePage();

        public bool TryHandleShortcut(Key key, ModifierKeys modifiers)
        {
            ModifierKeys mods = modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift);

            if (mods == ModifierKeys.Control)
            {
                int pageNumber = 0;
                if (key >= Key.D1 && key <= Key.D9) pageNumber = (int)(key - Key.D1) + 1;
                else if (key >= Key.NumPad1 && key <= Key.NumPad9) pageNumber = (int)(key - Key.NumPad1) + 1;

                if (pageNumber >= 1 && pageNumber <= 9)
                {
                    NavigateTo((WorkbenchPageId)pageNumber);
                    return true;
                }

                if (key == Key.B)
                {
                    ToggleSidebar();
                    return true;
                }
            }

            if (mods == ModifierKeys.None && key == Key.F5)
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

        public void InitializeTrayIcon()
        {
            if (NoTray || _trayIcon != null) return;

            try
            {
                System.Drawing.Icon? icon = LoadTrayIcon();
                var menu = new Forms.ContextMenuStrip();
                menu.Items.Add("打开个人工作台", null, (_, _) => Dispatcher.BeginInvoke(new Action(RestoreFromTray)));
                menu.Items.Add("彻底退出", null, (_, _) => Dispatcher.BeginInvoke(new Action(RequestExit)));

                _trayIcon = new Forms.NotifyIcon
                {
                    Text = "个人工作台",
                    Icon = icon ?? System.Drawing.SystemIcons.Application,
                    ContextMenuStrip = menu,
                    Visible = true
                };
                _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(RestoreFromTray));
            }
            catch
            {
                _trayIcon = null;
            }
        }

        public void DisposeTrayIcon()
        {
            if (_trayIcon != null)
            {
                try
                {
                    _trayIcon.Visible = false;
                    _trayIcon.ContextMenuStrip?.Dispose();
                    _trayIcon.Dispose();
                }
                catch
                {
                }
                _trayIcon = null;
            }

            if (_trayIconHandle != null)
            {
                if (_ownsTrayIconHandle)
                {
                    try { _trayIconHandle.Dispose(); } catch { }
                }
                _trayIconHandle = null;
                _ownsTrayIconHandle = false;
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            _hwndSource?.AddHook(WndProcHook);
            if (!NoTray) InitializeTrayIcon();
        }

        protected override void OnPreviewKeyDown(KeyEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            if (!e.Handled && TryHandleShortcut(e.Key, Keyboard.Modifiers))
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
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (_closingForExit || Environment.HasShutdownStarted) return;

            if (!ConfirmCloseOnExit)
            {
                if (CloseToTrayPreference && !NoTray)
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
                var dlg = new DialogCloseConfirmWindow { TrayAvailable = !NoTray };
                DialogCloseChoice choice;
                bool remember;
                if (CloseConfirmChooser != null)
                {
                    choice = CloseConfirmChooser(dlg);
                    remember = dlg.RememberChoice || dlg.DontAsk;
                }
                else
                {
                    choice = dlg.ShowModal(this);
                    remember = dlg.Tag is DialogCloseConfirmWindow.DialogCloseDecision decision
                        ? decision.RememberChoice
                        : dlg.RememberChoice;
                    if (dlg.Tag is DialogCloseConfirmWindow.DialogCloseDecision d) choice = d.Choice;
                }

                bool effectiveTray = choice == DialogCloseChoice.MinimizeToTray && !NoTray;
                if (remember)
                {
                    ConfirmCloseOnExit = false;
                    CloseToTrayPreference = effectiveTray;
                }

                if (choice == DialogCloseChoice.Cancel) return;
                if (effectiveTray)
                {
                    HideToTray();
                }
                else
                {
                    ForceClose();
                }
            }
            finally
            {
                _closePromptActive = false;
            }
        }

        protected override void OnClosed(EventArgs e)
        {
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
            if (_contentRenderedHandled || _app == null) return;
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

            if (ActivePageView is not TaskGridPageView overview)
            {
                NavigateTo(WorkbenchPageId.Overview);
                await WaitNextRenderFrameAsync();
                overview = ActivePageView as TaskGridPageView ?? throw new InvalidOperationException("Overview page is not TaskGridPageView.");
            }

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

            List<TaskRowItem> fullDesired = overview.PrimaryDesired.ToList();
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

            int realizedRows = CountVisualDescendants<DataGridRow>(overview.PrimaryGrid);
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
                    return new TaskGridPageView(_services.TaskRowSync, WorkbenchPageId.Overview);
                case WorkbenchPageId.Todo:
                    return new TaskGridPageView(_services.TaskRowSync, WorkbenchPageId.Todo);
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
                    return new PlaceholderPageView(pageId, "NAND 计时", "NAND 测试计时与完成判定将在后续里程碑从现有工作台迁入。当前为 M1 壳层占位页。");
                case WorkbenchPageId.Bake:
                    return new PlaceholderPageView(pageId, "Bake 取样", "Bake 取样计划与提醒将在后续里程碑迁入。当前为 M1 壳层占位页。");
                case WorkbenchPageId.Dppm:
                    return new PlaceholderPageView(pageId, "DPPM 计算", "DPPM 不良率计算工具将在后续里程碑迁入。当前为 M1 壳层占位页。");
                case WorkbenchPageId.Usage:
                    return new PlaceholderPageView(pageId, "AI 用量", "AI 用量统计与展示将在后续里程碑迁入。当前为 M1 壳层占位页。");
                case WorkbenchPageId.Settings:
                    return new PlaceholderPageView(pageId, "设置", "应用设置与数据源配置将在后续里程碑迁入。当前为 M1 壳层占位页。");
                case WorkbenchPageId.UsedBlocks:
                default:
                    return new PlaceholderPageView(pageId, "已用块清单", "已用块清单（预留 M3 迁入，M1 占位页）。");
            }
        }

        private void UpdateTodoBadgeFromCachedPages()
        {
            if (_pageCache.TryGetValue(WorkbenchPageId.Todo, out FrameworkElement? todoView) && todoView is TaskGridPageView todoPage)
            {
                SetTodoBadgeCount(todoPage.PrimaryRows.Count(r => !r.IsDone));
            }
            else if (_pageCache.TryGetValue(WorkbenchPageId.Overview, out FrameworkElement? ovView) && ovView is TaskGridPageView overviewPage)
            {
                SetTodoBadgeCount(overviewPage.SecondaryRows.Count(r => !r.IsDone) > 0 ? overviewPage.UnfinishedCount : 0);
            }
        }

        private static string GetPageTitle(WorkbenchPageId pageId) => pageId switch
        {
            WorkbenchPageId.Overview => "总览",
            WorkbenchPageId.Nand => "NAND 计时",
            WorkbenchPageId.Bake => "Bake 取样",
            WorkbenchPageId.Todo => "待办",
            WorkbenchPageId.Dppm => "DPPM 计算",
            WorkbenchPageId.Usage => "AI 用量",
            WorkbenchPageId.Links => "常用网址",
            WorkbenchPageId.Settings => "设置",
            WorkbenchPageId.UsedBlocks => "已用块清单",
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
