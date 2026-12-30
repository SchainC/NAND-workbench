using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Usage;

public partial class UsageView
{
    private CancellationTokenSource? _queryCts;
    private long _queryGeneration;
    private bool _hasLoadedOnce;
    private bool _dataDirty = true;
    private bool _isQueryLoading;
    private bool _visibleEntryPending;

    public bool HasLoadedOnce => _hasLoadedOnce;
    public bool IsQueryLoading => _isQueryLoading;

    internal void QueryPage()
    {
        if (_disposed) return;
        _dataDirty = true;
        StartQueryLoad();
    }

    internal void EnsureInitialLoad()
    {
        if (_disposed || _hasLoadedOnce || _isQueryLoading) return;
        QueryPage();
    }

    private void OnLoadedInitialLoad(object sender, System.Windows.RoutedEventArgs e) => EnsureInitialLoad();

    private void StartQueryLoad()
    {
        if (_disposed) return;
        try { _queryCts?.Cancel(); } catch (Exception) { }

        var cts = new CancellationTokenSource();
        _queryCts = cts;
        long generation = ++_queryGeneration;
        _isQueryLoading = true;

        UsageQueryRequest querySnapshot = ViewModel.SnapshotQuery();
        string metricKey = ViewModel.MetricKey;
        DateTimeOffset? syncAt = ViewModel.SyncAt;
        string status = ViewModel.Status;
        bool busy = ViewModel.Busy;
        string traeState = ViewModel.TraeState;
        bool loadSettings = !ViewModel.SettingsLoaded;
        long settingsVersion = ViewModel.GetSettingsVersion();

        _ = RunQueryLoadAsync(cts, generation, querySnapshot, metricKey, syncAt, status,
            busy, traeState, loadSettings, settingsVersion);
    }

    private async Task RunQueryLoadAsync(
        CancellationTokenSource cts, long generation, UsageQueryRequest querySnapshot,
        string metricKey, DateTimeOffset? syncAt, string status, bool busy, string traeState,
        bool loadSettings, long settingsVersion)
    {
        try
        {
            UsagePageLoadResult? result = null;
            bool failed = false;
            try
            {
                result = await ViewModel.FetchPageAsync(
                    querySnapshot, metricKey, syncAt, status, busy, traeState, loadSettings, settingsVersion, cts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
                failed = true;
            }

            await Dispatcher.InvokeAsync(new Action(() =>
            {
                if (!ReferenceEquals(_queryCts, cts)) return;
                _queryCts = null;
                _isQueryLoading = false;
                if (_disposed || failed || cts.IsCancellationRequested || result == null || generation != _queryGeneration)
                    return;

                bool settingsBecameReady = ViewModel.ApplyPageResult(result);
                _hasLoadedOnce = true;
                _dataDirty = false;
                Render();
                if (settingsBecameReady && _settings.IsOpen) _settings.SyncFieldsFromSettings();

                if (!_pageVisible) return;
                if (settingsBecameReady) _trae.SetPageVisible(true);
                if (_visibleEntryPending)
                {
                    _visibleEntryPending = false;
                    if (!ViewModel.IsTrae && ViewModel.Settings.RefreshOnVisible) _ = ScanClaudeAsync();
                }
            }), DispatcherPriority.Normal).Task.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // View or dispatcher is shutting down; never surface unhandled background exceptions.
        }
        finally
        {
            try { cts.Dispose(); } catch (Exception) { }
        }
    }
}
