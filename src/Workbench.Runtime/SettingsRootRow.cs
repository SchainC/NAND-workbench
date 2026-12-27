using System;
using System.ComponentModel;

namespace Workbench.Runtime
{
    public sealed class SettingsRootRow : INotifyPropertyChanged
    {
        private string _path;
        private PathProbeState _probeState;

        public event PropertyChangedEventHandler PropertyChanged;

        public SettingsRootRow(string path)
            : this(path, PathProbeState.Pending)
        {
        }

        public SettingsRootRow(string path, PathProbeState initialState)
        {
            _path = path ?? string.Empty;
            _probeState = initialState;
        }

        public string Path
        {
            get { return _path; }
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_path, next, StringComparison.Ordinal))
                {
                    _path = next;
                    OnPropertyChanged("Path");
                    if (_probeState != PathProbeState.Pending)
                    {
                        _probeState = PathProbeState.Pending;
                        OnPropertyChanged("ProbeState");
                        OnPropertyChanged("StatusText");
                    }
                }
            }
        }

        public PathProbeState ProbeState
        {
            get { return _probeState; }
            set
            {
                if (_probeState != value)
                {
                    _probeState = value;
                    OnPropertyChanged("ProbeState");
                    OnPropertyChanged("StatusText");
                }
            }
        }

        public string StatusText
        {
            get { return PathProbeText.FromState(_probeState); }
        }

        public bool ApplyResult(PathProbeResult result)
        {
            return ApplyResult(result, null);
        }

        public bool ApplyResult(PathProbeResult result, long? expectedGeneration)
        {
            if (result == null)
            {
                return false;
            }

            string rowKey = PathProbeService.NormalizePathKey(_path);
            string resultKey = !string.IsNullOrEmpty(result.NormalizedKey)
                ? PathProbeService.NormalizePathKey(result.NormalizedKey)
                : PathProbeService.NormalizePathKey(result.Path);

            if (string.IsNullOrEmpty(rowKey) || !string.Equals(rowKey, resultKey, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (expectedGeneration.HasValue && result.Generation != expectedGeneration.Value)
            {
                return false;
            }

            ProbeState = result.State;
            return true;
        }

        private void OnPropertyChanged(string propertyName)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null)
            {
                handler(this, new PropertyChangedEventArgs(propertyName));
            }
        }
    }
}
