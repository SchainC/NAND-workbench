using System;
using System.IO;
using System.Linq;
using Workbench.Core.Schedule;
using Xunit;

namespace Workbench.Tests.Core.M6
{
    [Trait("Category", "Core")]
    public sealed class ScheduleEngineTests
    {
        [Fact]
        public void Calculate_AppliesCalendarsOverridesAndAllStartModes()
        {
            SchedulePlan plan = NewPlan();
            plan.DaysOff.Add(Jan(12));
            plan.WorkDays.Add(Jan(10));
            AddRow(plan, "A", StartMode.Plan, 3);
            AddRow(plan, "B", StartMode.AfterPrevious, 1, CalendarMode.Weekdays);
            AddRow(plan, "C", StartMode.WithPrevious, 2, CalendarMode.Continuous);
            AddRow(plan, "D", StartMode.Fixed, 1, CalendarMode.Weekdays, Jan(11));
            AddRow(plan, "E", StartMode.Plan, 2, CalendarMode.Continuous);
            AddRow(plan, "F", StartMode.Fixed, 2, CalendarMode.Continuous, Jan(11));

            ScheduledRow[] rows = ScheduleEngine.Calculate(plan);

            Assert.Equal(6, rows.Length);
            Assert.Equal(new[] { Jan(9), Jan(10), Jan(13) }, rows[0].Dates);
            Assert.Equal(Jan(14), rows[1].Start);
            Assert.Equal(new[] { Jan(14), Jan(15) }, rows[2].Dates);
            Assert.Equal(Jan(13), rows[3].Start);
            Assert.Equal(new[] { Jan(9), Jan(10) }, rows[4].Dates);
            Assert.Equal(new[] { Jan(11), Jan(12) }, rows[5].Dates);
        }

        [Theory]
        [InlineData(StartMode.AfterPrevious)]
        [InlineData(StartMode.WithPrevious)]
        public void Calculate_FirstRelativeRowUsesPlanStartAndInheritsCalendar(StartMode startMode)
        {
            SchedulePlan plan = NewPlan(Jan(10), skip: false);
            AddRow(plan, "first", startMode, 1);
            AddRow(plan, "weekdays", StartMode.Plan, 1, CalendarMode.Weekdays);

            ScheduledRow[] rows = ScheduleEngine.Calculate(plan);

            Assert.Equal(Jan(10), rows[0].Start);
            Assert.Equal(Jan(12), rows[1].Start);
        }

        [Fact]
        public void Move_SnapsInTheDirectionOfTravelAndRecalculatesDependents()
        {
            SchedulePlan plan = DependencyPlan();
            ScheduledRow[] before = ScheduleEngine.Calculate(plan);

            SchedulePlan moved = ScheduleEngine.Edit(plan, [0], EditKind.Move, 1, false);
            ScheduledRow[] rows = ScheduleEngine.Calculate(moved);
            Assert.Equal(new[] { Jan(12), Jan(13) }, rows[0].Dates);
            Assert.Equal(Jan(14), rows[1].Start);
            Assert.Equal(Jan(15), rows[2].Start);
            Assert.Equal(Jan(20), rows[3].Start);
            Assert.Equal(StartMode.Fixed, moved.Rows[0].StartMode);
            Assert.Equal(StartMode.Plan, plan.Rows[0].StartMode);
            Assert.Equal(Jan(9), before[0].Start);
            Assert.NotSame(plan, moved);
            Assert.NotSame(plan.Rows, moved.Rows);
            Assert.NotSame(plan.Rows[0], moved.Rows[0]);
            Assert.NotSame(plan.DaysOff, moved.DaysOff);
            Assert.NotSame(plan.WorkDays, moved.WorkDays);

            SchedulePlan left = ScheduleEngine.Edit(plan, [0], EditKind.Move, -1, false);
            Assert.Equal(new[] { Jan(8), Jan(9) }, ScheduleEngine.Calculate(left)[0].Dates);

            SchedulePlan monday = NewPlan(Jan(12));
            AddRow(monday, "Monday", StartMode.Plan, 1);
            left = ScheduleEngine.Edit(monday, [0], EditKind.Move, -1, false);
            Assert.Equal(Jan(9), Assert.Single(ScheduleEngine.Calculate(left)).Start);

            SchedulePlan zero = ScheduleEngine.Edit(plan, [0], EditKind.Move, 0, false);
            Assert.NotSame(plan, zero);
            Assert.Equal(StartMode.Plan, zero.Rows[0].StartMode);
        }

        [Theory]
        [InlineData(EditKind.ResizeStart, -1, 8, 12, 3, 13, StartMode.Fixed)]
        [InlineData(EditKind.ResizeStart, 100, 12, 12, 1, 13, StartMode.Fixed)]
        [InlineData(EditKind.ResizeEnd, 1, 9, 13, 3, 14, StartMode.Plan)]
        [InlineData(EditKind.ResizeEnd, -100, 9, 9, 1, 12, StartMode.Plan)]
        public void Resize_ClampsToOneDayAndPreservesTheOppositeEdge(
            EditKind kind, int delta, int start, int end, int days, int followingStart, StartMode mode)
        {
            SchedulePlan edited = ScheduleEngine.Edit(DependencyPlan(), [0], kind, delta, false);
            ScheduledRow[] rows = ScheduleEngine.Calculate(edited);

            Assert.Equal(Jan(start), rows[0].Start);
            Assert.Equal(Jan(end), rows[0].End);
            Assert.Equal(days, rows[0].Row.Days);
            Assert.Equal(days, rows[0].Dates.Length);
            Assert.Equal(mode, rows[0].Row.StartMode);
            Assert.Equal(Jan(followingStart), rows[1].Start);
        }

        [Fact]
        public void Edit_IndependentAndBatchEditsUseOriginalDatesAndFreezeOnlyAffectedRows()
        {
            SchedulePlan plan = DependencyPlan();

            SchedulePlan independent = ScheduleEngine.Edit(plan, [0], EditKind.Move, 1, true);
            ScheduledRow[] rows = ScheduleEngine.Calculate(independent);
            Assert.Equal(Jan(12), rows[0].Start);
            Assert.Equal(Jan(13), rows[1].Start);
            Assert.Equal(StartMode.Fixed, rows[1].Row.StartMode);
            Assert.Equal(Jan(14), rows[2].Start);
            Assert.Equal(StartMode.AfterPrevious, rows[2].Row.StartMode);

            SchedulePlan batch = ScheduleEngine.Edit(plan, [0, 2], EditKind.Move, 1, true);
            rows = ScheduleEngine.Calculate(batch);
            Assert.Equal(Jan(13), rows[1].Start);
            Assert.Equal(Jan(15), rows[2].Start);
            Assert.Equal(StartMode.Fixed, rows[2].Row.StartMode);
        }

        [Fact]
        public void Edit_RejectsChangesToSelectedAndDependentLockedRowsTransactionally()
        {
            SchedulePlan plan = DependencyPlan();
            plan.Rows[1].Locked = true;
            Assert.Contains("锁定", Assert.Throws<InvalidOperationException>(
                () => ScheduleEngine.Edit(plan, [0], EditKind.Move, 1, false)).Message);
            Assert.Contains("锁定", Assert.Throws<InvalidOperationException>(
                () => ScheduleEngine.Edit(plan, [0], EditKind.Move, 1, true)).Message);
            Assert.Contains("锁定", Assert.Throws<InvalidOperationException>(
                () => ScheduleEngine.Edit(plan, [1], EditKind.Move, 1, false)).Message);
            Assert.Equal(StartMode.Plan, plan.Rows[0].StartMode);
            Assert.Equal(StartMode.AfterPrevious, plan.Rows[1].StartMode);

            plan.Rows[1].Locked = false;
            plan.Rows[2].Locked = true;
            SchedulePlan frozen = ScheduleEngine.Edit(plan, [0], EditKind.Move, 1, true);
            Assert.Equal(StartMode.AfterPrevious, frozen.Rows[2].StartMode);
            Assert.Contains("锁定", Assert.Throws<InvalidOperationException>(
                () => ScheduleEngine.Edit(plan, [0], EditKind.Move, 1, false)).Message);
        }

        [Fact]
        public void Edit_IndependentFreezeRetainsADependentAtTheDateCeiling()
        {
            SchedulePlan plan = NewPlan(new DateTime(9998, 12, 29), skip: false);
            AddRow(plan, "near maximum", StartMode.Plan, 1, CalendarMode.Continuous);
            AddRow(plan, "dependent", StartMode.AfterPrevious, 1, CalendarMode.Continuous);

            SchedulePlan edited = ScheduleEngine.Edit(plan, [0], EditKind.Move, 2, true);
            ScheduledRow[] rows = ScheduleEngine.Calculate(edited);
            Assert.Equal(new DateTime(9998, 12, 31), rows[0].Start);
            Assert.Equal(new DateTime(9998, 12, 30), rows[1].Start);
            Assert.Equal(StartMode.Fixed, rows[1].Row.StartMode);
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Edit(plan, [0], EditKind.Move, 2, false));

            plan.Rows[1].Locked = true;
            Assert.Contains("锁定", Assert.Throws<InvalidOperationException>(
                () => ScheduleEngine.Edit(plan, [0], EditKind.Move, 2, true)).Message);
        }

        [Fact]
        public void Reorder_RecalculatesRelativeDatesAndChecksLocksAgainstTheSameRows()
        {
            SchedulePlan plan = DependencyPlan();
            plan.Rows[3].Locked = true;

            SchedulePlan reordered = ScheduleEngine.Reorder(plan, 1, 0);
            Assert.Equal(new[] { "A", "B", "C", "D" }, plan.Rows.Select(row => row.Name));
            Assert.Equal(new[] { "B", "A", "C", "D" }, reordered.Rows.Select(row => row.Name));
            ScheduledRow[] rows = ScheduleEngine.Calculate(reordered);
            Assert.Equal(Jan(9), rows[0].Start);
            Assert.Equal(Jan(13), rows[2].Start);
            Assert.Equal(Jan(20), rows[3].Start);
            Assert.Equal(plan.Rows[1].Id, reordered.Rows[0].Id);
            Assert.NotSame(plan.Rows[1], reordered.Rows[0]);

            plan.Rows[2].Locked = true;
            Assert.Contains("锁定", Assert.Throws<InvalidOperationException>(
                () => ScheduleEngine.Reorder(plan, 1, 0)).Message);
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Reorder(plan, -1, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Reorder(plan, 0, 4));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        [InlineData(3661)]
        public void Calculate_RejectsOutOfRangeDurations(int days)
        {
            SchedulePlan plan = NewPlan();
            AddRow(plan, "duration", StartMode.Plan, days);
            Assert.Throws<ArgumentException>(() => ScheduleEngine.Calculate(plan));
        }

        [Fact]
        public void Calculate_ValidatesPlanRowsCalendarsAndSelections()
        {
            Assert.Empty(ScheduleEngine.Calculate(NewPlan()));
            Assert.Throws<ArgumentNullException>(() => ScheduleEngine.Calculate(null!));

            SchedulePlan plan = NewPlan();
            plan.Name = "  ";
            Assert.Throws<ArgumentException>(() => ScheduleEngine.Calculate(plan));
            plan.Name = "Plan";

            ScheduleRow row = AddRow(plan, " ", StartMode.Plan, 1);
            Assert.Throws<ArgumentException>(() => ScheduleEngine.Calculate(plan));
            row.Name = "valid";

            row.Calendar = (CalendarMode)99;
            Assert.Throws<ArgumentException>(() => ScheduleEngine.Calculate(plan));
            row.Calendar = CalendarMode.Continuous;
            row.StartMode = (StartMode)99;
            Assert.Throws<ArgumentException>(() => ScheduleEngine.Calculate(plan));
            row.StartMode = StartMode.Plan;

            plan.DaysOff.Add(Jan(10));
            plan.WorkDays.Add(Jan(10).AddHours(1));
            Assert.Throws<ArgumentException>(() => ScheduleEngine.Calculate(plan));
            plan.WorkDays.Clear();
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Edit(plan, [1], EditKind.Move, 1, false));
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Edit(plan, [0], (EditKind)99, 1, false));
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Edit(plan, [0], EditKind.Move, int.MaxValue, false));
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Edit(plan, [0], EditKind.Move, int.MinValue, false));
            Assert.Throws<ArgumentNullException>(() => ScheduleEngine.Edit(plan, null!, EditKind.Move, 1, false));

            plan.WorkDays.AddRange(Enumerable.Repeat(Jan(11), ScheduleEngine.MaxSpanDays + 1));
            Assert.Throws<ArgumentException>(() => ScheduleEngine.Calculate(plan));
        }

        [Fact]
        public void Calculate_EnforcesCalendarDateBounds()
        {
            SchedulePlan plan = NewPlan(new DateTime(1899, 12, 31), skip: false);
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Calculate(plan));
            plan.Start = new DateTime(9999, 1, 1);
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Calculate(plan));

            plan.Start = new DateTime(9998, 12, 31);
            ScheduleRow row = AddRow(plan, "edge date", StartMode.Plan, 1, CalendarMode.Continuous);
            Assert.Equal(plan.Start, Assert.Single(ScheduleEngine.Calculate(plan)).Start);
            row.Days = 2;
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Calculate(plan));

            plan.Start = new DateTime(1900, 1, 1);
            row.Days = 1;
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Edit(plan, [0], EditKind.Move, -1, false));
            row.StartMode = StartMode.Fixed;
            row.FixedDate = plan.Start.AddDays(-1);
            Assert.Throws<ArgumentOutOfRangeException>(() => ScheduleEngine.Calculate(plan));
        }

        [Fact]
        public void Calculate_EnforcesInclusiveSpanAndRowLimits()
        {
            SchedulePlan plan = NewPlan(Jan(1), skip: false);
            ScheduleRow row = AddRow(plan, "long", StartMode.Plan, 3660, CalendarMode.Continuous);

            ScheduledRow scheduled = Assert.Single(ScheduleEngine.Calculate(plan));
            Assert.Equal(3660, scheduled.Dates.Length);
            Assert.Equal(plan.Start.AddDays(3659), scheduled.End);

            row.Days = 1;
            row.StartMode = StartMode.Fixed;
            row.FixedDate = plan.Start.AddDays(3660);
            Assert.ThrowsAny<InvalidOperationException>(() => ScheduleEngine.Calculate(plan));
            row.FixedDate = plan.Start.AddDays(-3660);
            Assert.ThrowsAny<InvalidOperationException>(() => ScheduleEngine.Calculate(plan));
            row.FixedDate = plan.Start.AddDays(-3659);
            Assert.Equal(row.FixedDate, Assert.Single(ScheduleEngine.Calculate(plan)).Start);

            plan.Rows.Clear();
            for (int i = 0; i < 500; i++)
                AddRow(plan, "row " + i, StartMode.Plan, 1, CalendarMode.Continuous);
            Assert.Equal(500, ScheduleEngine.Calculate(plan).Length);
            AddRow(plan, "501", StartMode.Plan, 1, CalendarMode.Continuous);
            Assert.Throws<ArgumentException>(() => ScheduleEngine.Calculate(plan));
        }

        [Fact]
        public void Apply_ProtectsAllLockedDatesAndAllowsRenameOrPlanReplacement()
        {
            SchedulePlan plan = NewPlan();
            ScheduleRow row = AddRow(plan, "locked", StartMode.Plan, 3);
            row.Locked = true;
            var doc = new ScheduleDocument(plan, "locked.json");

            SchedulePlan changedDates = plan.Clone();
            changedDates.DaysOff.Add(Jan(12));
            changedDates.WorkDays.Add(Jan(10));
            Assert.Equal(doc.Rows[0].End, ScheduleEngine.Calculate(changedDates)[0].End);
            Assert.Throws<InvalidOperationException>(() => doc.Apply(changedDates, replacePlan: false));

            SchedulePlan removed = plan.Clone();
            removed.Rows.Clear();
            Assert.Throws<InvalidOperationException>(() => doc.Apply(removed, replacePlan: false));
            Assert.Same(plan, doc.Plan);
            Assert.False(doc.CanUndo);
            Assert.Equal("locked.json", doc.CurrentPath);

            SchedulePlan renamed = plan.Clone();
            renamed.Rows[0].Name = "new name";
            doc.Apply(renamed, replacePlan: false);
            Assert.Equal("new name", doc.Rows[0].Row.Name);
            Assert.Equal("locked.json", doc.CurrentPath);
            doc.Apply(removed, replacePlan: true, path: "other.json");
            Assert.Empty(doc.Rows);
            Assert.Equal("other.json", doc.CurrentPath);
        }

        [Fact]
        public void UndoAndRedo_RestoreDatesAndPathsAndDiscardAnEditedRedoBranch()
        {
            SchedulePlan initial = DependencyPlan();
            var doc = new ScheduleDocument(initial, "A.json");
            var moved = ScheduleEngine.Edit(initial, [0], EditKind.Move, 1, false);
            doc.Apply(moved, replacePlan: false);
            doc.Apply(NewPlan(), replacePlan: true, path: "B.json");
            Assert.False(doc.CanRedo);
            Assert.Equal("B.json", doc.CurrentPath);

            doc.Undo();
            Assert.Equal(Jan(12), doc.Rows[0].Start);
            Assert.Equal("A.json", doc.CurrentPath);
            doc.Undo();
            Assert.Equal(Jan(9), doc.Rows[0].Start);
            Assert.False(doc.CanUndo);
            doc.Undo();
            Assert.Same(initial, doc.Plan);

            doc.Redo();
            Assert.Equal(Jan(12), doc.Rows[0].Start);
            doc.ClearPath("a.JSON");
            Assert.Null(doc.CurrentPath);
            doc.Undo();
            Assert.Null(doc.CurrentPath);
            doc.Redo();
            doc.Redo();
            doc.Redo();
            Assert.Equal("B.json", doc.CurrentPath);

            doc.Undo();
            doc.Apply(NewPlan(Jan(20)), replacePlan: true, path: "C.json");
            Assert.False(doc.CanRedo);
            Assert.Equal("C.json", doc.CurrentPath);
        }

        [Fact]
        public void UndoAndRedo_KeepExactlyFiftySteps()
        {
            var doc = new ScheduleDocument(NewPlan());
            for (int i = 1; i <= 51; i++)
                doc.Apply(new SchedulePlan { Name = "revision " + i, Start = Jan(9) }, replacePlan: false);

            for (int i = 0; i < 50; i++)
            {
                Assert.True(doc.CanUndo);
                doc.Undo();
            }
            Assert.False(doc.CanUndo);
            Assert.Equal("revision 1", doc.Plan.Name);

            for (int i = 0; i < 50; i++)
            {
                Assert.True(doc.CanRedo);
                doc.Redo();
            }
            Assert.False(doc.CanRedo);
            Assert.Equal("revision 51", doc.Plan.Name);
        }

        [Fact]
        public void Paste_ParsesRowsTransactionallyAndAppliesPaletteAndDependencies()
        {
            SchedulePlan plan = NewPlan();
            SchedulePlan pasted = ScheduleDocument.Paste(plan, "设计\t2\r\n\r\n  Code review  3天 \n");
            Assert.Empty(plan.Rows);
            Assert.Equal(new[] { "设计", "Code review" }, pasted.Rows.Select(row => row.Name));
            Assert.Equal(new[] { 2, 3 }, pasted.Rows.Select(row => row.Days));
            Assert.Equal(StartMode.Plan, pasted.Rows[0].StartMode);
            Assert.Equal(StartMode.AfterPrevious, pasted.Rows[1].StartMode);
            Assert.Equal(ScheduleDocument.Palette.Take(2), pasted.Rows.Select(row => row.Color));
            Assert.Equal(Jan(13), ScheduleDocument.Validate(pasted)[1].Start);

            Assert.Throws<FormatException>(() => ScheduleDocument.Paste(plan, "valid\t1\r\ninvalid\t0"));
            Assert.Throws<FormatException>(() => ScheduleDocument.Paste(plan, "extra\tcolumn\t2"));
            Assert.Throws<ArgumentException>(() => ScheduleDocument.Paste(plan, " \t "));
            Assert.Throws<ArgumentException>(() => ScheduleDocument.Paste(plan, new string('a', 200001)));
            Assert.Throws<ArgumentException>(() =>
                ScheduleDocument.Paste(plan, string.Join('\n', Enumerable.Repeat("r\t1", 501))));
            Assert.Empty(plan.Rows);
        }

        [Fact]
        public void FromTemplate_ShiftsFixedDatesAndRegeneratesIdsAndExampleValidates()
        {
            SchedulePlan source = DependencyPlan();
            source.DaysOff.Add(Jan(12));
            source.WorkDays.Add(Jan(10));
            source.Rows[3].Locked = true;

            SchedulePlan shifted = ScheduleDocument.FromTemplate(source, Jan(16).AddHours(12));

            Assert.Equal(Jan(16), shifted.Start);
            Assert.Equal(Jan(20), source.Rows[3].FixedDate);
            Assert.Equal(Jan(27), shifted.Rows[3].FixedDate);
            Assert.Equal(source.Rows[0].FixedDate, shifted.Rows[0].FixedDate);
            Assert.All(shifted.Rows, row => Assert.DoesNotContain(source.Rows, old => old.Id == row.Id));
            Assert.Equal(source.DaysOff, shifted.DaysOff);
            Assert.Equal(source.WorkDays, shifted.WorkDays);
            Assert.NotSame(source.DaysOff, shifted.DaysOff);
            Assert.True(shifted.Rows[3].Locked);
            Assert.Equal(Jan(27), ScheduleDocument.Validate(shifted)[3].Start);

            SchedulePlan example = ScheduleDocument.Example(Jan(9).AddHours(12));
            Assert.Equal(Jan(9), example.Start);
            Assert.Equal(8, ScheduleDocument.Validate(example).Length);
            Assert.Equal(CalendarMode.Continuous, example.Rows[0].Calendar);
            Assert.Equal(StartMode.WithPrevious, example.Rows[2].StartMode);
        }

        [Theory]
        [InlineData("duplicate id")]
        [InlineData("missing id")]
        [InlineData("invalid color")]
        [InlineData("long plan name")]
        [InlineData("long row name")]
        [InlineData("long note")]
        public void DocumentValidation_RejectsInvalidMetadata(string fault)
        {
            SchedulePlan plan = DependencyPlan();
            switch (fault)
            {
                case "duplicate id": plan.Rows[0].Id = plan.Rows[1].Id; break;
                case "missing id": plan.Rows[0].Id = ""; break;
                case "invalid color": plan.Rows[0].Color = "#abcdef\n"; break;
                case "long plan name": plan.Name = new string('n', 101); break;
                case "long row name": plan.Rows[0].Name = new string('n', 129); break;
                case "long note": plan.Rows[0].Note = new string('n', 301); break;
            }
            Assert.Throws<InvalidDataException>(() => ScheduleDocument.Validate(plan));
        }

        private static DateTime Jan(int day) => new(2026, 1, day);

        private static SchedulePlan NewPlan(DateTime? start = null, bool skip = true)
            => new() { Name = "示例排期", Start = start ?? Jan(9), SkipWeekends = skip };

        private static SchedulePlan DependencyPlan()
        {
            SchedulePlan plan = NewPlan();
            AddRow(plan, "A", StartMode.Plan, 2);
            AddRow(plan, "B", StartMode.AfterPrevious, 1);
            AddRow(plan, "C", StartMode.AfterPrevious, 1);
            AddRow(plan, "D", StartMode.Fixed, 1, CalendarMode.Weekdays, Jan(20));
            return plan;
        }

        private static ScheduleRow AddRow(SchedulePlan plan, string name, StartMode mode, int days,
            CalendarMode calendar = CalendarMode.Inherit, DateTime? fixedDate = null)
        {
            var row = new ScheduleRow
            {
                Name = name,
                StartMode = mode,
                Days = days,
                Calendar = calendar,
                FixedDate = fixedDate ?? Jan(9)
            };
            plan.Rows.Add(row);
            return row;
        }
    }
}
