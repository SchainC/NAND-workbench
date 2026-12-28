using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Workbench.Runtime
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

        public event PropertyChangedEventHandler PropertyChanged;

        public string Id
        {
            get { return _id; }
            set { SetString(ref _id, value, "Id"); }
        }

        public bool Done
        {
            get { return _done; }
            set { SetBool(ref _done, value, "Done"); }
        }

        public bool IsDone
        {
            get { return _isDone; }
            set { SetBool(ref _isDone, value, "IsDone"); }
        }

        public string Kind
        {
            get { return _kind; }
            set { SetString(ref _kind, value, "Kind"); }
        }

        public string Title
        {
            get { return _title; }
            set { SetString(ref _title, value, "Title"); }
        }

        public string WorkStatusCode
        {
            get { return _workStatusCode; }
            set { SetString(ref _workStatusCode, value, "WorkStatusCode"); }
        }

        public string WorkStatusText
        {
            get { return _workStatusText; }
            set { SetString(ref _workStatusText, value, "WorkStatusText"); }
        }

        public bool HasPriority
        {
            get { return _hasPriority; }
            set { SetBool(ref _hasPriority, value, "HasPriority"); }
        }

        public string Stars
        {
            get { return _stars; }
            set { SetString(ref _stars, value, "Stars"); }
        }

        public string StarToolTip
        {
            get { return _starToolTip; }
            set { SetString(ref _starToolTip, value, "StarToolTip"); }
        }

        public string TagText
        {
            get { return _tagText; }
            set { SetString(ref _tagText, value, "TagText"); }
        }

        public string DueBucket
        {
            get { return _dueBucket; }
            set { SetString(ref _dueBucket, value, "DueBucket"); }
        }

        public string Due
        {
            get { return _due; }
            set { SetString(ref _due, value, "Due"); }
        }

        public string DueState
        {
            get { return _dueState; }
            set { SetString(ref _dueState, value, "DueState"); }
        }

        public string Sync
        {
            get { return _sync; }
            set { SetString(ref _sync, value, "Sync"); }
        }

        public string SyncToolTip
        {
            get { return _syncToolTip; }
            set { SetString(ref _syncToolTip, value, "SyncToolTip"); }
        }

        public bool HasSyncWarning
        {
            get { return _hasSyncWarning; }
            set { SetBool(ref _hasSyncWarning, value, "HasSyncWarning"); }
        }

        public string SourceSync
        {
            get { return _sourceSync; }
            set { SetString(ref _sourceSync, value, "SourceSync"); }
        }

        public string NotesGlyph
        {
            get { return _notesGlyph; }
            set { SetString(ref _notesGlyph, value, "NotesGlyph"); }
        }

        public string NotesToolTip
        {
            get { return _notesToolTip; }
            set { SetString(ref _notesToolTip, value, "NotesToolTip"); }
        }

        public bool HasNotes
        {
            get { return _hasNotes; }
            set { SetBool(ref _hasNotes, value, "HasNotes"); }
        }

        public string Source
        {
            get { return _source; }
            set { SetString(ref _source, value, "Source"); }
        }

        // PowerShell 侧任务对象桥接引用；CopyFrom 始终无条件刷新，避免原地复用后持有过期 PS 对象。
        public object Task { get; set; }

        public override string ToString()
        {
            return _title;
        }

        public int CopyFrom(TaskRowItem source)
        {
            if (source == null)
            {
                throw new ArgumentNullException("source");
            }

            int changed = 0;
            changed += SetString(ref _id, source._id, "Id") ? 1 : 0;
            changed += SetBool(ref _done, source._done, "Done") ? 1 : 0;
            changed += SetBool(ref _isDone, source._isDone, "IsDone") ? 1 : 0;
            changed += SetString(ref _kind, source._kind, "Kind") ? 1 : 0;
            changed += SetString(ref _title, source._title, "Title") ? 1 : 0;
            changed += SetString(ref _workStatusCode, source._workStatusCode, "WorkStatusCode") ? 1 : 0;
            changed += SetString(ref _workStatusText, source._workStatusText, "WorkStatusText") ? 1 : 0;
            changed += SetBool(ref _hasPriority, source._hasPriority, "HasPriority") ? 1 : 0;
            changed += SetString(ref _stars, source._stars, "Stars") ? 1 : 0;
            changed += SetString(ref _starToolTip, source._starToolTip, "StarToolTip") ? 1 : 0;
            changed += SetString(ref _tagText, source._tagText, "TagText") ? 1 : 0;
            changed += SetString(ref _dueBucket, source._dueBucket, "DueBucket") ? 1 : 0;
            changed += SetString(ref _due, source._due, "Due") ? 1 : 0;
            changed += SetString(ref _dueState, source._dueState, "DueState") ? 1 : 0;
            changed += SetString(ref _sync, source._sync, "Sync") ? 1 : 0;
            changed += SetString(ref _syncToolTip, source._syncToolTip, "SyncToolTip") ? 1 : 0;
            changed += SetBool(ref _hasSyncWarning, source._hasSyncWarning, "HasSyncWarning") ? 1 : 0;
            changed += SetString(ref _sourceSync, source._sourceSync, "SourceSync") ? 1 : 0;
            changed += SetString(ref _notesGlyph, source._notesGlyph, "NotesGlyph") ? 1 : 0;
            changed += SetString(ref _notesToolTip, source._notesToolTip, "NotesToolTip") ? 1 : 0;
            changed += SetBool(ref _hasNotes, source._hasNotes, "HasNotes") ? 1 : 0;
            changed += SetString(ref _source, source._source, "Source") ? 1 : 0;

            Task = source.Task;
            return changed;
        }

        private bool SetString(ref string field, string value, string propertyName)
        {
            string normalized = value ?? string.Empty;
            if (EqualityComparer<string>.Default.Equals(field, normalized))
            {
                return false;
            }

            field = normalized;
            OnPropertyChanged(propertyName);
            return true;
        }

        private bool SetBool(ref bool field, bool value, string propertyName)
        {
            if (EqualityComparer<bool>.Default.Equals(field, value))
            {
                return false;
            }

            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        private void OnPropertyChanged(string propertyName)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null)
            {
                handler(this, new PropertyChangedEventArgs(propertyName));
            }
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

        public void ReplaceAll(IList<T> items)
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
        public TaskRowSyncMode Mode { get; private set; }
        public int AddedCount { get; private set; }
        public int RemovedCount { get; private set; }
        public int MovedCount { get; private set; }
        public int UpdatedItemCount { get; private set; }
        public int ChangedFieldCount { get; private set; }
        public int MinMoves { get; private set; }
        public int CommonCount { get; private set; }
        public int FinalCount { get; private set; }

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

    public sealed class TaskSelectionRestoreResult
    {
        public List<TaskRowItem> SelectedRows { get; private set; }
        public TaskRowItem CurrentRow { get; private set; }
        public TaskRowItem AnchorRow { get; private set; }
        public int AnchorIndex { get; private set; }

        public TaskSelectionRestoreResult(
            List<TaskRowItem> selectedRows,
            TaskRowItem currentRow,
            TaskRowItem anchorRow,
            int anchorIndex)
        {
            SelectedRows = selectedRows ?? new List<TaskRowItem>();
            CurrentRow = currentRow;
            AnchorRow = anchorRow;
            AnchorIndex = anchorIndex;
        }
    }

    public static class TaskRowSync
    {
        public static TaskRowSyncResult Sync(
            BatchObservableCollection<TaskRowItem> target,
            IList<TaskRowItem> desired)
        {
            return Sync(target, desired, 60, 20);
        }

        public static TaskRowSyncResult Sync(
            BatchObservableCollection<TaskRowItem> target,
            IList<TaskRowItem> desired,
            int resetThresholdRatioPct,
            int resetMinCount)
        {
            if (target == null) throw new ArgumentNullException("target");
            if (desired == null) throw new ArgumentNullException("desired");
            if (resetThresholdRatioPct < 0 || resetThresholdRatioPct > 100)
            {
                throw new ArgumentOutOfRangeException("resetThresholdRatioPct");
            }
            if (resetMinCount < 0)
            {
                throw new ArgumentOutOfRangeException("resetMinCount");
            }

            // 预校验目标集合与期望集合，任何空项、空 ID 或大小写重复 ID 都在修改 target 前抛错。
            HashSet<string> desiredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < desired.Count; i++)
            {
                TaskRowItem item = desired[i];
                if (item == null)
                {
                    throw new ArgumentException("desired contains a null TaskRowItem at index " + i + ".", "desired");
                }
                if (string.IsNullOrWhiteSpace(item.Id))
                {
                    throw new ArgumentException("desired contains a blank Id at index " + i + ".", "desired");
                }
                if (!desiredIds.Add(item.Id))
                {
                    throw new ArgumentException("desired contains duplicate Id '" + item.Id + "' (case-insensitive).", "desired");
                }
            }

            Dictionary<string, int> existingIndexById = new Dictionary<string, int>(target.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < target.Count; i++)
            {
                TaskRowItem item = target[i];
                if (item == null)
                {
                    throw new ArgumentException("target contains a null TaskRowItem at index " + i + ".", "target");
                }
                if (string.IsNullOrWhiteSpace(item.Id))
                {
                    throw new ArgumentException("target contains a blank Id at index " + i + ".", "target");
                }
                if (existingIndexById.ContainsKey(item.Id))
                {
                    throw new ArgumentException("target contains duplicate Id '" + item.Id + "' (case-insensitive).", "target");
                }
                existingIndexById[item.Id] = i;
            }

            List<int> commonOldPositions = new List<int>(Math.Min(target.Count, desired.Count));
            for (int i = 0; i < desired.Count; i++)
            {
                int oldPos;
                if (existingIndexById.TryGetValue(desired[i].Id, out oldPos))
                {
                    commonOldPositions.Add(oldPos);
                }
            }

            int commonCount = commonOldPositions.Count;
            bool[] lisMask = ComputeLisMask(commonOldPositions);
            int lisLength = 0;
            for (int i = 0; i < commonCount; i++)
            {
                if (lisMask[i])
                {
                    lisLength++;
                }
            }
            int minMoves = commonCount - lisLength;
            int removedCount = target.Count - commonCount;
            int addedCount = desired.Count - commonCount;

            bool useBatchReset =
                (desired.Count > resetMinCount) &&
                (commonCount > 0) &&
                ((long)minMoves * 100L >= (long)resetThresholdRatioPct * (long)commonCount);

            if (useBatchReset)
            {
                int updatedItems = 0;
                int changedFields = 0;
                List<TaskRowItem> merged = new List<TaskRowItem>(desired.Count);
                for (int i = 0; i < desired.Count; i++)
                {
                    TaskRowItem want = desired[i];
                    int oldPos;
                    if (existingIndexById.TryGetValue(want.Id, out oldPos))
                    {
                        TaskRowItem existing = target[oldPos];
                        int changed = existing.CopyFrom(want);
                        if (changed > 0)
                        {
                            updatedItems++;
                            changedFields += changed;
                        }
                        merged.Add(existing);
                    }
                    else
                    {
                        merged.Add(want);
                    }
                }

                target.ReplaceAll(merged);
                return new TaskRowSyncResult(
                    TaskRowSyncMode.BatchReset,
                    addedCount,
                    removedCount,
                    minMoves,
                    updatedItems,
                    changedFields,
                    minMoves,
                    commonCount,
                    target.Count);
            }

            // 增量路径：先从后往前剔除旧项，再仅移动不在 LIS 中的共有项到其首个已就位后继之前（严格最小 Move 次数），最后单遍插入新项并原地 CopyFrom。
            int removedActual = 0;
            for (int i = target.Count - 1; i >= 0; i--)
            {
                if (!desiredIds.Contains(target[i].Id))
                {
                    target.RemoveAt(i);
                    removedActual++;
                }
            }

            Dictionary<string, int> finalCommonRank = new Dictionary<string, int>(commonCount, StringComparer.OrdinalIgnoreCase);
            string[] commonIds = new string[commonCount];
            int rankCursor = 0;
            for (int i = 0; i < desired.Count; i++)
            {
                if (existingIndexById.ContainsKey(desired[i].Id))
                {
                    finalCommonRank[desired[i].Id] = rankCursor;
                    commonIds[rankCursor] = desired[i].Id;
                    rankCursor++;
                }
            }

            bool[] placed = new bool[commonCount];
            for (int i = 0; i < commonCount; i++)
            {
                placed[i] = lisMask[i];
            }

            int[] targetRanks = new int[target.Count];
            Dictionary<string, int> liveIndex = new Dictionary<string, int>(target.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < target.Count; i++)
            {
                string id = target[i].Id;
                liveIndex[id] = i;
                targetRanks[i] = finalCommonRank[id];
            }

            int addedActual = 0;
            int movedActual = 0;
            int updatedItemCount = 0;
            int changedFieldCount = 0;

            for (int r = 0; r < commonCount; r++)
            {
                if (placed[r])
                {
                    continue;
                }

                int oldIdx = liveIndex[commonIds[r]];
                int anchorIdx = -1;
                for (int k = 0; k < target.Count; k++)
                {
                    int kr = targetRanks[k];
                    if (placed[kr] && kr > r)
                    {
                        anchorIdx = k;
                        break;
                    }
                }

                int dest;
                if (anchorIdx >= 0)
                {
                    dest = (oldIdx < anchorIdx) ? (anchorIdx - 1) : anchorIdx;
                }
                else
                {
                    dest = target.Count - 1;
                }

                if (dest != oldIdx)
                {
                    int movingRank = targetRanks[oldIdx];
                    target.Move(oldIdx, dest);
                    movedActual++;
                    if (oldIdx < dest)
                    {
                        for (int k = oldIdx; k < dest; k++)
                        {
                            targetRanks[k] = targetRanks[k + 1];
                            liveIndex[target[k].Id] = k;
                        }
                    }
                    else
                    {
                        for (int k = oldIdx; k > dest; k--)
                        {
                            targetRanks[k] = targetRanks[k - 1];
                            liveIndex[target[k].Id] = k;
                        }
                    }
                    targetRanks[dest] = movingRank;
                    liveIndex[target[dest].Id] = dest;
                }

                placed[r] = true;
            }

            for (int i = 0; i < desired.Count; i++)
            {
                TaskRowItem want = desired[i];
                if (i < target.Count && string.Equals(target[i].Id, want.Id, StringComparison.OrdinalIgnoreCase))
                {
                    int changed = target[i].CopyFrom(want);
                    if (changed > 0)
                    {
                        updatedItemCount++;
                        changedFieldCount += changed;
                    }
                }
                else
                {
                    target.Insert(i, want);
                    addedActual++;
                }
            }

            TaskRowSyncMode mode = (addedActual == 0 && removedActual == 0 && movedActual == 0 && changedFieldCount == 0)
                ? TaskRowSyncMode.NoOp
                : TaskRowSyncMode.Incremental;

            return new TaskRowSyncResult(
                mode,
                addedActual,
                removedActual,
                movedActual,
                updatedItemCount,
                changedFieldCount,
                minMoves,
                commonCount,
                target.Count);
        }

        public static TaskSelectionRestoreResult ResolveSelectionAfterSync(
            IList<TaskRowItem> currentRows,
            IEnumerable<string> previousSelectedIds,
            string previousCurrentId,
            string previousAnchorId)
        {
            return ResolveSelectionAfterSync(currentRows, previousSelectedIds, previousCurrentId, previousAnchorId, -1);
        }

        public static TaskSelectionRestoreResult ResolveSelectionAfterSync(
            IList<TaskRowItem> currentRows,
            IEnumerable<string> previousSelectedIds,
            string previousCurrentId,
            string previousAnchorId,
            int previousAnchorIndex)
        {
            List<TaskRowItem> selected = new List<TaskRowItem>();
            if (currentRows == null || currentRows.Count == 0)
            {
                return new TaskSelectionRestoreResult(selected, null, null, -1);
            }

            HashSet<string> prevSelectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (previousSelectedIds != null)
            {
                foreach (string id in previousSelectedIds)
                {
                    if (!string.IsNullOrWhiteSpace(id))
                    {
                        prevSelectedSet.Add(id);
                    }
                }
            }

            Dictionary<string, int> indexById = new Dictionary<string, int>(currentRows.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < currentRows.Count; i++)
            {
                TaskRowItem row = currentRows[i];
                if (row == null)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(row.Id) && !indexById.ContainsKey(row.Id))
                {
                    indexById[row.Id] = i;
                }

                if (!string.IsNullOrWhiteSpace(row.Id) && prevSelectedSet.Contains(row.Id))
                {
                    selected.Add(row);
                }
            }

            TaskRowItem currentRow = null;
            int currentIdx;
            if (!string.IsNullOrWhiteSpace(previousCurrentId) && indexById.TryGetValue(previousCurrentId, out currentIdx))
            {
                currentRow = currentRows[currentIdx];
            }

            TaskRowItem anchorRow = null;
            int anchorIndex = -1;
            int foundAnchorIdx;
            if (!string.IsNullOrWhiteSpace(previousAnchorId) && indexById.TryGetValue(previousAnchorId, out foundAnchorIdx))
            {
                anchorIndex = foundAnchorIdx;
                anchorRow = currentRows[foundAnchorIdx];
            }
            else if (previousAnchorIndex >= 0)
            {
                anchorIndex = Math.Min(previousAnchorIndex, currentRows.Count - 1);
                anchorRow = currentRows[anchorIndex];
            }
            else if (selected.Count > 0)
            {
                anchorRow = selected[0];
                int selIdx;
                anchorIndex = (!string.IsNullOrWhiteSpace(anchorRow.Id) && indexById.TryGetValue(anchorRow.Id, out selIdx)) ? selIdx : 0;
            }
            else
            {
                anchorIndex = 0;
                anchorRow = currentRows[0];
            }

            return new TaskSelectionRestoreResult(selected, currentRow, anchorRow, anchorIndex);
        }

        private static bool[] ComputeLisMask(List<int> values)
        {
            int n = values.Count;
            bool[] inLis = new bool[n];
            if (n == 0)
            {
                return inLis;
            }

            int[] tailPos = new int[n];
            int[] prevPos = new int[n];
            int tailLen = 0;
            for (int i = 0; i < n; i++)
            {
                int v = values[i];
                int lo = 0;
                int hi = tailLen;
                while (lo < hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    if (values[tailPos[mid]] < v)
                    {
                        lo = mid + 1;
                    }
                    else
                    {
                        hi = mid;
                    }
                }

                prevPos[i] = (lo > 0) ? tailPos[lo - 1] : -1;
                tailPos[lo] = i;
                if (lo == tailLen)
                {
                    tailLen++;
                }
            }

            int cur = tailPos[tailLen - 1];
            while (cur >= 0)
            {
                inLis[cur] = true;
                cur = prevPos[cur];
            }

            return inLis;
        }
    }
}
