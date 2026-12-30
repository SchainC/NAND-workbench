using System.Windows;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Dialogs
{
    public sealed class UsageDialogService : IUsageDialogService
    {
        public TraeQuotaSnapshot? ShowCalibrationDialog(Window? owner, TraeQuotaSnapshot? current)
        {
            var dialog = new DialogUsageCalibrationWindow(current);
            return dialog.ShowModal(owner);
        }
    }
}
