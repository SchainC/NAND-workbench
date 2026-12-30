using System.Windows;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Dialogs
{
    public interface IUsageDialogService
    {
        TraeQuotaSnapshot? ShowCalibrationDialog(Window? owner, TraeQuotaSnapshot? current);
    }
}
