using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Workbench.Core.Contracts;
using Workbench.Core.TaskGrid;
using Xunit;

namespace Workbench.Tests.Core.M1
{
    [Trait("Category", "Core")]
    public sealed class TaskRowSyncTests
    {
        private readonly ITaskRowSync _sync = new TaskRowSync();

        private static TaskRowItem MakeRow(string id, string? title = null, string dueBucket = "Normal", bool done = false, object? taskObj = null) =>
            new TaskRowItem
            {
                Id = id,
                Title = title ?? ("Task " + id),
                DueBucket = dueBucket,
                Done = done,
                IsDone = done,
                Kind = "个人",
                WorkStatusCode = done ? "Done" : "InProgress",
                WorkStatusText = done ? "已完成" : "进行中",
                Task = taskObj ?? new { id, v = 1 }
            };

        [Fact]
        public void NullNormalization_AndNoOp_RefreshesTaskBridgeWithoutEvents()
        {
            var nullRow = new TaskRowItem { Title = null!, Source = null! };
            Assert.Equal(string.Empty, nullRow.Title);
            Assert.Equal(string.Empty, nullRow.Source);

            var col = new BatchObservableCollection<TaskRowItem>();
            var t1v1 = new object();
            var t2v1 = new object();
            _sync.Sync(col, new[] { MakeRow("t1", "One", taskObj: t1v1), MakeRow("t2", "Two", taskObj: t2v1) });

            var colActions = new List<NotifyCollectionChangedAction>();
            col.CollectionChanged += (_, e) => colActions.Add(e.Action);
            var propEvents = new List<string>();
            foreach (TaskRowItem r in col)
            {
                string idCap = r.Id;
                r.PropertyChanged += (_, e) => propEvents.Add($"{idCap}.{e.PropertyName}");
            }

            var t1v2 = new object();
            var t2v2 = new object();
            TaskRowSyncResult res = _sync.Sync(col, new[] { MakeRow("t1", "One", taskObj: t1v2), MakeRow("t2", "Two", taskObj: t2v2) });

            Assert.Equal(TaskRowSyncMode.NoOp, res.Mode);
            Assert.Empty(colActions);
            Assert.Empty(propEvents);
            Assert.Same(t1v2, col[0].Task);
            Assert.Same(t2v2, col[1].Task);

            // Edit 2 fields in t2
            TaskRowSyncResult edit = _sync.Sync(col, new[]
            {
                MakeRow("t1", "One", taskObj: t1v2),
                MakeRow("t2", "Two-Updated", "Overdue", taskObj: t2v2)
            });

            Assert.Equal(TaskRowSyncMode.Incremental, edit.Mode);
            Assert.Equal(1, edit.UpdatedItemCount);
            Assert.Equal(2, edit.ChangedFieldCount);
            Assert.Empty(colActions);
            Assert.Equal(new[] { "t2.Title", "t2.DueBucket" }, propEvents);
        }

        [Fact]
        public void OutOfOrderIncremental_ReusesCaseInsensitiveInstances()
        {
            var col = new BatchObservableCollection<TaskRowItem>();
            _sync.Sync(col, new[] { MakeRow("A", "A0"), MakeRow("B", "B0"), MakeRow("C", "C0"), MakeRow("D", "D0"), MakeRow("E", "E0") });
            TaskRowItem refA = col[0], refB = col[1], refD = col[3], refE = col[4];

            TaskRowSyncResult res = _sync.Sync(col, new[]
            {
                MakeRow("D", "D1"),
                MakeRow("X", "X1"),
                MakeRow("B", "B1"),
                MakeRow("a", "A1"),
                MakeRow("Y", "Y1"),
                MakeRow("E", "E1")
            });

            Assert.Equal(TaskRowSyncMode.Incremental, res.Mode);
            Assert.Equal("D,X,B,a,Y,E", string.Join(",", col.Select(r => r.Id)));
            Assert.Same(refD, col[0]);
            Assert.Same(refB, col[2]);
            Assert.Same(refA, col[3]);
            Assert.Same(refE, col[5]);
            Assert.Equal("A1", col[3].Title);
        }

        [Fact]
        public void HeadInsert_40Rows_StaysIncrementalWithZeroMoves()
        {
            var col = new BatchObservableCollection<TaskRowItem>();
            var initial = Enumerable.Range(0, 40).Select(i => MakeRow($"T{i:D2}")).ToList();
            _sync.Sync(col, initial);

            var actions = new List<NotifyCollectionChangedAction>();
            col.CollectionChanged += (_, e) => actions.Add(e.Action);

            var desired = new List<TaskRowItem> { MakeRow("HEAD") };
            desired.AddRange(initial.Select(r => MakeRow(r.Id, r.Title)));

            TaskRowSyncResult res = _sync.Sync(col, desired);
            Assert.Equal(TaskRowSyncMode.Incremental, res.Mode);
            Assert.Equal(0, res.MinMoves);
            Assert.Equal(0, res.MovedCount);
            Assert.DoesNotContain(NotifyCollectionChangedAction.Reset, actions);
            Assert.Equal(1, actions.Count(a => a == NotifyCollectionChangedAction.Add));
            Assert.Equal(41, col.Count);
        }

        [Fact]
        public void FullReverse_40Rows_UsesSingleBatchReset_AndReusesAllInstances()
        {
            var col = new BatchObservableCollection<TaskRowItem>();
            var initial = Enumerable.Range(0, 40).Select(i => MakeRow($"R{i:D2}", $"Orig {i}")).ToList();
            _sync.Sync(col, initial);
            Dictionary<string, TaskRowItem> origRefs = col.ToDictionary(r => r.Id, r => r);

            var actions = new List<NotifyCollectionChangedAction>();
            var colProps = new List<string>();
            col.CollectionChanged += (_, e) => actions.Add(e.Action);
            ((System.ComponentModel.INotifyPropertyChanged)col).PropertyChanged += (_, e) => colProps.Add(e.PropertyName ?? string.Empty);

            var reversed = Enumerable.Range(0, 40).Reverse().Select(i => MakeRow($"R{i:D2}", $"Rev {i}")).ToList();
            TaskRowSyncResult res = _sync.Sync(col, reversed);

            Assert.Equal(TaskRowSyncMode.BatchReset, res.Mode);
            Assert.Equal(new[] { NotifyCollectionChangedAction.Reset }, actions);
            Assert.Equal(1, colProps.Count(p => p == "Count"));
            Assert.Equal(1, colProps.Count(p => p == "Item[]"));
            Assert.Equal("R39", col[0].Id);
            Assert.Equal("Rev 39", col[0].Title);
            Assert.All(col, r => Assert.Same(origRefs[r.Id], r));

            // Selection restore & fallbacks
            SelectionRestoreResult restored = _sync.ResolveSelectionAfterSync(col, new[] { "R02", "R15", "R38", "MISSING" }, "R15", "R10");
            Assert.Equal("R38,R15,R02", string.Join(",", restored.SelectedRows.Select(r => r.Id)));
            Assert.Equal("R15", restored.CurrentRow?.Id);
            Assert.Equal("R10", restored.AnchorRow?.Id);
            Assert.Equal(29, restored.AnchorIndex);

            SelectionRestoreResult fallbackIdx = _sync.ResolveSelectionAfterSync(col, Array.Empty<string>(), "", "GONE", 99);
            Assert.Equal(39, fallbackIdx.AnchorIndex);
            Assert.Equal("R00", fallbackIdx.AnchorRow?.Id);

            SelectionRestoreResult fallbackSel = _sync.ResolveSelectionAfterSync(col, new[] { "R10" }, "", "GONE", -1);
            Assert.Equal("R10", fallbackSel.AnchorRow?.Id);

            SelectionRestoreResult fallbackFirst = _sync.ResolveSelectionAfterSync(col, Array.Empty<string>(), "", "GONE", -1);
            Assert.Equal(0, fallbackFirst.AnchorIndex);
            Assert.Equal("R39", fallbackFirst.AnchorRow?.Id);

            SelectionRestoreResult emptyRestore = _sync.ResolveSelectionAfterSync(Array.Empty<TaskRowItem>(), new[] { "a" }, "a", "a", 0);
            Assert.Empty(emptyRestore.SelectedRows);
            Assert.Null(emptyRestore.CurrentRow);
            Assert.Null(emptyRestore.AnchorRow);
            Assert.Equal(-1, emptyRestore.AnchorIndex);
        }

        [Fact]
        public void Rotate200Rows_UsesExactlyOneMove()
        {
            var col = new BatchObservableCollection<TaskRowItem>();
            var initial = Enumerable.Range(0, 200).Select(i => MakeRow($"R{i:D3}")).ToList();
            _sync.Sync(col, initial);
            Dictionary<string, TaskRowItem> refs = col.ToDictionary(r => r.Id, r => r);

            var actions = new List<NotifyCollectionChangedAction>();
            col.CollectionChanged += (_, e) => actions.Add(e.Action);

            var headToTail = Enumerable.Range(1, 199).Select(i => MakeRow($"R{i:D3}")).Concat(new[] { MakeRow("R000") }).ToList();
            TaskRowSyncResult r1 = _sync.Sync(col, headToTail);
            Assert.Equal(TaskRowSyncMode.Incremental, r1.Mode);
            Assert.Equal(1, r1.MinMoves);
            Assert.Equal(1, r1.MovedCount);
            Assert.Equal(new[] { NotifyCollectionChangedAction.Move }, actions);
            Assert.All(col, r => Assert.Same(refs[r.Id], r));

            _sync.Sync(col, initial);
            actions.Clear();

            var tailToHead = new[] { MakeRow("R199") }.Concat(Enumerable.Range(0, 199).Select(i => MakeRow($"R{i:D3}"))).ToList();
            TaskRowSyncResult r2 = _sync.Sync(col, tailToHead);
            Assert.Equal(TaskRowSyncMode.Incremental, r2.Mode);
            Assert.Equal(1, r2.MinMoves);
            Assert.Equal(1, r2.MovedCount);
            Assert.Equal(new[] { NotifyCollectionChangedAction.Move }, actions);
            Assert.All(col, r => Assert.Same(refs[r.Id], r));
        }

        [Fact]
        public void InvalidInputs_ThrowBeforeMutatingTarget()
        {
            var col = new BatchObservableCollection<TaskRowItem>(new[] { MakeRow("a"), MakeRow("b") });
            var beforeIds = col.Select(r => r.Id).ToArray();

            Assert.Throws<ArgumentNullException>(() => _sync.Sync(null!, Array.Empty<TaskRowItem>()));
            Assert.Throws<ArgumentNullException>(() => _sync.Sync(col, null!));
            Assert.Throws<ArgumentOutOfRangeException>(() => _sync.Sync(col, Array.Empty<TaskRowItem>(), -1, 20));
            Assert.Throws<ArgumentOutOfRangeException>(() => _sync.Sync(col, Array.Empty<TaskRowItem>(), 101, 20));
            Assert.Throws<ArgumentOutOfRangeException>(() => _sync.Sync(col, Array.Empty<TaskRowItem>(), 60, -1));

            Assert.Throws<ArgumentException>(() => _sync.Sync(col, new TaskRowItem[] { null! }));
            Assert.Throws<ArgumentException>(() => _sync.Sync(col, new[] { MakeRow("   ") }));
            Assert.Throws<ArgumentException>(() => _sync.Sync(col, new[] { MakeRow("x"), MakeRow("X") }));

            Assert.Equal(beforeIds, col.Select(r => r.Id).ToArray());

            var badTarget = new BatchObservableCollection<TaskRowItem>(new[] { MakeRow("dup"), MakeRow("DUP") });
            Assert.Throws<ArgumentException>(() => _sync.Sync(badTarget, new[] { MakeRow("z") }));
            Assert.Equal(2, badTarget.Count);
        }
    }
}
