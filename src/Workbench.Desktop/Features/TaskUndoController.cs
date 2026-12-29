using System;
using System.Collections.Generic;
using System.Linq;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features
{
    public sealed class TaskUndoController
    {
        private readonly ITaskStateCoordinator _coordinator;
        private List<TaskModel> _snapshots = new List<TaskModel>();
        private List<TaskModel> _deleted = new List<TaskModel>();

        public TaskUndoController(ITaskStateCoordinator coordinator)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        }

        public bool HasUndo { get; private set; }
        public string Message { get; private set; } = string.Empty;
        public bool CanQuickArchive { get; private set; }

        public event EventHandler? Changed;

        public void ToggleDone(string taskId, DateTimeOffset? now = null)
        {
            if (string.IsNullOrWhiteSpace(taskId)) return;
            TaskModel? task = _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));
            if (task == null) return;

            var snap = task.Clone();
            bool targetDone = !task.Done;
            _coordinator.SetTaskStatus(taskId, targetDone ? TaskStatusNames.Done : TaskStatusNames.NotStarted, now);

            _deleted.Clear();
            _snapshots = new List<TaskModel> { snap };
            HasUndo = true;

            if (targetDone)
            {
                if (_coordinator.State.Settings.AutoArchiveOnDone)
                {
                    _coordinator.ArchiveTasks(new[] { taskId }, true, now);
                    CanQuickArchive = false;
                    Message = $"已将「{task.Title}」完成并归档";
                }
                else
                {
                    CanQuickArchive = true;
                    Message = $"已将「{task.Title}」标记为已完成";
                }
            }
            else
            {
                CanQuickArchive = false;
                Message = $"已将「{task.Title}」恢复为未完成";
            }

            SafeSave();
            RaiseChanged();
        }

        public void RecordSnapshots(IEnumerable<TaskModel> before, string message, bool canQuickArchive = false)
        {
            _snapshots = before?.Where(t => t != null).Select(t => t.Clone()).ToList() ?? new List<TaskModel>();
            _deleted.Clear();
            CanQuickArchive = canQuickArchive && _snapshots.Count > 0;
            Message = message ?? string.Empty;
            HasUndo = _snapshots.Count > 0 || Message.Length > 0;
            RaiseChanged();
        }

        public void RecordDeletion(IEnumerable<TaskModel> deleted)
        {
            _deleted = deleted?.Where(t => t != null).Select(t => t.Clone()).ToList() ?? new List<TaskModel>();
            _snapshots.Clear();
            CanQuickArchive = false;
            Message = _deleted.Count == 1
                ? $"已删除「{_deleted[0].Title}」"
                : $"已删除 {_deleted.Count} 项待办";
            HasUndo = _deleted.Count > 0;
            RaiseChanged();
        }

        public void QuickArchive(DateTimeOffset? now = null)
        {
            if (_snapshots.Count == 0)
            {
                CanQuickArchive = false;
                RaiseChanged();
                return;
            }

            var ids = new List<string>();
            foreach (TaskModel snap in _snapshots)
            {
                TaskModel? current = _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, snap.Id, StringComparison.Ordinal));
                if (current != null && current.Done && current.Archived != true) ids.Add(current.Id);
            }

            if (ids.Count > 0) _coordinator.ArchiveTasks(ids, true, now);
            CanQuickArchive = false;
            string firstTitle = _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, ids.FirstOrDefault(), StringComparison.Ordinal))?.Title
                                ?? _snapshots[0].Title;
            Message = ids.Count <= 1
                ? $"已将「{firstTitle}」完成并归档"
                : $"已将 {ids.Count} 项待办完成并归档";
            SafeSave();
            RaiseChanged();
        }

        public void Undo(DateTimeOffset? now = null)
        {
            if (_deleted.Count > 0)
            {
                foreach (TaskModel snap in _deleted)
                {
                    bool exists = _coordinator.State.Tasks.Any(t => string.Equals(t.Id, snap.Id, StringComparison.Ordinal));
                    if (exists) _coordinator.UpdateTask(snap.Clone(), now);
                    else _coordinator.AddTask(snap.Clone(), now);
                }
                SafeSave();
                Dismiss();
                return;
            }

            if (_snapshots.Count == 0) return;
            foreach (TaskModel snap in _snapshots)
            {
                TaskModel? current = _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, snap.Id, StringComparison.Ordinal));
                if (current == null) continue;
                TaskModel restored = current.Clone();
                restored.Status = snap.Status;
                restored.Done = snap.Done;
                restored.CompletedAt = snap.CompletedAt;
                restored.Archived = snap.Archived;
                restored.ArchivedAt = snap.ArchivedAt;
                _coordinator.UpdateTask(restored, now);
            }

            SafeSave();
            Dismiss();
        }

        public void Dismiss()
        {
            _snapshots.Clear();
            _deleted.Clear();
            HasUndo = false;
            CanQuickArchive = false;
            Message = string.Empty;
            RaiseChanged();
        }

        private void SafeSave()
        {
            try { _coordinator.Save(); } catch { }
        }

        private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
    }
}
