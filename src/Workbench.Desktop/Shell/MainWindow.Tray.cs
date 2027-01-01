using System;
using System.Linq;
using Workbench.Core.Contracts;
using Workbench.Desktop.Features.Settings;
using Forms = System.Windows.Forms;

namespace Workbench.Desktop.Shell
{
    public partial class MainWindow
    {
        private Forms.NotifyIcon? _trayIcon;
        private System.Drawing.Icon? _trayIconHandle;
        private bool _ownsTrayIconHandle;
        private bool _noTray;

        public bool NoTray
        {
            get => _noTray;
            set
            {
                if (value == _noTray) return;
                _noTray = value;
                if (value) DisposeTrayIcon();
                else if (_hwndSource != null && !_windowClosed) InitializeTrayIcon();
            }
        }

        public bool NotifyMuted
        {
            get => _services.TaskCoordinator.State.Settings.NotifyMuted;
            set
            {
                if (value != NotifyMuted) SaveTraySettings(settings => settings.NotifyMuted = value);
            }
        }

        public void InitializeTrayIcon()
        {
            if (NoTray || _trayIcon != null) return;

            Forms.ContextMenuStrip? menu = null;
            try
            {
                System.Drawing.Icon? icon = LoadTrayIcon();
                menu = BuildTrayMenu();
                _trayIcon = new Forms.NotifyIcon
                {
                    Text = "个人工作台",
                    Icon = icon ?? System.Drawing.SystemIcons.Application,
                    ContextMenuStrip = menu
                };
                _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(RestoreFromTray));
                _trayIcon.BalloonTipClicked += (_, _) => Dispatcher.BeginInvoke(new Action(RestoreFromTray));
                _trayIcon.Visible = true;
            }
            catch
            {
                DisposeTrayIcon();
                menu?.Dispose();
            }
        }

        public Forms.ContextMenuStrip BuildTrayMenu()
        {
            var menu = new Forms.ContextMenuStrip();

            void UpdateChecks()
            {
                WorkbenchSettingsModel settings = _services.TaskCoordinator.State.Settings;
                ((Forms.ToolStripMenuItem)menu.Items["toggle-popup"]!).Checked = settings.NotifyPopup;
                ((Forms.ToolStripMenuItem)menu.Items["toggle-flash"]!).Checked = settings.NotifyFlash;
                ((Forms.ToolStripMenuItem)menu.Items["toggle-balloon"]!).Checked = settings.NotifyBalloon;
                ((Forms.ToolStripMenuItem)menu.Items["toggle-tray"]!).Checked = !settings.ConfirmClose && settings.CloseToTray;
                ((Forms.ToolStripMenuItem)menu.Items["toggle-mute"]!).Checked = settings.NotifyMuted;
                var themes = (Forms.ToolStripMenuItem)menu.Items["theme"]!;
                ((Forms.ToolStripMenuItem)themes.DropDownItems["theme-light"]!).Checked = CurrentTheme == WorkbenchTheme.Light;
                ((Forms.ToolStripMenuItem)themes.DropDownItems["theme-dark"]!).Checked = CurrentTheme == WorkbenchTheme.Dark;
                var dirs = (Forms.ToolStripMenuItem)menu.Items["dirs"]!;
                dirs.DropDownItems["dir-logs"]!.Enabled = GetCurrentLogRoots().Count != 0;
                menu.Items["restart"]!.Enabled = CanRestartFromTray;
            }

            Forms.ToolStripMenuItem ActionItem(string name, string text, Action action)
            {
                var item = new Forms.ToolStripMenuItem(text) { Name = name };
                item.Click += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_windowClosed) return;
                    action();
                    if (!menu.IsDisposed) UpdateChecks();
                }));
                return item;
            }

            var jump = new Forms.ToolStripMenuItem("快速跳转") { Name = "jump" };
            foreach (WorkbenchPageId page in new[] { WorkbenchPageId.Overview, WorkbenchPageId.Nand,
                         WorkbenchPageId.Bake, WorkbenchPageId.Todo, WorkbenchPageId.Settings })
            {
                jump.DropDownItems.Add(ActionItem("nav-" + page.ToString().ToLowerInvariant(), GetPageTitle(page), () =>
                {
                    RestoreFromTray();
                    NavigateTo(page);
                }));
            }

            var dirs = new Forms.ToolStripMenuItem("打开目录") { Name = "dirs" };
            dirs.DropDownItems.Add(ActionItem("dir-data", "数据目录", () =>
                OpenTrayFolder(_app?.Options.StateDir ?? SyncStateDir, create: true)));
            dirs.DropDownItems.Add(ActionItem("dir-logs", "日志目录", () =>
                OpenTrayFolder(GetCurrentLogRoots().FirstOrDefault(), create: false)));
            dirs.DropDownItems.Add(ActionItem("dir-app", "工作台目录", () =>
                OpenTrayFolder(AppContext.BaseDirectory, create: false)));

            var themes = new Forms.ToolStripMenuItem("外观主题") { Name = "theme" };
            themes.DropDownItems.Add(ActionItem("theme-light", "浅色主题", () => ApplyTheme(WorkbenchTheme.Light)));
            themes.DropDownItems.Add(ActionItem("theme-dark", "深色主题", () => ApplyTheme(WorkbenchTheme.Dark)));

            menu.Items.AddRange(new Forms.ToolStripItem[]
            {
                ActionItem("open", "打开个人工作台", RestoreFromTray),
                ActionItem("scan", "立即检查", RunImmediateCheck),
                jump,
                new Forms.ToolStripSeparator(),
                ActionItem("toggle-popup", "桌面提醒弹窗", () =>
                    SaveTraySettings(settings => settings.NotifyPopup = !settings.NotifyPopup)),
                ActionItem("toggle-flash", "任务栏闪烁", () =>
                    SaveTraySettings(settings => settings.NotifyFlash = !settings.NotifyFlash)),
                ActionItem("toggle-balloon", "Windows 托盘气泡", () =>
                    SaveTraySettings(settings => settings.NotifyBalloon = !settings.NotifyBalloon)),
                ActionItem("toggle-tray", "关闭到托盘", () => SaveTraySettings(settings =>
                {
                    settings.CloseToTray = settings.ConfirmClose || !settings.CloseToTray;
                    settings.ConfirmClose = false;
                })),
                ActionItem("toggle-mute", "静音提醒", () => NotifyMuted = !NotifyMuted),
                new Forms.ToolStripSeparator(),
                dirs,
                themes,
                new Forms.ToolStripSeparator(),
                ActionItem("restart", "重新启动", RestartFromTray),
                ActionItem("exit", "彻底退出", RequestExit)
            });
            menu.Opening += (_, _) => UpdateChecks();
            UpdateChecks();
            return menu;
        }

        private void SaveTraySettings(Action<WorkbenchSettingsModel> change)
        {
            if (_windowClosed) return;

            string? error = ShellSettingsSave.TrySave(_services.TaskCoordinator, change);
            if (error != null) StatusText.Text = error;
            SyncCloseBehaviorFromSettings();
            if (_pageCache.TryGetValue(WorkbenchPageId.Settings, out var view) && view is SettingsView settings)
                settings.UpdateShellSettingsInPlace();
            WakeDueReminderTimer();
        }

        private void OpenTrayFolder(string? path, bool create)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            if (!_services.FolderLauncher.TryOpen(path, create))
            {
                RestoreFromTray();
                StatusText.Text = "无法打开目录：" + path;
            }
        }

        internal Action? QueueApplicationRestart { get; set; }

        private bool CanRestartFromTray => QueueApplicationRestart != null || _app?.CanRestart == true;

        private void RestartFromTray()
        {
            if (!CanRestartFromTray || _closingForExit || _windowClosed) return;
            try
            {
                _services.TaskCoordinator.Save();
                if (QueueApplicationRestart != null) QueueApplicationRestart();
                else _app!.QueueRestart();
            }
            catch (Exception ex)
            {
                RestoreFromTray();
                StatusText.Text = "重新启动失败：" + ex.Message;
                return;
            }
            RequestExit();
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
                if (_ownsTrayIconHandle) _trayIconHandle.Dispose();
                _trayIconHandle = null;
                _ownsTrayIconHandle = false;
            }
        }
    }
}
