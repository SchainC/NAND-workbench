using System;
using System.Collections.Generic;

namespace Workbench.Core.Schedule
{
    /// <summary>Pure, bounded calendar calculation and transactional schedule edits.</summary>
    public static class ScheduleEngine
    {
        public const int MaxRows = 500;
        public const int MaxSpanDays = 3660;
        private static readonly DateTime MinDate = new DateTime(1900, 1, 1);
        private static readonly DateTime MaxDate = new DateTime(9998, 12, 31);

        private sealed class ScheduleLimitException : InvalidOperationException
        {
            public ScheduleLimitException(string message) : base(message) { }
        }

        private sealed class CalendarContext
        {
            public readonly HashSet<DateTime> DaysOff = new HashSet<DateTime>();
            public readonly HashSet<DateTime> WorkDays = new HashSet<DateTime>();
        }

        public static ScheduledRow[] Calculate(SchedulePlan plan)
        {
            CalendarContext calendar = Validate(plan);
            return CalculateRows(plan, calendar);
        }

        /// <summary>
        /// Deltas are calendar days. A non-working target snaps in the direction
        /// of travel; all operations leave the input untouched, including errors.
        /// </summary>
        public static SchedulePlan Edit(SchedulePlan plan, int[] indices, EditKind kind, int deltaDays, bool independent)
        {
            CalendarContext calendar = Validate(plan);
            if (indices == null) throw new ArgumentNullException(nameof(indices));
            if (kind != EditKind.Move && kind != EditKind.ResizeStart && kind != EditKind.ResizeEnd)
                throw new ArgumentOutOfRangeException(nameof(kind), "未知的排期编辑方式。");
            if (deltaDays < -MaxSpanDays || deltaDays > MaxSpanDays)
                throw new ArgumentOutOfRangeException(nameof(deltaDays), "单次编辑不能超过 3660 天。");

            bool[] selected = new bool[plan.Rows.Count];
            foreach (int index in indices)
            {
                if (index < 0 || index >= selected.Length)
                    throw new ArgumentOutOfRangeException(nameof(indices), "选择的排期行不存在。");
                selected[index] = true;
            }

            ScheduledRow[] original = CalculateRows(plan, calendar);
            SchedulePlan copy = plan.Clone();
            if (deltaDays == 0) return copy;

            for (int i = 0; i < selected.Length; i++)
            {
                if (!selected[i]) continue;
                ScheduleRow row = copy.Rows[i];
                if (row.Locked) throw LockedError(row);
                ScheduledRow before = original[i];
                DateTime target;
                int direction = deltaDays < 0 ? -1 : 1;

                if (kind == EditKind.Move)
                {
                    target = FindValid(AddDays(before.Start, deltaDays), direction, row, copy, calendar);
                    if (target != before.Start)
                    {
                        row.StartMode = StartMode.Fixed;
                        row.FixedDate = target;
                    }
                }
                else if (kind == EditKind.ResizeStart)
                {
                    int width = (before.End - before.Start).Days;
                    target = deltaDays >= width ? before.End : AddDays(before.Start, deltaDays);
                    target = FindValid(target, direction, row, copy, calendar);
                    if (target > before.End) target = before.End;
                    if (target != before.Start)
                    {
                        row.StartMode = StartMode.Fixed;
                        row.FixedDate = target;
                        row.Days = CountDates(target, before.End, row, copy, calendar);
                    }
                }
                else
                {
                    int width = (before.End - before.Start).Days;
                    target = deltaDays <= -width ? before.Start : AddDays(before.End, deltaDays);
                    target = FindValid(target, direction, row, copy, calendar);
                    if (target < before.Start) target = before.Start;
                    if (target != before.End)
                        row.Days = CountDates(before.Start, target, row, copy, calendar);
                }
            }

            // Process in order: freezing an unselected row can itself change a
            // later selected dependency, so a single after-the-fact sweep is not enough.
            CalculateRows(copy, calendar, (original, selected), independent);
            return copy;
        }

        /// <summary>Moves a row to its final index and recalculates its dependencies transactionally.</summary>
        public static SchedulePlan Reorder(SchedulePlan plan, int fromIndex, int toIndex)
        {
            var original = new List<ScheduledRow>(Calculate(plan));
            if (fromIndex < 0 || fromIndex >= original.Count)
                throw new ArgumentOutOfRangeException(nameof(fromIndex));
            if (toIndex < 0 || toIndex >= original.Count)
                throw new ArgumentOutOfRangeException(nameof(toIndex));

            SchedulePlan copy = plan.Clone();
            ScheduleRow row = copy.Rows[fromIndex];
            copy.Rows.RemoveAt(fromIndex);
            copy.Rows.Insert(toIndex, row);

            ScheduledRow moved = original[fromIndex];
            original.RemoveAt(fromIndex);
            original.Insert(toIndex, moved);
            ScheduledRow[] updated = Calculate(copy);
            for (int i = 0; i < updated.Length; i++)
            {
                if (original[i].Row.Locked && !original[i].Dates.AsSpan().SequenceEqual(updated[i].Dates))
                    throw LockedError(original[i].Row);
            }
            return copy;
        }

        private static CalendarContext Validate(SchedulePlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (String.IsNullOrWhiteSpace(plan.Name))
                throw new ArgumentException("排期名称不能为空。", nameof(plan));
            CheckDate(plan.Start);
            if (plan.Rows == null || plan.DaysOff == null || plan.WorkDays == null)
                throw new ArgumentException("排期行、休假和补班列表不能为空。", nameof(plan));
            if (plan.Rows.Count > MaxRows)
                throw new ArgumentException("排期最多 500 行。", nameof(plan));
            if (plan.DaysOff.Count > MaxSpanDays || plan.WorkDays.Count > MaxSpanDays)
                throw new ArgumentException("休假和补班列表各最多 3660 项。", nameof(plan));

            CalendarContext calendar = new CalendarContext();
            foreach (DateTime date in plan.DaysOff)
            {
                CheckDate(date);
                calendar.DaysOff.Add(date.Date);
            }
            foreach (DateTime date in plan.WorkDays)
            {
                CheckDate(date);
                if (calendar.DaysOff.Contains(date.Date))
                    throw new ArgumentException("同一天不能同时设为休假和补班。", nameof(plan));
                calendar.WorkDays.Add(date.Date);
            }

            foreach (ScheduleRow row in plan.Rows)
            {
                if (row == null) throw new ArgumentException("排期行不能为空。", nameof(plan));
                if (String.IsNullOrWhiteSpace(row.Name))
                    throw new ArgumentException("排期行名称不能为空。", nameof(plan));
                if (row.Days < 1 || row.Days > MaxSpanDays)
                    throw new ArgumentException("每行工期必须在 1 到 3660 天之间。", nameof(plan));
                switch (row.StartMode)
                {
                    case StartMode.Plan:
                    case StartMode.AfterPrevious:
                    case StartMode.WithPrevious:
                        break;
                    case StartMode.Fixed:
                        CheckDate(row.FixedDate);
                        break;
                    default:
                        throw new ArgumentException("未知的排期开始方式。", nameof(plan));
                }
                switch (row.Calendar)
                {
                    case CalendarMode.Inherit:
                    case CalendarMode.Continuous:
                    case CalendarMode.Weekdays:
                        break;
                    default:
                        throw new ArgumentException("未知的排期日历方式。", nameof(plan));
                }
            }
            return calendar;
        }

        private static ScheduledRow[] CalculateRows(SchedulePlan plan, CalendarContext calendar,
            (ScheduledRow[] Original, bool[] Selected)? edit = null, bool independent = false)
        {
            ScheduledRow[] result = new ScheduledRow[plan.Rows.Count];
            DateTime first = plan.Start.Date;
            DateTime last = first;
            for (int i = 0; i < result.Length; i++)
            {
                ScheduleRow row = plan.Rows[i];
                ScheduledRow? previous = i == 0 ? null : result[i - 1];
                ScheduledRow current;
                try
                {
                    current = CalculateRow(plan, calendar, row, previous);
                }
                catch (Exception ex) when (ex is ArgumentOutOfRangeException or ScheduleLimitException)
                {
                    if (edit is not { } failedEdit ||
                        !CanFreezeFailedDependency(failedEdit.Original, failedEdit.Selected, i, row, previous))
                        throw;
                    if (row.Locked) throw LockedError(row);
                    if (!independent) throw;
                    current = Freeze(plan, calendar, row, previous, failedEdit.Original[i]);
                }

                if (edit is { } baseline)
                {
                    bool changed = current.Start != baseline.Original[i].Start || current.End != baseline.Original[i].End;
                    if (changed && row.Locked) throw LockedError(row);
                    if (changed && independent && !baseline.Selected[i])
                        current = Freeze(plan, calendar, row, previous, baseline.Original[i]);
                }
                result[i] = current;
                if (current.Start < first) first = current.Start;
                if (current.End > last) last = current.End;
                if ((last - first).Days >= MaxSpanDays)
                    throw new ScheduleLimitException("排期起点和全部任务的总跨度不能超过 3660 天。");
            }
            return result;
        }

        private static bool CanFreezeFailedDependency(ScheduledRow[] original, bool[] selected, int index,
            ScheduleRow row, ScheduledRow? previous)
        {
            if (selected[index] || index == 0 || previous == null) return false;
            if (row.StartMode == StartMode.AfterPrevious)
                return previous.End != original[index - 1].End;
            if (row.StartMode == StartMode.WithPrevious)
                return previous.Start != original[index - 1].Start;
            return false;
        }

        private static ScheduledRow Freeze(SchedulePlan plan, CalendarContext calendar, ScheduleRow row,
            ScheduledRow? previous, ScheduledRow original)
        {
            row.StartMode = StartMode.Fixed;
            row.FixedDate = original.Start;
            return CalculateRow(plan, calendar, row, previous);
        }

        private static ScheduledRow CalculateRow(SchedulePlan plan, CalendarContext calendar,
            ScheduleRow row, ScheduledRow? previous)
        {
            DateTime source;
            switch (row.StartMode)
            {
                case StartMode.Fixed:
                    source = row.FixedDate.Date;
                    break;
                case StartMode.AfterPrevious:
                    source = previous == null ? plan.Start.Date : AddDays(previous.End, 1);
                    break;
                case StartMode.WithPrevious:
                    source = previous == null ? plan.Start.Date : previous.Start;
                    break;
                default:
                    source = plan.Start.Date;
                    break;
            }

            DateTime start = FindValid(source, 1, row, plan, calendar);
            DateTime[] dates = new DateTime[row.Days];
            DateTime date = start;
            for (int i = 0; i < dates.Length; i++)
            {
                if ((date - start).Days >= MaxSpanDays)
                    throw new ScheduleLimitException("单行排期跨度不能超过 3660 天。");
                dates[i] = date;
                if (i + 1 < dates.Length)
                    date = FindValid(AddDays(date, 1), 1, row, plan, calendar);
            }
            return new ScheduledRow { Row = row, Start = start, End = date, Dates = dates };
        }

        private static int CountDates(DateTime start, DateTime end, ScheduleRow row,
            SchedulePlan plan, CalendarContext calendar)
        {
            if ((end - start).Days >= MaxSpanDays)
                throw new ScheduleLimitException("单行排期跨度不能超过 3660 天。");
            int count = 0;
            DateTime date = start;
            while (true)
            {
                if (IsValid(date, row, plan, calendar)) count++;
                if (date == end) return count;
                date = AddDays(date, 1);
            }
        }

        private static DateTime FindValid(DateTime date, int direction, ScheduleRow row,
            SchedulePlan plan, CalendarContext calendar)
        {
            date = date.Date;
            for (int i = 0; i < MaxSpanDays; i++)
            {
                if (IsValid(date, row, plan, calendar)) return date;
                date = AddDays(date, direction);
            }
            throw new ScheduleLimitException("连续非工作日超过允许的排期跨度。");
        }

        private static bool IsValid(DateTime date, ScheduleRow row, SchedulePlan plan, CalendarContext calendar)
        {
            bool weekdays = row.Calendar == CalendarMode.Weekdays ||
                (row.Calendar == CalendarMode.Inherit && plan.SkipWeekends);
            if (!weekdays) return true;
            if (calendar.WorkDays.Contains(date)) return true;
            if (calendar.DaysOff.Contains(date)) return false;
            return date.DayOfWeek != DayOfWeek.Saturday && date.DayOfWeek != DayOfWeek.Sunday;
        }

        private static DateTime AddDays(DateTime date, int days)
        {
            date = date.Date;
            if (days < (MinDate - date).Days || days > (MaxDate - date).Days)
                throw new ArgumentOutOfRangeException(nameof(date), "排期日期必须在 1900-01-01 到 9998-12-31 之间。");
            return date.AddDays(days);
        }

        private static void CheckDate(DateTime date)
        {
            if (date.Date < MinDate || date.Date > MaxDate)
                throw new ArgumentOutOfRangeException(nameof(date), "排期日期必须在 1900-01-01 到 9998-12-31 之间。");
        }

        private static InvalidOperationException LockedError(ScheduleRow row)
        {
            return new InvalidOperationException("排期行已锁定，无法修改或因依赖而移动：" + row.Name);
        }
    }
}
