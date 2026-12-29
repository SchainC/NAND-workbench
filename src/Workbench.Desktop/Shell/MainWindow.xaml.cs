using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Workbench.Core.Application;
using Workbench.Core.Common;
using Workbench.Core.Domain;
using Forms = System.Windows.Forms;

namespace Workbench.Desktop.Shell
{
    public partial class MainWindow : Window
    {
        private readonly App _app;
        private readonly PrototypeCoordinator _coordinator;
        private Forms.NotifyIcon? _trayIcon;
        private Icon? _trayIconHandle;
        private HwndSource? _hwndSource;
        private bool _firstFrameRecorded;
        private double _firstFrameMs;
        private double _totalStartupMs;
        private bool _closingForExit;

        public MainWindow(App app)
        {
            _app = app ?? throw new ArgumentNullException(nameof(app));
            _coordinator = new PrototypeCoordinator(taskCount: 30, linkCount: 30);

            InitializeComponent();

            TaskGrid.ItemsSource = _coordinator.VisibleTasks;
            LinksGroupsControl.ItemsSource = _coordinator.LinkGroups;
            UpdateThemeLabels();

            SourceInitialized += OnSourceInitialized;
            ContentRendered += OnContentRendered;
            Closed += OnWindowClosed;
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            _hwndSource = PresentationSource.FromVisual(this) as HwndSource;
            _hwndSource?.AddHook(WndProcHook);

            if (!_app.Options.NoTray)
            {
                InitializeTrayIcon();
            }
        }

        private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (_app.WakeMessageId != 0 && (uint)msg == _app.WakeMessageId)
            {
                RestoreFromTray();
                handled = true;
            }
            return IntPtr.Zero;
        }

        private void InitializeTrayIcon()
        {
            try
            {
                using Stream? iconStream = System.Windows.Application.GetResourceStream(
                    new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute))?.Stream;
                if (iconStream != null)
                {
                    _trayIconHandle = new Icon(iconStream);
                }

                var menu = new Forms.ContextMenuStrip();
                menu.Items.Add("打开原型窗口", null, (_, _) => Dispatcher.BeginInvoke(RestoreFromTray));
                menu.Items.Add("切换浅/深主题", null, (_, _) => Dispatcher.BeginInvoke(ToggleTheme));
                menu.Items.Add(new Forms.ToolStripSeparator());
                menu.Items.Add("彻底退出", null, (_, _) => Dispatcher.BeginInvoke(RequestExit));

                _trayIcon = new Forms.NotifyIcon
                {
                    Text = "个人工作台 (.NET 10 原型)",
                    Icon = _trayIconHandle ?? SystemIcons.Application,
                    ContextMenuStrip = menu,
                    Visible = true
                };
                _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(RestoreFromTray);
            }
            catch
            {
                // 无托盘宿主环境下允许降级。
            }
        }

        private void RestoreFromTray()
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
            Focus();
        }

        private void RequestExit()
        {
            _closingForExit = true;
            Close();
        }

        private async void OnContentRendered(object? sender, EventArgs e)
        {
            if (_firstFrameRecorded) return;
            _firstFrameRecorded = true;

            double beforeFrame = _app.StartupWatch.Elapsed.TotalMilliseconds;
            await WaitNextRenderFrameAsync();
            double afterFrame = _app.StartupWatch.Elapsed.TotalMilliseconds;
            _firstFrameMs = Math.Round(afterFrame - beforeFrame, 2);
            _totalStartupMs = Math.Round(afterFrame, 2);

            UpdateEnvironmentReadouts();

            if (!string.IsNullOrWhiteSpace(_app.Options.BenchOutPath) || _app.Options.SmokeMode)
            {
                PrototypeBenchmarkReport report = await RunSelfVerificationAsync();
                if (!string.IsNullOrWhiteSpace(_app.Options.BenchOutPath))
                {
                    report.WriteToFile(_app.Options.BenchOutPath!);
                }

                if (_app.Options.AutoCloseMs > 0)
                {
                    await Task.Delay(_app.Options.AutoCloseMs);
                }

                _closingForExit = true;
                int exitCode = report.Passed ? 0 : 1;
                Close();
                _app.Shutdown(exitCode);
                return;
            }

            if (_app.Options.AutoCloseMs > 0)
            {
                await Task.Delay(_app.Options.AutoCloseMs);
                RequestExit();
            }
        }

        private void UpdateEnvironmentReadouts()
        {
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            int tier = RenderCapability.Tier >> 16;
            bool isRdp = SystemParameters.IsRemoteSession;
            string suffix = SingleInstanceIdentity.ComputeSuffix(_app.Options.StateDir);

            EnvironmentSummary.Text =
                $"渲染模式: {_app.Options.RenderMode} | WPF Tier: {tier} | DPI: {dpi.DpiScaleX:0.##}x ({dpi.DpiScaleY:0.##}y) | RDP: {isRdp} | 互斥后缀: {suffix}";

            var screens = Forms.Screen.AllScreens;
            var screenSummary = new List<string>(screens.Length);
            foreach (Forms.Screen s in screens)
            {
                screenSummary.Add($"{(s.Primary ? "[主]" : "[副]")}{s.Bounds.Width}x{s.Bounds.Height}");
            }
            MonitorInfoText.Text = $"显示器 ({screens.Length}): {string.Join(" / ", screenSummary)}";

            (bool medOk, string medName) = VerifyDrawnFont(PrototypeTitle, 500);
            (bool regOk, string regName) = VerifyDrawnFont(StatusText, 400);
            FontCheckText.Text = $"字体实绘: Medium(500)={(medOk ? "OK" : "FAIL")} [{medName}] | Regular(400)={(regOk ? "OK" : "FAIL")} [{regName}]";

            StartupTimingText.Text =
                $"启动耗时: AppInit={_app.AppInitMs:0.0}ms | BAML={_app.MainWindowBamlMs:0.0}ms | FirstFrame={_firstFrameMs:0.0}ms | Total={_totalStartupMs:0.0}ms";
        }

        private async Task<PrototypeBenchmarkReport> RunSelfVerificationAsync()
        {
            var errors = new List<string>();
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            int tier = RenderCapability.Tier >> 16;

            (bool medOk, string medName) = VerifyDrawnFont(PrototypeTitle, 500);
            (bool regOk, string regName) = VerifyDrawnFont(StatusText, 400);
            if (!medOk) errors.Add($"Medium(500) 字体未命中 HarmonyOS Sans SC: {medName}");
            if (!regOk) errors.Add($"Regular(400) 字体未命中 HarmonyOS Sans SC: {regName}");

            // 1. 退订防泄漏 5 帧自检（期望 1,1,1,1,1）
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
            bool leakFree = true;
            foreach (int c in leakCounts)
            {
                if (c != 1) leakFree = false;
            }
            if (!leakFree) errors.Add("CompositionTarget.Rendering 退订计数异常: " + string.Join(",", leakCounts));

            // 2. 切主题 10 轮热测（预热 2 轮），并校验 ItemsSource 引用零变化
            object? sourceBefore = TaskGrid.ItemsSource;
            bool zeroSourceSwap = true;
            var themeSamples = new List<double>(10);
            var sw = new Stopwatch();
            for (int i = 0; i < 12; i++)
            {
                PrototypeTheme next = _app.CurrentTheme == PrototypeTheme.Light ? PrototypeTheme.Dark : PrototypeTheme.Light;
                sw.Restart();
                _app.ApplyTheme(next);
                UpdateThemeLabels();
                await WaitNextRenderFrameAsync();
                sw.Stop();
                if (!ReferenceEquals(sourceBefore, TaskGrid.ItemsSource)) zeroSourceSwap = false;
                if (i >= 2) themeSamples.Add(sw.Elapsed.TotalMilliseconds);
            }
            if (!zeroSourceSwap) errors.Add("切主题导致 TaskGrid.ItemsSource 引用发生变化");

            // 3. 筛选 All <-> Today 20 轮热测（预热 2 轮），原地增量更新零换源
            var filterSamples = new List<double>(20);
            for (int i = 0; i < 22; i++)
            {
                bool todayOnly = (i % 2 == 0);
                sw.Restart();
                _coordinator.SetFilter(todayOnly);
                UpdateFilterLabel();
                await WaitNextRenderFrameAsync();
                sw.Stop();
                if (!ReferenceEquals(sourceBefore, TaskGrid.ItemsSource)) zeroSourceSwap = false;
                if (i >= 2) filterSamples.Add(sw.Elapsed.TotalMilliseconds);
            }
            _coordinator.SetFilter(false);
            UpdateFilterLabel();
            await WaitNextRenderFrameAsync();

            int realizedRows = CountVisualDescendants<DataGridRow>(TaskGrid);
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
                RenderMode = _app.Options.RenderMode.ToString(),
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
                TotalTaskRows = _coordinator.TotalTaskCount,
                TotalLinkRows = _coordinator.TotalLinkCount,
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

        private void ToggleTheme()
        {
            PrototypeTheme next = _app.CurrentTheme == PrototypeTheme.Light
                ? PrototypeTheme.Dark
                : PrototypeTheme.Light;
            _app.ApplyTheme(next);
            UpdateThemeLabels();
        }

        private void UpdateThemeLabels()
        {
            bool isLight = _app.CurrentTheme == PrototypeTheme.Light;
            ThemeToggleBtn.Content = isLight ? "深色主题" : "浅色主题";
            ThemeStatusText.Text = isLight ? "冷白主题" : "深岩主题";
        }

        private void UpdateFilterLabel()
        {
            FilterToggleBtn.Content = _coordinator.FilterTodayOnly
                ? $"筛选：本日 ({_coordinator.VisibleTasks.Count})"
                : $"筛选：全部 ({_coordinator.VisibleTasks.Count})";
        }

        private void OnThemeToggleClick(object sender, RoutedEventArgs e) => ToggleTheme();

        private void OnFilterToggleClick(object sender, RoutedEventArgs e)
        {
            _coordinator.SetFilter(!_coordinator.FilterTodayOnly);
            UpdateFilterLabel();
        }

        private void OnFolderPickerClick(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择测试目录（.NET 10 原生 WPF 目录选择器）"
            };
            if (dlg.ShowDialog(this) == true)
            {
                FolderResultText.Text = "已选择目录：" + dlg.FolderName;
            }
        }

        private void OnHideToTrayClick(object sender, RoutedEventArgs e)
        {
            if (_trayIcon != null)
            {
                Hide();
                StatusText.Text = "已隐藏到托盘（双击托盘图标可恢复）";
            }
        }

        private void OnWindowClosed(object? sender, EventArgs e)
        {
            if (_hwndSource != null)
            {
                try { _hwndSource.RemoveHook(WndProcHook); } catch { }
                _hwndSource = null;
            }

            if (_trayIcon != null)
            {
                try { _trayIcon.Visible = false; } catch { }
                try { _trayIcon.ContextMenuStrip?.Dispose(); } catch { }
                try { _trayIcon.Dispose(); } catch { }
                _trayIcon = null;
            }

            if (_trayIconHandle != null)
            {
                try { _trayIconHandle.Dispose(); } catch { }
                _trayIconHandle = null;
            }

            if (_closingForExit)
            {
                _app.Shutdown();
            }
        }
    }
}
