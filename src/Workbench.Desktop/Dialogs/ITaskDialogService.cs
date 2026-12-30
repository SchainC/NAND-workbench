using System;
using System.Collections.Generic;
using System.Windows;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Dialogs
{
    public interface ITaskDialogService
    {
        TaskModel? ShowAdd(Window? owner, IEnumerable<string>? suggestedTags = null);
        TaskModel? ShowEdit(Window? owner, TaskModel existing, IEnumerable<string>? suggestedTags = null);
    }

    public sealed class DefaultTaskDialogService : ITaskDialogService
    {
        public TaskModel? ShowAdd(Window? owner, IEnumerable<string>? suggestedTags = null)
        {
            var dlg = new DialogTaskWindow(null, suggestedTags)
            {
                Owner = owner,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
            };
            return dlg.ShowModal(owner);
        }

        public TaskModel? ShowEdit(Window? owner, TaskModel existing, IEnumerable<string>? suggestedTags = null)
        {
            var dlg = new DialogTaskWindow(existing, suggestedTags)
            {
                Owner = owner,
                WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
            };
            return dlg.ShowModal(owner);
        }
    }
}
