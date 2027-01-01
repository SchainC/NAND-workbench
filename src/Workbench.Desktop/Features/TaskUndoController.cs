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
        public string SaveMessage { get; private set; } = string.Empty;

        public event EventHandler? Changed;

        internal bool TrySaveChange(Action change)
        {
            bool saved = _coordinator.TrySaveTaskChange(change, out string message);
            if (!string.Equals(SaveMessage, message, StringComparison.Ordinal))
            {
                SaveMessage = message;
                RaiseChanged();
            }
            return saved;
        }

        public bool ToggleDone(string taskId, DateTimeOffset? now = null)
        {
            if (string.IsNullOrWhiteSpace(taskId)) return false;
            TaskModel? task = _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, taskId, StringComparison.Ordinal));
            if (task == null) return false;

            var snap = task.Clone();
            bool targetDone = !task.Done;
            bool autoArchive = targetDone && _coordinator.State.Settings.AutoArchiveOnDone;
            bool saved = TrySaveChange(() =>
            {
                _coordinator.SetTaskStatus(taskId, targetDone ? TaskStatusNames.Done : TaskStatusNames.NotStarted, now);
                if (autoArchive) _coordinator.ArchiveTasks(new[] { taskId }, true, now);
            });
            if (!saved) return false;

            string message = !targetDone
                ? $"已将「{task.Title}」恢复为未完成"
                : autoArchive
                    ? $"已将「{task.Title}」完成并归档"
                    : $"已将「{task.Title}」标记为已完成";
            RecordSnapshots(new[] { snap }, message, canQuickArchive: targetDone && !autoArchive);
            return true;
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

        public bool QuickArchive(DateTimeOffset? now = null)
        {
            var ids = new List<string>();
            foreach (TaskModel snap in _snapshots)
            {
                TaskModel? current = _coordinator.State.Tasks.FirstOrDefault(t => string.Equals(t.Id, snap.Id, StringComparison.Ordinal));
                if (current != null && current.Done && current.Archived != true) ids.Add(current.Id);
            }

            if (ids.Count == 0)
            {
                CanQuickArchive = false;
                RaiseChanged();
                return false;
            }

            if (!TrySaveChange(() => _coordinator.ArchiveTasks(ids, true, now))) return false;

            CanQuickArchive = false;
            string firstTitle = _coordinator.State.Tasks.First(t => string.Equals(t.Id, ids[0], StringComparison.Ordinal)).Title;
            Message = ids.Count == 1
                ? $"已将「{firstTitle}」完成并归档"
                : $"已将 {ids.Count} 项待办完成并归档";
            RaiseChanged();
            return true;
        }

        public bool Undo(DateTimeOffset? now = null)
        {
            if (!HasUndo) return false;

            bool saved = TrySaveChange(() =>
            {
                foreach (TaskModel snap in _deleted)
                {
                    bool exists = _coordinator.State.Tasks.Any(t => string.Equals(t.Id, snap.Id, StringComparison.Ordinal));
                    if (exists) _coordinator.UpdateTask(snap.Clone(), now);
                    else _coordinator.AddTask(snap.Clone(), now);
                }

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
            });
            if (!saved) return false;

            Dismiss();
            return true;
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

        private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
    }
}
