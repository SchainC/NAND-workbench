using System.Collections.Generic;
using System.Windows;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Dialogs
{
    public interface ILinkDialogService
    {
        LinkItem? ShowAddEditDialog(Window? owner, LinkItem? existingItem, IReadOnlyList<string> groupNames, ILinkUrlValidator validator);
        string? ShowRenameGroupDialog(Window? owner, string currentGroupName);
        bool ConfirmDelete(Window? owner, LinkItem item);
    }
}
