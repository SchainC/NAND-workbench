using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Settings
{
    public sealed class SettingsViewModel
    {
        private readonly ITaskStateCoordinator _coordinator;

        public SettingsViewModel(ITaskStateCoordinator coordinator)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            Rows = new ObservableCollection<SettingsRootRow>();
            SourceRows = new ObservableCollection<SettingsRemoteSourceRow>();
        }

        public ITaskStateCoordinator Coordinator => _coordinator;
        public ObservableCollection<SettingsRootRow> Rows { get; }
        public ObservableCollection<SettingsRemoteSourceRow> SourceRows { get; }
        public string? LastValidationError { get; set; }

        public void SyncSourcesFromSettings()
        {
            List<RemoteSessionSource> sources = RemoteSessionSource.ReadFromSettings(_coordinator.State.Settings);
            Dictionary<string, RemoteSourceSyncStatus> statuses = RemoteSourceSyncStatus.ReadFromSettings(_coordinator.State.Settings);

            var desiredIds = new HashSet<string>(sources.Select(s => s.Id), StringComparer.Ordinal);
            for (int i = SourceRows.Count - 1; i >= 0; i--)
            {
                if (!desiredIds.Contains(SourceRows[i].Id)) SourceRows.RemoveAt(i);
            }

            for (int targetIndex = 0; targetIndex < sources.Count; targetIndex++)
            {
                RemoteSessionSource source = sources[targetIndex];
                statuses.TryGetValue(source.Id, out RemoteSourceSyncStatus? status);
                int existingIndex = -1;
                for (int i = 0; i < SourceRows.Count; i++)
                {
                    if (string.Equals(SourceRows[i].Id, source.Id, StringComparison.Ordinal))
                    {
                        existingIndex = i;
                        break;
                    }
                }

                if (existingIndex < 0)
                {
                    var row = new SettingsRemoteSourceRow { Id = source.Id };
                    row.UpdateDetails(source.Name, source.UncRoot, source.Enabled, source.SameDirJson);
                    row.UpdateStatus(status);
                    SourceRows.Insert(Math.Min(targetIndex, SourceRows.Count), row);
                }
                else
                {
                    SettingsRemoteSourceRow row = SourceRows[existingIndex];
                    row.UpdateDetails(source.Name, source.UncRoot, source.Enabled, source.SameDirJson);
                    row.UpdateStatus(status);
                    if (existingIndex != targetIndex) SourceRows.Move(existingIndex, targetIndex);
                }
            }
        }

        public List<string> ComputeNormalizedRoots()
        {
            WorkbenchSettingsModel s = _coordinator.State.Settings;
            var raw = new List<string>();
            if (s.LogRoots != null) raw.AddRange(s.LogRoots);
            if (raw.Count == 0 && !string.IsNullOrWhiteSpace(s.LogRoot)) raw.Add(s.LogRoot!);
            return _coordinator.NormalizeLogRoots(raw);
        }

        public void SyncRootsFromSettings()
        {
            List<string> normalized = ComputeNormalizedRoots();
            WorkbenchSettingsModel s = _coordinator.State.Settings;
            s.LogRoots = new List<string>(normalized);

            var desiredKeys = new HashSet<string>(
                normalized.Select(r => SettingsRootRow.NormalizePathKey(r)),
                StringComparer.OrdinalIgnoreCase);

            for (int i = Rows.Count - 1; i >= 0; i--)
            {
                string key = SettingsRootRow.NormalizePathKey(Rows[i].Path);
                if (!desiredKeys.Contains(key)) Rows.RemoveAt(i);
            }

            for (int targetIndex = 0; targetIndex < normalized.Count; targetIndex++)
            {
                string path = normalized[targetIndex];
                string key = SettingsRootRow.NormalizePathKey(path);
                int existingIndex = -1;
                for (int i = 0; i < Rows.Count; i++)
                {
                    if (string.Equals(SettingsRootRow.NormalizePathKey(Rows[i].Path), key, StringComparison.OrdinalIgnoreCase))
                    {
                        existingIndex = i;
                        break;
                    }
                }

                if (existingIndex < 0)
                {
                    Rows.Insert(Math.Min(targetIndex, Rows.Count), new SettingsRootRow(path));
                }
                else if (existingIndex != targetIndex)
                {
                    Rows.Move(existingIndex, targetIndex);
                }
            }
        }

        public static string FormatSummary(IEnumerable<SettingsRootRow> rows)
        {
            List<SettingsRootRow> list = rows.ToList();
            if (list.Count == 0) return "尚未设置日志目录";
            int accessible = list.Count(r => r.ProbeState == PathProbeState.Accessible);
            int unavailable = list.Count(r => r.ProbeState == PathProbeState.Inaccessible || r.ProbeState == PathProbeState.Timeout);
            int pending = list.Count - accessible - unavailable;
            string text = "日志目录 " + list.Count + " 个 · 可访问 " + accessible;
            if (unavailable > 0) text += " · 异常 " + unavailable;
            if (pending > 0) text += " · 检查中/繁忙 " + pending;
            return text;
        }
    }
}
