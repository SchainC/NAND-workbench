using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Settings
{
    public partial class SettingsView : UserControl, IShellRefreshable, IDisposable
    {
        private readonly ITaskStateCoordinator _coordinator;
        private readonly IPathProbeService _probe;
        private readonly IShellFolderLauncher _launcher;
        private readonly string _dataDir;
        private readonly Action? _settingsChanged;
        private readonly Action? _syncNowCallback;
        private readonly Action<string?>? _testNotifyCallback;
        private readonly Action? _closeBehaviorChangedCallback;
        private readonly List<string> _messages = new List<string>();
        private bool _initializing;
        private bool _disposed;
        private bool _planRootDirty;
        private Window? _hostWindow;
        private long _probeGeneration;

        public SettingsView()
            : this(
                new Workbench.Core.Tasks.TaskStateCoordinator(
                    new Workbench.Core.Tasks.TaskStateStore(Path.Combine(Path.GetTempPath(), "wb-settings-temp"))),
                new Workbench.Core.Runtime.PathProbeService(),
                new Workbench.Core.Runtime.ShellFolderLauncher())
        {
        }

        public SettingsView(WorkbenchServices services)
            : this(
                services?.TaskCoordinator ?? throw new ArgumentNullException(nameof(services)),
                services.PathProbe,
                services.FolderLauncher)
        {
        }

        public SettingsView(
            ITaskStateCoordinator coordinator,
            IPathProbeService pathProbe,
            IShellFolderLauncher folderLauncher,
            string? dataDir = null,
            Action? settingsChanged = null,
            Action? syncNowCallback = null,
            Action<string?>? testNotifyCallback = null,
            Action? closeBehaviorChangedCallback = null)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            _probe = pathProbe ?? throw new ArgumentNullException(nameof(pathProbe));
            _launcher = folderLauncher ?? throw new ArgumentNullException(nameof(folderLauncher));
            _dataDir = dataDir ?? Path.Combine(Path.GetTempPath(), "wb-csharp-state");
            _settingsChanged = settingsChanged;
            _syncNowCallback = syncNowCallback;
            _testNotifyCallback = testNotifyCallback;
            _closeBehaviorChangedCallback = closeBehaviorChangedCallback;

            ViewModel = new SettingsViewModel(_coordinator);
            PollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            LastValidationError = null;

            InitializeComponent();
            ThemeResources.Attach(this);

            _initializing = true;
            try
            {
                SettingsRootGrid.ItemsSource = ViewModel.Rows;
                ViewModel.SyncRootsFromSettings();

                WorkbenchSettingsModel s = _coordinator.State.Settings;
                SettingsPlanRoot.Text = s.PlanRoot ?? string.Empty;
                SettingsSyncMinutes.Text = s.SyncMinutes.ToString(CultureInfo.InvariantCulture);
                SettingsAutoArchiveOnDone.IsChecked = s.AutoArchiveOnDone;
                SettingsCloseBehavior.SelectedIndex = s.ConfirmClose ? 0 : (s.CloseToTray ? 1 : 2);
                SettingsNotifyPopup.IsChecked = s.NotifyPopup;
                SettingsNotifyFlash.IsChecked = s.NotifyFlash;
                SettingsNotifyBalloon.IsChecked = s.NotifyBalloon;
                SettingsDataPath.Text = "数据位置：" + _dataDir;
                UpdateRecoveryBanner();
                UpdateLastSyncText();
                UpdateRootSummary();
                UpdateSelectionButtons();
            }
            finally
            {
                _initializing = false;
            }

            SettingsPlanRoot.TextChanged += (_, _) =>
            {
                if (_initializing || _disposed) return;
                _planRootDirty = true;
                SettingsPlanHint.Text = "有未保存的修改（点击「保存」生效）。";
            };
            SettingsPlanSave.Click += (_, _) => SavePlanRoot();
            SettingsPlanBrowse.Click += (_, _) =>
            {
                string? p = BrowsePlanRootHook != null ? BrowsePlanRootHook() : PickPlanRootFolder();
                if (!string.IsNullOrWhiteSpace(p))
                {
                    SettingsPlanRoot.Text = p;
                    _planRootDirty = true;
                    SettingsPlanHint.Text = "有未保存的修改（点击「保存」生效）。";
                }
            };

            SettingsSyncMinutes.LostFocus += (_, _) => CommitSyncMinutes();
            SettingsSyncMinutes.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    CommitSyncMinutes();
                }
            };

            SettingsRootGrid.SelectionChanged += (_, _) => UpdateSelectionButtons();
            SettingsRootAdd.Click += (_, _) =>
            {
                if (PromptRootPath != null) AddLogRoot(PromptRootPath());
                else if (!string.IsNullOrWhiteSpace(SettingsRootAddInput.Text)) AddLogRoot(SettingsRootAddInput.Text);
                else
                {
                    string? picked = PickLogRootFolder();
                    if (!string.IsNullOrWhiteSpace(picked)) AddLogRoot(picked);
                }
            };
            SettingsRootAddConfirm.Click += (_, _) => AddLogRoot(SettingsRootAddInput.Text);
            SettingsRootAddInput.PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    e.Handled = true;
                    AddLogRoot(SettingsRootAddInput.Text);
                }
            };
            SettingsOpen.Click += (_, _) => OpenSelectedRoot();
            SettingsRootRemove.Click += (_, _) => RemoveSelectedRoot();
            SettingsSave.Click += (_, _) => RunImmediateCheck();

            SettingsAutoArchiveOnDone.Click += (_, _) =>
            {
                if (_initializing || _disposed) return;
                _coordinator.State.Settings.AutoArchiveOnDone = SettingsAutoArchiveOnDone.IsChecked == true;
                TrySaveSettings();
                _settingsChanged?.Invoke();
            };

            SettingsCloseBehavior.SelectionChanged += (_, _) =>
            {
                if (_initializing || _disposed) return;
                string tag = (SettingsCloseBehavior.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Ask";
                WorkbenchSettingsModel s = _coordinator.State.Settings;
                if (tag == "Tray")
                {
                    s.ConfirmClose = false;
                    s.CloseToTray = true;
                }
                else if (tag == "Exit")
                {
                    s.ConfirmClose = false;
                    s.CloseToTray = false;
                }
                else
                {
                    s.ConfirmClose = true;
                    s.CloseToTray = true;
                }
                TrySaveSettings();
                _closeBehaviorChangedCallback?.Invoke();
                CloseBehaviorChanged?.Invoke(this, EventArgs.Empty);
                _settingsChanged?.Invoke();
            };

            SettingsNotifyPopup.Click += (_, _) =>
            {
                _coordinator.State.Settings.NotifyPopup = SettingsNotifyPopup.IsChecked == true;
                TrySaveSettings();
                _settingsChanged?.Invoke();
            };
            SettingsNotifyFlash.Click += (_, _) =>
            {
                _coordinator.State.Settings.NotifyFlash = SettingsNotifyFlash.IsChecked == true;
                TrySaveSettings();
                _settingsChanged?.Invoke();
            };
            SettingsNotifyBalloon.Click += (_, _) =>
            {
                _coordinator.State.Settings.NotifyBalloon = SettingsNotifyBalloon.IsChecked == true;
                TrySaveSettings();
                _settingsChanged?.Invoke();
            };

            SettingsTestNotify.Click += (_, _) =>
            {
                if (_testNotifyCallback != null)
                {
                    _testNotifyCallback(null);
                    AppendMessage("已发送测试提醒。");
                }
                else
                {
                    AppendMessage("已触发测试提醒（未配置提醒回调）。");
                }
            };

            SettingsOpenData.Click += (_, _) =>
            {
                _launcher.TryOpen(_dataDir, create: true);
                DrainLauncherErrors();
                EnsurePollTimerRunning();
            };
            SettingsCopyPath.Click += (_, _) =>
            {
                CopyDataPath();
            };

            PollTimer.Tick += OnPollTimerTick;
            Loaded += OnLoaded;

            InitialProbe();
        }

        public SettingsViewModel ViewModel { get; }
        public System.Collections.ObjectModel.ObservableCollection<SettingsRootRow> Rows => ViewModel.Rows;
        public string? LastValidationError { get; private set; }
        public DispatcherTimer PollTimer { get; }
        public bool IsDisposed => _disposed;
        public bool PlanRootDirty => _planRootDirty;
        public string DataDir => _dataDir;
        public IReadOnlyList<string> Messages => _messages.ToArray();
        public Func<string?>? PromptRootPath { get; set; }
        public Func<string?>? BrowsePlanRootHook { get; set; }
        public Func<string, bool>? ClipboardWriter { get; set; }
        public event EventHandler? CloseBehaviorChanged;
        public event EventHandler? SyncNowRequested;
        public event EventHandler? SettingsSaved;

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Window? w = Window.GetWindow(this);
            if (!ReferenceEquals(_hostWindow, w))
            {
                if (_hostWindow != null) _hostWindow.Closed -= OnHostWindowClosed;
                _hostWindow = w;
                if (_hostWindow != null) _hostWindow.Closed += OnHostWindowClosed;
            }
        }

        private void OnHostWindowClosed(object? sender, EventArgs e) => Dispose();

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            PollTimer.Stop();
            PollTimer.Tick -= OnPollTimerTick;
            Loaded -= OnLoaded;
            if (_hostWindow != null)
            {
                _hostWindow.Closed -= OnHostWindowClosed;
                _hostWindow = null;
            }
            try { _probe.Dispose(); } catch { }
            try { _launcher.Dispose(); } catch { }
        }

        private void EnsurePollTimerRunning()
        {
            if (!_disposed && (_probe.HasPendingWork || _launcher.HasPendingWork) && !PollTimer.IsEnabled)
            {
                PollTimer.Start();
            }
        }

        private void OnPollTimerTick(object? sender, EventArgs e)
        {
            if (_disposed) return;
            _probe.CheckTimeouts();
            DrainProbeResults();
            DrainLauncherErrors();
            UpdateRootSummary();
            if (!_probe.HasPendingWork && !_launcher.HasPendingWork)
            {
                PollTimer.Stop();
            }
        }

        private void DrainProbeResults()
        {
            if (_disposed) return;
            List<PathProbeResult> results;
            try
            {
                results = _probe.DrainResults();
            }
            catch
            {
                return;
            }
            if (results == null) return;
            foreach (PathProbeResult result in results)
            {
                if (result == null) continue;
                if (_probeGeneration != 0 && result.Generation != _probeGeneration) continue;
                ApplyProbeResult(result, _probeGeneration != 0 ? _probeGeneration : (long?)null);
            }
        }

        private string? PickPlanRootFolder()
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择 JSON 脚本目录", Multiselect = false };
            string candidate = (SettingsPlanRoot.Text ?? string.Empty).Trim();
            if (_probe.TryGetCachedAccessibleLocalPath(candidate, out string local) && !string.IsNullOrWhiteSpace(local))
            {
                dlg.InitialDirectory = local;
            }
            return dlg.ShowDialog(Window.GetWindow(this)) == true ? dlg.FolderName : null;
        }

        private string? PickLogRootFolder()
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "选择要添加的日志目录", Multiselect = false };
            return dlg.ShowDialog(Window.GetWindow(this)) == true ? dlg.FolderName : null;
        }

        private void DrainLauncherErrors()
        {
            List<string> errors;
            try
            {
                errors = _launcher.DrainErrors();
            }
            catch
            {
                return;
            }
            if (errors == null) return;
            foreach (string error in errors)
            {
                if (!string.IsNullOrWhiteSpace(error)) AppendMessage(error);
            }
        }

        public bool ApplyProbeResult(PathProbeResult? result, long? expectedGeneration = null)
        {
            if (result == null || _disposed) return false;
            bool matched = false;
            foreach (SettingsRootRow row in Rows)
            {
                if (row.ApplyResult(result, expectedGeneration)) matched = true;
            }
            UpdateRootSummary();
            return matched;
        }

        private void InitialProbe()
        {
            if (Rows.Count == 0) return;
            _probeGeneration = _probe.NextGeneration();
            foreach (SettingsRootRow row in Rows)
            {
                try
                {
                    PathProbeResult result = _probe.Submit(row.Path, _probeGeneration, false, "LogRoot");
                    if (result != null) row.ApplyResult(result, _probeGeneration);
                }
                catch (Exception ex)
                {
                    AppendMessage("目录探测失败：" + ex.Message);
                }
            }
            DrainProbeResults();
            EnsurePollTimerRunning();
            UpdateRootSummary();
        }

        public void RefreshPage()
        {
            if (_disposed) return;
            bool anyExpired = false;
            foreach (SettingsRootRow row in Rows)
            {
                if (_probe.IsCacheExpired(row.Path)) { anyExpired = true; break; }
            }

            if (anyExpired)
            {
                _probeGeneration = _probe.NextGeneration();
                foreach (SettingsRootRow row in Rows)
                {
                    try
                    {
                        PathProbeResult result = _probe.Submit(row.Path, _probeGeneration, false, "LogRoot");
                        if (result != null) row.ApplyResult(result, _probeGeneration);
                    }
                    catch (Exception ex)
                    {
                        AppendMessage("目录探测失败：" + ex.Message);
                    }
                }
            }

            DrainProbeResults();
            DrainLauncherErrors();
            EnsurePollTimerRunning();
            UpdateRootSummary();
            UpdateLastSyncText();
            UpdateRecoveryBanner();
            UpdateSelectionButtons();
        }

        public bool CommitSyncMinutes()
        {
            if (_initializing || _disposed) return true;
            WorkbenchSettingsModel s = _coordinator.State.Settings;
            string text = (SettingsSyncMinutes.Text ?? string.Empty).Trim();
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) || minutes < 1 || minutes > 1440)
            {
                LastValidationError = "同步间隔必须是 1–1440 之间的整数分钟。";
                ViewModel.LastValidationError = LastValidationError;
                AppendMessage(LastValidationError);
                return false;
            }

            if (minutes == s.SyncMinutes)
            {
                LastValidationError = null;
                ViewModel.LastValidationError = null;
                _initializing = true;
                SettingsSyncMinutes.Text = minutes.ToString(CultureInfo.InvariantCulture);
                _initializing = false;
                return true;
            }

            s.SyncMinutes = minutes;
            LastValidationError = null;
            ViewModel.LastValidationError = null;
            _initializing = true;
            SettingsSyncMinutes.Text = minutes.ToString(CultureInfo.InvariantCulture);
            _initializing = false;
            if (TrySaveSettings())
            {
                AppendMessage("同步间隔已保存：" + minutes.ToString(CultureInfo.InvariantCulture) + " 分钟");
                _settingsChanged?.Invoke();
                SettingsSaved?.Invoke(this, EventArgs.Empty);
            }
            return LastValidationError == null;
        }

        public bool SavePlanRoot()
        {
            if (_disposed) return false;
            string value = (SettingsPlanRoot.Text ?? string.Empty).Trim();
            _coordinator.State.Settings.PlanRoot = value.Length > 0 ? value : null;
            if (!TrySaveSettings())
            {
                SettingsPlanHint.Text = LastValidationError ?? "保存失败";
                return false;
            }
            _planRootDirty = false;
            LastValidationError = null;
            SettingsPlanHint.Text = "JSON 目录已保存。";
            AppendMessage("已保存 JSON 脚本目录。");
            _settingsChanged?.Invoke();
            SettingsSaved?.Invoke(this, EventArgs.Empty);
            return true;
        }

        public void SetAutoArchiveOnDone(bool value)
        {
            _initializing = true;
            SettingsAutoArchiveOnDone.IsChecked = value;
            _initializing = false;
            _coordinator.State.Settings.AutoArchiveOnDone = value;
            TrySaveSettings();
            _settingsChanged?.Invoke();
        }

        public bool AddLogRoot(string? rawPath)
        {
            if (_disposed) return false;
            string trimmed = (rawPath ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                LastValidationError = "请输入要添加的日志目录路径。";
                AppendMessage(LastValidationError);
                return false;
            }

            WorkbenchSettingsModel s = _coordinator.State.Settings;
            List<string> normalizedExisting = _coordinator.NormalizeLogRoots(s.LogRoots ?? new List<string>());
            if (normalizedExisting.Count == 0 && !string.IsNullOrWhiteSpace(s.LogRoot)) normalizedExisting.Add(s.LogRoot!);
            List<string> singleNorm = _coordinator.NormalizeLogRoots(new[] { trimmed });
            string normPath = singleNorm.Count > 0 ? singleNorm[0] : trimmed;
            string addedKey = SettingsRootRow.NormalizePathKey(normPath);
            bool alreadyExists = normalizedExisting.Any(r =>
                string.Equals(SettingsRootRow.NormalizePathKey(r), addedKey, StringComparison.OrdinalIgnoreCase));

            if (!alreadyExists)
            {
                var nextRoots = new List<string>(normalizedExisting) { normPath };
                List<string> normalized = _coordinator.NormalizeLogRoots(nextRoots);
                s.LogRoots = normalized;
                if (string.IsNullOrWhiteSpace(s.LogRoot)) s.LogRoot = normalized.Count > 0 ? normalized[0] : normPath;

                ViewModel.SyncRootsFromSettings();
                if (!TrySaveSettings()) return false;
            }
            SettingsRootRow? addedRow = null;
            foreach (SettingsRootRow row in Rows)
            {
                if (string.Equals(SettingsRootRow.NormalizePathKey(row.Path), addedKey, StringComparison.OrdinalIgnoreCase))
                {
                    addedRow = row;
                    break;
                }
            }

            if (addedRow != null)
            {
                try
                {
                    if (_probeGeneration == 0) _probeGeneration = _probe.NextGeneration();
                    PathProbeResult result = _probe.Submit(addedRow.Path, _probeGeneration, true, "LogRoot");
                    if (result != null) addedRow.ApplyResult(result, _probeGeneration);
                }
                catch (Exception ex)
                {
                    AppendMessage("目录探测失败：" + ex.Message);
                }
                SettingsRootGrid.SelectedItem = addedRow;
                SettingsRootGrid.ScrollIntoView(addedRow);
            }

            _initializing = true;
            SettingsRootAddInput.Text = string.Empty;
            _initializing = false;
            EnsurePollTimerRunning();
            UpdateRootSummary();
            UpdateSelectionButtons();
            AppendMessage("已添加日志目录：" + (addedRow?.Path ?? trimmed));
            return true;
        }

        public bool RemoveSelectedRoot()
        {
            if (_disposed || SettingsRootGrid.SelectedItem is not SettingsRootRow row) return false;
            WorkbenchSettingsModel s = _coordinator.State.Settings;
            string key = SettingsRootRow.NormalizePathKey(row.Path);
            s.LogRoots = (s.LogRoots ?? new List<string>())
                .Where(r => !string.Equals(SettingsRootRow.NormalizePathKey(r), key, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (!string.IsNullOrWhiteSpace(s.LogRoot) &&
                string.Equals(SettingsRootRow.NormalizePathKey(s.LogRoot), key, StringComparison.OrdinalIgnoreCase))
            {
                s.LogRoot = s.LogRoots.Count > 0 ? s.LogRoots[0] : null;
            }

            SettingsRootGrid.SelectedItem = null;
            ViewModel.SyncRootsFromSettings();
            TrySaveSettings();
            UpdateRootSummary();
            UpdateSelectionButtons();
            AppendMessage("已移除日志目录配置：" + row.Path);
            return true;
        }

        public void OpenSelectedRoot()
        {
            if (_disposed || SettingsRootGrid.SelectedItem is not SettingsRootRow row) return;
            _launcher.TryOpen(row.Path, create: false);
            DrainLauncherErrors();
            EnsurePollTimerRunning();
        }

        public void RunImmediateCheck()
        {
            if (_disposed) return;
            if (!_initializing && SettingsSyncMinutes.Text != _coordinator.State.Settings.SyncMinutes.ToString(CultureInfo.InvariantCulture))
                CommitSyncMinutes();

            _probeGeneration = _probe.NextGeneration();
            List<string> paths = Rows.Select(r => r.Path).ToList();
            try
            {
                List<PathProbeResult> batch = _probe.SubmitBatch(paths, _probeGeneration, true, "manual");
                if (batch != null)
                {
                    foreach (PathProbeResult result in batch)
                        if (result != null) ApplyProbeResult(result, _probeGeneration);
                }
            }
            catch (Exception ex)
            {
                AppendMessage("立即检查失败：" + ex.Message);
            }

            DrainProbeResults();
            EnsurePollTimerRunning();
            _coordinator.State.LastSync = DateTimeOffset.Now.ToString("o");
            _coordinator.State.LastSyncOk = true;
            UpdateLastSyncText();
            UpdateRootSummary();
            AppendMessage("已完成立即检查（强制刷新目录探测）。");

            _syncNowCallback?.Invoke();
            SyncNowRequested?.Invoke(this, EventArgs.Empty);
            _settingsChanged?.Invoke();
        }

        public void CopyDataPath()
        {
            bool ok;
            if (ClipboardWriter != null)
            {
                ok = ClipboardWriter(_dataDir);
            }
            else
            {
                try
                {
                    Clipboard.SetText(_dataDir);
                    ok = true;
                }
                catch
                {
                    ok = false;
                }
            }
            AppendMessage(ok ? "已复制数据目录路径。" : "复制路径失败（剪贴板不可用）。");
        }

        public void AppendMessage(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            string line = "[" + DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "] " + text;
            _messages.Add(line);
            while (_messages.Count > 200) _messages.RemoveAt(0);
            SettingsMessages.Text = string.Join(Environment.NewLine, _messages);
            SettingsMessages.ScrollToEnd();
        }

        private bool TrySaveSettings()
        {
            try
            {
                _coordinator.Save();
                return true;
            }
            catch (Exception ex)
            {
                LastValidationError = "保存失败：" + ex.Message;
                ViewModel.LastValidationError = LastValidationError;
                AppendMessage(LastValidationError);
                return false;
            }
        }

        private void UpdateRootSummary()
        {
            SettingsTest.Text = SettingsViewModel.FormatSummary(Rows);
        }

        private void UpdateLastSyncText()
        {
            string? last = _coordinator.State.LastSync;
            if (!string.IsNullOrWhiteSpace(last) && DateTimeOffset.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset dto))
                SettingsLast.Text = "上次检查：" + dto.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            else
                SettingsLast.Text = "上次检查：尚未检查";
        }

        private void UpdateRecoveryBanner()
        {
            if (_coordinator.RecoveryRequired)
            {
                SettingsRecovery.Text = "状态文件和备份均无法读取，自动保存已暂停。请先备份并手动修复数据文件。";
                SettingsRecovery.Visibility = Visibility.Visible;
            }
            else if (!string.IsNullOrWhiteSpace(_coordinator.RecoveryNotice))
            {
                SettingsRecovery.Text = _coordinator.RecoveryNotice;
                SettingsRecovery.Visibility = Visibility.Visible;
            }
            else
            {
                SettingsRecovery.Text = string.Empty;
                SettingsRecovery.Visibility = Visibility.Collapsed;
            }
        }

        private void UpdateSelectionButtons()
        {
            bool hasSelection = SettingsRootGrid.SelectedItem is SettingsRootRow;
            SettingsOpen.IsEnabled = hasSelection;
            SettingsRootRemove.IsEnabled = hasSelection;
        }
    }
}
