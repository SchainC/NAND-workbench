using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Workbench.Core.Contracts;
using Workbench.Core.TaskGrid;
using Workbench.Core.UsedBlocks;
using Workbench.Desktop.Features.Dppm;
using Workbench.Desktop.Features.Todo;
using Workbench.Desktop.Features.UsedBlocks;
using Workbench.Desktop.Shell;
using Xunit;

namespace Workbench.Tests.Desktop
{
    [Trait("Category", "UI")]
    public sealed class UsedBlocksTodoDppmReviewFixesTests
    {
        [Fact]
        public void UsedBlocks_ServiceNotes_AreUsedAsSingleSourceWithoutDuplication()
        {
            var service = new UsedBlocksService();
            var vm = new UsedBlocksViewModel(service);
            vm.AddScriptFiles(new[] { @"C:\scripts\scriptA.json" });
            vm.WriteDiesToSelection(vm.Jobs.ToList(), "1-2");

            const string scanSummary = "共扫描 12 个 CSV，匹配 10 个，跳过 2 个。";
            string scriptSection =
                "脚本 1：scriptA.json\r\n路径：C:\\scripts\\scriptA.json\r\nDie：1-2\r\n有效 case：3\r\n忽略项：\r\n  无";
            var plan = new UsedBlockAnalysisResult
            {
                ExcelPath = @"C:\books\input.xlsx",
                DataSourceCount = 1,
                CsvCount = 12,
                MatchedCsvCount = 10,
                SkippedCsvCount = 2,
                SkippedCsvExamples = new[] { @"C:\data\bad name.csv" },
                ScriptJobCount = 1,
                ValidCaseCount = 3,
                JobStatuses = new[] { "3 个 case · 通过" },
                TotalAdded = 6,
                Notes = new[]
                {
                    "校验通过\r\n\r\n脚本：1\r\n有效 case：3\r\n忽略的配置项：0\r\n更新 CE / Die 组合：2\r\n新增 block 记录：6\r\n已存在的 block 记录：0\r\n原列中将去除的重复条目：0",
                    "测试数据\r\n" + scanSummary + "\r\n扫描目录\r\nC:\\csv",
                    "跳过的 CSV 示例\r\nC:\\data\\bad name.csv",
                    scriptSection,
                    service.GetHelpText()
                }
            };

            vm.ShowPlan(plan);

            Assert.Equal(1, CountOccurrences(vm.Notes, "校验通过"));
            Assert.Equal(1, CountOccurrences(vm.Notes, scanSummary));
            Assert.Equal(1, CountOccurrences(vm.Notes, "共扫描"));
            Assert.Equal(1, CountOccurrences(vm.Notes, "处理规则"));
            Assert.Equal(1, CountOccurrences(vm.Notes, "脚本 1：scriptA.json"));
            Assert.Equal(1, CountOccurrences(vm.Notes, "跳过的 CSV 示例"));
            Assert.Contains("忽略项", vm.Notes);
        }

        [Fact]
        public void UsedBlocks_EmptyPlanNotes_FallbackBuildsEachSectionOnce()
        {
            var service = new UsedBlocksService();
            var vm = new UsedBlocksViewModel(service);
            vm.AddScriptFiles(new[] { @"C:\scripts\scriptA.json" });
            vm.WriteDiesToSelection(vm.Jobs.ToList(), "3");

            const string scanSummary = "共扫描 5 个 CSV，匹配 4 个，跳过 1 个。";
            var plan = new UsedBlockAnalysisResult
            {
                ExcelPath = @"C:\books\input.xlsx",
                DataSourceCount = 1,
                CsvCount = 5,
                MatchedCsvCount = 4,
                SkippedCsvCount = 1,
                SkippedCsvExamples = new[] { @"C:\data\skip.csv" },
                ScriptJobCount = 1,
                ValidCaseCount = 2,
                JobStatuses = new[] { "2 个 case · 通过" },
                Notes = Array.Empty<string>()
            };

            vm.ShowPlan(plan);

            Assert.Equal(1, CountOccurrences(vm.Notes, "校验通过"));
            Assert.Equal(1, CountOccurrences(vm.Notes, scanSummary));
            Assert.Equal(1, CountOccurrences(vm.Notes, "处理规则"));
            Assert.Equal(1, CountOccurrences(vm.Notes, "脚本 1：scriptA.json"));
            Assert.Equal(1, CountOccurrences(vm.Notes, "skip.csv"));
        }

        [Fact]
        public void Todo_500Rows_PureReverseAndFieldSort_EmitZeroResetAndExactOrderAndFields()
        {
            var now = new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.FromHours(8));
            var coord = new StubTodoCoordinator();
            var initial = Enumerable.Range(0, 500).Select(i => new TaskRowItem
            {
                Id = $"T{i:D4}",
                Title = $"Initial {i:D4}",
                Stars = (i % 5).ToString(),
                Due = now.AddHours(i).ToString("O"),
                WorkStatusText = "未开始"
            }).ToList();
            coord.DesiredRows = initial;

            var vm = new TodoViewModel(coord, new TaskRowSync());
            vm.Refresh(now);
            Assert.Equal(500, vm.Rows.Count);
            var instances = vm.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);

            int resets = 0;
            vm.Rows.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
            };

            // 1) Pure reverse of 500 rows (would trigger TaskRowSync BatchReset by default).
            List<TaskRowItem> reversed = initial.AsEnumerable().Reverse()
                .Select(r => CloneRow(r)).ToList();
            coord.DesiredRows = reversed;
            TaskRowSyncResult reverseResult = vm.Refresh(now);

            Assert.Equal(0, resets);
            Assert.Equal(TaskRowSyncMode.Incremental, reverseResult.Mode);
            Assert.Equal(0, reverseResult.AddedCount);
            Assert.Equal(0, reverseResult.RemovedCount);
            Assert.Equal(500, reverseResult.CommonCount);
            Assert.Equal(499, reverseResult.MinMoves);
            Assert.Equal(reverseResult.MinMoves, reverseResult.MovedCount);
            AssertRowsMatch(vm.Rows, reversed);
            Assert.All(vm.Rows, row => Assert.Same(instances[row.Id], row));

            // 2) Field-driven sort with simultaneous field updates, still pure reorder (no add/remove).
            List<TaskRowItem> fieldSorted = initial
                .OrderBy(r => int.Parse(r.Stars))
                .ThenByDescending(r => r.Id, StringComparer.Ordinal)
                .Select(r =>
                {
                    TaskRowItem clone = CloneRow(r);
                    clone.Title = "Sorted-" + clone.Title;
                    clone.WorkStatusText = "排序后";
                    return clone;
                })
                .ToList();
            Assert.False(reversed.Select(r => r.Id).SequenceEqual(fieldSorted.Select(r => r.Id)));

            resets = 0;
            coord.DesiredRows = fieldSorted;
            TaskRowSyncResult fieldResult = vm.Refresh(now);

            Assert.Equal(0, resets);
            Assert.Equal(TaskRowSyncMode.Incremental, fieldResult.Mode);
            Assert.Equal(0, fieldResult.AddedCount);
            Assert.Equal(0, fieldResult.RemovedCount);
            AssertRowsMatch(vm.Rows, fieldSorted);
            Assert.All(vm.Rows, row => Assert.Same(instances[row.Id], row));
        }

        [Fact]
        public void Todo_TwoRowSwap_ReportsSingleMoveAndPreservesAllRows()
        {
            var now = new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.FromHours(8));
            var coord = new StubTodoCoordinator
            {
                DesiredRows = new List<TaskRowItem>
                {
                    MakeRow("A", "Alpha"),
                    MakeRow("B", "Beta")
                }
            };
            var vm = new TodoViewModel(coord, new TaskRowSync());
            vm.Refresh(now);
            TaskRowItem instA = vm.Rows[0];
            TaskRowItem instB = vm.Rows[1];

            int resets = 0;
            int moveEvents = 0;
            vm.Rows.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
                if (e.Action == NotifyCollectionChangedAction.Move) moveEvents++;
            };

            coord.DesiredRows = new List<TaskRowItem>
            {
                MakeRow("B", "Beta-edited"),
                MakeRow("A", "Alpha")
            };
            TaskRowSyncResult swap = vm.Refresh(now);

            Assert.Equal(0, resets);
            Assert.Equal(1, moveEvents);
            Assert.Equal(TaskRowSyncMode.Incremental, swap.Mode);
            Assert.Equal(1, swap.MovedCount);
            Assert.Equal(1, swap.MinMoves);
            Assert.Equal(2, swap.CommonCount);
            Assert.Equal(0, swap.AddedCount);
            Assert.Equal(0, swap.RemovedCount);
            Assert.Equal(new[] { "B", "A" }, vm.Rows.Select(r => r.Id).ToArray());
            Assert.Same(instB, vm.Rows[0]);
            Assert.Same(instA, vm.Rows[1]);
            Assert.Equal("Beta-edited", vm.Rows[0].Title);

            moveEvents = 0;
            TaskRowSyncResult noop = vm.Refresh(now);
            Assert.Equal(0, moveEvents);
            Assert.Equal(0, noop.MovedCount);
            Assert.Equal(0, noop.MinMoves);
            Assert.Equal(TaskRowSyncMode.NoOp, noop.Mode);

            // Two-row swap embedded inside a 50-row list (ApplyMergedInPlace path).
            var many = Enumerable.Range(0, 50).Select(i => MakeRow($"R{i:D2}", "Row " + i)).ToList();
            var coordMany = new StubTodoCoordinator { DesiredRows = many };
            var vmMany = new TodoViewModel(coordMany, new TaskRowSync());
            vmMany.Refresh(now);
            var manyRefs = vmMany.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
            int manyResets = 0;
            vmMany.Rows.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset) manyResets++;
            };

            var swappedMany = many.Select(CloneRow).ToList();
            TaskRowItem tmp = swappedMany[20];
            swappedMany[20] = swappedMany[21];
            swappedMany[21] = tmp;
            coordMany.DesiredRows = swappedMany;
            TaskRowSyncResult embeddedSwap = vmMany.Refresh(now);

            Assert.Equal(0, manyResets);
            Assert.Equal(1, embeddedSwap.MovedCount);
            Assert.Equal(1, embeddedSwap.MinMoves);
            AssertRowsMatch(vmMany.Rows, swappedMany);
            Assert.All(vmMany.Rows, row => Assert.Same(manyRefs[row.Id], row));
        }

        [Fact]
        public void Todo_CyclicShiftAndMixedAddRemoveProduceExactElementsWithoutReset()
        {
            var now = new DateTimeOffset(2027, 1, 1, 11, 0, 0, TimeSpan.FromHours(8));

            // Cyclic shift [A,B,C,D] -> [B,C,D,A]
            var coord = new StubTodoCoordinator
            {
                DesiredRows = new List<TaskRowItem> { MakeRow("A"), MakeRow("B"), MakeRow("C"), MakeRow("D") }
            };
            var vm = new TodoViewModel(coord, new TaskRowSync());
            vm.Refresh(now);
            var refs = vm.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
            int resets = 0;
            vm.Rows.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
            };

            List<TaskRowItem> cycled = new List<TaskRowItem> { MakeRow("B"), MakeRow("C"), MakeRow("D"), MakeRow("A") };
            coord.DesiredRows = cycled;
            TaskRowSyncResult cycResult = vm.Refresh(now);
            Assert.Equal(0, resets);
            Assert.Equal(1, cycResult.MovedCount);
            Assert.Equal(1, cycResult.MinMoves);
            AssertRowsMatch(vm.Rows, cycled);
            Assert.All(vm.Rows, row => Assert.Same(refs[row.Id], row));

            // Full reverse of 4 rows from a clean [A,B,C,D] baseline
            var revCoord = new StubTodoCoordinator
            {
                DesiredRows = new List<TaskRowItem> { MakeRow("A"), MakeRow("B"), MakeRow("C"), MakeRow("D") }
            };
            var revVm = new TodoViewModel(revCoord, new TaskRowSync());
            revVm.Refresh(now);
            var revRefs = revVm.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
            int revResets = 0;
            revVm.Rows.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset) revResets++;
            };

            List<TaskRowItem> rev4 = new List<TaskRowItem> { MakeRow("D"), MakeRow("C"), MakeRow("B"), MakeRow("A") };
            revCoord.DesiredRows = rev4;
            TaskRowSyncResult revResult = revVm.Refresh(now);
            Assert.Equal(0, revResets);
            Assert.Equal(revResult.MinMoves, revResult.MovedCount);
            Assert.Equal(3, revResult.MinMoves);
            AssertRowsMatch(revVm.Rows, rev4);
            Assert.All(revVm.Rows, row => Assert.Same(revRefs[row.Id], row));

            // Mixed removals (B, D), additions (X, Y) and reorder [E, X, A, Y, C]
            var freshCoord = new StubTodoCoordinator
            {
                DesiredRows = new List<TaskRowItem>
                {
                    MakeRow("A"), MakeRow("B"), MakeRow("C"), MakeRow("D"), MakeRow("E")
                }
            };
            var mixedVm = new TodoViewModel(freshCoord, new TaskRowSync());
            mixedVm.Refresh(now);
            var mixedRefs = mixedVm.Rows.ToDictionary(r => r.Id, StringComparer.Ordinal);
            int mixedResets = 0;
            mixedVm.Rows.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset) mixedResets++;
            };

            List<TaskRowItem> mixed = new List<TaskRowItem>
            {
                MakeRow("E", "E-new"), MakeRow("X", "Added X"), MakeRow("A", "A-new"), MakeRow("Y", "Added Y"), MakeRow("C")
            };
            freshCoord.DesiredRows = mixed;
            TaskRowSyncResult mixedResult = mixedVm.Refresh(now);
            Assert.Equal(0, mixedResets);
            Assert.Equal(TaskRowSyncMode.Incremental, mixedResult.Mode);
            Assert.Equal(2, mixedResult.AddedCount);
            Assert.Equal(2, mixedResult.RemovedCount);
            Assert.Equal(3, mixedResult.CommonCount);
            AssertRowsMatch(mixedVm.Rows, mixed);
            Assert.Same(mixedRefs["E"], mixedVm.Rows[0]);
            Assert.Same(mixedRefs["A"], mixedVm.Rows[2]);
            Assert.Same(mixedRefs["C"], mixedVm.Rows[4]);
        }

        [Fact]
        public void Dppm_DirtyEditsClearFileMessage_LoadSaveAndImportMessagesRemainIntact() => StaRunner.Run(() =>
        {
            ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            Window? host = null;
            DppmView? view = null;
            try
            {
                const string ownedPath = @"C:\books\owned-review.xlsx";
                const string externalPath = @"C:\books\external-review.xlsx";
                var store = new FakeDppmWorkbookStore();
                store.Books[ownedPath] = new DppmWorkbookData
                {
                    IsOwned = true,
                    Confidence = 0.95m,
                    Rows = new System.Collections.ObjectModel.ObservableCollection<DppmBatchRow>
                    {
                        new DppmBatchRow { Total = "10000", Defective = "1", Target = "500", Lot = "LOT-1" }
                    }
                };
                store.Books[externalPath] = new DppmWorkbookData
                {
                    IsOwned = false,
                    Confidence = 0.95m,
                    Rows = new System.Collections.ObjectModel.ObservableCollection<DppmBatchRow>
                    {
                        new DppmBatchRow { Total = "20000", Defective = "2", Target = "500", Lot = "EXT-1" }
                    }
                };
                var dialogs = new FakeDppmFileDialogService
                {
                    NextOpenPath = ownedPath,
                    NextSavePath = ownedPath,
                    ConfirmDiscardResult = true
                };

                view = new DppmView(new Workbench.Core.Dppm.DppmEngine(), store, dialogs);
                host = new Window { Width = 1400, Height = 900, ShowInTaskbar = false, Content = view };
                host.Show();
                StaRunner.PumpLayout();

                TextBlock message = Find<TextBlock>(view, "DppmFileMessage");

                // Owned load + save messages
                view.OpenWorkbook();
                Assert.Equal("已加载专用工作簿。", message.Text);

                view.SaveWorkbook(false);
                Assert.False(view.Dirty);
                Assert.Equal("已保存批次记录。", message.Text);

                // 1) Confidence dirty edit clears saved message
                Find<TextBox>(view, "DppmBatchConfidence").Text = "92";
                Assert.True(view.Dirty);
                Assert.Equal(string.Empty, message.Text);

                // Save again, then add batch
                view.SaveWorkbook(false);
                Assert.Equal("已保存批次记录。", message.Text);
                Find<TextBox>(view, "DppmTotal").Text = "10000";
                Find<TextBox>(view, "DppmDefective").Text = "2";
                Find<TextBox>(view, "DppmTarget").Text = "500";
                StaRunner.PumpLayout();
                int rowsBeforeAdd = view.Rows.Count;
                view.AddToBatch();
                Assert.Equal(rowsBeforeAdd + 1, view.Rows.Count);
                Assert.True(view.Dirty);
                Assert.Equal(string.Empty, message.Text);

                // Save again, then remove row
                view.SaveWorkbook(false);
                Assert.Equal("已保存批次记录。", message.Text);
                view.RemoveRows(new[] { view.Rows[0] });
                Assert.True(view.Dirty);
                Assert.Equal(string.Empty, message.Text);

                // Save again, then real grid cell edit commit
                view.SaveWorkbook(false);
                Assert.Equal("已保存批次记录。", message.Text);
                DppmBatchRow editTarget = view.Rows[0];
                DataGrid grid = Find<DataGrid>(view, "DppmGrid");
                DataGridColumn lotColumn = grid.Columns.First(c => Equals(c.Header, "批次号"));
                grid.ScrollIntoView(editTarget, lotColumn);
                grid.Focus();
                grid.UpdateLayout();
                StaRunner.PumpLayout();
                grid.SelectedItem = editTarget;
                grid.CurrentCell = new DataGridCellInfo(editTarget, lotColumn);
                Assert.True(grid.BeginEdit());
                StaRunner.PumpLayout();
                DependencyObject? rowContainer = grid.ItemContainerGenerator.ContainerFromItem(editTarget);
                Assert.NotNull(rowContainer);
                DataGridCell? lotCell = DescendantsOf(rowContainer!).OfType<DataGridCell>().FirstOrDefault(c => c.Column == lotColumn);
                Assert.NotNull(lotCell);
                TextBox? editor = DescendantsOf(lotCell!).OfType<TextBox>().FirstOrDefault();
                if (editor == null)
                {
                    StaRunner.Pump(30);
                    StaRunner.PumpLayout();
                    editor = DescendantsOf(lotCell!).OfType<TextBox>().FirstOrDefault();
                }
                Assert.NotNull(editor);
                editor!.Text = "LOT-CELL-EDITED";
                Assert.True(view.CommitEdits());
                StaRunner.PumpLayout();
                Assert.Equal("LOT-CELL-EDITED", editTarget.Lot);
                Assert.True(view.Dirty);
                Assert.Equal(string.Empty, message.Text);

                // Direct SetDirty(true) path as well
                view.SaveWorkbook(false);
                Assert.Equal("已保存批次记录。", message.Text);
                view.ViewModel.SetDirty(true);
                Assert.Equal(string.Empty, message.Text);

                // External workbook import message must survive the import's own SetDirty(true)
                dialogs.NextOpenPath = externalPath;
                view.OpenWorkbook();
                Assert.True(view.Dirty);
                Assert.Equal(string.Empty, view.Path);
                Assert.Equal("已导入外部工作簿；保存时请选择新文件。", message.Text);

                // Subsequent dirty edit after external import clears import prompt too
                view.ViewModel.SetDirty(true);
                Assert.Equal(string.Empty, message.Text);

                view.Dispose();
            }
            finally
            {
                if (host != null) host.Close();
                view?.Dispose();
                ThemeResources.ApplyGlobalTheme(WorkbenchTheme.Light);
            }
        });

        private static TaskRowItem MakeRow(string id, string? title = null) => new TaskRowItem
        {
            Id = id,
            Title = title ?? ("Task " + id),
            Kind = TaskKind.Manual,
            Stars = "★",
            WorkStatusText = "未开始"
        };

        private static TaskRowItem CloneRow(TaskRowItem source)
        {
            var clone = new TaskRowItem();
            clone.CopyFrom(source);
            return clone;
        }

        private static void AssertRowsMatch(IReadOnlyList<TaskRowItem> actual, IReadOnlyList<TaskRowItem> expected)
        {
            Assert.Equal(expected.Count, actual.Count);
            Assert.Equal(expected.Select(r => r.Id).ToArray(), actual.Select(r => r.Id).ToArray());
            Assert.Equal(actual.Count, actual.Select(r => r.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.Equal(expected[i].Title, actual[i].Title);
                Assert.Equal(expected[i].Stars, actual[i].Stars);
                Assert.Equal(expected[i].Due, actual[i].Due);
                Assert.Equal(expected[i].WorkStatusText, actual[i].WorkStatusText);
                Assert.Equal(expected[i].Done, actual[i].Done);
            }
        }

        private static int CountOccurrences(string text, string needle)
        {
            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(needle)) return 0;
            int count = 0;
            int index = 0;
            while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
            {
                count++;
                index += needle.Length;
            }
            return count;
        }

        private static T Find<T>(FrameworkElement root, string name) where T : class =>
            root.FindName(name) as T ?? throw new InvalidOperationException("Missing control: " + name);

        private static IEnumerable<DependencyObject> DescendantsOf(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                yield return child;
                foreach (DependencyObject nested in DescendantsOf(child)) yield return nested;
            }
        }

        private sealed class StubTodoCoordinator : ITaskStateCoordinator
        {
            public List<TaskRowItem> DesiredRows { get; set; } = new List<TaskRowItem>();
            public WorkbenchStateModel State => new WorkbenchStateModel();
            public bool RecoveryRequired => false;
            public bool RecoveredFromBackup => false;
            public string RecoveryNotice => string.Empty;
            public IReadOnlySet<string> SessionCompletedIds => new HashSet<string>();
            public DateTime? NextDueBoundaryUtc => null;
            public string NandOverdueSignature => string.Empty;

            public List<TaskRowItem> BuildTodoRows(TaskFilterQuery query, DateTimeOffset now) =>
                DesiredRows.Select(CloneRow).ToList();

            public StateLoadResult Load() => throw new NotSupportedException();
            public void Save() => throw new NotSupportedException();
            public TaskModel CreateTask(string title, DateTimeOffset? due = null, string kind = TaskKind.Manual, string notes = "", TaskBindingModel? binding = null, TaskBakeModel? bake = null, bool autoSync = false, DateTimeOffset? now = null, string status = TaskStatusNames.NotStarted, int priority = 0, IEnumerable<string>? tags = null) => throw new NotSupportedException();
            public TaskModel AddTask(TaskModel task, DateTimeOffset? now = null) => throw new NotSupportedException();
            public TaskModel UpdateTask(TaskModel task, DateTimeOffset? now = null) => throw new NotSupportedException();
            public bool SetTaskStatus(string taskId, string status, DateTimeOffset? now = null) => throw new NotSupportedException();
            public int ArchiveTasks(IEnumerable<string> taskIds, bool archived, DateTimeOffset? now = null) => throw new NotSupportedException();
            public int DeleteTasks(IEnumerable<string> taskIds) => throw new NotSupportedException();
            public TaskViewsSnapshot ComputeViews(DateTimeOffset now) => throw new NotSupportedException();
            public List<TaskModel> QueryTasks(TaskFilterQuery query, DateTimeOffset now) => throw new NotSupportedException();
            public List<TaskRowItem> BuildOverviewTestRows(TaskSortMode sortMode, DateTimeOffset now) => throw new NotSupportedException();
            public List<TaskRowItem> BuildOverviewPersonalRows(TaskSortMode sortMode, DateTimeOffset now) => throw new NotSupportedException();
            public List<string> GetAllTags(bool includeArchived = false) => throw new NotSupportedException();
            public string? RegisterNandCompletion(string taskId, string status, string lastEventTime, DateTimeOffset? now = null) => throw new NotSupportedException();
            public List<TaskModel> GetDueReminders(DateTimeOffset now) => throw new NotSupportedException();
            public void RegisterShownReminders(IEnumerable<TaskModel> tasks, DateTimeOffset now) => throw new NotSupportedException();
            public TaskTickResult EvaluateTimeTick(DateTimeOffset now) => throw new NotSupportedException();
            public List<string> NormalizeLogRoots(IEnumerable<string>? roots) => throw new NotSupportedException();
            public List<string> ParseTags(string? text) => throw new NotSupportedException();
            public string FormatStars(int priority) => throw new NotSupportedException();
            public DateTimeOffset GetQuickDue(string preset, DateTime localDay) => throw new NotSupportedException();
        }
    }
}
