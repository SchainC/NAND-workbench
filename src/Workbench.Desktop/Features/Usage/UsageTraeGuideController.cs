using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Usage;

internal sealed class UsageTraeGuideController : IDisposable
{
    private const string OfficialUrl = "https://console.enterprise.trae.cn/personal/usage?usageTab=usage";
    private readonly UsageView _view;
    private readonly UsageViewModel _model;
    private readonly ITraeCredentialStore _credentials;
    private readonly UsageTraeAutoCheck _autoCheck;
    private readonly IUsagePresentationEngine _presentation;
    private readonly UsageSettingsOverlayController _settings;
    private UsageTraeCheckOutcome? _lastAppliedCheck;
    private CancellationTokenSource? _run;
    private Task? _activeTask;
    private bool _disposed;
    private bool _lastUsedApi;
    private bool _lastInteractive;
    private string _step = string.Empty;
    private string _failureText = string.Empty;
    private string _previousState = "Idle";
    private FailureAction _failure;
    private TraeSyncResult? _result;

    internal UsageTraeGuideController(UsageView view, UsageViewModel model, ITraeCredentialStore credentials,
        UsageTraeAutoCheck autoCheck, IUsagePresentationEngine presentation, UsageSettingsOverlayController settings)
    {
        _view = view;
        _model = model;
        _credentials = credentials;
        _autoCheck = autoCheck;
        _autoCheck.Checked += OnAutoCheckCompleted;
        _presentation = presentation;
        _settings = settings;
        view.TraeUrl.Text = OfficialUrl;
        view.TraeHelp.Click += (_, _) => Open(_run != null ? GuideMode.Running : GuideMode.Intro);
        view.TraeClose.Click += (_, _) => Close();
        view.TraeCancel.Click += (_, _) => Cancel();
        view.TraeReopen.Click += async (_, _) => await ReopenAsync();
        view.TraeNext.Click += async (_, _) => await NextAsync();
        view.TraeCopy.Click += (_, _) => CopyUrl();
        view.TraeAuto.Click += (_, _) => SaveAutoCheck();
        view.TraeGuideApiSync.Click += async (_, _) => await PrepareAndSyncAsync();
        view.TraeGuidePassword.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await PrepareAndSyncAsync();
        };
    }

    internal GuideMode Mode { get; private set; }
    internal bool IsOpen => _view.TraeOverlay.Visibility == Visibility.Visible;

    internal Task StartApiAsync() => StartAsync(api: true, interactive: false);

    private void OnAutoCheckCompleted(UsageTraeCheckOutcome outcome)
    {
        ApplyLatestAutoCheck();
        if (outcome.Result is { NeedsLogin: false }) _view.MarkTraeDataChanged();
    }

    internal void ApplyLatestAutoCheck()
    {
        UsageTraeCheckOutcome? outcome = _autoCheck.LastCheck;
        if (_disposed || outcome == null || ReferenceEquals(_lastAppliedCheck, outcome) ||
            _run != null || IsOpen || _model.Query.App == UsageAppNames.Claude)
            return;

        _lastAppliedCheck = outcome;
        _lastUsedApi = outcome.UsedApi;
        _lastInteractive = false;
        if (outcome.Error != null)
        {
            Fail(GetFailureAction(outcome.Error.Message), automatic: true);
        }
        else if (outcome.Result is { } result)
        {
            if (result.NeedsLogin) Fail(FailureAction.Login, automatic: true);
            else SetCompletedState(result, outcome.At);
        }
    }

    internal Task SyncAsync()
    {
        if (_disposed) return Task.CompletedTask;
        if (_run != null)
        {
            Open(GuideMode.Running);
            return _activeTask ?? Task.CompletedTask;
        }

        bool useApi;
        try { useApi = _credentials.HasCredentials(_model.DbPath); }
        catch (Exception) { useApi = false; }
        if (Mode is GuideMode.Failed)
        {
            Open(_failure == FailureAction.Login ? GuideMode.Intro : Mode);
            return Task.CompletedTask;
        }
        if (!useApi && !Directory.Exists(_model.BrowserProfilePath))
        {
            Open(GuideMode.Intro);
            return Task.CompletedTask;
        }

        return StartAsync(useApi, interactive: false);
    }

    internal void Close()
    {
        _view.TraeGuidePassword.Clear();
        _view.SetOverlay(_view.TraeOverlay, false, _view.TraeHelp);
        ApplyLatestAutoCheck();
    }

    internal void OpenOfficial()
    {
        if (_model.IsAutomatedRun) return;
        try { Process.Start(new ProcessStartInfo(OfficialUrl) { UseShellExecute = true }); }
        catch (Exception)
        {
            _model.Status = "无法打开官方用量页面。";
            _view.UpdateStatus();
        }
    }

    private void Open(GuideMode mode)
    {
        if (_disposed) return;
        Mode = mode;
        _view.TraeNote.Text = string.Empty;
        if (mode == GuideMode.Intro)
        {
            _view.TraeGuideEmail.Text = _settings.GetCredentialSummary()?.Email ?? string.Empty;
            _view.TraeGuidePassword.Clear();
            _view.TraeGuideCredError.Text = string.Empty;
        }
        Render();
        _view.SetOverlay(_view.TraeOverlay, true, mode == GuideMode.Intro ? _view.TraeGuideEmail : _view.TraeNext);
    }

    private async Task NextAsync()
    {
        switch (Mode)
        {
            case GuideMode.Intro:
                await StartAsync(api: false, interactive: true);
                break;
            case GuideMode.Running:
                Close();
                break;
            case GuideMode.Failed:
                switch (_failure)
                {
                    case FailureAction.Login: Open(GuideMode.Intro); break;
                    case FailureAction.Official: Close(); OpenOfficial(); break;
                    default: await StartAsync(_lastUsedApi, _lastInteractive); break;
                }
                break;
            case GuideMode.Done:
                Close();
                _view.ShowTraeRows();
                break;
        }
    }

    private async Task PrepareAndSyncAsync()
    {
        if (_settings.TryPrepareCredentials(_view.TraeGuideEmail, _view.TraeGuidePassword,
            _view.TraeGuideCredError, requireExisting: true))
            await StartApiAsync();
    }

    private Task StartAsync(bool api, bool interactive)
    {
        if (_disposed) return Task.CompletedTask;
        if (_run != null)
        {
            Open(GuideMode.Running);
            return _activeTask ?? Task.CompletedTask;
        }

        _lastUsedApi = api;
        _lastInteractive = interactive;
        _step = api ? "ApiLogin" : interactive ? "Open" : "Check";
        _previousState = _model.TraeState;
        _model.TraeState = "Running";
        _model.Status = "正在同步 TRAE 用量…";
        _view.UpdateStatus();
        Mode = GuideMode.Running;
        _run = new CancellationTokenSource();
        Open(GuideMode.Running);
        _activeTask = RunAsync(_run, api, interactive);
        return _activeTask;
    }

    private async Task RunAsync(CancellationTokenSource operation, bool api, bool interactive)
    {
        // Callbacks can originate on any thread and can arrive after cancellation or a later run.
        IProgress<string> progress = new Progress<string>(step => _view.Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_run, operation) || operation.IsCancellationRequested || Mode != GuideMode.Running)
                return;
            if (step is "ApiLogin" or "ApiFetch" or "Save" or "Check" or "Open" or "Login" or
                "Navigate" or "Page" or "Select" or "Export" or "Download")
            {
                _step = step;
                if (IsOpen) Render();
            }
        }));

        try
        {
            TraeSyncResult result = await _autoCheck.RunManualAsync(api, interactive, progress, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (_disposed) return;

            if (result.NeedsLogin)
            {
                Fail(FailureAction.Login);
            }
            else
            {
                SetCompletedState(result, DateTimeOffset.Now);
                _view.QueryPage();
            }
        }
        catch (Exception) when (operation.IsCancellationRequested)
        {
            if (_disposed) return;
            _model.TraeState = _previousState;
            _model.Status = "已取消 TRAE 同步。";
            Mode = GuideMode.Intro;
            if (IsOpen) Open(Mode);
            _view.UpdateStatus();
        }
        catch (Exception error)
        {
            if (!_disposed)
                Fail(GetFailureAction(error.Message), error.Message.Contains("登录窗口已关闭", StringComparison.Ordinal));
        }
        finally
        {
            _lastAppliedCheck = _autoCheck.LastCheck;
            _run = null;
            operation.Dispose();
        }
    }

    private void SetCompletedState(TraeSyncResult result, DateTimeOffset at)
    {
        _result = result;
        _model.SyncAt = at;
        _model.TraeState = "Connected";
        _model.Status = result.Downloaded ? "TRAE 用量已同步。" : "TRAE 用量已检查，数据无变化。";
        Mode = GuideMode.Done;
        if (IsOpen) Open(Mode);
        _view.UpdateStatus();
    }

    private static FailureAction GetFailureAction(string message)
    {
        if (message.Contains("默认浏览器", StringComparison.Ordinal) || message.Contains("默认 HTTPS", StringComparison.Ordinal)
            || message.Contains("default browser", StringComparison.OrdinalIgnoreCase))
            return FailureAction.Official;

        foreach (string marker in new[] { "重新登录", "登录超时", "登录窗口已关闭", "浏览器启动失败", "未识别到官方用量",
            "登录失败", "凭据无法解密", "401", "login required", "credentials" })
        {
            if (message.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return FailureAction.Login;
        }
        return FailureAction.Retry;
    }

    private void Fail(FailureAction action, bool browserClosed = false, bool automatic = false)
    {
        _failure = action;
        _failureText = action switch
        {
            FailureAction.Login when browserClosed => "专用登录窗口已关闭，请重新打开并保留官方用量页面。",
            FailureAction.Login => "TRAE 登录失败或已过期，请重新登录后同步。",
            FailureAction.Official => "请将 Chrome 或 Edge 设为默认浏览器，也可在官网查看用量后手工录入额度。",
            _ when !automatic && _step == "Save" => "无法保存 TRAE 用量，请检查本地数据目录后重试。",
            _ => "无法完成 TRAE 同步，请检查网络后重试。"
        };
        _model.TraeState = action == FailureAction.Login ? "Login" : "Failed";
        _model.Status = _failureText;
        Mode = GuideMode.Failed;
        if (IsOpen)
        {
            Open(Mode);
            if (browserClosed) _view.TraeNote.Text = "请重新登录后保持专用窗口开启，直到同步结束。";
        }
        _view.UpdateStatus();
    }

    private void Cancel()
    {
        if (Mode == GuideMode.Failed && _failure == FailureAction.Official)
        {
            Open(GuideMode.Intro);
            return;
        }
        Close();
        if (Mode == GuideMode.Running) _run?.Cancel();
    }

    private async Task ReopenAsync()
    {
        if (_run == null || _run.IsCancellationRequested) return;
        Task? running = _activeTask;
        _run.Cancel();
        if (running != null) await running;
        await StartAsync(api: false, interactive: true);
    }

    private void SaveAutoCheck()
    {
        try
        {
            _model.SetAutoTrae(_view.TraeAuto.IsChecked == true);
            _view.AutoTrae.IsChecked = _model.Settings.AutoTrae;
        }
        catch (Exception)
        {
            _view.TraeAuto.IsChecked = _model.Settings.AutoTrae;
            _view.TraeNote.Text = "未能保存自动检查设置。";
        }
    }

    private void CopyUrl()
    {
        try
        {
            Clipboard.SetText(OfficialUrl);
            _view.TraeCopy.Content = "已复制";
        }
        catch (ExternalException)
        {
            _view.TraeUrl.Focus();
            _view.TraeUrl.SelectAll();
            _view.TraeNote.Text = "剪贴板暂不可用，请按 Ctrl+C 复制网址。";
        }
    }

    private void Render()
    {
        _view.TraeAuto.IsChecked = _model.Settings.AutoTrae;
        _view.TraeDirectLogin.Visibility = UsageView.VisibleWhen(Mode == GuideMode.Intro);
        _view.TraeAddress.Visibility = UsageView.VisibleWhen(Mode == GuideMode.Intro ||
            (Mode == GuideMode.Running && !_lastUsedApi && _lastInteractive));
        _view.TraeReopen.Visibility = UsageView.VisibleWhen(Mode == GuideMode.Running && _lastInteractive);
        _view.TraeSummary.Visibility = UsageView.VisibleWhen(Mode == GuideMode.Done);
        _view.TraeCancel.Visibility = UsageView.VisibleWhen(Mode != GuideMode.Done);
        _view.TraeTitle.Text = Mode switch
        {
            GuideMode.Intro => "连接 TRAE 企业版",
            GuideMode.Running => "正在同步 TRAE 用量",
            GuideMode.Failed => "TRAE 同步失败",
            _ => "TRAE 用量同步完成"
        };
        _view.TraeHint.Text = Mode switch
        {
            GuideMode.Intro => "可使用企业账号直连，也可在专用浏览器窗口中登录并同步。",
            GuideMode.Running => _presentation.GetTraeStepText(_step),
            GuideMode.Failed => _failureText,
            _ => "可在用量明细中查看本次同步结果。"
        };
        _view.TraeNext.Content = Mode switch
        {
            GuideMode.Intro => "打开浏览器并登录",
            GuideMode.Running => "后台继续",
            GuideMode.Failed when _failure == FailureAction.Login => "查看登录步骤",
            GuideMode.Failed when _failure == FailureAction.Official => "查看官方用量",
            GuideMode.Failed => "重试",
            _ => "查看用量明细"
        };
        _view.TraeCancel.Content = Mode == GuideMode.Running ? "取消同步" :
            Mode == GuideMode.Failed && _failure == FailureAction.Official ? "重新连接" : "关闭";
        _view.TraeSteps.Children.Clear();
        if (Mode == GuideMode.Intro)
        {
            RenderSteps(new[] { "打开专用浏览器窗口", "登录 TRAE 企业账号",
                "进入「个人用量 → 用量管理」", "保持窗口打开，等待近 30 天用量同步完成" });
        }
        else if (Mode == GuideMode.Running && _lastUsedApi)
        {
            RenderSteps(new[] { "登录企业账号", "读取官方用量", "保存用量明细" },
                _step == "Save" ? 3 : _step == "ApiFetch" ? 2 : 1);
        }
        else if (Mode == GuideMode.Running)
        {
            int current = _step switch
            {
                "Login" => 2, "Navigate" or "Page" => 3, "Select" or "Export" or "Download" => 4, "Save" => 5, _ => 1
            };
            RenderSteps(new[] { "打开或检查专用窗口", "登录企业账号", "打开官方用量页面", "导出用量明细", "保存到本地" }, current);
        }
        else if (Mode == GuideMode.Done && _result is { } result)
        {
            _view.TraeRows.Text = result.RowCount.ToString("N0", CultureInfo.CurrentCulture);
            _view.TraeCalls.Text = _presentation.FormatNumber(result.Calls);
            _view.TraeTokens.Text = _presentation.FormatNumber(result.TotalTokens);
        }
    }

    private void RenderSteps(string[] steps, int current = 0)
    {
        for (int index = 0; index < steps.Length; index++)
        {
            int step = index + 1;
            var label = new TextBlock { Text = $"{step}. {steps[index]}", TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0) };
            label.SetResourceReference(TextBlock.ForegroundProperty, step == current ? "Brush.Accent" : "Brush.TextMuted");
            _view.TraeSteps.Children.Add(label);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _autoCheck.Checked -= OnAutoCheckCompleted;
        _run?.Cancel();
        _view.TraeGuidePassword.Clear();
    }

    internal enum GuideMode { Intro, Running, Failed, Done }
    private enum FailureAction { Login, Official, Retry }
}
