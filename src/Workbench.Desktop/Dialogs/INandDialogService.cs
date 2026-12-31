using System;
using System.Windows;
using Microsoft.Win32;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Dialogs
{
    public interface INandDialogService
    {
        string[]? PickSessionFiles(string? initialDirectory = null);
        string? PickSessionFile(string? initialDirectory = null);
        string? PickFolder(string? initialDirectory = null);
        string[]? PickSessionFolders(Window? owner = null, string? initialDir = null);
        string? PickJsonFile(string? initialDirectory = null);
        NandResumeDialogResult? ShowResume(Window? owner = null, string? selectedPlanPath = null, string? planRoot = null);
        NandEtaDialogResult? ShowEta(Window? owner, NandTimingResult timing, string defaultTitle);
        bool Confirm(string message, string title, Window? owner = null);
        void ShowInfo(string message, string title, Window? owner = null);
    }

    public sealed class NandDialogService : INandDialogService
    {
        private readonly INandSessionParser _sessionParser;

        public NandDialogService(INandSessionParser sessionParser)
        {
            _sessionParser = sessionParser ?? throw new ArgumentNullException(nameof(sessionParser));
        }

        public Func<string[]?>? PickSessionFilesHook { get; set; }
        public Func<string?>? PickSessionFileHook { get; set; }
        public Func<string?>? PickFolderHook { get; set; }
        public Func<string[]?>? PickSessionFoldersHook { get; set; }
        public Func<string?>? PickJsonFileHook { get; set; }
        public Func<NandResumeDialogResult?>? ShowResumeHook { get; set; }
        public Func<NandTimingResult, string, NandEtaDialogResult?>? ShowEtaHook { get; set; }
        public Func<string, string, bool>? ConfirmHook { get; set; }
        public Action<string, string>? InfoHook { get; set; }

        public string[]? PickSessionFiles(string? initialDirectory = null)
        {
            if (PickSessionFilesHook != null) return PickSessionFilesHook();
            var dlg = new OpenFileDialog
            {
                Title = "选择 session 日志",
                Filter = "session 日志|session*.dat|所有文件|*.*",
                Multiselect = true
            };
            ApplyInitialDirectory(dlg, initialDirectory);
            return dlg.ShowDialog(GetActiveWindow()) == true ? dlg.FileNames : null;
        }

        public string? PickSessionFile(string? initialDirectory = null)
        {
            if (PickSessionFileHook != null) return PickSessionFileHook();
            if (PickSessionFilesHook != null)
            {
                string[]? files = PickSessionFilesHook();
                return files != null && files.Length > 0 ? files[0] : null;
            }
            var dlg = new OpenFileDialog
            {
                Title = "选择 session 日志",
                Filter = "session 日志|session*.dat|所有文件|*.*",
                Multiselect = false
            };
            ApplyInitialDirectory(dlg, initialDirectory);
            return dlg.ShowDialog(GetActiveWindow()) == true ? dlg.FileName : null;
        }

        public string? PickFolder(string? initialDirectory = null)
        {
            if (PickFolderHook != null) return PickFolderHook();
            var dlg = new OpenFolderDialog { Title = "选择日志文件夹", Multiselect = false };
            if (!string.IsNullOrWhiteSpace(initialDirectory)) dlg.InitialDirectory = initialDirectory;
            return dlg.ShowDialog(GetActiveWindow()) == true ? dlg.FolderName : null;
        }

        public string[]? PickSessionFolders(Window? owner = null, string? initialDir = null)
        {
            if (PickSessionFoldersHook != null) return PickSessionFoldersHook();
            var dlg = new OpenFolderDialog
            {
                Title = "选择文件夹（可多选）",
                Multiselect = true
            };
            if (!string.IsNullOrWhiteSpace(initialDir) && System.IO.Directory.Exists(initialDir))
            {
                dlg.InitialDirectory = initialDir;
            }
            return dlg.ShowDialog(owner ?? GetActiveWindow()) == true ? dlg.FolderNames : null;
        }

        public string? PickJsonFile(string? initialDirectory = null)
        {
            if (PickJsonFileHook != null) return PickJsonFileHook();
            var dlg = new OpenFileDialog
            {
                Title = "选择测试 JSON",
                Filter = "测试 JSON|*.json|所有文件|*.*",
                Multiselect = false
            };
            ApplyInitialDirectory(dlg, initialDirectory);
            return dlg.ShowDialog(GetActiveWindow()) == true ? dlg.FileName : null;
        }

        public NandResumeDialogResult? ShowResume(Window? owner = null, string? selectedPlanPath = null, string? planRoot = null)
        {
            if (ShowResumeHook != null) return ShowResumeHook();
            var dlg = new DialogResumeWindow(_sessionParser, selectedPlanPath, planRoot)
            {
                Owner = owner ?? GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            return dlg.ShowModal(dlg.Owner);
        }

        public NandEtaDialogResult? ShowEta(Window? owner, NandTimingResult timing, string defaultTitle)
        {
            if (ShowEtaHook != null) return ShowEtaHook(timing, defaultTitle);
            var dlg = new DialogEtaWindow(timing, defaultTitle)
            {
                Owner = owner ?? GetActiveWindow(),
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            return dlg.ShowModal(dlg.Owner);
        }

        public bool Confirm(string message, string title, Window? owner = null)
        {
            if (ConfirmHook != null) return ConfirmHook(message, title);
            Window? w = owner ?? GetActiveWindow();
            return w != null
                ? MessageBox.Show(w, message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes
                : MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
        }

        public void ShowInfo(string message, string title, Window? owner = null)
        {
            if (InfoHook != null)
            {
                InfoHook(message, title);
                return;
            }
            Window? w = owner ?? GetActiveWindow();
            if (w != null) MessageBox.Show(w, message, title, MessageBoxButton.OK, MessageBoxImage.Information);
            else MessageBox.Show(message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private static Window? GetActiveWindow()
        {
            Application? app = Application.Current;
            if (app == null) return null;
            foreach (Window w in app.Windows)
            {
                if (w.IsActive) return w;
            }
            return app.MainWindow;
        }

        private static void ApplyInitialDirectory(OpenFileDialog dlg, string? initialDirectory)
        {
            if (!string.IsNullOrWhiteSpace(initialDirectory) && System.IO.Directory.Exists(initialDirectory))
            {
                dlg.InitialDirectory = initialDirectory;
            }
        }
    }
}
