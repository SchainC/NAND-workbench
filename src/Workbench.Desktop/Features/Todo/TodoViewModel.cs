using System;
using System.Collections.Generic;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Todo
{
    public sealed class TodoViewModel
    {
        private readonly ITaskStateCoordinator _coordinator;
        private readonly ITaskRowSync _rowSync;

        public TodoViewModel(ITaskStateCoordinator coordinator, ITaskRowSync rowSync)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            _rowSync = rowSync ?? throw new ArgumentNullException(nameof(rowSync));
            Rows = new BatchObservableCollection<TaskRowItem>();
        }

        public BatchObservableCollection<TaskRowItem> Rows { get; }
        public TaskFilterBucket Bucket { get; set; } = TaskFilterBucket.All;
        public bool ShowArchived { get; set; }
        public string? SearchText { get; set; } = string.Empty;
        public string? StatusFilter { get; set; }
        public string? TagFilter { get; set; }
        public TaskSortMode SortMode { get; set; } = TaskSortMode.DueAsc;
        public TaskRowSyncResult? LastSyncResult { get; private set; }
        public int RefreshCount { get; private set; }

        public TaskFilterQuery BuildQuery()
        {
            return new TaskFilterQuery
            {
                Bucket = Bucket,
                ShowArchived = ShowArchived,
                SearchText = string.IsNullOrWhiteSpace(SearchText) ? null : SearchText!.Trim(),
                StatusFilter = string.IsNullOrWhiteSpace(StatusFilter) || string.Equals(StatusFilter, "All", StringComparison.OrdinalIgnoreCase) ? null : StatusFilter,
                TagFilter = string.IsNullOrWhiteSpace(TagFilter) ? null : TagFilter,
                SortMode = SortMode
            };
        }

        public void SetFilter(TaskFilterBucket bucket)
        {
            Bucket = bucket;
            ShowArchived = false;
        }

        public TaskRowSyncResult Refresh(DateTimeOffset now)
        {
            List<TaskRowItem> desired = _coordinator.BuildTodoRows(BuildQuery(), now);
            var existingIndexById = new Dictionary<string, int>(Rows.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Rows.Count; i++)
            {
                existingIndexById[Rows[i].Id] = i;
            }

            var commonOldPositions = new List<int>(Math.Min(Rows.Count, desired.Count));
            foreach (TaskRowItem want in desired)
            {
                if (existingIndexById.TryGetValue(want.Id, out int oldIndex))
                {
                    commonOldPositions.Add(oldIndex);
                }
            }

            int common = commonOldPositions.Count;
            int added = desired.Count - common;
            int removed = Rows.Count - common;
            if ((Rows.Count + desired.Count >= 40) &&
                (Math.Abs(desired.Count - Rows.Count) >= 32 || added + removed >= 40))
            {
                int updated = 0;
                int changedFields = 0;
                var merged = new List<TaskRowItem>(desired.Count);
                foreach (TaskRowItem want in desired)
                {
                    if (existingIndexById.TryGetValue(want.Id, out int oldIndex))
                    {
                        TaskRowItem existing = Rows[oldIndex];
                        int changed = existing.CopyFrom(want);
                        if (changed > 0)
                        {
                            updated++;
                            changedFields += changed;
                        }
                        merged.Add(existing);
                    }
                    else
                    {
                        merged.Add(want);
                    }
                }

                int minMoves = common - ComputeLisLength(commonOldPositions);
                int moved = 0;
                if (added == 0 && minMoves == 0)
                {
                    // A narrower filter with the same sort only needs removals.
                    int keep = commonOldPositions.Count - 1;
                    for (int i = Rows.Count - 1; i >= 0; i--)
                    {
                        if (keep >= 0 && i == commonOldPositions[keep]) keep--;
                        else Rows.RemoveAt(i);
                    }
                }
                else
                {
                    moved = ApplyMergedInPlace(Rows, merged, existingIndexById);
                }
                LastSyncResult = new TaskRowSyncResult(
                    TaskRowSyncMode.Incremental, added, removed, moved, updated, changedFields, minMoves, common, Rows.Count);
            }
            else
            {
                LastSyncResult = _rowSync.Sync(Rows, desired);
            }

            RefreshCount++;
            return LastSyncResult;
        }

        private static int ComputeLisLength(List<int> positions)
        {
            var tails = new int[positions.Count];
            int length = 0;
            foreach (int position in positions)
            {
                int index = Array.BinarySearch(tails, 0, length, position);
                if (index < 0) index = ~index;
                tails[index] = position;
                if (index == length) length++;
            }
            return length;
        }

        private static int ApplyMergedInPlace(
            BatchObservableCollection<TaskRowItem> rows, List<TaskRowItem> merged,
            Dictionary<string, int> existingIndexById)
        {
            // Positional Replace/RemoveAt/Add keeps virtualized DataGridRow containers alive; Reset recreates them and blows S3 layout budgets.
            int moved = 0;
            for (int k = 0; k < merged.Count; k++)
            {
                if (k < rows.Count)
                {
                    if (ReferenceEquals(rows[k], merged[k])) continue;
                    int otherIndex = -1;
                    for (int j = k + 1; j < rows.Count; j++)
                    {
                        if (ReferenceEquals(rows[j], merged[k]))
                        {
                            otherIndex = j;
                            break;
                        }
                    }
                    if (otherIndex > k) rows.RemoveAt(otherIndex);
                    rows[k] = merged[k];
                }
                else
                {
                    rows.Add(merged[k]);
                }

                // A common row was explicitly repositioned, including rows displaced by an earlier Replace.
                if (existingIndexById.ContainsKey(merged[k].Id)) moved++;
            }

            while (rows.Count > merged.Count) rows.RemoveAt(rows.Count - 1);
            return moved;
        }
    }
}
