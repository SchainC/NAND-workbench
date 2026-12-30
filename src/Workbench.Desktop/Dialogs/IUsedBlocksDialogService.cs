namespace Workbench.Desktop.Dialogs
{
    public interface IUsedBlocksDialogService
    {
        string? PickExcelPath(string? currentPath = null);
        string[]? PickDataFolders(string? initialDirectory = null);
        string[]? PickScriptFiles(string? initialDirectory = null);
        string? PickExportPath(string? excelPath = null, string? suggestedFileName = null);
        void OpenOutput(string outputPath);
        void ShowInfo(string message, string title);
        void ShowError(string message, string title);
    }
}
