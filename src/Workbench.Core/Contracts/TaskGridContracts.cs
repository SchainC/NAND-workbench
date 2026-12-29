using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Workbench.Core.Contracts
{
    public sealed class TaskRowItem : INotifyPropertyChanged
    {
        private string _id = string.Empty;
        private bool _done;
        private bool _isDone;
        private string _kind = string.Empty;
        private string _title = string.Empty;
        private string _workStatusCode = string.Empty;
        private string _workStatusText = string.Empty;
        private bool _hasPriority;
        private string _stars = string.Empty;
        private string _starToolTip = string.Empty;
        private string _tagText = string.Empty;
        private string _dueBucket = string.Empty;
        private string _due = string.Empty;
        private string _dueState = string.Empty;
        private string _sync = string.Empty;
        private string _syncToolTip = string.Empty;
        private bool _hasSyncWarning;
        private string _sourceSync = string.Empty;
        private string _notesGlyph = string.Empty;
        private string _notesToolTip = string.Empty;
        private bool _hasNotes;
        private string _source = string.Empty;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Id
        {
            get => _id;
            set => SetString(ref _id, value, nameof(Id));
        }

        public bool Done
        {
            get => _done;
            set => SetBool(ref _done, value, nameof(Done));
        }

        public bool IsDone
        {
            get => _isDone;
            set => SetBool(ref _isDone, value, nameof(IsDone));
        }

        public string Kind
        {
            get => _kind;
            set => SetString(ref _kind, value, nameof(Kind));
        }

        public string Title
        {
            get => _title;
            set => SetString(ref _title, value, nameof(Title));
        }

        public string WorkStatusCode
        {
            get => _workStatusCode;
            set => SetString(ref _workStatusCode, value, nameof(WorkStatusCode));
        }

        public string WorkStatusText
        {
            get => _workStatusText;
            set => SetString(ref _workStatusText, value, nameof(WorkStatusText));
        }

        public bool HasPriority
        {
            get => _hasPriority;
            set => SetBool(ref _hasPriority, value, nameof(HasPriority));
        }

        public string Stars
        {
            get => _stars;
            set => SetString(ref _stars, value, nameof(Stars));
        }

        public string StarToolTip
        {
            get => _starToolTip;
            set => SetString(ref _starToolTip, value, nameof(StarToolTip));
        }

        public string TagText
        {
            get => _tagText;
            set => SetString(ref _tagText, value, nameof(TagText));
        }

        public string DueBucket
        {
            get => _dueBucket;
            set => SetString(ref _dueBucket, value, nameof(DueBucket));
        }

        public string Due
        {
            get => _due;
            set => SetString(ref _due, value, nameof(Due));
        }

        public string DueState
        {
            get => _dueState;
            set => SetString(ref _dueState, value, nameof(DueState));
        }

        public string Sync
        {
            get => _sync;
            set => SetString(ref _sync, value, nameof(Sync));
        }

        public string SyncToolTip
        {
            get => _syncToolTip;
            set => SetString(ref _syncToolTip, value, nameof(SyncToolTip));
        }

        public bool HasSyncWarning
        {
            get => _hasSyncWarning;
            set => SetBool(ref _hasSyncWarning, value, nameof(HasSyncWarning));
        }

        public string SourceSync
        {
            get => _sourceSync;
            set => SetString(ref _sourceSync, value, nameof(SourceSync));
        }

        public string NotesGlyph
        {
            get => _notesGlyph;
            set => SetString(ref _notesGlyph, value, nameof(NotesGlyph));
        }

        public string NotesToolTip
        {
            get => _notesToolTip;
            set => SetString(ref _notesToolTip, value, nameof(NotesToolTip));
        }

        public bool HasNotes
        {
            get => _hasNotes;
            set => SetBool(ref _hasNotes, value, nameof(HasNotes));
        }

        public string Source
        {
            get => _source;
            set => SetString(ref _source, value, nameof(Source));
        }

        // 任务模型对象桥接引用；CopyFrom 始终无条件刷新，避免原地复用后持有过期引用。
        public object? Task { get; set; }

        public override string ToString() => _title;

        public int CopyFrom(TaskRowItem source)
        {
            if (source == null)
            {
                throw new ArgumentNullException(nameof(source));
            }

            int changed = 0;
            changed += SetString(ref _id, source._id, nameof(Id)) ? 1 : 0;
            changed += SetBool(ref _done, source._done, nameof(Done)) ? 1 : 0;
            changed += SetBool(ref _isDone, source._isDone, nameof(IsDone)) ? 1 : 0;
            changed += SetString(ref _kind, source._kind, nameof(Kind)) ? 1 : 0;
            changed += SetString(ref _title, source._title, nameof(Title)) ? 1 : 0;
            changed += SetString(ref _workStatusCode, source._workStatusCode, nameof(WorkStatusCode)) ? 1 : 0;
            changed += SetString(ref _workStatusText, source._workStatusText, nameof(WorkStatusText)) ? 1 : 0;
            changed += SetBool(ref _hasPriority, source._hasPriority, nameof(HasPriority)) ? 1 : 0;
            changed += SetString(ref _stars, source._stars, nameof(Stars)) ? 1 : 0;
            changed += SetString(ref _starToolTip, source._starToolTip, nameof(StarToolTip)) ? 1 : 0;
            changed += SetString(ref _tagText, source._tagText, nameof(TagText)) ? 1 : 0;
            changed += SetString(ref _dueBucket, source._dueBucket, nameof(DueBucket)) ? 1 : 0;
            changed += SetString(ref _due, source._due, nameof(Due)) ? 1 : 0;
            changed += SetString(ref _dueState, source._dueState, nameof(DueState)) ? 1 : 0;
            changed += SetString(ref _sync, source._sync, nameof(Sync)) ? 1 : 0;
            changed += SetString(ref _syncToolTip, source._syncToolTip, nameof(SyncToolTip)) ? 1 : 0;
            changed += SetBool(ref _hasSyncWarning, source._hasSyncWarning, nameof(HasSyncWarning)) ? 1 : 0;
            changed += SetString(ref _sourceSync, source._sourceSync, nameof(SourceSync)) ? 1 : 0;
            changed += SetString(ref _notesGlyph, source._notesGlyph, nameof(NotesGlyph)) ? 1 : 0;
            changed += SetString(ref _notesToolTip, source._notesToolTip, nameof(NotesToolTip)) ? 1 : 0;
            changed += SetBool(ref _hasNotes, source._hasNotes, nameof(HasNotes)) ? 1 : 0;
            changed += SetString(ref _source, source._source, nameof(Source)) ? 1 : 0;

            Task = source.Task;
            return changed;
        }

        private bool SetString(ref string field, string? value, string propertyName)
        {
            string normalized = value ?? string.Empty;
            if (EqualityComparer<string>.Default.Equals(field, normalized))
            {
                return false;
            }

            field = normalized;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }

        private bool SetBool(ref bool field, bool value, string propertyName)
        {
            if (EqualityComparer<bool>.Default.Equals(field, value))
            {
                return false;
            }

            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }
    }

    public sealed class BatchObservableCollection<T> : ObservableCollection<T>
    {
        public BatchObservableCollection()
        {
        }

        public BatchObservableCollection(IEnumerable<T> collection)
            : base(collection)
        {
        }

        public void ReplaceAll(IList<T>? items)
        {
            CheckReentrancy();
            Items.Clear();
            if (items != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    Items.Add(items[i]);
                }
            }

            OnPropertyChanged(new PropertyChangedEventArgs("Count"));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    public enum TaskRowSyncMode
    {
        NoOp = 0,
        Incremental = 1,
        BatchReset = 2
    }

    public sealed class TaskRowSyncResult
    {
        public TaskRowSyncMode Mode { get; }
        public int AddedCount { get; }
        public int RemovedCount { get; }
        public int MovedCount { get; }
        public int UpdatedItemCount { get; }
        public int ChangedFieldCount { get; }
        public int MinMoves { get; }
        public int CommonCount { get; }
        public int FinalCount { get; }

        public TaskRowSyncResult(
            TaskRowSyncMode mode,
            int addedCount,
            int removedCount,
            int movedCount,
            int updatedItemCount,
            int changedFieldCount,
            int minMoves,
            int commonCount,
            int finalCount)
        {
            Mode = mode;
            AddedCount = addedCount;
            RemovedCount = removedCount;
            MovedCount = movedCount;
            UpdatedItemCount = updatedItemCount;
            ChangedFieldCount = changedFieldCount;
            MinMoves = minMoves;
            CommonCount = commonCount;
            FinalCount = finalCount;
        }
    }

    public sealed class SelectionRestoreResult
    {
        public List<TaskRowItem> SelectedRows { get; }
        public TaskRowItem? CurrentRow { get; }
        public TaskRowItem? AnchorRow { get; }
        public int AnchorIndex { get; }

        public SelectionRestoreResult(
            List<TaskRowItem>? selectedRows,
            TaskRowItem? currentRow,
            TaskRowItem? anchorRow,
            int anchorIndex)
        {
            SelectedRows = selectedRows ?? new List<TaskRowItem>();
            CurrentRow = currentRow;
            AnchorRow = anchorRow;
            AnchorIndex = anchorIndex;
        }
    }

    public interface ITaskRowSync
    {
        TaskRowSyncResult Sync(BatchObservableCollection<TaskRowItem> target, IList<TaskRowItem> desired);

        TaskRowSyncResult Sync(
            BatchObservableCollection<TaskRowItem> target,
            IList<TaskRowItem> desired,
            int resetThresholdRatioPct,
            int resetMinCount);

        SelectionRestoreResult ResolveSelectionAfterSync(
            IList<TaskRowItem>? currentRows,
            IEnumerable<string>? previousSelectedIds,
            string? previousCurrentId,
            string? previousAnchorId,
            int previousAnchorIndex = -1);
    }
}
