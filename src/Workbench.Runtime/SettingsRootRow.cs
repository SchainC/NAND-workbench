using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Workbench.Runtime
{
    public sealed class SettingsRootRow : INotifyPropertyChanged
    {
        private string _path;
        private string _statusText;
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
            _statusText = PathProbeText.FromState(initialState);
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
                }
                StatusText = PathProbeText.FromState(value);
            }
        }

        public string StatusText
        {
            get { return _statusText; }
            set
            {
                string next = value ?? string.Empty;
                if (!string.Equals(_statusText, next, StringComparison.Ordinal))
                {
                    _statusText = next;
                    OnPropertyChanged("StatusText");
                }
            }
        }

        public void ApplyResult(PathProbeResult result)
        {
            if (result == null)
            {
                return;
            }

            ProbeState = result.State;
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
