using System;
using System.Collections.Generic;
using Workbench.Core.Contracts;

namespace Workbench.Core.TaskGrid
{
    public sealed class TaskRowSync : ITaskRowSync
    {
        public TaskRowSyncResult Sync(BatchObservableCollection<TaskRowItem> target, IList<TaskRowItem> desired)
        {
            return Sync(target, desired, 60, 20);
        }

        public TaskRowSyncResult Sync(
            BatchObservableCollection<TaskRowItem> target,
            IList<TaskRowItem> desired,
            int resetThresholdRatioPct,
            int resetMinCount)
        {
            if (target == null)
            {
                throw new ArgumentNullException(nameof(target));
            }
            if (desired == null)
            {
                throw new ArgumentNullException(nameof(desired));
            }
            if (resetThresholdRatioPct < 0 || resetThresholdRatioPct > 100)
            {
                throw new ArgumentOutOfRangeException(nameof(resetThresholdRatioPct));
            }
            if (resetMinCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(resetMinCount));
            }

            // 预校验目标集合与期望集合，任何空项、空 ID 或大小写重复 ID 都在修改 target 前抛错。
            var desiredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < desired.Count; i++)
            {
                TaskRowItem? item = desired[i];
                if (item == null)
                {
                    throw new ArgumentException("desired contains a null TaskRowItem at index " + i + ".", nameof(desired));
                }
                if (string.IsNullOrWhiteSpace(item.Id))
                {
                    throw new ArgumentException("desired contains a blank Id at index " + i + ".", nameof(desired));
                }
                if (!desiredIds.Add(item.Id))
                {
                    throw new ArgumentException("desired contains duplicate Id '" + item.Id + "' (case-insensitive).", nameof(desired));
                }
            }

            var existingIndexById = new Dictionary<string, int>(target.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < target.Count; i++)
            {
                TaskRowItem? item = target[i];
                if (item == null)
                {
                    throw new ArgumentException("target contains a null TaskRowItem at index " + i + ".", nameof(target));
                }
                if (string.IsNullOrWhiteSpace(item.Id))
                {
                    throw new ArgumentException("target contains a blank Id at index " + i + ".", nameof(target));
                }
                if (existingIndexById.ContainsKey(item.Id))
                {
                    throw new ArgumentException("target contains duplicate Id '" + item.Id + "' (case-insensitive).", nameof(target));
                }
                existingIndexById[item.Id] = i;
            }

            var commonOldPositions = new List<int>(Math.Min(target.Count, desired.Count));
            for (int i = 0; i < desired.Count; i++)
            {
                if (existingIndexById.TryGetValue(desired[i].Id, out int oldPos))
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
                var merged = new List<TaskRowItem>(desired.Count);
                for (int i = 0; i < desired.Count; i++)
                {
                    TaskRowItem want = desired[i];
                    if (existingIndexById.TryGetValue(want.Id, out int oldPos))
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

            var finalCommonRank = new Dictionary<string, int>(commonCount, StringComparer.OrdinalIgnoreCase);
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
            var liveIndex = new Dictionary<string, int>(target.Count, StringComparer.OrdinalIgnoreCase);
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

                int dest = anchorIdx >= 0
                    ? (oldIdx < anchorIdx ? anchorIdx - 1 : anchorIdx)
                    : target.Count - 1;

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

        public SelectionRestoreResult ResolveSelectionAfterSync(
            IList<TaskRowItem>? currentRows,
            IEnumerable<string>? previousSelectedIds,
            string? previousCurrentId,
            string? previousAnchorId,
            int previousAnchorIndex = -1)
        {
            var selected = new List<TaskRowItem>();
            if (currentRows == null || currentRows.Count == 0)
            {
                return new SelectionRestoreResult(selected, null, null, -1);
            }

            var prevSelectedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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

            var indexById = new Dictionary<string, int>(currentRows.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < currentRows.Count; i++)
            {
                TaskRowItem? row = currentRows[i];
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

            TaskRowItem? currentRow = null;
            if (!string.IsNullOrWhiteSpace(previousCurrentId) && indexById.TryGetValue(previousCurrentId, out int currentIdx))
            {
                currentRow = currentRows[currentIdx];
            }

            TaskRowItem? anchorRow;
            int anchorIndex;
            if (!string.IsNullOrWhiteSpace(previousAnchorId) && indexById.TryGetValue(previousAnchorId, out int foundAnchorIdx))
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
                anchorIndex = (!string.IsNullOrWhiteSpace(anchorRow.Id) && indexById.TryGetValue(anchorRow.Id, out int selIdx))
                    ? selIdx
                    : 0;
            }
            else
            {
                anchorIndex = 0;
                anchorRow = currentRows[0];
            }

            return new SelectionRestoreResult(selected, currentRow, anchorRow, anchorIndex);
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

                prevPos[i] = lo > 0 ? tailPos[lo - 1] : -1;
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
