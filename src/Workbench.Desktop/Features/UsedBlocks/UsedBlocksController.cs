using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;

namespace Workbench.Desktop.Features.UsedBlocks
{
    public sealed class UsedBlocksController : IDisposable
    {
        private sealed class OperationState
        {
            public readonly CancellationTokenSource Cts = new CancellationTokenSource();
            public bool CancelRequested;
            public bool Completed;
            public bool DisposePending;
            public int ActiveCancelUsers;
        }

        private readonly UsedBlocksViewModel _vm;
        private readonly IUsedBlocksService _service;
        private readonly Dispatcher _dispatcher;
        private readonly object _opLock = new object();
        private OperationState? _activeOp;
        private IReadOnlyList<UsedBlockJobRow> _currentJobSelection = Array.Empty<UsedBlockJobRow>();
        private volatile bool _disposed;

        public UsedBlocksController(
            UsedBlocksViewModel viewModel,
            IUsedBlocksService service,
            IUsedBlocksDialogService dialogs,
            Dispatcher? dispatcher = null)
        {
            _vm = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
            _service = service ?? throw new ArgumentNullException(nameof(service));
            Dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
            _dispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;
        }

        public event Action<IReadOnlyList<string>>? DataSelectionRequested;
        public event Action<IReadOnlyList<UsedBlockJobRow>>? ScriptSelectionRequested;
        public event Action? SelectAllScriptsRequested;

        public UsedBlocksViewModel ViewModel => _vm;
        public IUsedBlocksDialogService Dialogs { get; set; }
        public CancellationTokenSource? CurrentCts { get; private set; }
        public Task? ActiveTask { get; private set; }
        public bool IsDisposed => _disposed;
        public string ActiveKind => _vm.ActiveKind;

        public void ChooseExcel()
        {
            if (_disposed || _vm.Busy) return;
            string? path = Dialogs.PickExcelPath(_vm.ExcelPath);
            if (!string.IsNullOrWhiteSpace(path)) _vm.SetExcelPath(path);
        }

        public void SetExcelPath(string path)
        {
            if (_disposed || _vm.Busy) return;
            _vm.SetExcelPath(path);
        }

        public void AddDataViaDialog()
        {
            if (_disposed || _vm.Busy) return;
            string[]? picked = Dialogs.PickDataFolders(_vm.LastDataLocation);
            if (picked == null || picked.Length == 0) return;
            try
            {
                string? parent = Path.GetDirectoryName(picked[0]);
                if (!string.IsNullOrEmpty(parent)) _vm.LastDataLocation = parent;
            }
            catch
            {
            }
            ApplyDataPaths(picked);
        }

        public void AddDataPaths(IEnumerable<string>? paths) => ApplyDataPaths(paths);

        private void ApplyDataPaths(IEnumerable<string>? paths)
        {
            if (_disposed || _vm.Busy || paths == null) return;
            List<string> resolved = _vm.AddDataPaths(paths);
            DataSelectionRequested?.Invoke(resolved);
            _vm.RefreshDerivedCounts();
        }

        public void RemoveData(IEnumerable<string>? selected)
        {
            if (_disposed || _vm.Busy || selected == null) return;
            var list = selected.ToList();
            if (list.Count == 0) return;
            _vm.RemoveDataPaths(list);
            DataSelectionRequested?.Invoke(Array.Empty<string>());
        }

        public void AddScriptsViaDialog()
        {
            if (_disposed || _vm.Busy) return;
            string[]? picked = Dialogs.PickScriptFiles();
            if (picked != null && picked.Length > 0) ApplyScriptPaths(picked);
        }

        public void AddScripts(IEnumerable<string>? paths) => ApplyScriptPaths(paths);

        private void ApplyScriptPaths(IEnumerable<string>? paths)
        {
            if (_disposed || _vm.Busy || paths == null) return;
            List<UsedBlockJobRow> newRows = _vm.AddScriptFiles(paths);
            if (newRows.Count == 0) return;
            _currentJobSelection = newRows;
            ScriptSelectionRequested?.Invoke(newRows);
            _vm.SyncDieEditor(_currentJobSelection);
            _vm.RefreshDerivedCounts();
        }

        public void RemoveScripts(IReadOnlyList<UsedBlockJobRow>? selected)
        {
            if (_disposed || _vm.Busy || selected == null || selected.Count == 0) return;
            _vm.RemoveScripts(selected);
            ScriptSelectionRequested?.Invoke(Array.Empty<UsedBlockJobRow>());
            _vm.SyncDieEditor(_currentJobSelection);
        }

        public void SelectAllScripts()
        {
            if (_disposed || _vm.Busy) return;
            SelectAllScriptsRequested?.Invoke();
        }

        public void SyncDieEditor(IReadOnlyList<UsedBlockJobRow>? selected)
        {
            if (_disposed) return;
            _currentJobSelection = selected ?? Array.Empty<UsedBlockJobRow>();
            _vm.SyncDieEditor(_currentJobSelection);
        }

        public bool WriteDies(IReadOnlyList<UsedBlockJobRow>? selected, string text)
        {
            if (_disposed || _vm.Busy) return false;
            return _vm.WriteDiesToSelection(selected, text);
        }

        public void ShowChangeDetail(UsedBlockChangeItem? item)
        {
            if (_disposed) return;
            _vm.ShowChangeDetail(item);
        }

        public void ShowLegendDetail(UsedBlockColorGroupItem? group)
        {
            if (_disposed) return;
            _vm.ShowLegendDetail(group);
        }

        public Task StartAnalyzeAsync()
        {
            if (_disposed || _vm.Busy) return Task.CompletedTask;
            string excel = _vm.ExcelPath;
            List<UsedBlockScriptEntry> entries = _vm.Jobs
                .Select(j => new UsedBlockScriptEntry(j.Path, j.Dies))
                .ToList();
            List<string> dataPaths = _vm.DataItems.ToList();
            bool colorByScript = _vm.ColorByScript;
            bool colorByPath = _vm.ColorByPath;

            _vm.ResetPreview();
            return RunOperationAsync(
                "analyze",
                "正在读取输入并校验 CE / Die…",
                (progress, ct) => _service.AnalyzeManyAsync(excel, entries, dataPaths, colorByScript, colorByPath, progress, ct),
                (result, kind) => { if (result != null) _vm.ShowPlan(result); });
        }

        public Task StartExportAsync(string? destination = null)
        {
            if (_disposed || _vm.Busy || _vm.Plan == null) return Task.CompletedTask;
            string? target = destination;
            if (string.IsNullOrWhiteSpace(target))
            {
                UsedBlockAnalysisResult planForName = _vm.Plan;
                string stem = Path.GetFileNameWithoutExtension(planForName.ExcelPath);
                string suggested = (string.IsNullOrEmpty(stem) ? "BlockList" : stem) + "_updated_" +
                    DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".xlsx";
                target = Dialogs.PickExportPath(planForName.ExcelPath, suggested);
            }
            if (string.IsNullOrWhiteSpace(target)) return Task.CompletedTask;

            UsedBlockAnalysisResult plan = _vm.Plan;
            string exportPath = target;
            return RunOperationAsync(
                "export",
                "正在生成 Excel 并校验导出结果…",
                (progress, ct) => _service.ExportPlanAsync(plan, exportPath, progress, ct),
                (result, kind) =>
                {
                    if (!string.IsNullOrWhiteSpace(result)) _vm.ShowExportSuccess(result);
                });
        }

        public Task StartDropAsync(string kind, IReadOnlyList<string>? paths)
        {
            if (_disposed || _vm.Busy || paths == null || paths.Count == 0) return Task.CompletedTask;
            if (kind != "dropData" && kind != "dropExcel" && kind != "dropJson") return Task.CompletedTask;

            string[] copy = paths.ToArray();
            return RunOperationAsync<string[]>(
                kind,
                "正在检查拖入的路径…",
                (progress, ct) => _service.FilterDropAsync(copy, kind, ct),
                (dropped, dropKind) => ApplyDropResult(dropKind, dropped));
        }

        public void CancelCurrentTask()
        {
            if (_disposed || !_vm.Busy || _vm.IsCancelling) return;
            OperationState? op = null;
            lock (_opLock)
            {
                if (_disposed || _activeOp == null || _activeOp.Completed || _activeOp.DisposePending || _activeOp.CancelRequested) return;
                op = _activeOp;
                op.CancelRequested = true;
                op.ActiveCancelUsers++;
            }
            if (op == null) return;
            CancelWithOwnership(op);
            if (_disposed) return;
            _vm.SetBusy(true, _vm.ActiveKind, cancelling: true);
            _vm.SetStatus("正在取消，请稍候…");
        }

        public void OpenOutput()
        {
            if (_disposed || string.IsNullOrWhiteSpace(_vm.OutputPath)) return;
            Dialogs.OpenOutput(_vm.OutputPath);
        }

        public static void CopyPathsToClipboard(IEnumerable<string>? paths)
        {
            if (paths == null) return;
            string[] lines = paths.Where(p => !string.IsNullOrEmpty(p)).ToArray();
            if (lines.Length == 0) return;
            try { Clipboard.SetText(string.Join(Environment.NewLine, lines)); }
            catch (Exception) { }
        }

        private void ApplyDropResult(string kind, string[]? dropped)
        {
            if (dropped == null || dropped.Length == 0)
            {
                _vm.SetStatus("拖入的路径中没有符合要求的可用项目。");
                return;
            }

            _vm.SetStatus("已检查拖入的路径。");
            switch (kind)
            {
                case "dropData":
                    ApplyDataPaths(dropped);
                    break;
                case "dropExcel":
                    _vm.SetExcelPath(dropped[0]);
                    break;
                case "dropJson":
                    ApplyScriptPaths(dropped);
                    break;
            }
            _vm.SetStatus(_vm.StatusText);
        }

        private async Task RunOperationAsync<T>(
            string kind,
            string startMessage,
            Func<IProgress<string>, CancellationToken, Task<T>> operation,
            Action<T?, string> onSuccess)
        {
            if (_disposed || _vm.Busy) return;

            var op = new OperationState();
            lock (_opLock)
            {
                if (_disposed || _activeOp != null)
                {
                    op.Completed = true;
                    op.DisposePending = true;
                }
                else
                {
                    _activeOp = op;
                    CurrentCts = op.Cts;
                }
            }
            if (op.Completed)
            {
                op.Cts.Dispose();
                return;
            }

            try
            {
                _vm.LastStatusError = "";
                _vm.SetBusy(true, kind, cancelling: false);
                _vm.SetStatus(startMessage);

                var progress = new UiProgress(_dispatcher, () =>
                {
                    if (_disposed || op.Cts.IsCancellationRequested || !_vm.Busy) return false;
                    lock (_opLock)
                    {
                        return !op.Completed && ReferenceEquals(_activeOp, op);
                    }
                }, message =>
                {
                    if (!_disposed) _vm.SetStatus(message);
                });

                Task<T> work;
                try
                {
                    work = operation(progress, op.Cts.Token) ?? Task.FromResult(default(T)!);
                }
                catch (Exception ex)
                {
                    work = Task.FromException<T>(ex);
                }
                lock (_opLock)
                {
                    if (ReferenceEquals(_activeOp, op)) ActiveTask = work;
                }

                T? result = default;
                Exception? error = null;
                bool canceled = false;
                try
                {
                    result = await work.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                }
                catch (Exception ex)
                {
                    error = UsedBlocksViewModel.UnwrapException(ex);
                    if (error is OperationCanceledException) canceled = true;
                }

                if (canceled || op.CancelRequested || op.Cts.IsCancellationRequested) canceled = true;
                if (_disposed) return;

                await MarshalToUiAsync(() =>
                {
                    ReleaseOperation(op);
                    if (_disposed) return;
                    _vm.SetBusy(false);
                    SyncCurrentEditorAfterBusy();
                    if (canceled)
                    {
                        _vm.ShowCanceled();
                        return;
                    }
                    if (error != null)
                    {
                        _vm.ShowError(kind, error);
                        return;
                    }
                    onSuccess(result, kind);
                }).ConfigureAwait(false);
            }
            finally
            {
                ReleaseOperation(op);
            }
        }

        private void CancelWithOwnership(OperationState op)
        {
            try
            {
                op.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                bool shouldDispose = false;
                lock (_opLock)
                {
                    op.ActiveCancelUsers--;
                    if (op.DisposePending && op.ActiveCancelUsers == 0)
                    {
                        op.DisposePending = false;
                        shouldDispose = true;
                    }
                }
                if (shouldDispose)
                {
                    op.Cts.Dispose();
                }
            }
        }

        private void ReleaseOperation(OperationState op)
        {
            bool shouldDispose = false;
            lock (_opLock)
            {
                if (!op.Completed)
                {
                    op.Completed = true;
                    if (ReferenceEquals(_activeOp, op))
                    {
                        _activeOp = null;
                        CurrentCts = null;
                        ActiveTask = null;
                    }
                    if (op.ActiveCancelUsers == 0)
                    {
                        shouldDispose = true;
                    }
                    else
                    {
                        op.DisposePending = true;
                    }
                }
            }
            if (shouldDispose)
            {
                op.Cts.Dispose();
            }
        }

        private void SyncCurrentEditorAfterBusy()
        {
            if (_disposed) return;
            _vm.SyncDieEditor(_currentJobSelection);
        }

        private Task MarshalToUiAsync(Action action)
        {
            if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            {
                return Task.CompletedTask;
            }
            if (_dispatcher.CheckAccess())
            {
                action();
                return Task.CompletedTask;
            }
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var operation = _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                {
                    try
                    {
                        if (!_disposed) action();
                        tcs.TrySetResult(true);
                    }
                    catch (Exception ex)
                    {
                        tcs.TrySetException(ex);
                    }
                }));
                operation.Aborted += (_, _) => tcs.TrySetResult(true);
            }
            catch (InvalidOperationException)
            {
                tcs.TrySetResult(true);
            }
            return tcs.Task;
        }

        public void Dispose()
        {
            OperationState? opToCancel = null;
            lock (_opLock)
            {
                if (_disposed) return;
                _disposed = true;
                if (_activeOp != null && !_activeOp.Completed && !_activeOp.DisposePending)
                {
                    opToCancel = _activeOp;
                    opToCancel.CancelRequested = true;
                    opToCancel.ActiveCancelUsers++;
                }
            }

            if (opToCancel != null)
            {
                CancelWithOwnership(opToCancel);
            }

            DataSelectionRequested = null;
            ScriptSelectionRequested = null;
            SelectAllScriptsRequested = null;

            if (_dispatcher.CheckAccess())
            {
                _vm.SetBusy(false);
                _vm.SyncDieEditor(Array.Empty<UsedBlockJobRow>());
            }
            else if (!_dispatcher.HasShutdownStarted && !_dispatcher.HasShutdownFinished)
            {
                try
                {
                    _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                    {
                        _vm.SetBusy(false);
                        _vm.SyncDieEditor(Array.Empty<UsedBlockJobRow>());
                    }));
                }
                catch (InvalidOperationException)
                {
                }
            }
        }

        private sealed class UiProgress : IProgress<string>
        {
            private readonly Dispatcher _dispatcher;
            private readonly Func<bool> _canReport;
            private readonly Action<string> _apply;

            public UiProgress(Dispatcher dispatcher, Func<bool> canReport, Action<string> apply)
            {
                _dispatcher = dispatcher;
                _canReport = canReport;
                _apply = apply;
            }

            public void Report(string value)
            {
                if (string.IsNullOrEmpty(value) || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
                try
                {
                    _dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
                    {
                        if (_canReport()) _apply(value);
                    }));
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }
}
