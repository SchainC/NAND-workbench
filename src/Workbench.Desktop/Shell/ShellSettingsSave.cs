using System;
using Workbench.Core.Contracts;
using Workbench.Core.Tasks;

namespace Workbench.Desktop.Shell
{
    internal static class ShellSettingsSave
    {
        internal static string? TrySave(ITaskStateCoordinator coordinator, Action<WorkbenchSettingsModel> change)
        {
            WorkbenchSettingsModel settings = coordinator.State.Settings;
            var previous = settings.Clone();
            change(settings);
            try
            {
                coordinator.Save();
                return null;
            }
            catch (Exception ex) when (TaskStateStore.WasPrimaryWritten(ex))
            {
                return "设置已写入，备份复核失败：" + ex.Message;
            }
            catch (Exception ex)
            {
                settings.NotifyPopup = previous.NotifyPopup;
                settings.NotifyFlash = previous.NotifyFlash;
                settings.NotifyBalloon = previous.NotifyBalloon;
                settings.NotifyMuted = previous.NotifyMuted;
                settings.ConfirmClose = previous.ConfirmClose;
                settings.CloseToTray = previous.CloseToTray;
                return "设置未保存，已恢复原值：" + ex.Message;
            }
        }
    }
}
