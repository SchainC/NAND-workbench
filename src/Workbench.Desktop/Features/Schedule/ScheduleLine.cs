using System;
using System.ComponentModel;
using System.Globalization;
using Workbench.Core.Schedule;

namespace Workbench.Desktop.Features.Schedule
{
    public sealed class ScheduleLine : INotifyPropertyChanged
    {
        public ScheduledRow Value { get; private set; } = null!;
        public int Index { get; private set; }
        public string Name => Value.Row.Name;
        public string Note => Value.Row.Note ?? "";
        public string Color => Value.Row.Color;
        public int Mode => (int)Value.Row.StartMode;
        public int Calendar => (int)Value.Row.Calendar;
        public int Days => Value.Row.Days;
        public bool Locked => Value.Row.Locked;
        public bool CanChange => !Locked;
        public string Start => Value.Start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        public string End => Value.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(int index, ScheduledRow row)
        {
            Index = index;
            Value = row;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(""));
        }
    }
}
