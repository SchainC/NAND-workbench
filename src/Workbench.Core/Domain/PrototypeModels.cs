using System;
using System.Collections.Generic;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Workbench.Core.Domain
{
    public enum PrototypeRenderMode
    {
        SoftwareOnly = 0,
        Default = 1
    }

    public enum PrototypeTheme
    {
        Light = 0,
        Dark = 1
    }

    public sealed partial class PrototypeTaskRow : ObservableObject
    {
        public string Id { get; }

        [ObservableProperty]
        private bool _done;

        [ObservableProperty]
        private bool _isDone;

        [ObservableProperty]
        private string _kind = "个人";

        [ObservableProperty]
        private string _title = string.Empty;

        [ObservableProperty]
        private string _workStatusCode = "NotStarted";

        [ObservableProperty]
        private string _workStatusText = "未开始";

        [ObservableProperty]
        private bool _hasPriority;

        [ObservableProperty]
        private string _stars = "—";

        [ObservableProperty]
        private string _dueBucket = "Normal";

        [ObservableProperty]
        private string _dueText = string.Empty;

        [ObservableProperty]
        private bool _isToday;

        public PrototypeTaskRow(string id)
        {
            Id = id ?? throw new ArgumentNullException(nameof(id));
        }
    }

    public sealed class PrototypeLinkRow
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string DisplayHost { get; init; } = string.Empty;
        public string GroupName { get; init; } = string.Empty;
        public string Note { get; init; } = string.Empty;
    }

    public sealed class PrototypeGroupSection
    {
        public string GroupName { get; init; } = string.Empty;
        public string CountText { get; init; } = string.Empty;
        public IReadOnlyList<PrototypeLinkRow> Rows { get; init; } = Array.Empty<PrototypeLinkRow>();
    }
}
