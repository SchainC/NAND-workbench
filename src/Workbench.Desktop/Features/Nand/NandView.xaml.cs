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
    public partial class NandView : UserControl, IShellRefreshable, IDisposable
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
                services?.NandSessionParser ?? new DefaultNandSessionParser(),
                services?.NandTimingEngine ?? new DefaultNandTimingEngine(new DefaultNandPlanParser(), services?.NandSessionParser ?? new DefaultNandSessionParser()),
                services?.NandFolderScanner ?? new DefaultNandFolderScanner(services?.NandSessionParser ?? new DefaultNandSessionParser()),
                services?.RemoteSourceService ?? new DefaultRemoteSourceService(),
                services?.NandDialogs ?? new NandDialogService(services?.NandSessionParser ?? new DefaultNandSessionParser()))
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
            foreach (object item in NandAdd.ContextMenu.Items)
            {
                if (item is MenuItem menuItem) menuItem.Click += OnNandAddMenuItemClick;
            }

            NandResume.Click += (_, _) => OpenResumeDialog();
            NandRecalc.Click += (_, _) => { _ = StartRecalcAsync(); };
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

        public async Task StartFolderScanAsync(string folderPath)
        {
            if (_disposed || string.IsNullOrWhiteSpace(folderPath)) return;
            string folder = folderPath.Trim();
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
            NandDetail.Text = "正在扫描文件夹并识别 session*.dat：" + folder;

            NandFolderScanResult? res = null;
            string? scanError = null;
            bool cancelled = false;
            try
            {
                res = await _folderScanner.ScanFolderAsync(folder, existingPaths, selectedJsonPath, planRoot, cts.Token);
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
            List<NandTimingResult> timings = ViewModel.GetBindableTimings();
            if (timings.Count == 0) return false;

            List<TaskModel> originalList = _coordinator.State.Tasks;
            var working = new List<TaskModel>(originalList);
            var saved = new List<TaskModel>();
            try
            {
                foreach (NandTimingResult t in timings)
                {
                    TaskModel? existing = NandViewModel.FindBoundTask(working, NandViewModel.GetNandKey(t));
                    TaskModel task;
                    if (existing != null)
                    {
                        task = NandViewModel.UpdateTaskFromTiming(existing, t);
                        for (int i = 0; i < working.Count; i++)
                        {
                            if (string.Equals(working[i].Id, existing.Id, StringComparison.Ordinal))
                            {
                                working[i] = task;
                                break;
                            }
                        }
                    }
                    else
                    {
                        task = NandViewModel.CreateTaskFromTiming(t, $"Die{t.Die} {t.FlowName}（{t.Plan.Name}）", true, string.Empty);
                        working.Add(task);
                    }
                    saved.Add(task);
                }

                _coordinator.State.Tasks = working;
                _coordinator.Save();
            }
            catch (Exception ex)
            {
                _coordinator.State.Tasks = originalList;
                NotifyInfo("待办保存失败：" + ex.Message, "个人工作台");
                return false;
            }

            UpdateBindActions();
            TasksChanged?.Invoke(this, EventArgs.Empty);
            if (saved.Count > 0) OpenBoundTaskCallback?.Invoke(saved[0]);
            return true;
        }

        public bool BindCurrentWithConfirm()
        {
            if (_disposed) return false;
            NandTimingResult? t = ViewModel.Timing;
            if (t == null) return false;

            TaskModel? existing = NandViewModel.FindBoundTask(_coordinator.State.Tasks, NandViewModel.GetNandKey(t));
            if ((!t.Complete || !t.Eta.HasValue) && !NandViewModel.IsProvisional(t)) return false;

            List<TaskModel> originalList = _coordinator.State.Tasks;
            if (existing != null)
            {
                TaskModel updated;
                try
                {
                    updated = NandViewModel.UpdateTaskFromTiming(existing, t);
                    var next = originalList
                        .Select(x => string.Equals(x.Id, existing.Id, StringComparison.Ordinal) ? updated : x)
                        .ToList();
                    _coordinator.State.Tasks = next;
                    _coordinator.Save();
                }
                catch (Exception ex)
                {
                    _coordinator.State.Tasks = originalList;
                    NotifyInfo("待办更新失败：" + ex.Message, "个人工作台");
                    return false;
                }

                UpdateBindActions();
                TasksChanged?.Invoke(this, EventArgs.Empty);
                OpenBoundTaskCallback?.Invoke(updated);
                return true;
            }

            string defaultTitle = $"Die{t.Die} {t.FlowName}（{t.Plan.Name}）" + (NandViewModel.IsProvisional(t) ? "（临时）" : string.Empty);
            NandEtaDialogResult? options = _dialogs.ShowEta(Window.GetWindow(this), t, defaultTitle);
            if (options == null) return false;

            TaskModel created;
            try
            {
                created = NandViewModel.CreateTaskFromTiming(t, options.Title, options.AutoSync, options.Notes);
                var next = new List<TaskModel>(originalList) { created };
                _coordinator.State.Tasks = next;
                _coordinator.Save();
            }
            catch (Exception ex)
            {
                _coordinator.State.Tasks = originalList;
                NotifyInfo("待办保存失败：" + ex.Message, "个人工作台");
                return false;
            }

            UpdateBindActions();
            TasksChanged?.Invoke(this, EventArgs.Empty);
            OpenBoundTaskCallback?.Invoke(created);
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

        private void OnNandAddClick(object sender, RoutedEventArgs e)
        {
            ContextMenu? menu = NandAdd.ContextMenu;
            if (menu == null) return;
            menu.PlacementTarget = NandAdd;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        private void OnNandAddMenuItemClick(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem item) return;
            string tag = item.Tag?.ToString() ?? string.Empty;
            switch (tag)
            {
                case "Files":
                {
                    string[]? files = _dialogs.PickSessionFiles(GetInitialDirectory(isJson: false));
                    if (files != null && files.Length > 0) AddSessionPaths(files, "Continue", string.Empty);
                    break;
                }
                case "Folder":
                {
                    string? folder = _dialogs.PickFolder(GetInitialDirectory(isJson: false));
                    if (!string.IsNullOrWhiteSpace(folder)) _ = StartFolderScanAsync(folder);
                    break;
                }
                case "Cancel":
                    CancelFolderScan();
                    break;
            }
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
            foreach (object obj in NandAdd.ContextMenu.Items)
            {
                if (obj is not MenuItem item) continue;
                string tag = item.Tag?.ToString() ?? string.Empty;
                if (tag == "Files")
                {
                    item.IsEnabled = !scanning;
                }
                else if (tag == "Folder" || tag == "Cancel")
                {
                    item.Header = scanning ? "取消扫描" : "递归选择文件夹…";
                    item.Tag = scanning ? "Cancel" : "Folder";
                    item.IsEnabled = true;
                }
            }
            NandAdd.Content = scanning ? "取消扫描 ▾" : "添加 session ▾";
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
                    string name = SafeFileName(seg.SessionPath);
                    string testComputer = GetTestComputerSafe(seg.SessionPath);
                    NandChainResult? r = ViewModel.GetResultForChain(seg.ChainId);
                    string die = !string.IsNullOrEmpty(seg.Die) ? seg.Die! : "—";
                    string plan = !string.IsNullOrEmpty(seg.ScriptName) ? seg.ScriptName! : "—";
                    string status = "待计算";
                    string eta = "—";
                    if (!string.IsNullOrEmpty(seg.HeaderError)) status = "识别失败：文件缺失或不可读";
                    if (r != null && !string.IsNullOrEmpty(r.Error))
                    {
                        status = "计算失败：" + r.Error;
                    }
                    else if (r?.Timing != null)
                    {
                        NandTimingResult t = r.Timing;
                        die = t.Die;
                        plan = t.Plan.Name;
                        status = t.Complete && t.Eta.HasValue ? "预计结束" : NandViewModel.GetPlanStatusText(t);
                        if (t.Eta.HasValue)
                        {
                            eta = NandViewModel.FormatTime(t.Eta, true);
                            etaCount++;
                        }
                    }

                    ViewModel.SessionRows.Add(new NandSessionRow
                    {
                        Index = i + 1,
                        FileName = name,
                        TestComputer = testComputer,
                        Die = die,
                        Script = plan,
                        Status = status,
                        Eta = eta,
                        Segment = seg,
                        ChainId = seg.ChainId
                    });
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
            NandTimingResult? t = ViewModel.Timing;
            if (t == null)
            {
                NandEta.Text = "—";
                NandDie.Text = "—";
                NandObserved.Text = "—";
                NandTotal.Text = "—";
                NandLast.Text = "—";
                NandEtaSub.Text = string.Empty;
                NandFlow.Text = string.Empty;
                NandObservedSub.Text = string.Empty;
                NandTotalSub.Text = string.Empty;
                NandLastSub.Text = string.Empty;
                NandEtaSub.ToolTip = string.Empty;
                return;
            }

            bool provisional = NandViewModel.IsProvisional(t);
            NandEta.Text = t.Eta.HasValue
                ? NandViewModel.FormatTime(t.Eta)
                : (provisional ? "待数据补齐" : "暂无法估算");
            NandEtaSub.Text = t.Eta.HasValue
                ? "剩余 " + NandViewModel.FormatDuration(t.KnownSeconds + t.ExternalWaitSeconds)
                : (provisional
                    ? "已知剩余 " + NandViewModel.FormatDuration(t.ProvisionalSeconds)
                    : (t.Unknown.Count > 0 ? "缺少估算依据" : "暂无 ETA"));
            NandEtaSub.ToolTip = provisional
                ? $"另有 {t.Unknown.Count} 项待估，详见诊断"
                : NandViewModel.GetPlanStatusText(t);
            NandDie.Text = "Die " + t.Die;
            NandFlow.Text = t.FlowName;
            NandObserved.Text = NandViewModel.FormatDuration(t.ObservedSeconds);
            NandObservedSub.Text = "首末跨度 " + NandViewModel.FormatDuration(t.WallSeconds);
            if (t.Eta.HasValue && t.FirstEventTime.HasValue)
            {
                NandTotal.Text = NandViewModel.FormatDuration((t.Eta.Value - t.FirstEventTime.Value).TotalSeconds);
                NandTotalSub.Text = "起 " + t.FirstEventTime.Value.ToString("MM-dd HH:mm", Inv);
            }
            else
            {
                NandTotal.Text = "—";
                NandTotalSub.Text = "待完整 ETA";
            }
            NandLast.Text = t.LastEventTime.HasValue ? t.LastEventTime.Value.ToString("MM-dd HH:mm:ss", Inv) : "—";
            NandLastSub.Text = t.LatestSessionName;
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

            string chainId = _selectedChain ?? string.Empty;
            NandChainEstimates entry = EnsureEstimateEntry(chainId, t.Plan.Sha256);

            bool was = _updatingList;
            _updatingList = true;
            try
            {
                ViewModel.StageRows.Clear();
                foreach (NandStageTiming st in t.Stages)
                {
                    string kindText = st.Kind == "Cycle" ? "循环" : "单次";
                    string doneText = string.Empty;
                    if (st.Kind == "Cycle")
                    {
                        string progressText = st.Segments == 0
                            ? "0"
                            : (st.Progress.HasValue ? st.Progress.Value.ToString(Inv) : string.Empty);
                        doneText = $"{progressText}/{((int)st.Duplication).ToString(Inv)}";
                    }
                    else if (st.Progress.HasValue && st.ProgressMax.HasValue)
                    {
                        string p = st.Progress.Value.ToString(Inv);
                        string pm = st.ProgressMax.Value.ToString(Inv);
                        doneText = st.ProgressUnit == "%" ? p + "%" : $"{p}/{pm} {st.ProgressUnit}";
                    }

                    string obsText = "—";
                    if (st.ObservedFirst.HasValue)
                    {
                        string end = st.ObservedLast.HasValue
                            ? (st.ObservedFirst.Value.Date == st.ObservedLast.Value.Date
                                ? st.ObservedLast.Value.ToString("HH:mm:ss", Inv)
                                : NandViewModel.FormatTime(st.ObservedLast, true))
                            : "—";
                        obsText = NandViewModel.FormatTime(st.ObservedFirst, true) + " ~ " + end;
                    }

                    string estText = entry.Minutes.TryGetValue(st.Key, out double m) && st.Status == "UserEstimate"
                        ? m.ToString(Inv)
                        : string.Empty;
                    bool canEstimate = st.Kind == "Once" && (st.Status == "Unknown" || st.Status == "UserEstimate");

                    ViewModel.StageRows.Add(new NandStageRow
                    {
                        Index = st.Index,
                        Stage = st.Key + "  (" + st.Folder + ")",
                        Kind = kindText,
                        Progress = doneText,
                        ObservedRange = obsText,
                        Observed = NandViewModel.CompactDuration(st.ObservedSeconds),
                        Remaining = NandViewModel.CompactDuration(st.RemainingSeconds),
                        StatusCode = st.Status,
                        StatusText = NandViewModel.GetStageStatusText(st.Status),
                        EstimateText = estText,
                        Minutes = entry.Minutes,
                        EstimateReadOnly = !canEstimate,
                        StageKey = st.Key,
                        StageInfo = st
                    });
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

            var sb = new StringBuilder();
            NandStageTiming? st = (NandStageGrid.SelectedItem as NandStageRow)?.StageInfo;
            if (st != null)
            {
                sb.AppendLine($"阶段 {st.Index}：{st.Key}（{st.Folder}）  ——  {NandViewModel.GetStageStatusText(st.Status)}");
                if (st.Matched == "folder") sb.AppendLine("匹配方式：日志中没有该步骤键，按唯一的 folder 名称匹配");
                if (st.Kind == "Cycle")
                {
                    if (st.Segments == 0)
                    {
                        sb.AppendLine($"循环阶段：duplication = {((int)st.Duplication).ToString(Inv)} 次/Block，delay = {st.DelayMs.ToString(Inv)} ms，JSON 计划使用 {st.N} 个 Block");
                        sb.AppendLine($"本阶段尚未开始：目标 {((int)st.Duplication).ToString(Inv)} 次/Block，剩余时间按 JSON 中的 Block 数估算");
                    }
                    else
                    {
                        sb.AppendLine($"循环阶段：duplication = {((int)st.Duplication).ToString(Inv)} 次/Block，delay = {st.DelayMs.ToString(Inv)} ms，日志中观测到 {st.N} 个 Block");
                        sb.AppendLine($"本阶段已完成：{st.Progress} 次 / 目标 {((int)st.Duplication).ToString(Inv)} 次（各 Block 进度 {st.Progress} ~ {st.ProgressMax}）");
                    }
                    if (st.Evidence != null)
                    {
                        NandCycleEvidence ev = st.Evidence;
                        sb.AppendLine($"测速检查点：cycle {ev.FromCycle} @ {NandViewModel.FormatTime(ev.FromTime, true)} → cycle {ev.ToCycle} @ {NandViewModel.FormatTime(ev.ToTime, true)}，共 {ev.DeltaCycles} 轮、{((int)ev.DeltaSeconds).ToString(Inv)} 秒");
                    }
                    if (st.RateSeconds.HasValue)
                    {
                        sb.AppendLine($"速率：每 Block 每轮 {st.RateSeconds.Value.ToString("N3", Inv)} 秒（{st.RateSource}）");
                        sb.AppendLine($"剩余 = 剩余轮数 × (Block 数 × 速率 + delay) = {NandViewModel.FormatDuration(st.RemainingSeconds)}");
                    }
                }
                if (st.Kind == "Once" && st.Progress.HasValue && st.ProgressMax.HasValue)
                {
                    if (st.ProgressUnit == "%") sb.AppendLine($"本轮进度 {st.Progress}%");
                    else sb.AppendLine($"已观测 {st.Progress}/{st.ProgressMax} {st.ProgressUnit}");
                }
                if (st.WorkTotal > 0 && st.Prefix != "pagerd")
                {
                    string scope = $"计划 {st.BlockCount} 个 Block，共 {st.GroupCount} 组";
                    if (st.PageCount > 0) scope += $"，每个 Block 选 {st.PageCount} 页";
                    if (st.WorkUnit == "页组") scope += "，每 3 页计一个检查点";
                    if (st.Kind == "Once") scope += $"，工作量 {st.WorkTotal} {st.WorkUnit}";
                    sb.AppendLine(scope);
                }
                if (st.ObservedFirst.HasValue)
                    sb.AppendLine($"已观测：{NandViewModel.FormatTime(st.ObservedFirst, true)} ~ {NandViewModel.FormatTime(st.ObservedLast, true)}，计 {NandViewModel.FormatDuration(st.ObservedSeconds)}");
                if (st.Status == "Estimated" && st.Kind == "Once")
                    sb.AppendLine($"依据：{st.RateSource}，剩余 {NandViewModel.FormatDuration(st.RemainingSeconds)}");
                if (st.Status == "UserEstimate")
                    sb.AppendLine($"用户填写的剩余时间  {NandViewModel.FormatDuration(st.RemainingSeconds)}");
                if (!string.IsNullOrEmpty(st.Note)) sb.AppendLine("说明：" + st.Note);
            }

            string historyText = t.PreviousSegments.Count > 0 ? $"，另有 {t.PreviousSegments.Count} 个旧段作参考" : string.Empty;
            sb.AppendLine($"时间基准：{t.LatestSessionName} 的最后记录 {NandViewModel.FormatTime(t.LastEventTime, true)}；{NandViewModel.GetPlanStatusText(t)}");
            sb.AppendLine($"--- 当前结果：流程 {t.FlowName}，Die {t.Die}，项目 {t.Plan.Name}，当前脚本 session {t.Chain.Count} 个{historyText}，当前脚本有效观测 {NandViewModel.FormatDuration(t.ObservedSeconds)}（首末跨度 {NandViewModel.FormatDuration(t.WallSeconds)}）");
            if (t.Eta.HasValue && t.FirstEventTime.HasValue)
                sb.AppendLine($"总时长：首条记录 {NandViewModel.FormatTime(t.FirstEventTime, true)} → 预计结束 {NandViewModel.FormatTime(t.Eta, true)}，计 {NandViewModel.FormatDuration((t.Eta.Value - t.FirstEventTime.Value).TotalSeconds)}");
            else if (NandViewModel.IsProvisional(t))
            {
                sb.AppendLine("已知阶段预计还需 " + NandViewModel.FormatDuration(t.ProvisionalSeconds));
                sb.AppendLine("待估阶段 " + string.Join("、", t.Unknown));
            }
            foreach (NandGapInfo gp in t.Gaps)
            {
                if (gp.Seconds > 1800)
                    sb.AppendLine($"空档：{gp.From} → {gp.To} 之间 {NandViewModel.FormatDuration(gp.Seconds)} 未计入机台耗时");
            }
            if (t.ExternalWaitSeconds > 0)
                sb.AppendLine($"已计入用户填写的计划外等待 {NandViewModel.FormatDuration(t.ExternalWaitSeconds)}，不计入机台观测");
            foreach (string d in t.Diagnostics) sb.AppendLine("提示：" + d);
            if (!string.IsNullOrEmpty(t.Evidence)) sb.AppendLine("完成依据：" + t.Evidence);

            NandDetail.Text = sb.ToString().TrimEnd();
            bool needsConfirm = t.Status == "NeedsConfirm" || t.Stages.Any(s => s.Status == "NeedsConfirm");
            SetDetailState(needsConfirm ? "Warning" : "Normal");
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
