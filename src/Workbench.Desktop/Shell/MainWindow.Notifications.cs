using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using Workbench.Core.Contracts;
using Forms = System.Windows.Forms;

namespace Workbench.Desktop.Shell
{
    public partial class MainWindow
    {
        private const uint FlashTaskbarButton = 2;
        private const int WindowsAcceptsNotifications = 5;

        private readonly HashSet<(string Id, string? Due)> _signalledPendingReminders = new();
        internal Func<bool>? ReminderForegroundProbe { get; set; }
        internal Func<ReminderNotificationItem, bool>? TrayBalloonSender { get; set; }
        internal Func<bool>? TaskbarFlasher { get; set; }

        private string ShowTestReminder(string? taskId)
        {
            if (NotifyMuted) return "提醒已静音，未发送测试提醒。";

            bool requested = DispatchReminder(new ReminderNotificationItem
            {
                TaskId = taskId ?? string.Empty,
                Title = "测试提醒",
                TaskTitle = "个人工作台提醒预览",
                Status = "测试",
                Detail = "这是一条来自设置页的测试提醒。"
            });
            return requested ? "已触发测试提醒。" : "当前没有可用的提醒方式。";
        }

        private bool DispatchReminder(ReminderNotificationItem item)
        {
            if (_windowClosed || NotifyMuted) return false;
            bool popup = _services.TaskCoordinator.State.Settings.NotifyPopup;
            if (popup) ShowReminderPopup(item);
            return SignalWindowsReminder(item) || popup;
        }

        private void SignalPendingDueReminders(IReadOnlyList<TaskModel> dueReminders)
        {
            if (NotifyMuted) return;

            TaskModel[] newReminders = dueReminders.Where(task => !_signalledPendingReminders.Contains((task.Id, task.Due))).ToArray();
            if (newReminders.Length == 0 || !SignalDueReminderBatch(newReminders)) return;

            // Native alerts can be suppressed by Windows. Keep the due tasks pending for the in-app strip.
            foreach (TaskModel task in newReminders) _signalledPendingReminders.Add((task.Id, task.Due));
        }

        private bool SignalDueReminderBatch(IReadOnlyList<TaskModel> dueReminders)
        {
            if (NotifyMuted) return false;

            return SignalWindowsReminder(new ReminderNotificationItem
            {
                TaskId = dueReminders.Count == 1 ? dueReminders[0].Id : string.Empty,
                Title = "到期提醒（" + dueReminders.Count + "）",
                TaskTitle = string.Join("、", dueReminders.Select(task => task.Title)),
                Status = "到期"
            });
        }

        private bool SignalWindowsReminder(ReminderNotificationItem item)
        {
            WorkbenchSettingsModel settings = _services.TaskCoordinator.State.Settings;
            bool balloon = settings.NotifyBalloon && (TrayBalloonSender?.Invoke(item) ?? TryShowTrayBalloon(item));
            bool flashed = settings.NotifyFlash && !(ReminderForegroundProbe?.Invoke() ?? IsReminderWindowForeground()) &&
                (TaskbarFlasher?.Invoke() ?? TryFlashTaskbar());
            return balloon || flashed;
        }

        private bool IsReminderWindowForeground() =>
            IsVisible && WindowState != WindowState.Minimized &&
            (IsActive || (_hwndSource != null && _hwndSource.Handle == GetForegroundWindow()));

        private bool AllowWindowsReminder => _app != null && !_app.Options.SmokeMode &&
            string.IsNullOrWhiteSpace(_app.Options.BenchOutPath);

        private bool TryFlashTaskbar()
        {
            if (!AllowWindowsReminder || !IsVisible || _hwndSource == null) return false;
            var info = new FlashInfo
            {
                Size = (uint)Marshal.SizeOf<FlashInfo>(),
                Window = _hwndSource.Handle,
                Flags = FlashTaskbarButton,
                Count = 3
            };
            FlashWindowEx(ref info);
            return true;
        }

        private bool TryShowTrayBalloon(ReminderNotificationItem item)
        {
            if (!AllowWindowsReminder || _trayIcon is not { Visible: true } ||
                SHQueryUserNotificationState(out int state) != 0 || state != WindowsAcceptsNotifications)
            {
                return false;
            }

            string body = string.IsNullOrEmpty(item.Detail)
                ? item.TaskTitle
                : item.TaskTitle + Environment.NewLine + item.Detail;
            try
            {
                _trayIcon.ShowBalloonTip(5000, item.Title, string.IsNullOrWhiteSpace(body) ? item.Title : body,
                    Forms.ToolTipIcon.Info);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FlashInfo
        {
            public uint Size;
            public IntPtr Window;
            public uint Flags;
            public uint Count;
            public uint Timeout;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FlashWindowEx(ref FlashInfo info);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int state);
    }
}
