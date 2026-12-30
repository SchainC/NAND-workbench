using System;
using System.Collections.Generic;

namespace Workbench.Schedule
{
    public enum StartMode { Plan, AfterPrevious, WithPrevious, Fixed }
    public enum CalendarMode { Inherit, Continuous, Weekdays }
    public enum EditKind { Move, ResizeStart, ResizeEnd }

    public sealed class SchedulePlan
    {
        public string Name { get; set; }
        public DateTime Start { get; set; }
        public bool SkipWeekends { get; set; }
        public List<ScheduleRow> Rows { get; set; }
        public List<DateTime> DaysOff { get; set; }
        public List<DateTime> WorkDays { get; set; }

        public SchedulePlan()
        {
            Name = "新排期";
            Start = DateTime.Today;
            SkipWeekends = true;
            Rows = new List<ScheduleRow>();
            DaysOff = new List<DateTime>();
            WorkDays = new List<DateTime>();
        }

        public SchedulePlan Clone()
        {
            var copy = (SchedulePlan)MemberwiseClone();
            copy.Rows = Rows.ConvertAll(row => row.Clone());
            copy.DaysOff = new List<DateTime>(DaysOff);
            copy.WorkDays = new List<DateTime>(WorkDays);
            return copy;
        }
    }

    public sealed class ScheduleRow
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public StartMode StartMode { get; set; }
        public DateTime FixedDate { get; set; }
        public int Days { get; set; }
        public CalendarMode Calendar { get; set; }
        public string Color { get; set; }
        public string Note { get; set; }
        public bool Locked { get; set; }

        public ScheduleRow()
        {
            Id = Guid.NewGuid().ToString("N");
            Name = "";
            StartMode = StartMode.AfterPrevious;
            FixedDate = DateTime.Today;
            Days = 1;
            Color = "#4185DD";
            Note = "";
        }

        public ScheduleRow Clone() { return (ScheduleRow)MemberwiseClone(); }
    }

    public sealed class ScheduledRow
    {
        public ScheduleRow Row { get; set; }
        public DateTime Start { get; set; }
        public DateTime End { get; set; }
        public DateTime[] Dates { get; set; }
    }
}
