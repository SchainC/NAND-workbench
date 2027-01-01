using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Usage;

public sealed class UsageTraeAutoCheck : IDisposable
{
    private readonly IUsageStore _store;
    private readonly ITraeCredentialStore _credentials;
    private readonly ITraeSyncService _sync;
    private readonly UsagePaths _paths;
    private readonly TimeSpan _interval;
    private readonly DispatcherTimer _timer;
    private readonly SemaphoreSlim _syncGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _waitingForFirstCheck;
    private bool _disposed;

    public UsageTraeAutoCheck(IUsageStore store, ITraeCredentialStore credentials, ITraeSyncService sync,
        string stateDir, Dispatcher dispatcher, TimeSpan? interval = null)
    {
        _store = store;
        _credentials = credentials;
        _sync = sync;
        _paths = new UsagePaths(stateDir);
        _interval = interval ?? TimeSpan.FromMinutes(30);
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = _interval };
        _timer.Tick += OnTick;
    }

    public bool IsEnabled => _timer.IsEnabled;

    internal UsageTraeCheckOutcome? LastCheck { get; private set; }
    internal event Action<UsageTraeCheckOutcome>? Checked;

    public void Start(TimeSpan? initialDelay = null)
    {
        if (_disposed || _timer.IsEnabled) return;

        TimeSpan delay = initialDelay.GetValueOrDefault();
        _waitingForFirstCheck = delay > TimeSpan.Zero;
        _timer.Interval = _waitingForFirstCheck ? delay : _interval;
        _timer.Start();
        if (!_waitingForFirstCheck) _ = CheckAsync();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_waitingForFirstCheck)
        {
            _waitingForFirstCheck = false;
            _timer.Interval = _interval;
        }
        _ = CheckAsync();
    }

    private async Task CheckAsync()
    {
        if (_disposed || !_syncGate.Wait(0)) return;

        CancellationToken token = _shutdown.Token;
        UsageTraeCheckOutcome? outcome = null;
        try
        {
            outcome = await Task.Run(async () =>
            {
                bool enabled;
                try { enabled = _store.IsTraeAutoCheckEnabled(_paths.SettingsPath); }
                catch (Exception) { return null; }
                if (!enabled) return null;

                bool useApi;
                try { useApi = _credentials.HasCredentials(_paths.DbPath); }
                catch (Exception) { useApi = false; }
                if (!useApi && !Directory.Exists(_paths.BrowserProfilePath))
                    return null;

                token.ThrowIfCancellationRequested();
                try
                {
                    TraeSyncResult result = await RunSyncAsync(useApi, automatic: true, interactive: false,
                        progress: null, token).ConfigureAwait(false);
                    return new UsageTraeCheckOutcome(result, null, useApi, DateTimeOffset.Now);
                }
                catch (Exception error) when (!token.IsCancellationRequested)
                {
                    return new UsageTraeCheckOutcome(null, error, useApi, DateTimeOffset.Now);
                }
            }, token);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Closing cancels the check and suppresses its result.
        }
        finally
        {
            _syncGate.Release();
        }

        if (_disposed || outcome == null) return;
        LastCheck = outcome;
        Checked?.Invoke(outcome);
    }

    internal async Task<TraeSyncResult> RunManualAsync(bool useApi, bool interactive, IProgress<string> progress,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await _syncGate.WaitAsync(linked.Token);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            return await RunSyncAsync(useApi, automatic: false, interactive, progress, linked.Token);
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private Task<TraeSyncResult> RunSyncAsync(bool useApi, bool automatic, bool interactive, IProgress<string>? progress,
        CancellationToken cancellationToken) =>
        useApi
            ? _sync.SyncApiAsync(_paths.DbPath, automatic: automatic, progress: progress, cancellationToken: cancellationToken)
            : _sync.SyncBrowserAsync(_paths.DbPath, automatic: automatic, interactive: interactive, progress: progress,
                cancellationToken: cancellationToken);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        try { _shutdown.Cancel(); }
        catch (AggregateException) { }
        finally { _shutdown.Dispose(); }
    }
}

internal sealed record UsageTraeCheckOutcome(TraeSyncResult? Result, Exception? Error, bool UsedApi, DateTimeOffset At);

internal sealed class UsagePaths(string stateDir)
{
    private readonly string _directory = Path.Combine(stateDir, "usage");
    internal string DbPath => Path.Combine(_directory, "usage.db");
    internal string SettingsPath => Path.Combine(_directory, "settings.json");
    internal string BrowserProfilePath => Path.Combine(_directory, "trae-browser-profile");
}
