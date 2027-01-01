using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.UsedBlocks
{
    public sealed class UsedBlocksViewModel : INotifyPropertyChanged
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public const string DefaultDataSummary = "支持递归扫描 Die_编号 目录下含 CE_编号 与 B_编号 独立字段的 CSV 文件名（不读取 CSV 内容），也可选中某次 session 子目录。";
        public const string DefaultDataHint = "选择原始 Excel，再添加测试数据目录或 JSON 脚本。";
        public const string DefaultSelectionHint = "选择一行单独设置，或按 Ctrl / Shift 多选后批量设置。";
        public const string InitialChangeDetail = "解析后可选择一行，查看对应 CE / Die 的新增、已存在及更新后 block。";
        public const string InitialLegendDetail = "解析后显示每种来源的填充色和新增 Block 数量；选择上方一行可查看各 CE / Die 对应的新增范围。";
        public const string ChangedDetail = "输入已改变。重新解析后显示更新结果。";
        public const string ChangedLegendDetail = "重新解析后显示标色明细。";
        public const string ChangedStatus = "点击「解析并预览」检查本次更新。";
        public const string DefaultHelpText =
            "处理规则\r\n" +
            "• 输入 Excel 为 .xlsx。sheet 名为 CE0、CE1 等，第一行是 Die 编号，其余单元格为 block。\r\n" +
            "• 可单独添加测试数据目录、JSON 脚本，或同时添加两类来源；每个脚本单独设置 Die 范围。\r\n" +
            "• 多选或全选脚本后填写 Die，可一次设置相同范围；相同 CE / Die / Block 跨来源只计一次。\r\n" +
            "• 任意脚本或范围报错时，整个批次都不能导出；仅在验证通过后生成新文件，不覆盖原始输入。\r\n" +
            "• 数据目录与 JSON 脚本可分别启用单独标色；20 种颜色循环使用。\r\n\r\n" +
            "Used Block List 1.4.1 · 文件在本机处理，无需安装 Excel 或 Python。";

        private readonly IUsedBlocksService? _service;
        private int _nextJobId = 1;
        private string _excelPath = string.Empty;
        private bool _colorByScript;
        private bool _colorByPath;
        private bool _busy;
        private bool _isCancelling;
        private string _activeKind = string.Empty;
        private UsedBlockAnalysisResult? _plan;
        private string _outputPath = string.Empty;
        private string _lastExportSummary = string.Empty;
        private string _lastStatusError = string.Empty;
        private string _lastDataLocation = string.Empty;
        private string _kpiSource = "—";
        private string _kpiTargets = "—";
        private string _kpiAdded = "—";
        private string _kpiExisting = "—";
        private string _dataSummary = DefaultDataSummary;
        private string _changeDetail = InitialChangeDetail;
        private string _legendDetail = InitialLegendDetail;
        private string _notes = string.Empty;
        private string _statusText = DefaultDataHint;
        private string _statusToolTip = DefaultDataHint;
        private string _dieEditorText = string.Empty;
        private bool _dieEditorEnabled;
        private string _selectionHint = DefaultSelectionHint;
        private string _sourceHint = string.Empty;
        private bool _colorKeyVisible;
        private bool _colorSwatchVisible;
        private string? _colorSwatchHex;
        private string _showLegendText = "查看标色明细";
        private string _selectedMainTab = "Config";

        public UsedBlocksViewModel(IUsedBlocksService? service)
        {
            _service = service;
            DataItems = new ObservableCollection<string>();
            Jobs = new ObservableCollection<UsedBlockJobRow>();
            Changes = new ObservableCollection<UsedBlockChangeItem>();
            CaseRows = new ObservableCollection<UsedBlockCaseRow>();
            ColorGroups = new ObservableCollection<UsedBlockColorGroupItem>();
            _notes = GetHelpText();
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public event Action? EditorSyncRequested;

        public ObservableCollection<string> DataItems { get; }
        public ObservableCollection<UsedBlockJobRow> Jobs { get; }
        public ObservableCollection<UsedBlockChangeItem> Changes { get; }
        public ObservableCollection<UsedBlockCaseRow> CaseRows { get; }
        public ObservableCollection<UsedBlockColorGroupItem> ColorGroups { get; }

        public ObservableCollection<UsedBlockChangeItem> ChangeItems => Changes;
        public ObservableCollection<UsedBlockCaseRow> Cases => CaseRows;
        public ObservableCollection<UsedBlockColorGroupItem> LegendItems => ColorGroups;

        public string Version => string.IsNullOrWhiteSpace(_service?.Version) ? "1.4.1" : _service!.Version;
        public string VersionText => "v" + Version.TrimStart('v', 'V');
        public string SourceTabDataHeader => $"测试数据目录 ({DataItems.Count})";
        public string SourceTabJsonHeader => $"JSON 脚本 ({Jobs.Count})";
        public bool DataEmptyVisible => DataItems.Count == 0;
        public bool JobsEmptyVisible => Jobs.Count == 0;
        public bool CanAnalyze => !Busy && !string.IsNullOrWhiteSpace(ExcelPath) && (Jobs.Count > 0 || DataItems.Count > 0);
        public bool CanExport => !Busy && Plan != null;
        public bool CanOpenOutput => !string.IsNullOrEmpty(OutputPath);
        public bool BusyBadgeVisible => Busy;
        public bool CancelVisible => Busy;
        public bool CancelEnabled => Busy && !IsCancelling;
        public bool InputsEnabled => !Busy;

        public string ExcelPath
        {
            get => _excelPath;
            set
            {
                value ??= string.Empty;
                if (_excelPath == value) return;
                _excelPath = value;
                OnPropertyChanged(nameof(ExcelPath));
                ResetPreview();
            }
        }

        public bool ColorByScript
        {
            get => _colorByScript;
            private set { if (_colorByScript != value) { _colorByScript = value; OnPropertyChanged(nameof(ColorByScript)); } }
        }

        public bool ColorByPath
        {
            get => _colorByPath;
            private set { if (_colorByPath != value) { _colorByPath = value; OnPropertyChanged(nameof(ColorByPath)); } }
        }

        public bool Busy { get => _busy; private set { if (_busy != value) { _busy = value; OnPropertyChanged(nameof(Busy)); } } }
        public bool IsCancelling { get => _isCancelling; private set { if (_isCancelling != value) { _isCancelling = value; OnPropertyChanged(nameof(IsCancelling)); } } }
        public string ActiveKind { get => _activeKind; private set { if (_activeKind != value) { _activeKind = value; OnPropertyChanged(nameof(ActiveKind)); } } }
        public UsedBlockAnalysisResult? Plan { get => _plan; private set { if (!ReferenceEquals(_plan, value)) { _plan = value; OnPropertyChanged(nameof(Plan)); } } }

        public string OutputPath { get => _outputPath; private set { if (_outputPath != value) { _outputPath = value; OnPropertyChanged(nameof(OutputPath)); } } }
        public string LastExportSummary { get => _lastExportSummary; set { if (_lastExportSummary != value) { _lastExportSummary = value; OnPropertyChanged(nameof(LastExportSummary)); } } }
        public string LastStatusError { get => _lastStatusError; set { if (_lastStatusError != value) { _lastStatusError = value; OnPropertyChanged(nameof(LastStatusError)); } } }
        public string LastDataLocation { get => _lastDataLocation; set { _lastDataLocation = value ?? string.Empty; } }

        public string KpiSource { get => _kpiSource; private set { if (_kpiSource != value) { _kpiSource = value; OnPropertyChanged(nameof(KpiSource)); } } }
        public string KpiTargets { get => _kpiTargets; private set { if (_kpiTargets != value) { _kpiTargets = value; OnPropertyChanged(nameof(KpiTargets)); } } }
        public string KpiAdded { get => _kpiAdded; private set { if (_kpiAdded != value) { _kpiAdded = value; OnPropertyChanged(nameof(KpiAdded)); } } }
        public string KpiExisting { get => _kpiExisting; private set { if (_kpiExisting != value) { _kpiExisting = value; OnPropertyChanged(nameof(KpiExisting)); } } }
        public string DataSummary { get => _dataSummary; private set { if (_dataSummary != value) { _dataSummary = value; OnPropertyChanged(nameof(DataSummary)); } } }
        public string ChangeDetail { get => _changeDetail; private set { if (_changeDetail != value) { _changeDetail = value; OnPropertyChanged(nameof(ChangeDetail)); } } }
        public string LegendDetail { get => _legendDetail; private set { if (_legendDetail != value) { _legendDetail = value; OnPropertyChanged(nameof(LegendDetail)); } } }
        public string Notes { get => _notes; private set { if (_notes != value) { _notes = value; OnPropertyChanged(nameof(Notes)); } } }
        public string StatusText { get => _statusText; private set { if (_statusText != value) { _statusText = value; OnPropertyChanged(nameof(StatusText)); } } }
        public string StatusToolTip { get => _statusToolTip; private set { if (_statusToolTip != value) { _statusToolTip = value; OnPropertyChanged(nameof(StatusToolTip)); } } }
        public string DieEditorText { get => _dieEditorText; private set { if (_dieEditorText != value) { _dieEditorText = value; OnPropertyChanged(nameof(DieEditorText)); } } }
        public bool DieEditorEnabled { get => _dieEditorEnabled; private set { if (_dieEditorEnabled != value) { _dieEditorEnabled = value; OnPropertyChanged(nameof(DieEditorEnabled)); } } }
        public string SelectionHint { get => _selectionHint; private set { if (_selectionHint != value) { _selectionHint = value; OnPropertyChanged(nameof(SelectionHint)); } } }
        public string SourceHint { get => _sourceHint; private set { if (_sourceHint != value) { _sourceHint = value; OnPropertyChanged(nameof(SourceHint)); } } }
        public bool ColorKeyVisible { get => _colorKeyVisible; private set { if (_colorKeyVisible != value) { _colorKeyVisible = value; OnPropertyChanged(nameof(ColorKeyVisible)); } } }
        public bool ColorSwatchVisible { get => _colorSwatchVisible; private set { if (_colorSwatchVisible != value) { _colorSwatchVisible = value; OnPropertyChanged(nameof(ColorSwatchVisible)); } } }
        public string? ColorSwatchHex { get => _colorSwatchHex; private set { if (_colorSwatchHex != value) { _colorSwatchHex = value; OnPropertyChanged(nameof(ColorSwatchHex)); } } }
        public string ShowLegendText { get => _showLegendText; private set { if (_showLegendText != value) { _showLegendText = value; OnPropertyChanged(nameof(ShowLegendText)); } } }

        public string SelectedMainTab
        {
            get => _selectedMainTab;
            set { if (_selectedMainTab != value) { _selectedMainTab = value; OnPropertyChanged(nameof(SelectedMainTab)); } }
        }

        public void SetStatus(string message, string? toolTip = null)
        {
            StatusText = message ?? string.Empty;
            StatusToolTip = toolTip ?? StatusText;
        }

        public void SetColorOptions(bool colorByScript, bool colorByPath)
        {
            ColorByScript = colorByScript;
            ColorByPath = colorByPath;
            if (!Busy) ResetPreview();
        }

        public void SetExcelPath(string path)
        {
            if (Busy) return;
            _excelPath = path ?? string.Empty;
            OnPropertyChanged(nameof(ExcelPath));
            ResetPreview();
        }

        public void SetBusy(bool busy, string? kind = null, bool cancelling = false)
        {
            Busy = busy;
            IsCancelling = busy && cancelling;
            ActiveKind = busy ? (kind ?? ActiveKind) : string.Empty;
            if (!busy) DieEditorEnabled = false;
            RefreshActionStates();
        }

        public void RefreshDerivedCounts()
        {
            OnPropertyChanged(nameof(SourceTabDataHeader));
            OnPropertyChanged(nameof(SourceTabJsonHeader));
            OnPropertyChanged(nameof(DataEmptyVisible));
            OnPropertyChanged(nameof(JobsEmptyVisible));
            RefreshActionStates();
        }

        public void RefreshActionStates()
        {
            OnPropertyChanged(nameof(CanAnalyze));
            OnPropertyChanged(nameof(CanExport));
            OnPropertyChanged(nameof(CanOpenOutput));
            OnPropertyChanged(nameof(BusyBadgeVisible));
            OnPropertyChanged(nameof(CancelVisible));
            OnPropertyChanged(nameof(CancelEnabled));
            OnPropertyChanged(nameof(InputsEnabled));
        }

        public string CompactValues(IEnumerable<long>? values)
        {
            if (values == null) return "—";
            return _service != null ? _service.Compact(values) : CompactFallback(values);
        }

        public string GetHelpText() => _service?.GetHelpText() ?? DefaultHelpText;

        public void ResetPreview()
        {
            Plan = null;
            KpiSource = "—";
            KpiTargets = "—";
            KpiAdded = "—";
            KpiExisting = "—";
            ColorKeyVisible = false;
            ColorSwatchVisible = false;
            ColorSwatchHex = null;
            ShowLegendText = "查看标色明细";
            DataSummary = DefaultDataSummary;
            Changes.Clear();
            CaseRows.Clear();
            ColorGroups.Clear();
            ChangeDetail = ChangedDetail;
            LegendDetail = ChangedLegendDetail;
            Notes = GetHelpText();
            SetStatus(ChangedStatus);
            foreach (UsedBlockJobRow row in Jobs) row.State = "待解析";
            RefreshDerivedCounts();
            RefreshActionStates();
        }

        public List<string> AddDataPaths(IEnumerable<string>? paths)
        {
            var resolved = new List<string>();
            if (Busy || paths == null) return resolved;

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string existing in DataItems) map[existing] = existing;

            var added = new List<string>();
            var seenSelect = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string clean = raw.Trim().Trim('"');
                string full;
                try { full = Path.GetFullPath(clean); }
                catch { continue; }
                string? root = Path.GetPathRoot(full) ?? string.Empty;
                while (full.Length > root.Length && (full.EndsWith("\\", StringComparison.Ordinal) || full.EndsWith("/", StringComparison.Ordinal)))
                {
                    full = full.Substring(0, full.Length - 1);
                }
                if (!map.TryGetValue(full, out string? stored))
                {
                    stored = full;
                    map[full] = full;
                    DataItems.Add(full);
                    added.Add(full);
                }
                if (seenSelect.Add(stored)) resolved.Add(stored);
            }

            RefreshDerivedCounts();
            if (added.Count > 0) ResetPreview();
            return resolved;
        }

        public int RemoveDataPaths(IEnumerable<string>? selected)
        {
            if (Busy || selected == null) return 0;
            var list = selected.Where(s => !string.IsNullOrEmpty(s)).ToList();
            if (list.Count == 0) return 0;
            int removed = 0;
            foreach (string item in list)
            {
                if (DataItems.Remove(item)) removed++;
            }
            if (removed > 0) ResetPreview();
            RefreshDerivedCounts();
            return removed;
        }

        public List<UsedBlockJobRow> AddScriptFiles(IEnumerable<string>? paths)
        {
            var newRows = new List<UsedBlockJobRow>();
            if (Busy || paths == null) return newRows;
            foreach (string? raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string path = raw.Trim().Trim('"');
                var row = new UsedBlockJobRow(_nextJobId.ToString(Inv), path) { Dies = string.Empty };
                _nextJobId++;
                Jobs.Add(row);
                newRows.Add(row);
            }
            if (newRows.Count == 0) return newRows;
            UpdateJobIndices();
            ResetPreview();
            return newRows;
        }

        public int RemoveScripts(IEnumerable<UsedBlockJobRow>? selected)
        {
            if (Busy || selected == null) return 0;
            var list = selected.ToList();
            int removed = 0;
            foreach (UsedBlockJobRow row in list)
            {
                if (Jobs.Remove(row)) removed++;
            }
            if (removed == 0) return 0;
            UpdateJobIndices();
            ResetPreview();
            return removed;
        }

        public void SyncDieEditor(IReadOnlyList<UsedBlockJobRow>? selected)
        {
            int count = selected?.Count ?? 0;
            if (count == 0 || selected == null)
            {
                DieEditorText = string.Empty;
                SelectionHint = DefaultSelectionHint;
                SourceHint = string.Empty;
                DieEditorEnabled = false;
            }
            else
            {
                var scopes = selected.Select(r => r.Dies ?? string.Empty).Distinct(StringComparer.Ordinal).ToList();
                DieEditorText = scopes.Count == 1 ? scopes[0] : string.Empty;
                string tail = scopes.Count == 1 ? "输入会立即更新所有选中行。" : "当前范围不同；输入后将统一为新范围。";
                SelectionHint = $"已选 {count} 个脚本。{tail}";
                SourceHint = count == 1 ? selected[0].Path : string.Empty;
                DieEditorEnabled = !Busy && count > 0;
            }
            EditorSyncRequested?.Invoke();
        }

        public bool WriteDiesToSelection(IReadOnlyList<UsedBlockJobRow>? selected, string text)
        {
            text ??= string.Empty;
            if (Busy || selected == null || selected.Count == 0) return false;
            foreach (UsedBlockJobRow row in selected) row.Dies = text;
            _dieEditorText = text;
            ResetPreview();
            SelectionHint = $"已将输入写入 {selected.Count} 个选中脚本。点击「解析并预览」进行校验。";
            return true;
        }

        public void ShowPlan(UsedBlockAnalysisResult plan)
        {
            _plan = plan;
            List<string> colors = plan.ColorGroups
                .Select(g => string.IsNullOrEmpty(g.Color) ? g.ColorHex : g.Color)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            ColorKeyVisible = plan.ColorGroups.Count > 0;
            ColorSwatchVisible = colors.Count == 1;
            ColorSwatchHex = plan.ColorGroups.Count > 0
                ? ToBrushHex(string.IsNullOrEmpty(plan.ColorGroups[0].ColorHex) ? plan.ColorGroups[0].Color : plan.ColorGroups[0].ColorHex)
                : null;
            ShowLegendText = plan.ColorGroups.Count > 0 ? $"查看标色明细（{colors.Count} 种）" : "查看标色明细";

            KpiSource = $"{plan.MatchedCsvCount.ToString("N0", Inv)} / {plan.ValidCaseCount.ToString("N0", Inv)}";
            KpiTargets = plan.Changes.Count.ToString("N0", Inv);
            KpiAdded = plan.TotalAdded.ToString("N0", Inv);
            KpiExisting = plan.TotalOverlap.ToString("N0", Inv);

            for (int i = 0; i < Jobs.Count; i++)
            {
                if (i < plan.JobStatuses.Count && !string.IsNullOrWhiteSpace(plan.JobStatuses[i]))
                {
                    Jobs[i].State = plan.JobStatuses[i];
                }
            }

            ReplaceAll(Changes, plan.Changes);
            ReplaceAll(CaseRows, plan.CaseRows);
            ReplaceAll(ColorGroups, plan.ColorGroups);
            OnPropertyChanged(nameof(Plan));

            string summary = $"共扫描 {plan.CsvCount.ToString("N0", Inv)} 个 CSV，匹配 {plan.MatchedCsvCount.ToString("N0", Inv)} 个，跳过 {plan.SkippedCsvCount.ToString("N0", Inv)} 个。";
            DataSummary = summary;
            ChangeDetail = plan.Changes.Count > 0
                ? BuildChangeDetail(plan.Changes[0], plan)
                : "本次没有涉及需要更新的 CE / Die 组合。";
            LegendDetail = plan.ColorGroups.Count > 0
                ? BuildLegendDetail(plan.ColorGroups[0])
                : "本批没有新增 Block。";
            Notes = BuildNotes(plan, summary);

            string status = $"预览完成，新增 {plan.TotalAdded.ToString("N0", Inv)} 条 block 记录。";
            if (plan.SkippedCsvCount > 0)
            {
                status += $"跳过 {plan.SkippedCsvCount.ToString("N0", Inv)} 个 CSV，详见「校验与说明」。";
            }
            LastStatusError = string.Empty;
            SetStatus(status);
            SelectedMainTab = "Changes";
            RefreshActionStates();
        }

        public void ShowChangeDetail(UsedBlockChangeItem? item)
        {
            if (Plan == null || item == null) return;
            ChangeDetail = BuildChangeDetail(item, Plan);
        }

        public void ShowLegendDetail(UsedBlockColorGroupItem? group)
        {
            if (group == null) return;
            LegendDetail = BuildLegendDetail(group);
        }

        public void ShowExportSuccess(string destination)
        {
            OutputPath = destination ?? string.Empty;
            LastStatusError = string.Empty;
            string fileName = string.IsNullOrEmpty(OutputPath) ? string.Empty : Path.GetFileName(OutputPath);
            SetStatus("已导出：" + fileName, OutputPath);

            List<string> colors = (Plan?.ColorGroups ?? Array.Empty<UsedBlockColorGroupItem>())
                .Select(g => string.IsNullOrEmpty(g.Color) ? g.ColorHex : g.Color)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (colors.Count == 1)
            {
                string hex = StripHash(colors[0]);
                if (hex.Length == 8) hex = hex.Substring(2);
                LastExportSummary = "本批新增 Block 的填充色为 #" + hex + "。";
            }
            else if (colors.Count > 1)
            {
                LastExportSummary = $"本批新增 Block 使用 {colors.Count} 种颜色。可在「标色明细」中查看各来源。";
            }
            else
            {
                LastExportSummary = "本批没有新增 Block。";
            }
            RefreshActionStates();
        }

        public void ShowCanceled()
        {
            SetStatus("已取消本次处理。");
        }

        public void ShowError(string kind, Exception ex)
        {
            Exception actual = UnwrapException(ex);
            string msg = string.IsNullOrWhiteSpace(actual.Message) ? actual.ToString() : actual.Message;
            if (kind == "export" && (actual is IOException || actual is UnauthorizedAccessException))
            {
                msg = "无法写入或读取文件。请关闭占用文件的程序、检查文件夹权限，或换用新文件名重试。\r\n\r\n" + msg;
            }
            LastStatusError = msg;
            if (kind == "analyze" || actual is UsedBlockValidationException)
            {
                ResetPreview();
            }
            SetStatus("处理未完成，请按提示修改后重试。", msg);
            Notes = "处理未完成\r\n\r\n" + msg + "\r\n\r\n" + GetHelpText();
            SelectedMainTab = "Notes";
            RefreshActionStates();
        }

        public string BuildChangeDetail(UsedBlockChangeItem item, UsedBlockAnalysisResult plan)
        {
            var sources = new List<string>();
            var seen = new HashSet<int>();
            foreach (int idx in item.SourceScriptIndexes)
            {
                if (idx >= 0 && idx < Jobs.Count && seen.Add(idx))
                {
                    sources.Add($"脚本 {idx + 1}. {Jobs[idx].FileName}");
                }
            }
            if (sources.Count == 0 && plan.DataSourceCount > 0) sources.Add("测试数据 CSV");
            string srcText = sources.Count > 0 ? string.Join("；", sources) : "无";
            string overlap = string.IsNullOrEmpty(item.OverlapText) ? "—" : item.OverlapText;

            var sb = new StringBuilder();
            sb.AppendLine($"CE{item.Ce} / Die {item.Die}");
            sb.AppendLine($"新增（{item.AddedCount}）：{CompactValues(item.AddedBlocks)}");
            sb.AppendLine($"本次已存在（{item.OverlapCount}）：{overlap}");
            sb.AppendLine($"更新后（{item.AfterCount}）：{CompactValues(item.AfterBlocks)}");
            sb.Append("来源：" + srcText);
            return sb.ToString();
        }

        private static string BuildLegendDetail(UsedBlockColorGroupItem group)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"填充色 {group.ColorHex}　来源：{group.Label}（共 {group.Count.ToString(Inv)} 条新增记录）");
            if (!string.IsNullOrWhiteSpace(group.SummaryText)) sb.AppendLine(group.SummaryText);
            int limit = Math.Min(200, group.CeDieLines.Count);
            for (int i = 0; i < limit; i++)
            {
                string line = group.CeDieLines[i];
                sb.AppendLine(line.StartsWith("  ", StringComparison.Ordinal) ? line : "  " + line);
            }
            if (group.CeDieLines.Count > limit)
            {
                sb.AppendLine($"  … 其余 {group.CeDieLines.Count - limit} 个 CE / Die 组合可在「CE / Die 更新明细」中逐行查看。");
            }
            return sb.ToString().TrimEnd('\r', '\n');
        }

        private string BuildNotes(UsedBlockAnalysisResult plan, string scanSummary)
        {
            if (plan.Notes != null)
            {
                var serviceSections = plan.Notes
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .ToList();
                if (serviceSections.Count > 0)
                {
                    return string.Join("\r\n\r\n", serviceSections);
                }
            }

            var header = new StringBuilder();
            header.Append("校验通过\r\n\r\n");
            header.Append($"脚本：{plan.ScriptJobCount.ToString(Inv)}\r\n");
            header.Append($"有效 case：{plan.ValidCaseCount.ToString(Inv)}\r\n");
            header.Append($"更新 CE / Die 组合：{plan.Changes.Count.ToString(Inv)}\r\n");
            header.Append($"新增 block 记录：{plan.TotalAdded.ToString(Inv)}\r\n");
            header.Append($"已存在的 block 记录：{plan.TotalOverlap.ToString(Inv)}\r\n");
            header.Append($"原列中将去除的重复条目：{plan.TotalDuplicates.ToString(Inv)}\r\n");

            var sections = new List<string>();
            if (plan.DataSourceCount > 0 || plan.CsvCount > 0 || DataItems.Count > 0)
            {
                string scanSection = "测试数据\r\n" + scanSummary;
                if (DataItems.Count > 0) scanSection += "\r\n扫描目录\r\n" + string.Join("\r\n", DataItems);
                sections.Add(scanSection);
            }
            if (plan.SkippedCsvExamples.Count > 0)
            {
                sections.Add("跳过的 CSV 示例\r\n" + string.Join("\r\n", plan.SkippedCsvExamples));
            }
            for (int i = 0; i < Jobs.Count; i++)
            {
                UsedBlockJobRow job = Jobs[i];
                sections.Add($"脚本 {i + 1}：{job.FileName}\r\n路径：{job.Path}\r\nDie：{(string.IsNullOrEmpty(job.Dies) ? "未设置" : job.Dies)}\r\n状态：{job.State}");
            }
            sections.Add(GetHelpText());
            return header.ToString() + string.Join("\r\n\r\n", sections);
        }

        private void UpdateJobIndices()
        {
            for (int i = 0; i < Jobs.Count; i++) Jobs[i].Index = i + 1;
        }

        private static void ReplaceAll<T>(ObservableCollection<T> target, IEnumerable<T> source)
        {
            target.Clear();
            foreach (T item in source) target.Add(item);
        }

        internal static string ToBrushHex(string hex)
        {
            string clean = StripHash(hex);
            if (clean.Length == 8) return "#" + clean;
            return "#" + clean;
        }

        private static string StripHash(string value) => (value ?? string.Empty).Trim().TrimStart('#');

        internal static string CompactFallback(IEnumerable<long> values)
        {
            List<long> ordered = values.Distinct().OrderBy(v => v).ToList();
            if (ordered.Count == 0) return "—";
            var parts = new List<string>();
            long first = ordered[0], last = ordered[0];
            for (int i = 1; i < ordered.Count; i++)
            {
                long n = ordered[i];
                if (n == last + 1) { last = n; continue; }
                parts.Add(first == last ? first.ToString(Inv) : first.ToString(Inv) + "-" + last.ToString(Inv));
                first = last = n;
            }
            parts.Add(first == last ? first.ToString(Inv) : first.ToString(Inv) + "-" + last.ToString(Inv));
            return string.Join(", ", parts);
        }

        internal static long[] ParseDiesFallback(string text)
        {
            string normalized = (text ?? string.Empty).Trim().Replace('，', ',').Replace('；', ',').Replace(';', ',');
            if (normalized.Length == 0)
            {
                throw new UsedBlockValidationException("请输入 Die 编号，例如 1-4,8,12-16。");
            }
            var values = new SortedSet<long>();
            foreach (string part in normalized.Split(new[] { ',', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string token = part.Trim();
                int dash = token.IndexOf('-');
                if (dash > 0)
                {
                    if (!long.TryParse(token.Substring(0, dash), NumberStyles.Integer, Inv, out long start) ||
                        !long.TryParse(token.Substring(dash + 1), NumberStyles.Integer, Inv, out long end))
                    {
                        throw new UsedBlockValidationException($"Die 范围：无法识别范围 '{token}'。");
                    }
                    if (start > end)
                    {
                        throw new UsedBlockValidationException($"Die 范围：范围 '{token}' 起点大于终点。");
                    }
                    if (end - start > 16384) throw new UsedBlockValidationException("选择的 Die 超过 Excel 的列数限制，请缩小范围。");
                    for (long v = start; v <= end; v++) values.Add(v);
                }
                else
                {
                    if (!long.TryParse(token, NumberStyles.Integer, Inv, out long single) || single < 0)
                    {
                        throw new UsedBlockValidationException($"Die 范围：无法识别编号 '{token}'。");
                    }
                    values.Add(single);
                }
                if (values.Count > 16384) throw new UsedBlockValidationException("选择的 Die 超过 Excel 的列数限制，请缩小范围。");
            }
            if (values.Count == 0) throw new UsedBlockValidationException("请输入 Die 编号，例如 1-4,8,12-16。");
            return values.ToArray();
        }

        internal static Exception UnwrapException(Exception ex)
        {
            Exception current = ex;
            while (true)
            {
                if (current is UsedBlockValidationException || current is OperationCanceledException) return current;
                if ((current is AggregateException agg && agg.InnerExceptions.Count > 0))
                {
                    current = agg.InnerExceptions[0];
                    continue;
                }
                if (current.InnerException != null &&
                    (current is System.Reflection.TargetInvocationException || current.GetType() == typeof(Exception)))
                {
                    current = current.InnerException;
                    continue;
                }
                return current;
            }
        }

        private void OnPropertyChanged(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    internal sealed class UsedBlocksDesignerService : IUsedBlocksService
    {
        public string Version => "1.4.1";
        public string[] Palette { get; } = new[]
        {
            "FF2F5597", "FF70AD47", "FFC00000", "FF7030A0", "FFED7D31",
            "FF00B0F0", "FFFFC000", "FF5B9BD5", "FFA5A5A5", "FF548235",
            "FFBF8F00", "FF2E75B6", "FFC55A11", "FF833C0C", "FF7F7F7F",
            "FF375623", "FF1F4E79", "FF843C0C", "FF595959", "FF767171"
        };

        public long[] ParseDies(string text) => UsedBlocksViewModel.ParseDiesFallback(text);
        public string Compact(IEnumerable<long> values) => values == null ? "—" : UsedBlocksViewModel.CompactFallback(values);
        public string GetHelpText() => UsedBlocksViewModel.DefaultHelpText;

        public Task<UsedBlockAnalysisResult> AnalyzeManyAsync(
            string excelPath,
            IReadOnlyList<UsedBlockScriptEntry> entries,
            IReadOnlyList<string> dataPaths,
            bool colorByScript,
            bool colorByPath,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException<UsedBlockAnalysisResult>(new InvalidOperationException("未配置 IUsedBlocksService 核心服务。"));

        public Task<string> ExportPlanAsync(
            UsedBlockAnalysisResult plan,
            string destination,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default) =>
            Task.FromException<string>(new InvalidOperationException("未配置 IUsedBlocksService 核心服务。"));

        public Task<string[]> FilterDropAsync(IReadOnlyList<string> paths, string kind, CancellationToken cancellationToken = default)
        {
            var valid = new List<string>();
            foreach (string p in paths ?? Array.Empty<string>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(p)) continue;
                if (kind == "dropData" && Directory.Exists(p)) valid.Add(p);
                else if (p.EndsWith(kind == "dropExcel" ? ".xlsx" : ".json", StringComparison.OrdinalIgnoreCase) && File.Exists(p))
                {
                    valid.Add(p);
                    if (kind == "dropExcel") break;
                }
            }
            return Task.FromResult(valid.ToArray());
        }
    }
}
