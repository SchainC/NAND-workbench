using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Workbench.Core.Schedule
{
    public enum StartMode { Plan, AfterPrevious, WithPrevious, Fixed }
    public enum CalendarMode { Inherit, Continuous, Weekdays }
    public enum EditKind { Move, ResizeStart, ResizeEnd }

    public sealed class SchedulePlan
    {
        [JsonRequired]
        public string Name { get; set; }
        [JsonRequired]
        public DateTime Start { get; set; }
        public bool SkipWeekends { get; set; }
        [JsonRequired]
        public List<ScheduleRow> Rows { get; set; }
        [JsonRequired]
        public List<DateTime> DaysOff { get; set; }
        [JsonRequired]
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
        [JsonRequired]
        public string Id { get; set; }
        [JsonRequired]
        public string Name { get; set; }
        public StartMode StartMode { get; set; }
        [JsonRequired]
        public DateTime FixedDate { get; set; }
        [JsonRequired]
        public int Days { get; set; }
        public CalendarMode Calendar { get; set; }
        [JsonRequired]
        public string Color { get; set; }
        public string? Note { get; set; }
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
        public ScheduleRow Row { get; set; } = null!;
        public DateTime Start { get; set; }
        public DateTime End { get; set; }
        public DateTime[] Dates { get; set; } = Array.Empty<DateTime>();
    }
}