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
            var existingById = new Dictionary<string, TaskRowItem>(Rows.Count, StringComparer.OrdinalIgnoreCase);
            foreach (TaskRowItem row in Rows)
            {
                existingById[row.Id] = row;
            }

            var desiredIds = new HashSet<string>(desired.Count, StringComparer.OrdinalIgnoreCase);
            int common = 0;
            foreach (TaskRowItem want in desired)
            {
                desiredIds.Add(want.Id);
                if (existingById.ContainsKey(want.Id)) common++;
            }

            int removed = 0;
            foreach (TaskRowItem row in Rows)
            {
                if (!desiredIds.Contains(row.Id)) removed++;
            }

            int added = desired.Count - common;
            if ((Rows.Count + desired.Count >= 40) &&
                (Math.Abs(desired.Count - Rows.Count) >= 32 || added + removed >= 40))
            {
                int updated = 0;
                int changedFields = 0;
                var merged = new List<TaskRowItem>(desired.Count);
                foreach (TaskRowItem want in desired)
                {
                    if (existingById.TryGetValue(want.Id, out TaskRowItem? existing))
                    {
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

                ApplyMergedInPlace(Rows, merged);
                LastSyncResult = new TaskRowSyncResult(
                    TaskRowSyncMode.BatchReset, added, removed, 0, updated, changedFields, 0, common, merged.Count);
            }
            else
            {
                LastSyncResult = _rowSync.Sync(Rows, desired);
            }

            RefreshCount++;
            return LastSyncResult;
        }

        private static void ApplyMergedInPlace(BatchObservableCollection<TaskRowItem> rows, List<TaskRowItem> merged)
        {
            // Positional Replace/RemoveAt/Add keeps virtualized DataGridRow containers alive; Reset recreates them and blows S3 layout budgets.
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
            }

            while (rows.Count > merged.Count) rows.RemoveAt(rows.Count - 1);
        }
    }
}
