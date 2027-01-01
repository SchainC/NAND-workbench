using System;
using System.Linq;
using Workbench.Core.Contracts;

namespace Workbench.Core.Tasks
{
    internal static class TaskChangeSave
    {
        public static bool TrySave(ITaskStateCoordinator coordinator, Action change, out string message)
        {
            ArgumentNullException.ThrowIfNull(change);

            WorkbenchStateModel state = coordinator.State;
            var tasks = state.Tasks;
            TaskModel[] originalTasks = tasks.ToArray();
            Action[] restoreTasks = originalTasks.Select(task => task.CaptureRollback()).ToArray();
            var shown = state.Shown;
            var originalShown = shown.ToArray();

            try
            {
                change();
                coordinator.Save();
            }
            catch (Exception ex) when (TaskStateStore.WasPrimaryWritten(ex))
            {
                message = "待办更改已写入，备份复核失败。请检查状态文件。" + Environment.NewLine + ex.Message;
                return true;
            }
            catch (Exception ex)
            {
                foreach (Action restoreTask in restoreTasks) restoreTask();
                tasks.Clear();
                tasks.AddRange(originalTasks);
                state.Tasks = tasks;
                shown.Clear();
                foreach (var entry in originalShown) shown.Add(entry.Key, entry.Value);
                state.Shown = shown;

                message = "待办更改未保存，已恢复原状。请处理以下问题后重试。" + Environment.NewLine + ex.Message;
                return false;
            }

            message = string.Empty;
            return true;
        }
    }
}
