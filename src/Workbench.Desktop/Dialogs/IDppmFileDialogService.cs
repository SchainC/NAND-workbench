using System;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace Workbench.Desktop.Dialogs
{
    public interface IDppmFileDialogService
    {
        string? PickOpenPath();
        string? PickSavePath(bool isSaveAs, string currentPath);
        bool ConfirmDiscard();
        bool ConfirmClearAll();
    }

    public sealed class DefaultDppmFileDialogService : IDppmFileDialogService
    {
        public string? PickOpenPath()
        {
            var dialog = new OpenFileDialog
            {
                Title = "打开批次文件",
                Filter = "Excel 工作簿 (*.xlsx)|*.xlsx|所有文件 (*.*)|*.*",
                DefaultExt = ".xlsx",
                AddExtension = true
            };
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        public string? PickSavePath(bool isSaveAs, string currentPath)
        {
            var dialog = new SaveFileDialog
            {
                Title = isSaveAs ? "另存为" : "保存批次记录（新建文件）",
                Filter = "Excel 工作簿 (*.xlsx)|*.xlsx|所有文件 (*.*)|*.*",
                DefaultExt = ".xlsx",
                AddExtension = true,
                OverwritePrompt = false
            };
            if (!string.IsNullOrWhiteSpace(currentPath))
            {
                try
                {
                    string? dir = Path.GetDirectoryName(currentPath);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) dialog.InitialDirectory = dir;
                    dialog.FileName = Path.GetFileName(currentPath);
                }
                catch
                {
                    dialog.FileName = currentPath;
                }
            }
            return dialog.ShowDialog() == true ? dialog.FileName : null;
        }

        public bool ConfirmDiscard()
        {
            return MessageBox.Show(
                "当前批次记录有未保存的修改。打开文件将替换当前记录，是否继续？",
                "打开批次文件",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes;
        }

        public bool ConfirmClearAll()
        {
            return MessageBox.Show(
                "确定清除表中全部批次记录吗？包括未勾选的记录。此操作不会立即修改 Excel 文件。",
                "全部清除",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes;
        }
    }
}
