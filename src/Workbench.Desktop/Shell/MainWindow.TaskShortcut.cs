using System;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Features;

namespace Workbench.Desktop.Shell
{
    public partial class MainWindow
    {
        private bool _newTaskDialogOpen;

        private void CreateTaskFromShortcut()
        {
            if (_windowClosed || _newTaskDialogOpen) return;
            _newTaskDialogOpen = true;
            try
            {
                if (IsQuickJumpOpen) CloseQuickJump(restoreFocus: false);

                ITaskStateCoordinator coordinator = _services.TaskCoordinator;
                ITaskDialogService dialog = _services.TaskDialogService ?? new DefaultTaskDialogService();
                TaskModel? task = dialog.ShowAdd(this, coordinator.GetAllTags(includeArchived: true));
                if (task == null) return;

                bool saved = _sharedUndo.TrySaveChange(() => coordinator.AddTask(task));
                StatusText.Text = _sharedUndo.SaveMessage.Length == 0 ? "待办已保存" : _sharedUndo.SaveMessage;
                if (!saved) return;

                if (_pageCache.TryGetValue(WorkbenchPageId.Overview, out var overview) && overview is IShellRefreshable overviewPage)
                    overviewPage.RefreshPage();
                if (_pageCache.TryGetValue(WorkbenchPageId.Todo, out var todo) && todo is IShellRefreshable todoPage)
                    todoPage.RefreshPage();
                OnTasksChanged(this, EventArgs.Empty);
            }
            finally
            {
                _newTaskDialogOpen = false;
            }
        }
    }
}
