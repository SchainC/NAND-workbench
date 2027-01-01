using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Nand
{
    public partial class NandView : UserControl, IShellRefreshable, IShellManualRefreshable, IDisposable
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private readonly ITaskStateCoordinator _coordinator;
        private readonly INandSessionParser _sessionParser;
        private readonly INandTimingEngine _timingEngine;
        private readonly INandFolderScanner _folderScanner;
        private readonly IRemoteSourceService _remoteSource;
        private readonly INandDialogService _dialogs;

        private bool _updatingList;
        private bool _updatingInputs;
        private bool _disposed;
        private bool _scanRunning;
        private bool _recalcRunning;
        private string? _selectedChain;
        private long _inputVersion;
        private long _scanGeneration;
        private long _recalcGeneration;
        private CancellationTokenSource? _scanCts;
        private CancellationTokenSource? _recalcCts;
        private string _detailState = "Normal";
        private Window? _hostWindow;

        public NandView()
            : this((WorkbenchServices?)null)
        {
        }

        public NandView(WorkbenchServices? services)
            : this(
                services?.TaskCoordinator ?? CreateTempCoordinator(),
                services?.NandSessionParser ?? new Workbench.Core.Nand.NandSessionParser(),
                services?.NandTimingEngine ?? new Workbench.Core.Nand.NandTimingEngine(
                    services?.NandPlanParser ?? new Workbench.Core.Nand.NandPlanParser(),
                    services?.NandSessionParser ?? new Workbench.Core.Nand.NandSessionParser()),
                services?.NandFolderScanner ?? new Workbench.Core.Nand.NandFolderScanner(
                    services?.NandSessionParser ?? new Workbench.Core.Nand.NandSessionParser()),
                services?.RemoteSourceService ?? new Workbench.Core.Sync.RemoteSourceService(),
                services?.NandDialogs ?? new NandDialogService(
                    services?.NandSessionParser ?? new Workbench.Core.Nand.NandSessionParser()))
        {
        }

        public NandView(
            ITaskStateCoordinator coordinator,
            INandSessionParser sessionParser,
            INandTimingEngine timingEngine,
            INandFolderScanner folderScanner,
            IRemoteSourceService remoteSourceService,
            INandDialogService? dialogs = null)
        {
            _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
            _sessionParser = sessionParser ?? throw new ArgumentNullException(nameof(sessionParser));
            _timingEngine = timingEngine ?? throw new ArgumentNullException(nameof(timingEngine));
            _folderScanner = folderScanner ?? throw new ArgumentNullException(nameof(folderScanner));
            _remoteSource = remoteSourceService ?? throw new ArgumentNullException(nameof(remoteSourceService));
            _dialogs = dialogs ?? new NandDialogService(_sessionParser);

            ViewModel = new NandViewModel();

            EnsureAppResources();
            InitializeComponent();
            ThemeResources.Attach(this);

            NandSessionGrid.ItemsSource = ViewModel.SessionRows;
            NandStageGrid.ItemsSource = ViewModel.StageRows;

            NandJson.ToolTip = "测试 JSON 路径；session 头中记录的 JSON 优先。";
            NandWait.ToolTip = "外部 Bake、换温等等待时间，不计入机台有效观测。";
            NandEtaSub.ToolTip = string.Empty;

            NandAdd.Click += OnNandAddClick;
            NandSessionGrid.DragOver += OnNandSessionGridDragOver;
            NandSessionGrid.Drop += OnNandSessionGridDrop;

            NandResume.Click += (_, _) => OpenResumeDialog();
            NandRecalc.Click += (_, _) => TriggerManualRefresh();
            NandBrowse.Click += (_, _) => BrowseJson();
            NandRemove.Click += (_, _) => RemoveSelectedSessions();
            NandClear.Click += (_, _) => ClearSessions();
            NandJson.TextChanged += (_, _) =>
            {
                if (_updatingInputs || _disposed) return;
                InvalidateNandWork();
            };
            NandWait.TextChanged += (_, _) =>
            {
                if (_updatingInputs || _disposed) return;
                InvalidateNandWork();
            };

            NandSessionGrid.SelectionChanged += (_, _) =>
            {
                if (_updatingList || _disposed) return;
                SelectResultForIndex(NandSessionGrid.SelectedIndex);
            };
            NandStageGrid.SelectionChanged += (_, _) =>
            {
                if (_updatingList || _disposed) return;
                UpdateDetailText();
            };

            NandDiagToggle.Click += (_, _) => ToggleDiagnostics();
            NandBind.Click += (_, _) => BindAllToTodo();
            NandBindConfirm.Click += (_, _) => BindCurrentWithConfirm();

            NandStageGrid.AddHandler(UIElement.LostFocusEvent, new RoutedEventHandler(OnStageEstimateLostFocus), true);
            NandStageGrid.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnStagePreviewKeyDown), true);

            Loaded += OnLoaded;
            UpdateBindActions();
            SetDetailState("Normal");
        }

        public NandViewModel ViewModel { get; }
        public IReadOnlyList<NandSegmentItem> Segments => ViewModel.Segments;
        public IReadOnlyList<NandChainResult> Results => ViewModel.Results;
        public IDictionary<string, NandChainEstimates> Estimates => ViewModel.Estimates;
        public ObservableCollection<NandSessionRow> SessionRows => ViewModel.SessionRows;
        public ObservableCollection<NandStageRow> StageRows => ViewModel.StageRows;
        public NandTimingResult? Timing => ViewModel.Timing;
        public string? SelectedChain => _selectedChain;
        public string SelectedJsonPath => NandJson.Text;
        public string ExternalWaitText => NandWait.Text;
        public bool IsScanning => _scanRunning;
        public bool IsRecalculating => _recalcRunning;
        public bool IsDisposed => _disposed;
        public bool DiagnosticsExpanded => NandDiagPanel.Visibility == Visibility.Visible;

        public Action<TaskModel>? OpenBoundTaskCallback { get; set; }
        public event EventHandler? TasksChanged;

        public void ApplyTheme(WorkbenchTheme theme)
        {
            if (_disposed) return;
            ThemeResources.ApplyGlobalTheme(theme);
            ThemeResources.SwapThemeSlot(Resources, theme);
        }

        public void RefreshPage()
        {
            if (_disposed) return;
            UpdateSessionRows(preserveSelection: true);
            UpdateResultSummary();
            if (ViewModel.Timing != null) UpdateStageRows();
            else UpdateBindActions();
        }

        public void TriggerManualRefresh()
        {
            if (_recalcRunning) return;
            _ = StartRecalcAsync();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            InvalidateNandInput();
            StopFolderScan(resetMenu: false);
            CancelRecalc(restoreButton: false);
            Loaded -= OnLoaded;
            if (_hostWindow != null)
            {
                _hostWindow.Closed -= OnHostWindowClosed;
                _hostWindow = null;
            }
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Window? w = Window.GetWindow(this);
            if (!ReferenceEquals(_hostWindow, w))
            {
                if (_hostWindow != null) _hostWindow.Closed -= OnHostWindowClosed;
                _hostWindow = w;
                if (_hostWindow != null) _hostWindow.Closed += OnHostWindowClosed;
            }
        }

        private void OnHostWindowClosed(object? sender, EventArgs e) => Dispose();

        public void ToggleDiagnostics()
        {
            if (_disposed) return;
            bool collapsed = NandDiagPanel.Visibility == Visibility.Visible;
            Visibility vis = collapsed ? Visibility.Collapsed : Visibility.Visible;
            NandDiagPanel.Visibility = vis;
            NandDiagSection.Visibility = vis;
            if (NandSplitGrid.RowDefinitions.Count >= 3)
            {
                NandSplitGrid.RowDefinitions[2].MinHeight = collapsed ? 0 : 120;
                NandSplitGrid.RowDefinitions[2].Height = collapsed
                    ? new GridLength(0)
                    : new GridLength(1.2, GridUnitType.Star);
                NandSplitGrid.RowDefinitions[1].Height = collapsed ? new GridLength(0) : new GridLength(6);
            }
            NandDiagToggle.Content = collapsed ? "展开诊断" : "收起诊断";
        }

        public void CancelFolderScan()
        {
            StopFolderScan(resetMenu: true);
            if (_disposed) return;
            SetDetailState("Normal");
            NandDetail.Text = "已取消扫描，已导入的 session 保持原样。";
        }

        public void InvalidateNandInput()
        {
            _inputVersion++;
            if (_scanRunning || _scanCts != null)
            {
                StopFolderScan(resetMenu: true);
                if (!_disposed && _detailState == "Loading")
                {
                    NandDetail.Text = "输入已更改，已取消文件夹扫描。";
                    SetDetailState("Warning");
                }
            }
        }

        public void InvalidateNandWork()
        {
            if (_disposed) return;
            InvalidateNandInput();
            bool wasBusy = _recalcRunning;
            if (wasBusy) CancelRecalc(restoreButton: true);
            bool hadResults = ViewModel.Results.Count > 0 || ViewModel.Timing != null;
            if (hadResults)
            {
                ViewModel.Results.Clear();
                ViewModel.Timing = null;
                ClearResultView(clearDetail: true);
                UpdateSessionRows(preserveSelection: true);
                UpdateResultSummary();
            }
            if (wasBusy || hadResults)
            {
                NandDetail.Text = "输入已更改，请重新计算。";
                SetDetailState("Warning");
            }
        }

        public int AddSessionPaths(
            IEnumerable<string>? paths,
            string relation = "Continue",
            string? json = null,
            string? chainId = null,
            bool refreshJson = false)
        {
            if (_disposed || paths == null) return 0;
            var preparedList = paths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => new NandImportedSegmentItem { SessionPath = p! })
                .ToList();
            return AddPreparedInternal(preparedList, relation, json ?? string.Empty, chainId, refreshJson, string.Empty, 0, isPrepared: false);
        }

        private int AddPreparedInternal(
            List<NandImportedSegmentItem> entries,
            string relation,
            string json,
            string? chainId,
            bool refreshJson,
            string resolvedJson,
            int initialSkipped,
            bool isPrepared)
        {
            if (_disposed) return 0;
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (NandSegmentItem old in ViewModel.Segments)
            {
                try { known.Add(Path.GetFullPath(old.SessionPath)); } catch { }
            }

            string explicitJson = json ?? string.Empty;
            string firstJson = !string.IsNullOrEmpty(resolvedJson) ? resolvedJson : explicitJson;
            int added = 0;
            int skipped = initialSkipped;
            var newSegs = new List<NandSegmentItem>();

            foreach (NandImportedSegmentItem entry in entries)
            {
                string? p = entry.SessionPath;
                if (string.IsNullOrEmpty(p)) continue;
                string full = GetFullPathSafe(p);
                if (!known.Add(full)) { skipped++; continue; }
                string id = !string.IsNullOrEmpty(chainId) ? chainId! : Guid.NewGuid().ToString("N");
                if (string.IsNullOrEmpty(firstJson) && !isPrepared)
                {
                    try
                    {
                        string? found = _sessionParser.FindSessionPlanPath(
                            _sessionParser.ReadHeader(full),
                            NandJson.Text,
                            _coordinator.State.Settings.PlanRoot);
                        if (!string.IsNullOrEmpty(found)) firstJson = found;
                    }
                    catch { }
                }
                newSegs.Add(CreateSegment(full, string.IsNullOrEmpty(relation) ? "Continue" : relation, explicitJson, id, isPrepared ? entry : null));
                added++;
            }

            if (added == 0)
            {
                if (skipped > 0)
                {
                    string msg = $"所选 {skipped} 个 session 已在列表中，已跳过重复项（保留当前计算结果）。";
                    if (ViewModel.Timing == null)
                    {
                        SetDetailState("Normal");
                        NandDetail.Text = msg;
                    }
                }
                return 0;
            }

            InvalidateNandInput();
            CancelRecalc(restoreButton: true);
            _updatingInputs = true;
            try
            {
                foreach (NandSegmentItem seg in newSegs) ViewModel.Segments.Add(seg);
                ViewModel.ManualJson = false;
                if (!string.IsNullOrEmpty(firstJson) && (refreshJson || string.IsNullOrWhiteSpace(NandJson.Text)))
                    NandJson.Text = firstJson;
                else if (refreshJson && string.IsNullOrEmpty(firstJson))
                    NandJson.Text = string.Empty;
            }
            finally
            {
                _updatingInputs = false;
            }

            ViewModel.Results.Clear();
            ViewModel.Timing = null;
            UpdateSessionRows(preserveSelection: true);
            UpdateResultSummary();
            ClearResultView(clearDetail: false);
            SetDetailState("Normal");
            NandDetail.Text = $"本次新增 {added} 个 session，跳过重复 {skipped} 个；当前共 {ViewModel.Segments.Count} 个。";
            return added;
        }

        public bool RemoveSelectedSessions()
        {
            if (_disposed) return false;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (object item in NandSessionGrid.SelectedItems)
            {
                if (item is NandSessionRow row && row.Segment != null) paths.Add(GetFullPathSafe(row.Segment.SessionPath));
            }
            if (paths.Count == 0 && NandSessionGrid.SelectedItem is NandSessionRow selected && selected.Segment != null)
                paths.Add(GetFullPathSafe(selected.Segment.SessionPath));
            if (paths.Count == 0) return false;

            InvalidateNandInput();
            ViewModel.Segments.RemoveAll(s => paths.Contains(GetFullPathSafe(s.SessionPath)));
            CancelRecalc(restoreButton: true);
            ViewModel.Results.Clear();
            ViewModel.Timing = null;

            var remainingChains = new HashSet<string>(ViewModel.Segments.Select(s => s.ChainId), StringComparer.Ordinal);
            foreach (string key in ViewModel.Estimates.Keys.Where(k => !remainingChains.Contains(k)).ToList())
                ViewModel.Estimates.Remove(key);

            if (remainingChains.Count == 0) _selectedChain = null;
            else if (_selectedChain == null || !remainingChains.Contains(_selectedChain)) _selectedChain = ViewModel.Segments[0].ChainId;
            ViewModel.SelectedChain = _selectedChain;

            UpdateSessionRows(preserveSelection: true);
            UpdateResultSummary();
            ClearResultView(clearDetail: true);
            if (ViewModel.Segments.Count > 0)
            {
                int idx = 0;
                if (_selectedChain != null)
                {
                    for (int i = 0; i < ViewModel.Segments.Count; i++)
                        if (ViewModel.Segments[i].ChainId == _selectedChain) { idx = i; break; }
                }
                SetSessionSelection(idx);
            }
            return true;
        }

        public void ClearSessions()
        {
            if (_disposed) return;
            InvalidateNandInput();
            StopFolderScan(resetMenu: true);
            CancelRecalc(restoreButton: true);
            ViewModel.Segments.Clear();
            ViewModel.Results.Clear();
            ViewModel.Timing = null;
            ViewModel.Estimates.Clear();
            _selectedChain = null;
            ViewModel.SelectedChain = null;
            ViewModel.ManualJson = false;
            _updatingInputs = true;
            try
            {
                NandJson.Text = string.Empty;
                NandWait.Text = "0";
            }
            finally
            {
                _updatingInputs = false;
            }
            UpdateSessionRows(preserveSelection: false);
            UpdateResultSummary();
            ClearResultView(clearDetail: true);
            SetDetailState("Normal");
            NandDetail.Text = "请选择 session 日志和测试 JSON。";
        }

        public Task AddFoldersAsync(IEnumerable<string>? paths)
        {
            if (_disposed || paths == null) return Task.CompletedTask;
            var clean = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? raw in paths)
            {
                string? full = NormalizeFolderPath(raw);
                if (string.IsNullOrEmpty(full) || !Directory.Exists(full)) continue;
                if (seen.Add(full)) clean.Add(full);
            }

            if (clean.Count == 0)
            {
                SetDetailState("Warning");
                NandDetail.Text = "所选路径中没有可访问的文件夹，请选择包含 session*.dat 的目录。";
                return Task.CompletedTask;
            }

            return StartFoldersScanAsync(clean);
        }

        public Task StartFolderScanAsync(string folderPath)
        {
            if (_disposed || string.IsNullOrWhiteSpace(folderPath)) return Task.CompletedTask;
            return StartFoldersScanAsync(new[] { folderPath });
        }

        public async Task StartFoldersScanAsync(IReadOnlyList<string> folderPaths)
        {
            if (_disposed || folderPaths == null || folderPaths.Count == 0) return;
            var roots = folderPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim())
                .ToList();
            if (roots.Count == 0) return;
            StopFolderScan(resetMenu: false);

            var existingPaths = ViewModel.Segments.Select(s => s.SessionPath).ToList();
            string? selectedJsonPath = NandJson.Text;
            string? planRoot = _coordinator.State.Settings.PlanRoot;

            long scanGen = ++_scanGeneration;
            long inputVersion = _inputVersion;
            long recalcGen = _recalcGeneration;
            var cts = new CancellationTokenSource();
            _scanCts = cts;
            _scanRunning = true;

            SetAddMenuState(true);
            SetDetailState("Loading");
            string scanTargetText = roots.Count == 1
                ? roots[0]
                : $"共 {roots.Count} 个文件夹：{string.Join("；", roots)}";
            NandDetail.Text = "正在扫描文件夹并识别 session*.dat：" + scanTargetText;

            NandFolderScanResult? res = null;
            string? scanError = null;
            bool cancelled = false;
            try
            {
                res = await _folderScanner.ScanFoldersAsync(roots, existingPaths, selectedJsonPath, planRoot, cts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                scanError = ex.Message;
            }

            await MarshalToUiAsync(() =>
            {
                bool contextOk = !_disposed
                    && scanGen == _scanGeneration
                    && inputVersion == _inputVersion
                    && recalcGen == _recalcGeneration;
                bool ownsSlot = ReferenceEquals(_scanCts, cts);
                try { cts.Dispose(); } catch { }
                if (!contextOk || !ownsSlot) return;

                _scanRunning = false;
                _scanCts = null;
                SetAddMenuState(false);

                if (cancelled || (res != null && res.Cancelled))
                {
                    SetDetailState("Normal");
                    NandDetail.Text = "已取消扫描，已导入的 session 保持原样。";
                    return;
                }

                if (scanError != null)
                {
                    SetDetailState("Error");
                    NandDetail.Text = "扫描文件夹失败：" + scanError;
                    return;
                }

                List<NandImportedSegmentItem> items = res?.Items ?? new List<NandImportedSegmentItem>();
                List<string> skippedDirs = res?.SkippedDirs ?? new List<string>();
                if (items.Count == 0)
                {
                    SetDetailState("Warning");
                    string warn = skippedDirs.Count > 0 ? $"（另有 {skippedDirs.Count} 个子目录不可访问已跳过）" : string.Empty;
                    NandDetail.Text = $"所选文件夹及子目录中没有找到 session*.dat。{warn}";
                    return;
                }

                AddPreparedInternal(items, "Continue", string.Empty, null, false, res?.FirstJsonPath ?? string.Empty, res?.SkippedDuplicates ?? 0, isPrepared: true);
                if (skippedDirs.Count > 0)
                {
                    SetDetailState("Warning");
                    NandDetail.Text += $" 警告：有 {skippedDirs.Count} 个子目录无权限或路径过长已跳过。";
                }
            });
        }

        public List<NandChainWorkItem> GetInputSnapshot()
        {
            string json = (NandJson.Text ?? string.Empty).Trim();
            if (ViewModel.Segments.Count == 0) throw new InvalidOperationException("请先选择 session 日志。");
            double ext = 0.0;
            string extText = (NandWait.Text ?? string.Empty).Trim();
            if (extText.Length > 0 &&
                (!double.TryParse(extText, NumberStyles.Float, Inv, out ext) || ext < 0 || double.IsNaN(ext) || double.IsInfinity(ext)))
            {
                throw new InvalidOperationException("计划外等待必须是不小于 0 的分钟数。");
            }

            return ViewModel.BuildWorkItems(json, ext, _coordinator.State.Settings.PlanRoot, ViewModel.ManualJson);
        }

        public async Task StartRecalcAsync()
        {
            if (_disposed) return;
            StopFolderScan(resetMenu: true);

            string? prevChain = _selectedChain;
            if (string.IsNullOrEmpty(prevChain) && NandSessionGrid.SelectedItem is NandSessionRow selRow)
                prevChain = selRow.ChainId;

            List<NandChainWorkItem> chains;
            try
            {
                chains = GetInputSnapshot();
            }
            catch (Exception ex)
            {
                NandDetail.Text = ex.Message;
                SetDetailState("Error");
                return;
            }

            CancelRecalc(restoreButton: false);
            var cts = new CancellationTokenSource();
            _recalcCts = cts;
            long gen = ++_recalcGeneration;
            _recalcRunning = true;
            NandRecalc.IsEnabled = false;
            SetDetailState("Loading");
            NandDetail.Text = "正在后台读取全部 session 并分别计算，大文件请稍候…";

            List<NandChainResult>? results = null;
            string? failure = null;
            try
            {
                results = await _timingEngine.CalculateChainsAsync(chains, DateTime.Now, cts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                failure = ex.Message;
            }

            await MarshalToUiAsync(() =>
            {
                bool isCurrent = !_disposed && gen == _recalcGeneration && !cts.IsCancellationRequested;
                try { cts.Dispose(); } catch { }
                if (!isCurrent)
                {
                    if (ReferenceEquals(_recalcCts, cts)) _recalcCts = null;
                    return;
                }

                _recalcRunning = false;
                if (ReferenceEquals(_recalcCts, cts)) _recalcCts = null;
                NandRecalc.IsEnabled = true;

                if (failure != null)
                {
                    NandDetail.Text = failure;
                    SetDetailState("Error");
                    return;
                }

                ApplyResults(results ?? new List<NandChainResult>(), prevChain);
            });
        }

        public bool BindAllToTodo()
        {
            if (_disposed) return false;
            NandBindOutcome outcome = NandBindingController.BindAll(_coordinator, ViewModel);
            if (!outcome.Success)
            {
                if (!string.IsNullOrEmpty(outcome.ErrorMessage)) NotifyInfo(outcome.ErrorMessage, "个人工作台");
                return false;
            }

            UpdateBindActions();
            TasksChanged?.Invoke(this, EventArgs.Empty);
            if (outcome.AffectedTask != null) OpenBoundTaskCallback?.Invoke(outcome.AffectedTask);
            return true;
        }

        public bool BindCurrentWithConfirm()
        {
            if (_disposed) return false;
            NandTimingResult? t = ViewModel.Timing;
            if (t == null) return false;

            TaskModel? existing = NandViewModel.FindBoundTask(_coordinator.State.Tasks, NandViewModel.GetNandKey(t));
            if ((!t.Complete || !t.Eta.HasValue) && !NandViewModel.IsProvisional(t)) return false;

            NandBindOutcome outcome;
            if (existing != null)
            {
                outcome = NandBindingController.BindExisting(_coordinator, existing, t);
            }
            else
            {
                string defaultTitle = $"Die{t.Die} {t.FlowName}（{t.Plan.Name}）" + (NandViewModel.IsProvisional(t) ? "（临时）" : string.Empty);
                NandEtaDialogResult? options = _dialogs.ShowEta(Window.GetWindow(this), t, defaultTitle);
                if (options == null) return false;
                outcome = NandBindingController.CreateNew(_coordinator, t, options);
            }

            if (!outcome.Success)
            {
                if (!string.IsNullOrEmpty(outcome.ErrorMessage)) NotifyInfo(outcome.ErrorMessage, "个人工作台");
                return false;
            }

            UpdateBindActions();
            TasksChanged?.Invoke(this, EventArgs.Empty);
            if (outcome.AffectedTask != null) OpenBoundTaskCallback?.Invoke(outcome.AffectedTask);
            return true;
        }

        public void OpenBinding(TaskModel task)
        {
            if (_disposed || task == null) return;
            InvalidateNandInput();
            StopFolderScan(resetMenu: true);
            CancelRecalc(restoreButton: true);

            NandBindingData data = NandBindingData.FromModel(task.Binding);
            ViewModel.Segments.Clear();
            ViewModel.Results.Clear();
            ViewModel.Estimates.Clear();
            ViewModel.Timing = null;
            _selectedChain = null;
            ViewModel.SelectedChain = null;

            double externalWaitMinutes = (data.ExternalWaitSeconds ?? 0.0) / 60.0;
            _updatingInputs = true;
            try
            {
                NandWait.Text = externalWaitMinutes > 0 ? externalWaitMinutes.ToString(Inv) : string.Empty;
                string chainId = Guid.NewGuid().ToString("N");
                foreach (NandBindingSegment s in data.Segments)
                {
                    string relation = string.IsNullOrEmpty(s.Relation) ? "Continue" : s.Relation;
                    ViewModel.Segments.Add(CreateSegment(s.SessionPath, relation, s.Json ?? string.Empty, chainId, null));
                }
                NandJson.Text = data.PlanPath ?? string.Empty;
            }
            finally
            {
                _updatingInputs = false;
            }

            ViewModel.ManualJson = false;
            UpdateSessionRows(preserveSelection: false);
            UpdateResultSummary();
            ClearResultView(clearDetail: true);
            SetDetailState("Normal");
            _ = StartRecalcAsync();
        }

        public bool CommitEstimateTextBox(TextBox tb)
        {
            if (_disposed || tb == null || _updatingList) return false;
            if (tb.DataContext is not NandStageRow row || row.EstimateReadOnly) return false;
            string key = row.StageKey;
            string text = (tb.Text ?? string.Empty).Trim();
            string old = row.Minutes.TryGetValue(key, out double oldVal) ? oldVal.ToString(Inv) : string.Empty;
            if (string.Equals(text, old, StringComparison.Ordinal)) return false;

            NandChainEstimates? entry = null;
            if (!string.IsNullOrEmpty(_selectedChain) && ViewModel.Timing != null)
                entry = EnsureEstimateEntry(_selectedChain, ViewModel.Timing.Plan.Sha256);
            Dictionary<string, double> minutes = entry?.Minutes ?? row.Minutes;

            if (text.Length == 0)
            {
                minutes.Remove(key);
            }
            else
            {
                if (!double.TryParse(text, NumberStyles.Float, Inv, out double v) || v <= 0 || double.IsNaN(v) || double.IsInfinity(v))
                {
                    NotifyInfo("请输入大于 0 的分钟数。", "个人工作台");
                    tb.Text = old;
                    return false;
                }
                minutes[key] = v;
            }

            _ = StartRecalcAsync();
            return true;
        }

        private void OpenResumeDialog()
        {
            if (_disposed) return;
            InvalidateNandInput();
            StopFolderScan(resetMenu: true);
            NandResumeDialogResult? r = _dialogs.ShowResume(
                Window.GetWindow(this),
                NandJson.Text,
                _coordinator.State.Settings.PlanRoot);
            if (r == null) return;

            if (ViewModel.Segments.Count == 0)
            {
                string segJson = string.IsNullOrWhiteSpace(r.Json) ? string.Empty : r.Json;
                var seg = CreateSegment(r.SessionPath, "Continue", segJson, Guid.NewGuid().ToString("N"), null);
                ViewModel.Segments.Clear();
                ViewModel.Segments.Add(seg);
                _updatingInputs = true;
                try
                {
                    if (!string.IsNullOrEmpty(segJson))
                    {
                        NandJson.Text = segJson;
                    }
                    else
                    {
                        ViewModel.ManualJson = false;
                        try
                        {
                            string? found = _sessionParser.FindSessionPlanPath(
                                _sessionParser.ReadHeader(r.SessionPath),
                                NandJson.Text,
                                _coordinator.State.Settings.PlanRoot);
                            if (!string.IsNullOrEmpty(found)) NandJson.Text = found;
                        }
                        catch { }
                    }
                }
                finally
                {
                    _updatingInputs = false;
                }
                ViewModel.Results.Clear();
                ViewModel.Timing = null;
                UpdateSessionRows(preserveSelection: false);
                UpdateResultSummary();
                ClearResultView(clearDetail: true);
                SetDetailState("Normal");
            }
            else
            {
                int selected = NandSessionGrid.SelectedIndex;
                if (selected < 0 || selected >= ViewModel.Segments.Count) selected = ViewModel.Segments.Count - 1;
                string chainId = ViewModel.Segments[selected].ChainId;
                if (string.IsNullOrEmpty(chainId))
                {
                    chainId = Guid.NewGuid().ToString("N");
                    ViewModel.Segments[selected].ChainId = chainId;
                }
                AddSessionPaths(new[] { r.SessionPath }, r.Relation, r.Json ?? string.Empty, chainId);
                if (!string.IsNullOrEmpty(r.Json))
                {
                    _updatingInputs = true;
                    try { NandJson.Text = r.Json; } finally { _updatingInputs = false; }
                }
                SetSessionSelection(ViewModel.Segments.Count - 1);
                if (!string.IsNullOrWhiteSpace(NandJson.Text)) _ = StartRecalcAsync();
            }
        }

        private void BrowseJson()
        {
            if (_disposed) return;
            string? picked = _dialogs.PickJsonFile(GetInitialDirectory(isJson: true));
            if (string.IsNullOrWhiteSpace(picked)) return;
            bool modeChanged = !ViewModel.ManualJson;
            ViewModel.ManualJson = true;
            if (modeChanged && string.Equals(NandJson.Text, picked, StringComparison.Ordinal)) InvalidateNandWork();
            NandJson.Text = picked;
        }

        public Task HandleSessionDropAsync(IDataObject? data)
        {
            if (_disposed || data == null || !data.GetDataPresent(DataFormats.FileDrop))
                return Task.CompletedTask;

            string[] raw = data.GetData(DataFormats.FileDrop) as string[] ?? Array.Empty<string>();
            var items = raw.Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            var dirs = items.Where(Directory.Exists).ToList();
            var files = items.Where(p => File.Exists(p) && p.EndsWith(".dat", StringComparison.OrdinalIgnoreCase)).ToList();

            if (dirs.Count == 0 && files.Count == 0)
            {
                SetDetailState("Warning");
                NandDetail.Text = "请拖入包含 session*.dat 的文件夹。";
                return Task.CompletedTask;
            }

            if (files.Count > 0)
                AddSessionPaths(files, "Continue", string.Empty);
            if (dirs.Count > 0)
                return AddFoldersAsync(dirs);

            return Task.CompletedTask;
        }

        private void OnNandAddClick(object sender, RoutedEventArgs e)
        {
            if (_disposed) return;
            if (_scanRunning || _scanCts != null)
            {
                CancelFolderScan();
                return;
            }

            try
            {
                string[]? picked = _dialogs.PickSessionFolders(Window.GetWindow(this), GetInitialDirectory(isJson: false));
                if (picked == null || picked.Length == 0) return;
                string[] valid = picked.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
                if (valid.Length == 0) return;
                SaveLastSessionDir(valid[0]);
                _ = AddFoldersAsync(valid);
            }
            catch (Exception ex)
            {
                SetDetailState("Error");
                NandDetail.Text = "选择文件夹未完成：" + ex.Message;
            }
        }

        private void OnNandSessionGridDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
                ? DragDropEffects.Copy
                : DragDropEffects.None;
            e.Handled = true;
        }

        private void OnNandSessionGridDrop(object sender, DragEventArgs e)
        {
            e.Handled = true;
            _ = HandleSessionDropAsync(e.Data);
        }

        private void SaveLastSessionDir(string firstFolder)
        {
            string trimmed = firstFolder.Trim().Trim('"');
            string normalized = NormalizeFolderPath(trimmed) ?? trimmed;
            string? parent = null;
            try { parent = Path.GetDirectoryName(normalized); } catch { }
            string? prev = _coordinator.State.Settings.LastSessionDir;
            _coordinator.State.Settings.LastSessionDir = !string.IsNullOrEmpty(parent) ? parent : normalized;
            try
            {
                _coordinator.Save();
            }
            catch
            {
                _coordinator.State.Settings.LastSessionDir = prev;
            }
        }

        private static string? NormalizeFolderPath(string? folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return null;
            string full;
            try
            {
                full = Path.GetFullPath(folderPath.Trim().Trim('"'));
            }
            catch
            {
                return null;
            }

            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root))
            {
                while (full.Length > root.Length && (full.EndsWith('\\') || full.EndsWith('/')))
                {
                    full = full.Substring(0, full.Length - 1);
                }
            }
            return full;
        }

        private string? GetInitialDirectory(bool isJson)
        {
            WorkbenchSettingsModel s = _coordinator.State.Settings;
            string? last = isJson ? s.LastJsonDir : s.LastSessionDir;
            if (!string.IsNullOrWhiteSpace(last)) return last;
            return isJson ? s.PlanRoot : s.LogRoot;
        }

        private void SetAddMenuState(bool scanning)
        {
            if (_disposed) return;
            NandAdd.IsEnabled = true;
            NandAdd.Content = scanning ? "取消扫描" : "选择文件夹（可多选）";
        }

        private void StopFolderScan(bool resetMenu)
        {
            _scanGeneration++;
            _scanRunning = false;
            var cts = _scanCts;
            _scanCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
            if (resetMenu) SetAddMenuState(false);
        }

        private void CancelRecalc(bool restoreButton)
        {
            _recalcGeneration++;
            _recalcRunning = false;
            var cts = _recalcCts;
            _recalcCts = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
            if (restoreButton && !_disposed) NandRecalc.IsEnabled = true;
        }

        private void ApplyResults(List<NandChainResult> results, string? selectedChain)
        {
            ViewModel.Results.Clear();
            foreach (NandChainResult r in results)
                if (r != null) ViewModel.Results.Add(r);

            _selectedChain = selectedChain;
            ViewModel.SelectedChain = selectedChain;
            UpdateSessionRows(preserveSelection: false);

            int idx = 0;
            for (int i = 0; i < ViewModel.Segments.Count; i++)
            {
                if (string.Equals(ViewModel.Segments[i].ChainId, selectedChain, StringComparison.Ordinal))
                {
                    idx = i;
                    break;
                }
            }
            if (ViewModel.Segments.Count == 0)
            {
                SetSessionSelection(-1);
                ViewModel.Timing = null;
                UpdateResultSummary();
                ClearResultView(clearDetail: true);
                return;
            }
            SetSessionSelection(idx);
        }

        private void SetSessionSelection(int index)
        {
            bool was = _updatingList;
            _updatingList = true;
            try
            {
                if (index < 0 || index >= NandSessionGrid.Items.Count)
                    NandSessionGrid.SelectedIndex = -1;
                else
                {
                    NandSessionGrid.SelectedIndex = index;
                    try { NandSessionGrid.ScrollIntoView(NandSessionGrid.Items[index]); } catch (InvalidOperationException) { }
                }
            }
            finally
            {
                _updatingList = was;
            }
            if (!was && !_disposed) SelectResultForIndex(NandSessionGrid.SelectedIndex);
        }

        private void SelectResultForIndex(int idx)
        {
            if (idx < 0 || idx >= ViewModel.Segments.Count)
            {
                ViewModel.Timing = null;
                UpdateResultSummary();
                ClearResultView(clearDetail: true);
                return;
            }

            NandSegmentItem seg = ViewModel.Segments[idx];
            _selectedChain = seg.ChainId;
            ViewModel.SelectedChain = seg.ChainId;
            NandChainResult? r = ViewModel.GetResultForChain(seg.ChainId);
            if (r?.Timing != null)
            {
                ViewModel.Timing = r.Timing;
                UpdateResultSummary();
                UpdateStageRows();
            }
            else
            {
                ClearResultView(clearDetail: true);
                UpdateResultSummary();
                if (!string.IsNullOrEmpty(r?.Error))
                {
                    NandDetail.Text = "当前 session 计算失败：" + r.Error;
                    SetDetailState("Error");
                }
            }
        }

        private void UpdateSessionRows(bool preserveSelection)
        {
            if (_disposed) return;
            bool was = _updatingList;
            _updatingList = true;
            try
            {
                int prevSelected = NandSessionGrid.SelectedIndex;
                ViewModel.SessionRows.Clear();
                int etaCount = 0;
                for (int i = 0; i < ViewModel.Segments.Count; i++)
                {
                    NandSegmentItem seg = ViewModel.Segments[i];
                    var (row, hasEta) = NandDetailFormatter.BuildSessionRow(
                        i + 1,
                        seg,
                        ViewModel.GetResultForChain(seg.ChainId),
                        GetTestComputerSafe(seg.SessionPath));
                    if (hasEta) etaCount++;
                    ViewModel.SessionRows.Add(row);
                }

                NandSessionEmpty.Visibility = ViewModel.Segments.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
                NandSessionTitle.Text = $"Session 列表（共 {ViewModel.Segments.Count} 项 · {etaCount} 项已得出 ETA）";

                if (preserveSelection)
                {
                    int target = -1;
                    if (!string.IsNullOrEmpty(_selectedChain))
                    {
                        for (int i = 0; i < ViewModel.Segments.Count; i++)
                            if (ViewModel.Segments[i].ChainId == _selectedChain) { target = i; break; }
                    }
                    if (target < 0 && prevSelected >= 0 && prevSelected < NandSessionGrid.Items.Count) target = prevSelected;
                    NandSessionGrid.SelectedIndex = target;
                }
            }
            finally
            {
                _updatingList = was;
            }
        }

        private void UpdateResultSummary()
        {
            if (_disposed) return;
            NandResultSummaryView s = NandDetailFormatter.BuildResultSummary(ViewModel.Timing);
            NandEta.Text = s.Eta;
            NandEtaSub.Text = s.EtaSub;
            NandEtaSub.ToolTip = s.EtaSubToolTip;
            NandDie.Text = s.Die;
            NandFlow.Text = s.Flow;
            NandObserved.Text = s.Observed;
            NandObservedSub.Text = s.ObservedSub;
            NandTotal.Text = s.Total;
            NandTotalSub.Text = s.TotalSub;
            NandLast.Text = s.Last;
            NandLastSub.Text = s.LastSub;
        }

        private NandChainEstimates EnsureEstimateEntry(string chainId, string planHash)
        {
            if (!ViewModel.Estimates.TryGetValue(chainId, out NandChainEstimates? entry) ||
                !string.Equals(entry.PlanHash, planHash, StringComparison.Ordinal))
            {
                entry = new NandChainEstimates
                {
                    PlanHash = planHash,
                    Minutes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
                };
                ViewModel.Estimates[chainId] = entry;
            }
            return entry;
        }

        private void UpdateStageRows()
        {
            if (_disposed) return;
            NandTimingResult? t = ViewModel.Timing;
            if (t == null)
            {
                ClearResultView(clearDetail: true);
                UpdateResultSummary();
                return;
            }

            NandChainEstimates entry = EnsureEstimateEntry(_selectedChain ?? string.Empty, t.Plan.Sha256);
            bool was = _updatingList;
            _updatingList = true;
            try
            {
                ViewModel.StageRows.Clear();
                foreach (NandStageRow row in NandDetailFormatter.BuildStageRows(t, entry.Minutes))
                {
                    ViewModel.StageRows.Add(row);
                }
                NandStageEmpty.Visibility = ViewModel.StageRows.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            }
            finally
            {
                _updatingList = was;
            }

            UpdateBindActions();
            UpdateDetailText();
        }

        private void ClearResultView(bool clearDetail)
        {
            ViewModel.Timing = null;
            bool was = _updatingList;
            _updatingList = true;
            try { ViewModel.StageRows.Clear(); } finally { _updatingList = was; }
            NandStageEmpty.Visibility = Visibility.Visible;
            if (clearDetail) NandDetail.Text = string.Empty;
            SetDetailState("Normal");
            UpdateBindActions();
        }

        private void UpdateBindActions()
        {
            if (_disposed) return;
            NandBind.Content = "一键转待办";
            NandBind.IsEnabled = ViewModel.GetBindableTimings().Count > 0;
            NandBindConfirm.Visibility = Visibility.Visible;
            NandBindConfirm.Content = "确认…";
            bool provisional = NandViewModel.IsProvisional(ViewModel.Timing);
            NandBindConfirm.ToolTip = provisional
                ? "先保存为临时待办（不写截止时间）；数据补齐后自动写入"
                : "将当前计算结果保存到待办";
            NandTimingResult? t = ViewModel.Timing;
            NandBindConfirm.IsEnabled = (t != null && t.Complete && t.Eta.HasValue) || provisional;
        }

        private void UpdateDetailText()
        {
            NandTimingResult? t = ViewModel.Timing;
            if (t == null || _disposed) return;

            var (text, state) = NandDetailFormatter.FormatDetailText(t, (NandStageGrid.SelectedItem as NandStageRow)?.StageInfo);
            NandDetail.Text = text;
            SetDetailState(state);
        }

        private void SetDetailState(string state)
        {
            string key;
            switch (state)
            {
                case "Loading": key = "Brush.TextMuted"; break;
                case "Warning": key = "Brush.Orange"; break;
                case "Error": key = "Brush.Red"; break;
                default:
                    state = "Normal";
                    key = "Brush.Text";
                    break;
            }
            _detailState = state;
            if (!_disposed) NandDetail.SetResourceReference(TextBox.ForegroundProperty, key);
        }

        private void OnStageEstimateLostFocus(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is TextBox tb && string.Equals(tb.Tag as string, "Estimate", StringComparison.Ordinal))
                CommitEstimateTextBox(tb);
        }

        private void OnStagePreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.OriginalSource is TextBox tb && string.Equals(tb.Tag as string, "Estimate", StringComparison.Ordinal) && e.Key == Key.Enter)
            {
                CommitEstimateTextBox(tb);
                try { tb.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)); } catch (InvalidOperationException) { }
                e.Handled = true;
            }
        }

        private NandSegmentItem CreateSegment(string path, string relation, string json, string chainId, NandImportedSegmentItem? prepared)
        {
            var seg = new NandSegmentItem
            {
                SessionPath = path,
                Relation = string.IsNullOrEmpty(relation) ? "Continue" : relation,
                Json = json ?? string.Empty,
                ChainId = chainId
            };
            if (prepared != null)
            {
                seg.Die = prepared.Die;
                seg.ScriptName = prepared.ScriptName;
                seg.HeaderError = prepared.HeaderError;
                return seg;
            }

            try
            {
                NandSessionHeader h = _sessionParser.ReadHeader(path);
                if (!string.IsNullOrEmpty(h.Die)) seg.Die = h.Die;
                if (!string.IsNullOrEmpty(h.Script)) seg.ScriptName = SafeFileName(h.Script!);
            }
            catch (Exception ex)
            {
                seg.HeaderError = ex.Message;
            }
            return seg;
        }

        private string GetTestComputerSafe(string sessionPath)
        {
            try { return _remoteSource.GetSessionTestComputer(sessionPath, _coordinator.State) ?? string.Empty; }
            catch { return string.Empty; }
        }

        private void NotifyInfo(string message, string title)
        {
            if (_dialogs is not NandDialogService || _dialogs.GetType() != typeof(NandDialogService))
            {
                _dialogs.ShowInfo(message, title, Window.GetWindow(this));
                return;
            }
            if (IsVisible && Window.GetWindow(this) != null)
                _dialogs.ShowInfo(message, title, Window.GetWindow(this));
            else
            {
                NandDetail.Text = message;
                SetDetailState("Error");
            }
        }

        private async Task MarshalToUiAsync(Action action)
        {
            if (Dispatcher.CheckAccess()) action();
            else await Dispatcher.InvokeAsync(action, DispatcherPriority.Normal);
        }

        private static string GetFullPathSafe(string path)
        {
            try { return Path.GetFullPath(path); } catch { return path; }
        }

        private static string SafeFileName(string path)
        {
            try { return Path.GetFileName(path); } catch { return path; }
        }

        private static ITaskStateCoordinator CreateTempCoordinator() =>
            new Workbench.Core.Tasks.TaskStateCoordinator(
                new Workbench.Core.Tasks.TaskStateStore(Path.Combine(Path.GetTempPath(), "wb-nand-temp-" + Guid.NewGuid().ToString("N"))));

        private static void EnsureAppResources()
        {
            try
            {
                Application? app = Application.Current;
                if (app == null || app.Dispatcher == null || !app.Dispatcher.CheckAccess()) return;
                foreach (ResourceDictionary dict in app.Resources.MergedDictionaries)
                {
                    if (dict.Source != null &&
                        dict.Source.OriginalString.EndsWith("Controls.xaml", StringComparison.OrdinalIgnoreCase))
                    {
                        return;
                    }
                }
                ThemeResources.SwapThemeSlot(app.Resources, ThemeResources.CurrentTheme);
            }
            catch (InvalidOperationException)
            {
            }
            catch (ArgumentException)
            {
            }
        }
    }
}
