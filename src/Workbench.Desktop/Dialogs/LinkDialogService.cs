using System.Collections.Generic;
using System.Windows;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Dialogs
{
    public sealed class LinkDialogService : ILinkDialogService
    {
        public LinkItem? ShowAddEditDialog(Window? owner, LinkItem? existingItem, IReadOnlyList<string> groupNames, ILinkUrlValidator validator)
        {
            var dialog = new DialogLinkWindow(groupNames, validator, existingItem);
            return dialog.ShowModal(owner);
        }

        public string? ShowRenameGroupDialog(Window? owner, string currentGroupName)
        {
            var dialog = new DialogLinkRenameWindow(currentGroupName);
            return dialog.ShowModal(owner);
        }

        public bool ConfirmDelete(Window? owner, LinkItem item)
        {
            string message = "确定删除「" + item.Name + "」？\r\n" + item.Url;
            MessageBoxResult result = owner != null
                ? MessageBox.Show(owner, message, "个人工作台", MessageBoxButton.YesNo, MessageBoxImage.Question)
                : MessageBox.Show(message, "个人工作台", MessageBoxButton.YesNo, MessageBoxImage.Question);
            return result == MessageBoxResult.Yes;
        }
    }
}
