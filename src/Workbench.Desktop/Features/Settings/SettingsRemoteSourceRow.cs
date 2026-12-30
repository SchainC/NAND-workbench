using System;
using System.ComponentModel;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Settings
{
    public sealed class SettingsRemoteSourceRow : INotifyPropertyChanged
    {
        private string _id = string.Empty;
        private string _name = string.Empty;
        private string _uncRoot = string.Empty;
        private bool _enabled = true;
        private bool _sameDirJson = true;
        private string _statusText = "尚未检查";

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Id
        {
            get => _id;
            set => SetField(ref _id, value, nameof(Id));
        }

        public string Name
        {
            get => _name;
            set => SetField(ref _name, value, nameof(Name));
        }

        public string UncRoot
        {
            get => _uncRoot;
            set => SetField(ref _uncRoot, value, nameof(UncRoot));
        }

        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (SetField(ref _enabled, value, nameof(Enabled)))
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(EnabledText)));
            }
        }

        public bool SameDirJson
        {
            get => _sameDirJson;
            set
            {
                if (SetField(ref _sameDirJson, value, nameof(SameDirJson)))
                    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(JsonText)));
            }
        }

        public string EnabledText => Enabled ? "是" : "否";
        public string JsonText => SameDirJson ? "是" : "否";

        public string StatusText
        {
            get => _statusText;
            set => SetField(ref _statusText, value, nameof(StatusText));
        }

        public static string FormatStatusText(RemoteSourceSyncStatus? status)
        {
            if (status == null) return "尚未检查";
            if (status.Ok) return $"正常：复制 {status.Copied}，跳过 {status.Skipped}";
            return $"失败：{status.ErrorCategory} [{status.ErrorCode}]";
        }

        public void UpdateStatus(RemoteSourceSyncStatus? status)
        {
            StatusText = FormatStatusText(status);
        }

        public void UpdateDetails(string name, string uncRoot, bool enabled, bool sameDirJson)
        {
            Name = name;
            UncRoot = uncRoot;
            Enabled = enabled;
            SameDirJson = sameDirJson;
        }

        private bool SetField<T>(ref T field, T value, string propertyName)
        {
            if (Equals(field, value)) return false;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
            return true;
        }
    }
}
