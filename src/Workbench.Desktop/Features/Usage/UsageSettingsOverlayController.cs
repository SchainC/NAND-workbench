using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Usage;

internal sealed class UsageSettingsOverlayController
{
    private const string LoadingSettingsText = "正在读取用量设置…";
    private readonly UsageView _view;
    private readonly UsageViewModel _model;
    private readonly ITraeCredentialStore _credentials;

    internal UsageSettingsOverlayController(UsageView view, UsageViewModel model, ITraeCredentialStore credentials)
    {
        _view = view;
        _model = model;
        _credentials = credentials;
        view.UsageSettings.Click += (_, _) => Open();
        view.UsageSettingsClose.Click += (_, _) => Close();
        view.UsageSettingsScrim.MouseLeftButtonDown += (_, _) => Close();
        view.UsageSettingsBrowse.Click += (_, _) => Browse();
        view.UsageSettingsSave.Click += (_, _) => SaveSettings(includeRoot: true);
        view.RootPath.LostFocus += (_, _) =>
        {
            if (IsOpen) SaveSettings(includeRoot: true);
        };
        view.RootPath.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            SaveSettings(includeRoot: true);
        };
        view.RefreshOnVisible.Click += (_, _) => SaveSettings(includeRoot: false);
        view.AutoTrae.Click += (_, _) => SaveSettings(includeRoot: false);
        view.TraeSettingsClearCred.Click += (_, _) => ClearCredentials();
        view.TraeSettingsSaveCred.Click += (_, _) => SaveCredentials(sync: false);
        view.TraeSettingsSaveSync.Click += (_, _) => SaveCredentials(sync: true);
        view.TraeSettingsPassword.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            SaveCredentials(sync: true);
        };
        view.UsageSettingsCalibrate.Click += (_, _) => view.CalibrateQuota();
    }

    internal bool IsOpen => _view.UsageSettingsOverlay.Visibility == Visibility.Visible;

    internal void Open()
    {
        _view.UsageSettingsSyncStatus.Text = string.Empty;
        SyncFieldsFromSettings();
        if (!_model.SettingsLoaded) _view.EnsureInitialLoad();
        _view.TraeSettingsCredError.Text = string.Empty;
        _view.TraeSettingsPassword.Clear();
        _view.UsageSettingsQuota.Text = _view.UsageQuotaSummary.Text;
        UpdateCredentialSummary(fillEmail: true);
        IInputElement focus = _model.SettingsLoaded ? _view.RootPath : _view.UsageSettingsClose;
        _view.SetOverlay(_view.UsageSettingsOverlay, true, focus);
    }

    internal void SyncFieldsFromSettings()
    {
        _view.UsageSettingsPreferences.IsEnabled = _model.SettingsLoaded;
        if (!_model.SettingsLoaded)
        {
            _view.UsageSettingsSyncStatus.Text = LoadingSettingsText;
            return;
        }

        if (_view.UsageSettingsSyncStatus.Text == LoadingSettingsText)
            _view.UsageSettingsSyncStatus.Text = string.Empty;
        _view.RootPath.Text = _model.Settings.Root;
        _view.RefreshOnVisible.IsChecked = _model.Settings.RefreshOnVisible;
        _view.AutoTrae.IsChecked = _model.Settings.AutoTrae;
    }

    internal void Close()
    {
        if (IsOpen) SaveSettings(includeRoot: true);
        _view.TraeSettingsPassword.Clear();
        _view.SetOverlay(_view.UsageSettingsOverlay, false, _view.UsageSettings);
    }

    internal bool TryPrepareCredentials(TextBox emailBox, PasswordBox passwordBox, TextBlock error, bool requireExisting)
    {
        string email = emailBox.Text.Trim();
        error.Text = string.Empty;
        try
        {
            string password = passwordBox.Password;
            if (password.Length != 0)
            {
                if (email.Length == 0)
                {
                    error.Text = "请输入 TRAE 企业版登录邮箱。";
                    return false;
                }

                _credentials.SaveCredentials(_model.DbPath, email, password);
                passwordBox.Clear();
                return true;
            }

            TraeCredentialSummary? saved = _credentials.GetCredentialSummary(_model.DbPath);
            if (requireExisting && saved != null &&
                (email.Length == 0 || email.Equals(saved.Email, StringComparison.OrdinalIgnoreCase)))
                return true;
            error.Text = "请输入 TRAE 企业版登录邮箱和密码。";
            return false;
        }
        catch (Exception)
        {
            error.Text = "无法读取或保存 TRAE 凭据，请重新输入后再试。";
            return false;
        }
    }

    internal TraeCredentialSummary? GetCredentialSummary()
    {
        try { return _credentials.GetCredentialSummary(_model.DbPath); }
        catch (Exception) { return null; }
    }

    private void Browse()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择 Claude 会话目录" };
        if (System.IO.Directory.Exists(_view.RootPath.Text))
            dialog.InitialDirectory = _view.RootPath.Text;
        if (dialog.ShowDialog(Window.GetWindow(_view)) == true)
        {
            _view.RootPath.Text = dialog.FolderName;
            SaveSettings(includeRoot: true);
        }
    }

    private void SaveSettings(bool includeRoot)
    {
        if (!_model.SettingsLoaded) return;

        try
        {
            UsageSettingsData current = _model.Settings;
            string root = includeRoot ? _view.RootPath.Text.Trim() : current.Root;
            bool rootChanged = !string.Equals(root, current.Root, StringComparison.Ordinal);
            bool refreshOnVisible = _view.RefreshOnVisible.IsChecked == true;
            bool autoTrae = _view.AutoTrae.IsChecked == true;
            if (!rootChanged && refreshOnVisible == current.RefreshOnVisible && autoTrae == current.AutoTrae) return;

            _model.SaveSettings(new UsageSettingsData { Root = root, RefreshOnVisible = refreshOnVisible, AutoTrae = autoTrae });
            _view.UsageSettingsSyncStatus.Text = "设置已保存";
            if (rootChanged) _view.ScanChangedClaudeRoot();
        }
        catch (Exception)
        {
            _view.RefreshOnVisible.IsChecked = _model.Settings.RefreshOnVisible;
            _view.AutoTrae.IsChecked = _model.Settings.AutoTrae;
            _view.UsageSettingsSyncStatus.Text = "无法保存用量设置。";
        }
    }

    private void SaveCredentials(bool sync)
    {
        if (!TryPrepareCredentials(_view.TraeSettingsEmail, _view.TraeSettingsPassword,
            _view.TraeSettingsCredError, requireExisting: sync))
            return;
        UpdateCredentialSummary(fillEmail: false);
        if (sync)
        {
            Close();
            _view.StartTraeApiSync();
        }
    }

    private void ClearCredentials()
    {
        _view.TraeSettingsPassword.Clear();
        try
        {
            _credentials.RemoveCredentials(_model.DbPath);
            _view.TraeSettingsCredError.Text = string.Empty;
            UpdateCredentialSummary(fillEmail: true);
        }
        catch (Exception)
        {
            _view.TraeSettingsCredError.Text = "无法清除 TRAE 凭据。";
        }
    }

    private void UpdateCredentialSummary(bool fillEmail)
    {
        TraeCredentialSummary? saved = GetCredentialSummary();
        _view.TraeSettingsCredStatus.Text = saved == null ? "未保存凭据" : "已保存登录凭据";
        _view.TraeSettingsClearCred.IsEnabled = saved != null;
        if (fillEmail) _view.TraeSettingsEmail.Text = saved?.Email ?? string.Empty;
    }
}
