using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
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
        private readonly IRemoteSourceService _remote;
        private readonly string _dataDir;
        private readonly Action? _settingsChanged;
        private readonly Action? _syncNowCallback;
        private readonly Func<string?, string>? _testNotifyCallback;
        private readonly Action? _closeBehaviorChangedCallback;
        private readonly List<string> _messages = new List<string>();
        private bool _initializing;
        private bool _disposed;
        private bool _planRootDirty;
        private Window? _hostWindow;
        private long _probeGeneration;
        private bool _updatingSourceSelection;
        private string? _lastRenderedSyncAt;
        private string[] _lastRenderedSyncMessages = Array.Empty<string>();
        private long _credentialGeneration;
        private long _testSourceGeneration;
        private CancellationTokenSource? _credentialCts;
        private CancellationTokenSource? _testSourceCts;
        private string? _lastSavedSourceId;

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
                services.FolderLauncher,
                dataDir: null,
                settingsChanged: null,
                syncNowCallback: null,
                testNotifyCallback: null,
                closeBehaviorChangedCallback: null,
                remoteSourceService: services.RemoteSourceService)
        {
        }

        public SettingsView(
            ITaskStateCoordinator coordinator,
            IPathProbeService pathProbe,
            IShellFolderLauncher folderLauncher,
            string? dataDir = null,
            Action? settingsChanged = null,
            Action? syncNowCallback = null,
            Func<string?, string>? testNotifyCallback = null,
            Action? closeBehaviorChangedCallback = null,
            IRemoteSourceService? remoteSourceService = null)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            _probe = pathProbe ?? throw new ArgumentNullException(nameof(pathProbe));
            _launcher = folderLauncher ?? throw new ArgumentNullException(nameof(folderLauncher));
            _remote = remoteSourceService ?? new Workbench.Core.Sync.RemoteSourceService();
            _dataDir = dataDir ?? Path.Combine(Path.GetTempPath(), "wb-csharp-state");
            _settingsChanged = settingsChanged;
            _syncNowCallback = syncNowCallback;
            _testNotifyCallback = testNotifyCallback;
            _closeBehaviorChangedCallback = closeBehaviorChangedCallback;

            ViewModel = new SettingsViewModel(_coordinator);
            PollTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(50) };
            LastValidationError = null;

            InitializeComponent();
            ThemeResources.Attach(this);

            _initializing = true;
            try
            {
                SettingsRootGrid.ItemsSource = ViewModel.Rows;
                ViewModel.SyncRootsFromSettings();
                SettingsSourceGrid.ItemsSource = ViewModel.SourceRows;
                ViewModel.SyncSourcesFromSettings();
                ClearSettingsSourceEditor();

                WorkbenchSettingsModel s = _coordinator.State.Settings;
                _lastRenderedSyncAt = _coordinator.State.LastSync;
                _lastRenderedSyncMessages = (_coordinator.State.SyncMessages ?? new List<string>()).ToArray();
                SettingsPlanRoot.Text = s.PlanRoot ?? string.Empty;
                SettingsSyncMinutes.Text = s.SyncMinutes.ToString(CultureInfo.InvariantCulture);
                SettingsAutoArchiveOnDone.IsChecked = s.AutoArchiveOnDone;
                UpdateShellSettingsInPlace();
                SettingsDataPath.Text = "数据位置：" + _dataDir;
                UpdateRecoveryBanner();
                UpdateLastSyncText();
                UpdateRootSummary();
                UpdateSelectionButtons();
                UpdateRdpHint();
            }
            finally
            {
                _initializing = false;
            }

            SettingsSourceGrid.SelectionChanged += (_, _) =>
            {
                if (_initializing || _disposed || _updatingSourceSelection) return;
                SelectSettingsSourceRow(SettingsSourceGrid.SelectedItem as SettingsRemoteSourceRow);
            };
            SettingsSourceNew.Click += (_, _) => ClearSettingsSourceEditor();
            SettingsSourceSave.Click += (_, _) => SaveSettingsSource(false, false);
            SettingsSourceDelete.Click += (_, _) => RemoveSelectedSource();
            SettingsSourceCred.Click += (_, _) => { _ = SetCredentialAndTestAsync(); };
            SettingsSourceTest.Click += (_, _) => { _ = TestSourceAsync(); };
            SettingsSourceCheck.Click += (_, _) => SaveSettingsSource(true, false);
            SettingsRdpHost.TextChanged += (_, _) =>
            {
                if (!_initializing && !_disposed) UpdateRdpHint();
            };
            SettingsRdpSourceDir.TextChanged += (_, _) =>
            {
                if (!_initializing && !_disposed) UpdateRdpHint();
            };
            SettingsRdpExport.Click += (_, _) => ExportRdpFile();
            SettingsRdpOnceCmd.Click += (_, _) => CopyRdpCommand(true);
            SettingsRdpCopyCmd.Click += (_, _) => CopyRdpCommand(false);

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
                SaveShellSetting(settings =>
                {
                    settings.ConfirmClose = tag == "Ask";
                    settings.CloseToTray = tag != "Exit";
                });
                _closeBehaviorChangedCallback?.Invoke();
                CloseBehaviorChanged?.Invoke(this, EventArgs.Empty);
            };

            SettingsNotifyPopup.Click += (_, _) =>
            {
                SaveShellSetting(settings => settings.NotifyPopup = SettingsNotifyPopup.IsChecked == true);
            };
            SettingsNotifyFlash.Click += (_, _) =>
            {
                SaveShellSetting(settings => settings.NotifyFlash = SettingsNotifyFlash.IsChecked == true);
            };
            SettingsNotifyBalloon.Click += (_, _) =>
            {
                SaveShellSetting(settings => settings.NotifyBalloon = SettingsNotifyBalloon.IsChecked == true);
            };

            SettingsTestNotify.Click += (_, _) =>
            {
                AppendMessage(_testNotifyCallback?.Invoke(null) ?? "未配置测试提醒。");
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
        public ObservableCollection<SettingsRemoteSourceRow> SourceRows => ViewModel.SourceRows;
        public Action<bool>? RequestSyncCheck { get; set; }
        public Func<string, string?>? PickRdpSavePath { get; set; }
        public Func<string, bool>? ConfirmSourceDeleteHook { get; set; }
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
            _credentialGeneration++;
            _testSourceGeneration++;
            try { _credentialCts?.Cancel(); } catch { }
            try { _testSourceCts?.Cancel(); } catch { }
            try { _credentialCts?.Dispose(); } catch { }
            try { _testSourceCts?.Dispose(); } catch { }
            _credentialCts = null;
            _testSourceCts = null;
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
            UpdateSyncStatusInPlace();
        }

        public void ApplyTheme(WorkbenchTheme theme)
        {
            ThemeResources.ApplyGlobalTheme(theme);
            ThemeResources.SwapThemeSlot(Resources, theme);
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
            if (RequestSyncCheck == null)
            {
                _coordinator.State.LastSync = DateTimeOffset.Now.ToString("o");
                _coordinator.State.LastSyncOk = true;
                UpdateLastSyncText();
                UpdateRootSummary();
                AppendMessage("已完成立即检查（强制刷新目录探测）。");
            }
            else
            {
                UpdateRootSummary();
                AppendMessage("已触发立即检查（正在刷新目录探测与同步）…");
            }

            _syncNowCallback?.Invoke();
            SyncNowRequested?.Invoke(this, EventArgs.Empty);
            _settingsChanged?.Invoke();
            RequestSyncCheck?.Invoke(true);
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

        internal void UpdateShellSettingsInPlace()
        {
            bool wasInitializing = _initializing;
            _initializing = true;
            try
            {
                WorkbenchSettingsModel settings = _coordinator.State.Settings;
                SettingsCloseBehavior.SelectedIndex = settings.ConfirmClose ? 0 : (settings.CloseToTray ? 1 : 2);
                SettingsNotifyPopup.IsChecked = settings.NotifyPopup;
                SettingsNotifyFlash.IsChecked = settings.NotifyFlash;
                SettingsNotifyBalloon.IsChecked = settings.NotifyBalloon;
            }
            finally
            {
                _initializing = wasInitializing;
            }
        }

        private void SaveShellSetting(Action<WorkbenchSettingsModel> change)
        {
            if (_initializing || _disposed) return;
            string? message = ShellSettingsSave.TrySave(_coordinator, change);
            UpdateShellSettingsInPlace();
            if (message != null) AppendMessage(message);
            _settingsChanged?.Invoke();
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

        public string? LastSavedSourceId => _lastSavedSourceId;

        private void SelectSettingsSourceRow(SettingsRemoteSourceRow? row)
        {
            if (row == null || _updatingSourceSelection) return;
            _updatingSourceSelection = true;
            try
            {
                SelectSettingsSourceRowCore(row);
            }
            finally
            {
                _updatingSourceSelection = false;
            }
        }

        private void SelectSettingsSourceRowCore(SettingsRemoteSourceRow row)
        {
            RemoteSessionSource? source = RemoteSessionSource.ReadFromSettings(_coordinator.State.Settings)
                .FirstOrDefault(s => string.Equals(s.Id, row.Id, StringComparison.Ordinal));
            if (source == null) return;
            SettingsSourceName.Text = source.Name;
            SettingsSourceUnc.Text = source.UncRoot;
            SettingsSourceUser.Text = source.User ?? string.Empty;
            SettingsSourcePassword.Password = string.Empty;
            SettingsSourceNoPassword.IsChecked = false;
            SettingsSourceEnabled.IsChecked = source.Enabled;
            SettingsSourceJson.IsChecked = source.SameDirJson;
        }

        public void ClearSettingsSourceEditor()
        {
            bool was = _updatingSourceSelection;
            _updatingSourceSelection = true;
            try
            {
                SettingsSourceName.Text = string.Empty;
                SettingsSourceUnc.Text = string.Empty;
                SettingsSourceUser.Text = string.Empty;
                SettingsSourcePassword.Password = string.Empty;
                SettingsSourceNoPassword.IsChecked = false;
                SettingsSourceEnabled.IsChecked = true;
                SettingsSourceJson.IsChecked = true;
                SettingsSourceGrid.SelectedItem = null;
            }
            finally
            {
                _updatingSourceSelection = was;
            }
        }

        public bool SaveSettingsSource(bool checkNow = false, bool keepPassword = false)
        {
            if (_disposed) return false;
            SettingsRemoteSourceRow? selectedRow = SettingsSourceGrid.SelectedItem as SettingsRemoteSourceRow;
            SourceSaveOutcome outcome = SettingsRemoteController.SaveSource(
                _coordinator,
                selectedRow?.Id,
                SettingsSourceName.Text,
                SettingsSourceUnc.Text,
                SettingsSourceUser.Text,
                SettingsSourceEnabled.IsChecked == true,
                SettingsSourceJson.IsChecked == true);
            if (!outcome.Success)
            {
                string message = outcome.ErrorMessage ?? "保存远程来源失败。";
                LastValidationError = message;
                ViewModel.LastValidationError = message;
                SetSourceHint(message, outcome.ErrorBrushKey);
                AppendMessage(message);
                return false;
            }

            string savedId = outcome.SavedId ?? string.Empty;
            string name = outcome.SavedName ?? string.Empty;
            _lastSavedSourceId = savedId;
            string passwordForRetry = SettingsSourcePassword.Password;
            bool emptyPasswordForRetry = SettingsSourceNoPassword.IsChecked == true;
            if (!keepPassword)
            {
                SettingsSourcePassword.Password = string.Empty;
                SettingsSourceNoPassword.IsChecked = false;
            }

            LastValidationError = null;
            ViewModel.LastValidationError = null;
            ViewModel.SyncSourcesFromSettings();

            SettingsRemoteSourceRow? savedRow = SourceRows.FirstOrDefault(r => string.Equals(r.Id, savedId, StringComparison.Ordinal));
            bool wasUpdating = _updatingSourceSelection;
            _updatingSourceSelection = true;
            try
            {
                SettingsSourceGrid.SelectedItem = savedRow;
                if (savedRow != null) SelectSettingsSourceRowCore(savedRow);
                if (keepPassword)
                {
                    SettingsSourcePassword.Password = passwordForRetry;
                    SettingsSourceNoPassword.IsChecked = emptyPasswordForRetry;
                }
            }
            finally
            {
                _updatingSourceSelection = wasUpdating;
            }

            SetSourceHint("已保存远程来源：" + name, "Brush.TextMuted");
            AppendMessage("已保存远程来源：" + name);
            _settingsChanged?.Invoke();
            SettingsSaved?.Invoke(this, EventArgs.Empty);
            if (checkNow) RequestSyncCheck?.Invoke(true);
            return true;
        }

        public bool RemoveSelectedSource()
        {
            if (_disposed || SettingsSourceGrid.SelectedItem is not SettingsRemoteSourceRow row) return false;
            bool confirmed;
            if (ConfirmSourceDeleteHook != null)
            {
                confirmed = ConfirmSourceDeleteHook(row.Name);
            }
            else if (!IsVisible)
            {
                confirmed = true;
            }
            else
            {
                confirmed = MessageBox.Show(Window.GetWindow(this), $"删除测试机来源「{row.Name}」？本地镜像会保留。", "个人工作台",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
            }
            if (!confirmed) return false;

            SourceDeleteOutcome outcome = SettingsRemoteController.RemoveSource(_coordinator, row.Id);
            if (!outcome.Success)
            {
                string message = outcome.ErrorMessage ?? "删除远程来源失败。";
                SetSourceHint(message, "Brush.Red");
                AppendMessage(message);
                return false;
            }

            ClearSettingsSourceEditor();
            ViewModel.SyncSourcesFromSettings();
            UpdateSyncStatusInPlace();
            _settingsChanged?.Invoke();
            SettingsSaved?.Invoke(this, EventArgs.Empty);
            AppendMessage("已删除远程来源：" + row.Name);
            return true;
        }

        public void UpdateSyncStatusInPlace()
        {
            if (_disposed) return;
            WorkbenchSettingsModel s = _coordinator.State.Settings;
            Dictionary<string, RemoteSourceSyncStatus> statuses = RemoteSourceSyncStatus.ReadFromSettings(s);
            foreach (SettingsRemoteSourceRow row in ViewModel.SourceRows)
            {
                row.UpdateStatus(statuses.TryGetValue(row.Id, out RemoteSourceSyncStatus? status) ? status : null);
            }

            UpdateLastSyncText();
            string? currentSyncAt = _coordinator.State.LastSync;
            List<string> syncMessages = _coordinator.State.SyncMessages ?? new List<string>();
            if (syncMessages.Count == 0)
            {
                _lastRenderedSyncAt = currentSyncAt;
                _lastRenderedSyncMessages = Array.Empty<string>();
                return;
            }

            bool sameTimestamp = string.Equals(_lastRenderedSyncAt, currentSyncAt, StringComparison.Ordinal);
            if (sameTimestamp && syncMessages.Count == _lastRenderedSyncMessages.Length)
            {
                bool identical = true;
                for (int i = 0; i < syncMessages.Count; i++)
                {
                    if (!string.Equals(syncMessages[i], _lastRenderedSyncMessages[i], StringComparison.Ordinal))
                    {
                        identical = false;
                        break;
                    }
                }
                if (identical) return;
            }

            int startIndex = 0;
            if (sameTimestamp && syncMessages.Count > _lastRenderedSyncMessages.Length)
            {
                bool isPrefix = true;
                for (int i = 0; i < _lastRenderedSyncMessages.Length; i++)
                {
                    if (!string.Equals(syncMessages[i], _lastRenderedSyncMessages[i], StringComparison.Ordinal))
                    {
                        isPrefix = false;
                        break;
                    }
                }
                if (isPrefix) startIndex = _lastRenderedSyncMessages.Length;
            }

            for (int i = startIndex; i < syncMessages.Count; i++)
            {
                AppendMessage(syncMessages[i]);
            }
            _lastRenderedSyncAt = currentSyncAt;
            _lastRenderedSyncMessages = syncMessages.ToArray();
        }

        public async Task<bool> SetCredentialAndTestAsync()
        {
            if (_disposed) return false;
            string account = (SettingsSourceUser.Text ?? string.Empty).Trim();
            string password = SettingsSourcePassword.Password ?? string.Empty;
            bool allowEmpty = SettingsSourceNoPassword.IsChecked == true && password.Length == 0;

            if (!SaveSettingsSource(false, true)) return false;
            RemoteSessionSource? source = FindSourceById(_lastSavedSourceId);
            if (source == null) return false;

            CancelCredentialOperation();
            var cts = new CancellationTokenSource();
            _credentialCts = cts;
            long gen = ++_credentialGeneration;

            try
            {
                CredentialFlowOutcome outcome = await OffloadAndApply(
                    () => RunCredentialFlow(source, account, password, allowEmpty, cts.Token),
                    o => o).ConfigureAwait(false);

                bool result = false;
                InvokeOnUi(() =>
                {
                    if (_disposed || gen != _credentialGeneration)
                    {
                        result = false;
                        return;
                    }
                    result = ApplyCredentialOutcome(outcome);
                });
                return result;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception ex)
            {
                InvokeOnUi(() =>
                {
                    if (!_disposed && gen == _credentialGeneration)
                    {
                        SetSourceHint("凭据/连接测试失败：" + ex.Message, "Brush.Red");
                        AppendMessage("凭据/连接测试失败：" + ex.Message);
                    }
                });
                return false;
            }
            finally
            {
                if (ReferenceEquals(_credentialCts, cts))
                {
                    _credentialCts = null;
                    try { cts.Dispose(); } catch { }
                }
            }
        }

        public async Task<bool> TestSourceAsync()
        {
            if (_disposed) return false;
            if (!SaveSettingsSource(false, true)) return false;
            RemoteSessionSource? source = FindSourceById(_lastSavedSourceId);
            if (source == null) return false;

            try { _testSourceCts?.Cancel(); } catch { }
            var cts = new CancellationTokenSource();
            _testSourceCts = cts;
            long gen = ++_testSourceGeneration;

            try
            {
                RemoteProbeResult? test = await OffloadAndApply(
                    () => _remote.TestSource(source),
                    r => r).ConfigureAwait(false);

                bool result = false;
                InvokeOnUi(() =>
                {
                    if (_disposed || gen != _testSourceGeneration)
                    {
                        result = false;
                        return;
                    }
                    bool ok = test != null && test.Ok;
                    string message = !string.IsNullOrWhiteSpace(test?.Message)
                        ? test!.Message
                        : (ok ? "共享可访问" : "共享不可访问");
                    SetSourceHint(message, ok ? "Brush.Green" : "Brush.Orange");
                    AppendMessage("测试连接：" + message);
                    result = ok;
                });
                return result;
            }
            catch (Exception ex)
            {
                InvokeOnUi(() =>
                {
                    if (!_disposed && gen == _testSourceGeneration)
                    {
                        SetSourceHint("测试连接失败：" + ex.Message, "Brush.Orange");
                        AppendMessage("测试连接失败：" + ex.Message);
                    }
                });
                return false;
            }
            finally
            {
                if (ReferenceEquals(_testSourceCts, cts))
                {
                    _testSourceCts = null;
                    try { cts.Dispose(); } catch { }
                }
            }
        }

        private void CancelCredentialOperation()
        {
            try { _credentialCts?.Cancel(); } catch { }
            try { _credentialCts?.Dispose(); } catch { }
            _credentialCts = null;
        }

        private bool ApplyCredentialOutcome(CredentialFlowOutcome outcome)
        {
            var (ok, hint, brushKey, clearPassword) = SettingsRemoteController.FormatCredentialOutcome(outcome);
            if (clearPassword)
            {
                SettingsSourcePassword.Password = string.Empty;
                SettingsSourceNoPassword.IsChecked = false;
            }
            SetSourceHint(hint, brushKey);
            AppendMessage(hint);
            return ok;
        }

        private CredentialFlowOutcome RunCredentialFlow(RemoteSessionSource source, string account, string password, bool allowEmpty, CancellationToken ct) =>
            SettingsRemoteController.RunCredentialFlow(_remote, source, account, password, allowEmpty, ct);

        private RemoteSessionSource? FindSourceById(string? id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            return RemoteSessionSource.ReadFromSettings(_coordinator.State.Settings)
                .FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.Ordinal));
        }

        private void InvokeOnUi(Action action)
        {
            if (Dispatcher.CheckAccess()) action();
            else Dispatcher.Invoke(action);
        }

        private static Task<TWork> OffloadAndApply<TWork>(Func<TWork> work, Func<TWork, TWork> apply)
        {
            Task<TWork> background = Task.Run(work);
            return background.ContinueWith(t =>
            {
                TWork value = t.GetAwaiter().GetResult();
                return apply(value);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        private string GetEffectiveLogRoot()
        {
            WorkbenchSettingsModel s = _coordinator.State.Settings;
            if (!string.IsNullOrWhiteSpace(s.LogRoot)) return s.LogRoot!.Trim();
            if (s.LogRoots != null)
            {
                foreach (string r in s.LogRoots)
                {
                    if (!string.IsNullOrWhiteSpace(r)) return r.Trim();
                }
            }
            return string.Empty;
        }

        public void UpdateRdpHint()
        {
            if (_disposed) return;
            var (text, brushKey) = SettingsRemoteController.BuildRdpHint(
                _remote,
                GetEffectiveLogRoot(),
                (SettingsRdpHost.Text ?? string.Empty).Trim());
            SetRdpHint(text, brushKey);
        }

        public bool ExportRdpFile()
        {
            if (_disposed) return false;
            RdpExportPrep prep = SettingsRemoteController.PrepareRdpExport(_remote, GetEffectiveLogRoot(), SettingsRdpHost.Text);
            if (!prep.Success)
            {
                string err = prep.ErrorMessage ?? "导出失败。";
                SetRdpHint(err, "Brush.Orange");
                if (prep.LogMessage) AppendMessage(err);
                return false;
            }

            string? path;
            if (PickRdpSavePath != null)
            {
                path = PickRdpSavePath(prep.SuggestedName);
            }
            else
            {
                var dlg = new Microsoft.Win32.SaveFileDialog
                {
                    Filter = "远程桌面连接|*.rdp|所有文件|*.*",
                    FileName = prep.SuggestedName
                };
                path = dlg.ShowDialog(Window.GetWindow(this)) == true ? dlg.FileName : null;
            }
            if (string.IsNullOrWhiteSpace(path)) return false;

            try
            {
                File.WriteAllText(path, prep.Content, new UTF8Encoding(false));
                string msg = $"已导出 .rdp：{path}（已配置映射本地 {prep.Drive}: 盘）";
                SetRdpHint(msg, "Brush.Green");
                AppendMessage(msg);
                return true;
            }
            catch (Exception ex)
            {
                string msg = "导出失败：" + ex.Message;
                SetRdpHint(msg, "Brush.Red");
                AppendMessage(msg);
                return false;
            }
        }

        public bool CopyRdpCommand(bool once)
        {
            if (_disposed) return false;
            RdpCommandPrep prep = SettingsRemoteController.BuildRdpCommand(
                _remote,
                GetEffectiveLogRoot(),
                SettingsRdpHost.Text,
                SettingsRdpSourceDir.Text,
                once);
            if (!prep.Success)
            {
                SetRdpHint(prep.ErrorMessage ?? "生成命令失败。", "Brush.Orange");
                return false;
            }

            bool copied;
            if (ClipboardWriter != null)
            {
                copied = ClipboardWriter(prep.Command);
            }
            else
            {
                try
                {
                    Clipboard.SetText(prep.Command);
                    copied = true;
                }
                catch
                {
                    copied = false;
                }
            }

            if (!copied)
            {
                SetRdpHint("复制命令失败：剪贴板不可用。", "Brush.Orange");
                return false;
            }

            SetRdpHint($"{prep.Message}。目标：{prep.TargetUnc}", "Brush.Green");
            AppendMessage(prep.Message);
            return true;
        }

        private void SetSourceHint(string text, string brushKey)
        {
            SettingsSourceHint.Text = text;
            SettingsSourceHint.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        }

        private void SetRdpHint(string text, string brushKey)
        {
            SettingsRdpHint.Text = text;
            SettingsRdpHint.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        }
    }
}
