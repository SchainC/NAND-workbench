using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Workbench.Core.Contracts;
using Workbench.Core.Tasks;
using Xunit;

namespace Workbench.Tests.Core.M2
{
    [Trait("Category", "Core")]
    public sealed class TaskStateCoordinatorTests : IDisposable
    {
        private readonly string _runDir;

        public TaskStateCoordinatorTests()
        {
            _runDir = Path.Combine(Path.GetTempPath(), "wb-m2-coord-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_runDir);
        }

        public void Dispose()
        {
            if (Directory.Exists(_runDir))
            {
                try { Directory.Delete(_runDir, recursive: true); } catch { }
            }
        }

        private TaskStateCoordinator CreateCoordinator(string name = "default")
        {
            string dir = Path.Combine(_runDir, name);
            Directory.CreateDirectory(dir);
            var store = new TaskStateStore(dir);
            var coord = new TaskStateCoordinator(store);
            coord.Load();
            return coord;
        }

        private static DateTimeOffset LocalAt(int year, int month, int day, int hour, int minute)
        {
            var local = new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Unspecified);
            return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
        }

        [Fact]
        public void ComputeViews_ExcludesProvisionalAndNullDueFromTodayWeekOverdueAndUsesMonToSunWeek()
        {
            var coord = CreateCoordinator("views");
            // Wednesday 2026-12-30 12:00 local -> Mon 2026-12-28 .. Sun 2027-01-03
            DateTimeOffset now = LocalAt(2026, 12, 30, 12, 0);

            TaskModel overdueThisWeek = coord.CreateTask("本周逾期", LocalAt(2026, 12, 29, 10, 0), now: now);
            TaskModel overdueLastWeek = coord.CreateTask("上周逾期", LocalAt(2026, 12, 27, 23, 0), now: now);
            TaskModel todayTask = coord.CreateTask("今日任务", LocalAt(2026, 12, 30, 18, 0), now: now);
            TaskModel sundayTask = coord.CreateTask("周日任务", LocalAt(2027, 1, 3, 23, 59), now: now);
            TaskModel nextMonday = coord.CreateTask("下周一", LocalAt(2027, 1, 4, 0, 0), now: now);
            TaskModel provisional = coord.CreateTask(
                "临时ETA",
                LocalAt(2026, 12, 30, 15, 0),
                kind: TaskKind.NandEta,
                binding: new TaskBindingModel { EtaKind = "provisional", Die = "D0" },
                now: now);
            TaskModel nullDue = coord.CreateTask("无截止时间", due: null, now: now);
            TaskModel archived = coord.CreateTask("已归档", LocalAt(2026, 12, 30, 14, 0), now: now);
            coord.ArchiveTasks(new[] { archived.Id }, true, now);
            TaskModel done = coord.CreateTask("已完成", LocalAt(2026, 12, 30, 14, 0), status: TaskStatusNames.Done, now: now);

            TaskViewsSnapshot views = coord.ComputeViews(now);

            Assert.Equal(1, views.TodayCount);
            Assert.Equal(new[] { todayTask.Id }, views.Today.Select(t => t.Id));

            Assert.Equal(2, views.OverdueCount);
            Assert.Equal(new[] { overdueLastWeek.Id, overdueThisWeek.Id }, views.Overdue.Select(t => t.Id));

            // Week includes Mon..Sun active non-provisional tasks (overdueThisWeek, todayTask, sundayTask).
            Assert.Equal(3, views.WeekCount);
            Assert.Equal(new[] { overdueThisWeek.Id, todayTask.Id, sundayTask.Id }, views.Week.Select(t => t.Id));

            Assert.Equal(7, views.ActiveCount);
            Assert.Contains(views.Active, t => t.Id == provisional.Id);
            Assert.Contains(views.Active, t => t.Id == nullDue.Id);
            Assert.Contains(views.Active, t => t.Id == nextMonday.Id);
            Assert.DoesNotContain(views.Active, t => t.Id == done.Id);
            Assert.DoesNotContain(views.Active, t => t.Id == archived.Id);
            Assert.Single(views.Archived);
        }

        [Fact]
        public void QueryTasks_SupportsAllFourSortModesAndFilters()
        {
            var coord = CreateCoordinator("sort");
            DateTimeOffset now = LocalAt(2026, 12, 30, 10, 0);

            TaskModel t1 = coord.CreateTask("甲任务", LocalAt(2026, 12, 31, 10, 0), status: TaskStatusNames.NotStarted, priority: 0, tags: new[] { "Lab" }, now: now);
            TaskModel t2 = coord.CreateTask("乙任务", LocalAt(2026, 12, 30, 15, 0), status: TaskStatusNames.InProgress, priority: 3, tags: new[] { "P0", "lab" }, now: now);
            TaskModel t3 = coord.CreateTask("丙任务", LocalAt(2027, 1, 2, 9, 0), status: TaskStatusNames.Done, priority: 5, tags: new[] { "Other" }, now: now);
            TaskModel t4 = coord.CreateTask("丁任务", LocalAt(2026, 12, 30, 12, 0), status: TaskStatusNames.NotStarted, priority: 1, notes: "需要检查 LAB 样品", now: now);

            var dueAsc = coord.QueryTasks(new TaskFilterQuery { SortMode = TaskSortMode.DueAsc }, now);
            Assert.Equal(new[] { t4.Id, t2.Id, t1.Id, t3.Id }, dueAsc.Select(t => t.Id));

            var prioDesc = coord.QueryTasks(new TaskFilterQuery { SortMode = TaskSortMode.PriorityDesc }, now);
            Assert.Equal(new[] { t3.Id, t2.Id, t4.Id, t1.Id }, prioDesc.Select(t => t.Id));

            var prioAsc = coord.QueryTasks(new TaskFilterQuery { SortMode = TaskSortMode.PriorityAsc }, now);
            Assert.Equal(new[] { t4.Id, t2.Id, t3.Id, t1.Id }, prioAsc.Select(t => t.Id));

            var statusOrder = coord.QueryTasks(new TaskFilterQuery { SortMode = TaskSortMode.StatusOrder }, now);
            Assert.Equal(new[] { t2.Id, t4.Id, t1.Id, t3.Id }, statusOrder.Select(t => t.Id));

            var tagFiltered = coord.QueryTasks(new TaskFilterQuery { TagFilter = "LAB" }, now);
            Assert.Equal(2, tagFiltered.Count);

            var searchFiltered = coord.QueryTasks(new TaskFilterQuery { SearchText = "lab" }, now);
            Assert.Equal(3, searchFiltered.Count);

            var statusFiltered = coord.QueryTasks(new TaskFilterQuery { StatusFilter = TaskStatusNames.InProgress }, now);
            Assert.Single(statusFiltered);
            Assert.Equal(t2.Id, statusFiltered[0].Id);
        }

        [Fact]
        public void SetTaskStatus_RespectsAutoArchiveOnDone()
        {
            var coord = CreateCoordinator("auto-archive");
            DateTimeOffset now = LocalAt(2026, 12, 30, 11, 0);
            coord.State.Settings.AutoArchiveOnDone = true;

            TaskModel task = coord.CreateTask("自动归档测试", now.AddHours(2), now: now);
            Assert.True(coord.SetTaskStatus(task.Id, TaskStatusNames.Done, now));

            Assert.True(task.Done);
            Assert.Equal(TaskStatusNames.Done, task.Status);
            Assert.True(task.Archived);
            Assert.NotNull(task.ArchivedAt);
            Assert.NotNull(task.CompletedAt);
        }

        [Fact]
        public void RegisterNandCompletion_DedupsThreeSegmentKeyAndPruneShownPreservesActiveTaskKey()
        {
            var coord = CreateCoordinator("nand-completion");
            DateTimeOffset now = LocalAt(2026, 12, 30, 12, 0);
            TaskModel nand = coord.CreateTask(
                "NAND 测试",
                now.AddHours(3),
                kind: TaskKind.NandEta,
                binding: new TaskBindingModel { Die = "Die0", EtaKind = "exact" },
                autoSync: true,
                now: now);
            TaskModel archivedOld = coord.CreateTask("已归档旧任务", now.AddDays(-100), now: now);
            coord.ArchiveTasks(new[] { archivedOld.Id }, true, now.AddDays(-95));

            string eventTime = "2026-12-30T11:30:00.0000000+08:00";
            string? key1 = coord.RegisterNandCompletion(nand.Id, TaskStatusNames.Done, eventTime, now);
            Assert.Equal(nand.Id + "|nand-done|" + eventTime, key1);
            Assert.Equal(eventTime, nand.Binding?.CompletionDetectedAt);

            // Second call with identical 3-segment key is deduplicated.
            string? key2 = coord.RegisterNandCompletion(nand.Id, TaskStatusNames.Done, eventTime, now);
            Assert.Null(key2);

            // Add stale orphan key and >90-day archived key, then trigger PruneShown via RegisterShownReminders.
            coord.State.Shown["missing-task|nand-done|" + eventTime] = now.ToString("o");
            coord.State.Shown[archivedOld.Id + "|" + archivedOld.Due] = now.AddDays(-91).ToString("o");
            coord.RegisterShownReminders(new[] { nand }, now);

            // Active task 3-segment key MUST survive PruneShown (FIRST '|', not LastIndexOf!).
            Assert.True(coord.State.Shown.ContainsKey(key1!));
            Assert.True(coord.State.Shown.ContainsKey(nand.Id + "|" + nand.Due));
            Assert.False(coord.State.Shown.ContainsKey("missing-task|nand-done|" + eventTime));
            Assert.False(coord.State.Shown.ContainsKey(archivedOld.Id + "|" + archivedOld.Due));
        }

        [Fact]
        public void DeleteTasks_RemovesShownEntriesOnlyForPermanentlyDeletedTasks()
        {
            var coord = CreateCoordinator("delete-shown");
            DateTimeOffset now = LocalAt(2026, 12, 30, 12, 0);
            TaskModel keep = coord.CreateTask("保留", now.AddHours(1), now: now);
            TaskModel drop = coord.CreateTask("删除", now.AddHours(2), now: now);

            coord.State.Shown[keep.Id + "|nand-done|t1"] = now.ToString("o");
            coord.State.Shown[drop.Id + "|nand-done|t2"] = now.ToString("o");
            coord.State.Shown[drop.Id + "|" + drop.Due] = now.ToString("o");

            int deleted = coord.DeleteTasks(new[] { drop.Id, "nonexistent" });
            Assert.Equal(1, deleted);
            Assert.True(coord.State.Shown.ContainsKey(keep.Id + "|nand-done|t1"));
            Assert.False(coord.State.Shown.ContainsKey(drop.Id + "|nand-done|t2"));
            Assert.False(coord.State.Shown.ContainsKey(drop.Id + "|" + drop.Due));
        }

        [Fact]
        public void OverviewRows_ShowSessionCompletedAtBottomUntilMidnightRolloverEvenWhenNoFutureDueExists()
        {
            var coord = CreateCoordinator("rollover");
            DateTimeOffset day1 = LocalAt(2026, 12, 30, 22, 0);
            TaskModel active = coord.CreateTask("进行中个人", due: null, now: day1);
            TaskModel completed = coord.CreateTask("今日完成个人", due: null, now: day1);
            coord.SetTaskStatus(completed.Id, TaskStatusNames.Done, day1);

            Assert.Contains(completed.Id, coord.SessionCompletedIds);

            TaskTickResult tick1 = coord.EvaluateTimeTick(day1);
            Assert.False(tick1.DateRolledOver);
            Assert.Null(tick1.NextDueBoundaryUtc);

            List<TaskRowItem> rowsDay1 = coord.BuildOverviewPersonalRows(TaskSortMode.DueAsc, day1);
            Assert.Equal(new[] { active.Id, completed.Id }, rowsDay1.Select(r => r.Id));
            Assert.False(rowsDay1[0].IsDone);
            Assert.True(rowsDay1[1].IsDone);
            Assert.Same(active, rowsDay1[0].Task);
            Assert.Same(completed, rowsDay1[1].Task);

            // Roll over to next day with NextDueBoundaryUtc == null.
            DateTimeOffset day2 = LocalAt(2026, 12, 31, 0, 1);
            TaskTickResult tick2 = coord.EvaluateTimeTick(day2);
            Assert.True(tick2.DateRolledOver);
            Assert.Empty(coord.SessionCompletedIds);

            List<TaskRowItem> rowsDay2 = coord.BuildOverviewPersonalRows(TaskSortMode.DueAsc, day2);
            Assert.Equal(new[] { active.Id }, rowsDay2.Select(r => r.Id));
        }

        [Fact]
        public void EvaluateTimeTick_AdvancesNextDueBoundaryContinuouslyTracksNandOverdueAndReturnsReminders()
        {
            var coord = CreateCoordinator("tick-bounds");
            DateTimeOffset t0 = LocalAt(2026, 12, 30, 10, 0);
            TaskModel nand1 = coord.CreateTask("N1", t0.AddMinutes(30), kind: TaskKind.NandEta, binding: new TaskBindingModel { Die = "D0" }, now: t0);
            TaskModel nand2 = coord.CreateTask("N2", t0.AddMinutes(90), kind: TaskKind.NandEta, binding: new TaskBindingModel { Die = "D1" }, now: t0);
            TaskModel prov = coord.CreateTask("P", t0.AddMinutes(10), kind: TaskKind.NandEta, binding: new TaskBindingModel { EtaKind = "provisional" }, now: t0);
            _ = prov;
            coord.CreateTask("NullDue", due: null, now: t0);

            TaskTickResult tick0 = coord.EvaluateTimeTick(t0);
            Assert.Equal(t0.AddMinutes(30).UtcDateTime, tick0.NextDueBoundaryUtc);
            Assert.Empty(tick0.DueReminders);
            Assert.False(tick0.DueBoundaryCrossed);
            Assert.False(tick0.NandOverdueChanged);

            // Cross first boundary -> must advance NextDueBoundaryUtc to nand2, NOT null!
            TaskTickResult tick1 = coord.EvaluateTimeTick(t0.AddMinutes(30));
            Assert.True(tick1.DueBoundaryCrossed);
            Assert.True(tick1.NandOverdueChanged);
            Assert.Equal(t0.AddMinutes(90).UtcDateTime, tick1.NextDueBoundaryUtc);
            Assert.Equal(nand1.Id, coord.NandOverdueSignature);
            Assert.Single(tick1.DueReminders);
            Assert.Equal(nand1.Id, tick1.DueReminders[0].Id);

            coord.RegisterShownReminders(tick1.DueReminders, t0.AddMinutes(30));

            // Cross second boundary -> nand1 already shown, only nand2 returned, boundary becomes null.
            TaskTickResult tick2 = coord.EvaluateTimeTick(t0.AddMinutes(90));
            Assert.True(tick2.DueBoundaryCrossed);
            Assert.True(tick2.NandOverdueChanged);
            Assert.Null(tick2.NextDueBoundaryUtc);
            Assert.Single(tick2.DueReminders);
            Assert.Equal(nand2.Id, tick2.DueReminders[0].Id);

            // Adding a new future task after null boundary must populate NextDueBoundaryUtc again.
            TaskModel later = coord.CreateTask("Later", t0.AddHours(4), now: t0.AddMinutes(95));
            TaskTickResult tick3 = coord.EvaluateTimeTick(t0.AddMinutes(95));
            Assert.Equal(t0.AddHours(4).UtcDateTime, tick3.NextDueBoundaryUtc);
            Assert.NotNull(later);
        }

        [Fact]
        public void BuildOverviewAndTodoRows_PopulateAllSemanticFields()
        {
            var coord = CreateCoordinator("row-fields");
            DateTimeOffset now = LocalAt(2026, 12, 30, 12, 0);
            var ext = new Dictionary<string, JsonElement>
            {
                ["pending"] = JsonDocument.Parse("\"planChanged\"").RootElement.Clone()
            };
            TaskModel nand = coord.CreateTask(
                "NAND 行",
                now.AddMinutes(-10),
                kind: TaskKind.NandEta,
                notes: "需要复核计划",
                binding: new TaskBindingModel { Die = "Die2", EtaKind = "exact", ExtensionData = ext },
                autoSync: true,
                priority: 4,
                tags: new[] { "A", "B" },
                now: now);

            List<TaskRowItem> ovTest = coord.BuildOverviewTestRows(TaskSortMode.DueAsc, now);
            Assert.Single(ovTest);
            TaskRowItem row = ovTest[0];
            Assert.Equal("NAND", row.Kind);
            Assert.Equal("Overdue", row.WorkStatusCode);
            Assert.Equal("逾期", row.WorkStatusText);
            Assert.True(row.HasPriority);
            Assert.Equal("★★★★☆", row.Stars);
            Assert.Equal("重要及紧急性：4 / 5 星", row.StarToolTip);
            Assert.Equal("A · B", row.TagText);
            Assert.Equal("Overdue", row.DueBucket);
            Assert.Equal("自动同步 · JSON 已变更，待确认", row.Sync);
            Assert.True(row.HasSyncWarning);
            Assert.Same(nand, row.Task);

            List<TaskRowItem> todoRows = coord.BuildTodoRows(new TaskFilterQuery { Bucket = TaskFilterBucket.Overdue }, now);
            Assert.Single(todoRows);
            Assert.Equal("Die Die2 · 自动同步", todoRows[0].SourceSync);
            Assert.Equal("✎", todoRows[0].NotesGlyph);
            Assert.True(todoRows[0].HasNotes);
            Assert.Equal("需要复核计划", todoRows[0].NotesToolTip);
            Assert.Equal("NAND 计算", todoRows[0].Source);
        }

        [Fact]
        public void UtilityMethods_NormalizeLogRootsParseTagsFormatStarsAndGetQuickDue_MatchSpec()
        {
            var coord = CreateCoordinator("utils");

            Assert.Equal(new[] { @"C:\", @"D:\Logs\Sub" }, coord.NormalizeLogRoots(new[] { "  \"C:\\\" ", "c:\\", "D:\\Logs\\Sub\\", "d:\\logs\\sub" }));
            Assert.Equal(new[] { "甲", "乙", "丙" }, coord.ParseTags("甲，乙; 丙\n甲"));
            Assert.Equal("—", coord.FormatStars(0));
            Assert.Equal("★☆☆☆☆", coord.FormatStars(1));
            Assert.Equal("★★★★★", coord.FormatStars(9));
            Assert.Equal("—", coord.FormatStars(-2));

            var wed = new DateTime(2026, 12, 30, 9, 0, 0);
            DateTimeOffset todayDue = coord.GetQuickDue("Today", wed);
            DateTimeOffset tomorrowDue = coord.GetQuickDue("Tomorrow", wed);
            DateTimeOffset weekDue = coord.GetQuickDue("Week", wed);

            Assert.Equal(new DateTime(2026, 12, 30, 18, 0, 0), todayDue.LocalDateTime);
            Assert.Equal(new DateTime(2026, 12, 31, 18, 0, 0), tomorrowDue.LocalDateTime);
            Assert.Equal(new DateTime(2027, 1, 3, 18, 0, 0), weekDue.LocalDateTime);
        }

        [Fact]
        public void AddTask_DuplicateId_ThrowsArgumentException_AndCreateTaskDowngradesUnboundNandEta()
        {
            var coord = CreateCoordinator("dup-id");
            DateTimeOffset now = LocalAt(2026, 12, 30, 10, 0);

            TaskModel existing = coord.CreateTask("已存在", now.AddHours(1), TaskKind.NandEta, binding: null, now: now);
            Assert.Equal(TaskKind.Manual, existing.Kind);

            var dup = existing.Clone();
            dup.Title = "重复 ID";
            Assert.Throws<ArgumentException>(() => coord.AddTask(dup, now));
            Assert.Single(coord.State.Tasks);

            var upperDup = existing.Clone();
            upperDup.Id = existing.Id.ToUpperInvariant();
            Assert.Throws<ArgumentException>(() => coord.AddTask(upperDup, now));
            Assert.Single(coord.State.Tasks);
        }

        [Fact]
        public void RecoveryNotice_SurfacesStoreWriteConflictError_EvenWhenInitialLoadSucceeded()
        {
            string dir = Path.Combine(Path.GetTempPath(), "wb-m2-coord-notice-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var store = new TaskStateStore(dir);
                var coord = new TaskStateCoordinator(store);
                Assert.False(coord.Load().RecoveryRequired);
                Assert.Equal(string.Empty, coord.RecoveryNotice);

                coord.CreateTask("本地任务", DateTimeOffset.Now.AddHours(1));
                coord.Save();

                File.WriteAllText(store.FilePath, "{\"schemaVersion\":2,\"tasks\":[]}", new System.Text.UTF8Encoding(false));
                Assert.Throws<InvalidOperationException>(() => coord.Save());
                Assert.True(coord.RecoveryRequired);
                Assert.False(string.IsNullOrWhiteSpace(coord.RecoveryNotice));
                Assert.Contains("schemaVersion=2", coord.RecoveryNotice);
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
