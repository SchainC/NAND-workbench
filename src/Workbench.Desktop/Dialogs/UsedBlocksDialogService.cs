using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Workbench.Desktop.Dialogs
{
    public sealed class UsedBlocksDialogService : IUsedBlocksDialogService
    {
        public Func<string?, string?>? PickExcelPathHook { get; set; }
        public Func<string?, string[]?>? PickDataFoldersHook { get; set; }
        public Func<string?, string[]?>? PickScriptFilesHook { get; set; }
        public Func<string?, string?, string?>? PickExportPathHook { get; set; }
        public Action<string>? OpenOutputHook { get; set; }
        public Action<string, string>? InfoHook { get; set; }
        public Action<string, string>? ErrorHook { get; set; }

        public string? PickExcelPath(string? currentPath = null)
        {
            if (PickExcelPathHook != null) return PickExcelPathHook(currentPath);
            var dlg = new OpenFileDialog
            {
                Title = "选择测试前的使用过 Block 清单",
                Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
                DefaultExt = ".xlsx",
                CheckFileExists = true,
                Multiselect = false
            };
            SetInitialDirectory(dlg, currentPath);
            return dlg.ShowDialog(GetActiveWindow()) == true ? dlg.FileName : null;
        }

        public string[]? PickDataFolders(string? initialDirectory = null)
        {
            if (PickDataFoldersHook != null) return PickDataFoldersHook(initialDirectory);
            var dlg = new OpenFolderDialog
            {
                Title = "选择测试数据目录（可多选）",
                Multiselect = true
            };
            if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            {
                dlg.InitialDirectory = initialDirectory;
            }
            return dlg.ShowDialog(GetActiveWindow()) == true ? dlg.FolderNames : null;
        }

        public string[]? PickScriptFiles(string? initialDirectory = null)
        {
            if (PickScriptFilesHook != null) return PickScriptFilesHook(initialDirectory);
            var dlg = new OpenFileDialog
            {
                Title = "添加测试脚本（支持多选）",
                Filter = "JSON 测试脚本 (*.json)|*.json|所有文件 (*.*)|*.*",
                DefaultExt = ".json",
                CheckFileExists = true,
                Multiselect = true
            };
            if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            {
                dlg.InitialDirectory = initialDirectory;
            }
            return dlg.ShowDialog(GetActiveWindow()) == true ? dlg.FileNames : null;
        }

        public string? PickExportPath(string? excelPath = null, string? suggestedFileName = null)
        {
            if (PickExportPathHook != null) return PickExportPathHook(excelPath, suggestedFileName);
            var dlg = new SaveFileDialog
            {
                Title = "另存更新后的 Block List",
                DefaultExt = ".xlsx",
                AddExtension = true,
                Filter = "Excel 工作簿 (*.xlsx)|*.xlsx",
                OverwritePrompt = true,
                FileName = string.IsNullOrWhiteSpace(suggestedFileName)
                    ? "BlockList_updated_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".xlsx"
                    : suggestedFileName
            };
            SetInitialDirectory(dlg, excelPath);
            return dlg.ShowDialog(GetActiveWindow()) == true ? dlg.FileName : null;
        }

        public void OpenOutput(string outputPath)
        {
            if (OpenOutputHook != null)
            {
                OpenOutputHook(outputPath);
                return;
            }
            try
            {
                string? folder = Path.GetDirectoryName(outputPath);
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    ShowError("找不到导出文件所在的文件夹。", "Block 清单");
                    return;
                }
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "\"" + folder + "\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                ShowError("无法打开文件夹：" + ex.Message, "Block 清单");
            }
        }

        public void ShowInfo(string message, string title)
        {
            if (InfoHook != null)
            {
                InfoHook(message, title);
                return;
            }
            MessageBox.Show(GetActiveWindow(), message, title, MessageBoxButton.OK, MessageBoxImage.Information);
        }

        public void ShowError(string message, string title)
        {
            if (ErrorHook != null)
            {
                ErrorHook(message, title);
                return;
            }
            MessageBox.Show(GetActiveWindow(), message, title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private static void SetInitialDirectory(FileDialog dlg, string? referencePath)
        {
            if (string.IsNullOrWhiteSpace(referencePath)) return;
            try
            {
                string? dir = Path.GetDirectoryName(referencePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dlg.InitialDirectory = dir;
            }
            catch
            {
            }
        }

        private static Window? GetActiveWindow()
        {
            Application? app = Application.Current;
            if (app == null) return null;
            foreach (Window window in app.Windows)
            {
                if (window.IsActive) return window;
            }
            return app.MainWindow;
        }
    }
}
