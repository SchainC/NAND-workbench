using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Workbench.Core.Contracts
{
    #region DPPM Contracts

    public sealed class DppmBatchResult
    {
        public double Rate { get; init; }
        public double Dppm { get; init; }
        public double? Lower { get; init; }
        public double? Upper { get; init; }
        public double UpperOne { get; init; }
        public string? PointVerdict { get; init; }
        public string? ConfidenceVerdict { get; init; }
        public bool ExceedsMillionWarning => (Upper.HasValue && Upper.Value > 1_000_000.0) || UpperOne > 1_000_000.0;
    }

    public sealed class DppmBatchRow : INotifyPropertyChanged
    {
        private string _date = string.Empty;
        private string _lot = string.Empty;
        private string _product = string.Empty;
        private string _total = string.Empty;
        private string _defective = string.Empty;
        private string _target = string.Empty;
        private bool _selected;
        private double? _rate;
        private double? _dppm;
        private double? _upperOne;
        private string? _pointVerdict;
        private string _verdictState = "None";
        private string _verdictText = "—";
        private string? _error;

        public event PropertyChangedEventHandler? PropertyChanged;

        public string Date
        {
            get => _date;
            set { string next = value ?? string.Empty; if (!string.Equals(_date, next, StringComparison.Ordinal)) { _date = next; OnPropertyChanged(nameof(Date)); } }
        }

        public string Lot
        {
            get => _lot;
            set { string next = value ?? string.Empty; if (!string.Equals(_lot, next, StringComparison.Ordinal)) { _lot = next; OnPropertyChanged(nameof(Lot)); } }
        }

        public string Product
        {
            get => _product;
            set { string next = value ?? string.Empty; if (!string.Equals(_product, next, StringComparison.Ordinal)) { _product = next; OnPropertyChanged(nameof(Product)); } }
        }

        public string Total
        {
            get => _total;
            set { string next = value ?? string.Empty; if (!string.Equals(_total, next, StringComparison.Ordinal)) { _total = next; OnPropertyChanged(nameof(Total)); } }
        }

        public string Defective
        {
            get => _defective;
            set { string next = value ?? string.Empty; if (!string.Equals(_defective, next, StringComparison.Ordinal)) { _defective = next; OnPropertyChanged(nameof(Defective)); } }
        }

        public string Target
        {
            get => _target;
            set { string next = value ?? string.Empty; if (!string.Equals(_target, next, StringComparison.Ordinal)) { _target = next; OnPropertyChanged(nameof(Target)); } }
        }

        public bool Selected
        {
            get => _selected;
            set { if (_selected != value) { _selected = value; OnPropertyChanged(nameof(Selected)); } }
        }

        public double? Rate
        {
            get => _rate;
            set { if (_rate != value) { _rate = value; OnPropertyChanged(nameof(Rate)); } }
        }

        public double? Dppm
        {
            get => _dppm;
            set { if (_dppm != value) { _dppm = value; OnPropertyChanged(nameof(Dppm)); } }
        }

        public double? UpperOne
        {
            get => _upperOne;
            set { if (_upperOne != value) { _upperOne = value; OnPropertyChanged(nameof(UpperOne)); } }
        }

        public string? PointVerdict
        {
            get => _pointVerdict;
            set { if (!string.Equals(_pointVerdict, value, StringComparison.Ordinal)) { _pointVerdict = value; OnPropertyChanged(nameof(PointVerdict)); } }
        }

        public string VerdictState
        {
            get => _verdictState;
            set { string next = value ?? "None"; if (!string.Equals(_verdictState, next, StringComparison.Ordinal)) { _verdictState = next; OnPropertyChanged(nameof(VerdictState)); } }
        }

        public string VerdictText
        {
            get => _verdictText;
            set { string next = value ?? "—"; if (!string.Equals(_verdictText, next, StringComparison.Ordinal)) { _verdictText = next; OnPropertyChanged(nameof(VerdictText)); } }
        }

        public string? Error
        {
            get => _error;
            set { if (!string.Equals(_error, value, StringComparison.Ordinal)) { _error = value; OnPropertyChanged(nameof(Error)); } }
        }

        public DppmBatchRow Clone()
        {
            return new DppmBatchRow
            {
                Date = Date,
                Lot = Lot,
                Product = Product,
                Total = Total,
                Defective = Defective,
                Target = Target,
                Selected = Selected,
                Rate = Rate,
                Dppm = Dppm,
                UpperOne = UpperOne,
                PointVerdict = PointVerdict,
                VerdictState = VerdictState,
                VerdictText = VerdictText,
                Error = Error
            };
        }

        private void OnPropertyChanged(string propertyName) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    public sealed class DppmSummaryResult
    {
        public long Total { get; init; }
        public long Defective { get; init; }
        public double? Rate { get; init; }
        public double? Dppm { get; init; }
        public double? UpperOne { get; init; }
        public double? PassRate { get; init; }
        public int Batches { get; init; }
        public int Rated { get; init; }
        public int Passed { get; init; }
        public string Error { get; init; } = string.Empty;
        public bool ModelWarning { get; init; }
    }

    public sealed class DppmWorkbookData
    {
        public decimal Confidence { get; init; }
        public ObservableCollection<DppmBatchRow> Rows { get; init; } = new ObservableCollection<DppmBatchRow>();
        public bool IsOwned { get; init; }
    }

    public interface IDppmEngine
    {
        decimal ParseDecimal(object? value, string label);
        decimal ParseConfidenceRatio(object? value);
        decimal ParseConfidencePercent(string? percentText);
        DppmBatchResult CalculateBatch(
            object? total,
            object? defective,
            object? confidenceRatio,
            object? target = null,
            bool oneSidedOnly = false);
        long CalculateZeroDefectSample(object? target, object? confidenceRatio);
        void EvaluateRow(DppmBatchRow row, decimal? confidenceRatio);
        DppmSummaryResult Summarize(IEnumerable<DppmBatchRow> rows, decimal confidenceRatio);
    }

    public interface IDppmWorkbookStore
    {
        DppmWorkbookData Read(string path);
        void Write(
            string path,
            decimal confidenceRatio,
            IEnumerable<DppmBatchRow> rows,
            DppmSummaryResult? summary = null,
            bool replace = false);
    }

    #endregion

    #region NAND Contracts

    public sealed class NandRangeGroup
    {
        public int First { get; init; }
        public int Last { get; init; }
        public long Count => (long)Last - First + 1;
    }

    public sealed class NandAddressRanges
    {
        public List<NandRangeGroup> Groups { get; init; } = new List<NandRangeGroup>();
        public long Total { get; init; }
        public bool Triples { get; init; }
        public string? Issue { get; init; }
        public long Width { get; init; }

        public int Find(long value)
        {
            int lo = 0;
            int hi = Groups.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (value < Groups[mid].First) hi = mid - 1;
                else if (value > Groups[mid].Last) lo = mid + 1;
                else return mid;
            }
            return -1;
        }
    }

    public sealed class NandPlanStep
    {
        public int Index { get; init; }
        public string Key { get; init; } = string.Empty;
        public string LogKey { get; init; } = string.Empty;
        public string Folder { get; init; } = string.Empty;
        public string Kind { get; init; } = "Once";
        public string Prefix { get; init; } = string.Empty;
        public double Duplication { get; init; } = 1.0;
        public double DelayMs { get; init; }
        public double? LogInterval { get; init; }
        public double? FixedSeconds { get; init; }
        public bool DoneOnRecord { get; init; }
        public int? GroupCount { get; init; }
        public long BlockCount { get; init; }
        public long PageCount { get; init; }
        public bool TrackPages { get; init; }
        public bool Physical { get; init; }
        public int PageStride { get; init; } = 1;
        public string Layout { get; init; } = string.Empty;
        public bool MapAnchor { get; init; }
        public NandAddressRanges BlockRanges { get; init; } = new NandAddressRanges();
        public NandAddressRanges Pages { get; init; } = new NandAddressRanges();
        public string? WorkIssue { get; init; }
        public string WorkUnit { get; init; } = string.Empty;
        public long WorkTotal { get; init; }
        public long Factor { get; init; } = 1L;
        public string WorkKey { get; init; } = string.Empty;
        public string PagerdKey { get; init; } = string.Empty;
        public string Cell { get; init; } = string.Empty;

        public NandPlanStep WithBlockRanges(NandAddressRanges blockRanges)
        {
            return new NandPlanStep
            {
                Index = Index,
                Key = Key,
                LogKey = LogKey,
                Folder = Folder,
                Kind = Kind,
                Prefix = Prefix,
                Duplication = Duplication,
                DelayMs = DelayMs,
                LogInterval = LogInterval,
                FixedSeconds = FixedSeconds,
                DoneOnRecord = DoneOnRecord,
                GroupCount = GroupCount,
                BlockCount = BlockCount,
                PageCount = PageCount,
                TrackPages = TrackPages,
                Physical = Physical,
                PageStride = PageStride,
                Layout = Layout,
                MapAnchor = MapAnchor,
                BlockRanges = blockRanges ?? throw new ArgumentNullException(nameof(blockRanges)),
                Pages = Pages,
                WorkIssue = WorkIssue,
                WorkUnit = WorkUnit,
                WorkTotal = WorkTotal,
                Factor = Factor,
                WorkKey = WorkKey,
                PagerdKey = PagerdKey,
                Cell = Cell
            };
        }
    }

    public sealed class NandPlanSnapshot
    {
        public string Path { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Sha256 { get; init; } = string.Empty;
        public int StepCount { get; init; }
    }

    public sealed class NandPlanModel
    {
        public string Path { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Sha256 { get; init; } = string.Empty;
        public List<NandPlanStep> Steps { get; init; } = new List<NandPlanStep>();
        public int StepCount => Steps.Count;
        public List<string> Diagnostics { get; init; } = new List<string>();

        public NandPlanSnapshot ToSnapshot() => new NandPlanSnapshot
        {
            Path = Path,
            Name = Name,
            Title = Title,
            Sha256 = Sha256,
            StepCount = StepCount
        };
    }

    public sealed class NandSessionHeader
    {
        public string Path { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Dir { get; init; } = string.Empty;
        public Dictionary<string, string> Header { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public DateTime? FirstEventTime { get; init; }
        public string? Script { get; init; }
        public string? Die { get; init; }
    }

    public sealed class NandSessionSnapshot
    {
        public string Path { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string? Script { get; init; }
        public string? Die { get; init; }
        public DateTime? FirstEventTime { get; init; }
        public DateTime? LastEventTime { get; init; }
        public int PartialLines { get; init; }
    }

    public sealed class NandSessionData
    {
        public string Path { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string Dir { get; init; } = string.Empty;
        public long Length { get; init; }
        public DateTime LastWriteTime { get; init; }
        public Dictionary<string, string> Header { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public string? Script { get; init; }
        public string? Die { get; init; }
        public string Text { get; init; } = string.Empty;
        public DateTime? FirstEventTime { get; init; }
        public DateTime? LastEventTime { get; init; }
        public int PartialLines { get; init; }

        public NandSessionSnapshot ToSnapshot() => new NandSessionSnapshot
        {
            Path = Path,
            Name = Name,
            Script = Script,
            Die = Die,
            FirstEventTime = FirstEventTime,
            LastEventTime = LastEventTime,
            PartialLines = PartialLines
        };

        public NandSessionHeader ToHeader() => new NandSessionHeader
        {
            Path = Path,
            Name = Name,
            Dir = Dir,
            Header = new Dictionary<string, string>(Header, StringComparer.OrdinalIgnoreCase),
            FirstEventTime = FirstEventTime,
            Script = Script,
            Die = Die
        };
    }

    public sealed class NandSegmentInput
    {
        public NandSessionData Session { get; init; } = new NandSessionData();
        public string Relation { get; init; } = "Continue";
        public NandPlanModel? Plan { get; init; }
        public NandPlanModel? BasePlan { get; init; }
        public string? PlanError { get; init; }
    }

    public sealed class NandSegmentSnapshot
    {
        public NandSessionSnapshot Session { get; init; } = new NandSessionSnapshot();
        public string Relation { get; init; } = "Continue";
        public NandPlanSnapshot? Plan { get; init; }
        public NandPlanSnapshot? BasePlan { get; init; }
    }

    public sealed class NandCycleEvidence
    {
        public long FromCycle { get; init; }
        public DateTime FromTime { get; init; }
        public long ToCycle { get; init; }
        public DateTime ToTime { get; init; }
        public double DeltaSeconds { get; init; }
        public long DeltaCycles { get; init; }
    }

    public sealed class NandGapInfo
    {
        public string From { get; init; } = string.Empty;
        public string To { get; init; } = string.Empty;
        public double Seconds { get; init; }
    }

    public sealed class NandStageTiming
    {
        public int Index { get; init; }
        public string Key { get; init; } = string.Empty;
        public string Folder { get; init; } = string.Empty;
        public string Kind { get; init; } = "Once";
        public string Prefix { get; init; } = string.Empty;
        public string WorkKey { get; init; } = string.Empty;
        public string PagerdKey { get; init; } = string.Empty;
        public long WorkTotal { get; init; }
        public double WorkDone { get; init; }
        public string WorkUnit { get; init; } = string.Empty;
        public bool TrackPages { get; init; }
        public long SampleUnits { get; init; }
        public double? UnitRate { get; init; }
        public double? MeasuredUnitRate { get; init; }
        public long Factor { get; init; } = 1L;
        public long PageCount { get; init; }
        public long BlockCount { get; init; }
        public string ProgressUnit { get; init; } = string.Empty;
        public double? FixedSeconds { get; init; }
        public bool DoneOnRecord { get; init; }
        public double Duplication { get; init; } = 1.0;
        public int? GroupCount { get; init; }
        public double DelayMs { get; init; }
        public long? N { get; init; }
        public DateTime? ObservedFirst { get; init; }
        public DateTime? ObservedLast { get; init; }
        public double ObservedSeconds { get; init; }
        public double? Progress { get; init; }
        public double? ProgressMax { get; init; }
        public double? RateSeconds { get; init; }
        public string? RateSource { get; init; }
        public double? RemainingSeconds { get; init; }
        public NandCycleEvidence? Evidence { get; init; }
        public string Status { get; init; } = "NotStarted";
        public string? Note { get; init; }
        public string? Matched { get; init; }
        public int Segments { get; init; }
    }

    public sealed class NandTimingResult
    {
        public int TimingVersion { get; init; } = 3;
        public string Flow { get; init; } = "Generic";
        public string FlowName { get; init; } = "通用脚本";
        public bool CycleEstimateAllowed { get; init; }
        public string Die { get; init; } = "—";
        public NandPlanSnapshot Plan { get; init; } = new NandPlanSnapshot();
        public List<NandSegmentSnapshot> Chain { get; init; } = new List<NandSegmentSnapshot>();
        public List<NandSegmentSnapshot> PreviousSegments { get; init; } = new List<NandSegmentSnapshot>();
        public List<NandStageTiming> Stages { get; init; } = new List<NandStageTiming>();
        public string Status { get; init; } = "Unknown";
        public bool Complete { get; init; }
        public DateTime? Eta { get; init; }
        public string? Evidence { get; init; }
        public DateTime? ProvisionalEta { get; init; }
        public double? ProvisionalSeconds { get; init; }
        public List<string> ProvisionalUnknown { get; init; } = new List<string>();
        public double KnownSeconds { get; init; }
        public double? RemainingSeconds { get; init; }
        public double ObservedSeconds { get; init; }
        public double WallSeconds { get; init; }
        public List<NandGapInfo> Gaps { get; init; } = new List<NandGapInfo>();
        public double ExternalWaitSeconds { get; init; }
        public string ExternalWaitLabel { get; init; } = "计划等待";
        public DateTime? FirstEventTime { get; init; }
        public DateTime? LastEventTime { get; init; }
        public string LatestSessionName { get; init; } = string.Empty;
        public double? HoursSinceLastEvent { get; init; }
        public List<string> Unknown { get; init; } = new List<string>();
        public List<string> Diagnostics { get; init; } = new List<string>();
        public bool ParseTrusted { get; init; } = true;
        public List<string> ParseDiagnostics { get; init; } = new List<string>();
    }

    public sealed class NandChainSegmentSpec
    {
        public string SessionPath { get; init; } = string.Empty;
        public string Relation { get; init; } = "Continue";
        public string? JsonPath { get; init; }
        public string ChainId { get; init; } = string.Empty;
    }

    public sealed class NandChainEstimates
    {
        public string PlanHash { get; init; } = string.Empty;
        public Dictionary<string, double> Minutes { get; init; } = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        public NandChainEstimates Clone() => new NandChainEstimates
        {
            PlanHash = PlanHash,
            Minutes = new Dictionary<string, double>(Minutes, StringComparer.OrdinalIgnoreCase)
        };
    }

    public sealed class NandChainWorkItem
    {
        public string ChainId { get; init; } = string.Empty;
        public List<NandChainSegmentSpec> Segments { get; init; } = new List<NandChainSegmentSpec>();
        public string? SelectedJsonPath { get; init; }
        public string? PlanRoot { get; init; }
        public bool ManualJson { get; init; }
        public double ExternalWaitMinutes { get; init; }
        public NandChainEstimates? Estimates { get; init; }
    }

    public sealed class NandChainResult
    {
        public string ChainId { get; init; } = string.Empty;
        public NandTimingResult? Timing { get; init; }
        public string? Error { get; init; }
        public NandPlanSnapshot? MainPlan { get; init; }
    }

    public sealed class NandImportedSegmentItem
    {
        public string SessionPath { get; init; } = string.Empty;
        public string? JsonPath { get; init; }
        public string? Die { get; init; }
        public string? ScriptName { get; init; }
        public string? HeaderError { get; init; }
    }

    public sealed class NandFolderScanResult
    {
        public List<NandImportedSegmentItem> Items { get; init; } = new List<NandImportedSegmentItem>();
        public int ScannedCount { get; init; }
        public int SkippedDuplicates { get; init; }
        public List<string> SkippedDirs { get; init; } = new List<string>();
        public string? FirstJsonPath { get; init; }
        public bool Cancelled { get; init; }
    }

    public interface INandPlanParser
    {
        NandPlanModel ParsePlan(string path, byte[]? bytes = null, string? sha256 = null);
    }

    public interface INandSessionParser
    {
        NandSessionHeader ReadHeader(string path);
        NandSessionData ReadSession(string path);
        string? FindSessionPlanPath(NandSessionHeader header, string? selectedPlanPath, string? planRoot = null);
    }

    public interface INandTimingEngine
    {
        NandTimingResult CalculateTiming(
            NandPlanModel plan,
            IReadOnlyList<NandSegmentInput> segments,
            DateTime now,
            IReadOnlyDictionary<string, double>? estimates = null,
            string? flowCode = null,
            double externalWaitMinutes = 0.0,
            string externalWaitLabel = "计划等待");

        Task<List<NandChainResult>> CalculateChainsAsync(
            IReadOnlyList<NandChainWorkItem> chains,
            DateTime now,
            CancellationToken cancellationToken = default);

        string FormatDuration(double? seconds);
        string FormatTime(DateTime? time, bool includeSeconds = false);
        string GetFlowCode(string text);
        string GetFlowName(string flowCode);
    }

    public interface INandFolderScanner
    {
        Task<NandFolderScanResult> ScanFolderAsync(
            string folderPath,
            IEnumerable<string>? existingPaths,
            string? selectedJsonPath,
            string? planRoot,
            CancellationToken cancellationToken = default);

        Task<NandFolderScanResult> ScanFoldersAsync(
            IReadOnlyList<string> folderPaths,
            IEnumerable<string>? existingPaths,
            string? selectedJsonPath,
            string? planRoot,
            CancellationToken cancellationToken = default);
    }

    #endregion

    #region Binding, Remote Source, and SessionSync Contracts

    internal static class JsonBindingExtensions
    {
        public static string? GetString(Dictionary<string, JsonElement>? ext, string key)
        {
            if (ext == null || !ext.TryGetValue(key, out JsonElement el)) return null;
            return el.ValueKind switch
            {
                JsonValueKind.String => el.GetString(),
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                _ => el.ToString()
            };
        }

        public static bool GetBool(Dictionary<string, JsonElement>? ext, string key)
        {
            if (ext == null || !ext.TryGetValue(key, out JsonElement el)) return false;
            return el.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined => false,
                JsonValueKind.Number => el.TryGetDouble(out double d) && d != 0.0,
                JsonValueKind.String => bool.TryParse(el.GetString(), out bool b) ? b : !string.IsNullOrEmpty(el.GetString()),
                _ => false
            };
        }

        public static double? GetDouble(Dictionary<string, JsonElement>? ext, string key)
        {
            if (ext == null || !ext.TryGetValue(key, out JsonElement el)) return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d)) return d;
            if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double parsed)) return parsed;
            return null;
        }

        public static int? GetInt(Dictionary<string, JsonElement>? ext, string key)
        {
            if (ext == null || !ext.TryGetValue(key, out JsonElement el)) return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int i)) return i;
            if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsed)) return parsed;
            return null;
        }

        public static List<string> GetStringList(Dictionary<string, JsonElement>? ext, string key)
        {
            var result = new List<string>();
            if (ext == null || !ext.TryGetValue(key, out JsonElement el) || el.ValueKind != JsonValueKind.Array) return result;
            foreach (JsonElement item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string? s = item.GetString();
                    if (!string.IsNullOrEmpty(s)) result.Add(s);
                }
                else if (item.ValueKind != JsonValueKind.Null && item.ValueKind != JsonValueKind.Undefined)
                {
                    result.Add(item.ToString());
                }
            }
            return result;
        }

        public static void SetOrRemove(Dictionary<string, JsonElement> ext, string key, object? value)
        {
            if (value == null)
            {
                ext[key] = JsonSerializer.SerializeToElement<string?>(null);
            }
            else
            {
                ext[key] = JsonSerializer.SerializeToElement(value, value.GetType());
            }
        }
    }

    public sealed class NandBindingSegment
    {
        [JsonPropertyName("sessionPath")]
        public string SessionPath { get; set; } = string.Empty;

        [JsonPropertyName("relation")]
        public string Relation { get; set; } = "Continue";

        [JsonPropertyName("json")]
        public string? Json { get; set; }

        public NandBindingSegment Clone() => new NandBindingSegment
        {
            SessionPath = SessionPath,
            Relation = Relation,
            Json = Json
        };
    }

    public sealed class NandBindingData
    {
        private static readonly HashSet<string> TypedPropertyKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "etaKind",
            "die",
            "planHash",
            "firstSessionPath",
            "completionDetectedAt"
        };

        public string? Die { get; set; }
        public string? Script { get; set; }
        public string? PlanPath { get; set; }
        public string? PlanHash { get; set; }
        public string? FirstSessionPath { get; set; }
        public List<NandBindingSegment> Segments { get; set; } = new List<NandBindingSegment>();
        public string? LastEventTime { get; set; }
        public string? Eta { get; set; }
        public string? EtaKind { get; set; }
        public string? ProvisionalEta { get; set; }
        public List<string> UnknownStages { get; set; } = new List<string>();
        public double? KnownSeconds { get; set; }
        public double? ExternalWaitSeconds { get; set; }
        public int? TimingVersion { get; set; }
        public string? Pending { get; set; }
        public string? PendingSession { get; set; }
        public bool PendingConflict { get; set; }
        public string? CompletionDetectedAt { get; set; }

        public static NandBindingData FromModel(TaskBindingModel? model)
        {
            var data = new NandBindingData();
            if (model == null) return data;

            data.Die = model.Die;
            data.PlanHash = model.PlanHash;
            data.FirstSessionPath = model.FirstSessionPath;
            data.EtaKind = model.EtaKind;
            data.CompletionDetectedAt = model.CompletionDetectedAt;

            Dictionary<string, JsonElement>? ext = model.ExtensionData;
            data.Script = JsonBindingExtensions.GetString(ext, "script");
            data.PlanPath = JsonBindingExtensions.GetString(ext, "planPath");
            data.LastEventTime = JsonBindingExtensions.GetString(ext, "lastEventTime");
            data.Eta = JsonBindingExtensions.GetString(ext, "eta");
            data.ProvisionalEta = JsonBindingExtensions.GetString(ext, "provisionalEta");
            data.UnknownStages = JsonBindingExtensions.GetStringList(ext, "unknownStages");
            data.KnownSeconds = JsonBindingExtensions.GetDouble(ext, "knownSeconds");
            data.ExternalWaitSeconds = JsonBindingExtensions.GetDouble(ext, "externalWaitSeconds");
            data.TimingVersion = JsonBindingExtensions.GetInt(ext, "timingVersion");
            data.Pending = JsonBindingExtensions.GetString(ext, "pending");
            data.PendingSession = JsonBindingExtensions.GetString(ext, "pendingSession");
            data.PendingConflict = JsonBindingExtensions.GetBool(ext, "pendingConflict");

            if (ext != null && ext.TryGetValue("segments", out JsonElement segsEl) && segsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in segsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    string? sessionPath = item.TryGetProperty("sessionPath", out JsonElement sp) && sp.ValueKind == JsonValueKind.String ? sp.GetString() : string.Empty;
                    string? relation = item.TryGetProperty("relation", out JsonElement rl) && rl.ValueKind == JsonValueKind.String ? rl.GetString() : "Continue";
                    string? json = item.TryGetProperty("json", out JsonElement js) && js.ValueKind == JsonValueKind.String ? js.GetString() : null;
                    data.Segments.Add(new NandBindingSegment
                    {
                        SessionPath = sessionPath ?? string.Empty,
                        Relation = string.IsNullOrEmpty(relation) ? "Continue" : relation,
                        Json = json
                    });
                }
            }

            return data;
        }

        public void ApplyTo(TaskBindingModel model)
        {
            if (model == null) throw new ArgumentNullException(nameof(model));

            // Keep typed properties solely on the CLR fields; never duplicate them inside ExtensionData.
            model.Die = Die;
            model.PlanHash = PlanHash;
            model.FirstSessionPath = FirstSessionPath;
            model.EtaKind = EtaKind;
            model.CompletionDetectedAt = CompletionDetectedAt;

            Dictionary<string, JsonElement> ext = model.ExtensionData != null
                ? new Dictionary<string, JsonElement>(model.ExtensionData, StringComparer.Ordinal)
                : new Dictionary<string, JsonElement>(StringComparer.Ordinal);

            foreach (string typedKey in TypedPropertyKeys)
            {
                ext.Remove(typedKey);
            }

            JsonBindingExtensions.SetOrRemove(ext, "script", Script);
            JsonBindingExtensions.SetOrRemove(ext, "planPath", PlanPath);
            JsonBindingExtensions.SetOrRemove(ext, "segments", Segments ?? new List<NandBindingSegment>());
            JsonBindingExtensions.SetOrRemove(ext, "lastEventTime", LastEventTime);
            JsonBindingExtensions.SetOrRemove(ext, "eta", Eta);
            JsonBindingExtensions.SetOrRemove(ext, "provisionalEta", ProvisionalEta);
            JsonBindingExtensions.SetOrRemove(ext, "unknownStages", UnknownStages ?? new List<string>());
            JsonBindingExtensions.SetOrRemove(ext, "knownSeconds", KnownSeconds);
            JsonBindingExtensions.SetOrRemove(ext, "externalWaitSeconds", ExternalWaitSeconds);
            JsonBindingExtensions.SetOrRemove(ext, "timingVersion", TimingVersion);
            JsonBindingExtensions.SetOrRemove(ext, "pending", Pending);
            JsonBindingExtensions.SetOrRemove(ext, "pendingSession", PendingSession);
            JsonBindingExtensions.SetOrRemove(ext, "pendingConflict", PendingConflict);

            model.ExtensionData = ext;
        }

        public TaskBindingModel ToModel()
        {
            var model = new TaskBindingModel();
            ApplyTo(model);
            return model;
        }
    }

    public sealed class RemoteSessionSource
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("uncRoot")]
        public string UncRoot { get; set; } = string.Empty;

        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("sameDirJson")]
        public bool SameDirJson { get; set; }

        [JsonPropertyName("user")]
        public string? User { get; set; }

        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }

        public RemoteSessionSource Clone() => new RemoteSessionSource
        {
            Id = Id,
            Name = Name,
            UncRoot = UncRoot,
            Enabled = Enabled,
            SameDirJson = SameDirJson,
            User = User,
            ExtensionData = JsonExtensionHelper.Clone(ExtensionData)
        };

        public static List<RemoteSessionSource> ReadFromSettings(WorkbenchSettingsModel settings)
        {
            var result = new List<RemoteSessionSource>();
            if (settings?.SessionSources == null) return result;
            foreach (JsonElement el in settings.SessionSources)
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                try
                {
                    RemoteSessionSource? item = JsonSerializer.Deserialize<RemoteSessionSource>(el.GetRawText());
                    if (item != null) result.Add(item);
                }
                catch
                {
                    // Skip malformed entries rather than throwing on unrelated settings reads.
                }
            }
            return result;
        }

        public static void WriteToSettings(WorkbenchSettingsModel settings, IEnumerable<RemoteSessionSource> sources)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            var list = new List<JsonElement>();
            if (sources != null)
            {
                foreach (RemoteSessionSource source in sources)
                {
                    if (source == null) continue;
                    list.Add(JsonSerializer.SerializeToElement(source));
                }
            }
            settings.SessionSources = list;
        }
    }

    public sealed class RemoteSourceSyncStatus
    {
        [JsonPropertyName("SourceId")]
        public string SourceId { get; set; } = string.Empty;

        [JsonPropertyName("Name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("Ok")]
        public bool Ok { get; set; }

        [JsonPropertyName("Copied")]
        public int Copied { get; set; }

        [JsonPropertyName("Skipped")]
        public int Skipped { get; set; }

        [JsonPropertyName("ErrorCategory")]
        public string? ErrorCategory { get; set; }

        [JsonPropertyName("ErrorCode")]
        public int ErrorCode { get; set; }

        [JsonPropertyName("Message")]
        public string? Message { get; set; }

        [JsonPropertyName("CheckedAt")]
        public string? CheckedAt { get; set; }

        public RemoteSourceSyncStatus Clone() => new RemoteSourceSyncStatus
        {
            SourceId = SourceId,
            Name = Name,
            Ok = Ok,
            Copied = Copied,
            Skipped = Skipped,
            ErrorCategory = ErrorCategory,
            ErrorCode = ErrorCode,
            Message = Message,
            CheckedAt = CheckedAt
        };

        public static Dictionary<string, RemoteSourceSyncStatus> ReadFromSettings(WorkbenchSettingsModel settings)
        {
            var result = new Dictionary<string, RemoteSourceSyncStatus>(StringComparer.Ordinal);
            if (settings?.SyncSourceStatus == null) return result;
            foreach (KeyValuePair<string, JsonElement> kvp in settings.SyncSourceStatus)
            {
                if (kvp.Value.ValueKind != JsonValueKind.Object) continue;
                try
                {
                    RemoteSourceSyncStatus? item = JsonSerializer.Deserialize<RemoteSourceSyncStatus>(kvp.Value.GetRawText());
                    if (item != null) result[kvp.Key] = item;
                }
                catch
                {
                    // Skip malformed entries.
                }
            }
            return result;
        }

        public static void WriteToSettings(WorkbenchSettingsModel settings, IDictionary<string, RemoteSourceSyncStatus> statuses)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (statuses != null)
            {
                foreach (KeyValuePair<string, RemoteSourceSyncStatus> kvp in statuses)
                {
                    if (kvp.Value == null) continue;
                    dict[kvp.Key] = JsonSerializer.SerializeToElement(kvp.Value);
                }
            }
            settings.SyncSourceStatus = dict;
        }
    }

    public sealed class RemoteErrorInfo
    {
        public string Category { get; init; } = "Unknown";
        public int Code { get; init; }
        public string Message { get; init; } = "未知错误";
    }

    public sealed class RemoteProbeResult
    {
        public bool Ok { get; init; }
        public string? Category { get; init; }
        public int Code { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    public enum RemoteCredentialAction
    {
        CurrentIdentity = 0,
        ReuseSaved = 1,
        Write = 2
    }

    public sealed class RemoteCredentialResult
    {
        public bool Ok { get; init; }
        public int Code { get; init; }
        public string Message { get; init; } = string.Empty;
        public string Output { get; init; } = string.Empty;
    }

    public sealed class RemoteFileCopyResult
    {
        public bool Ok { get; init; }
        public long Length { get; init; }
        public DateTime LastWriteTimeUtc { get; init; }
    }

    public sealed class RemoteMirrorResult
    {
        public bool Ok { get; init; } = true;
        public string CheckedAt { get; init; } = string.Empty;
        public List<RemoteSourceSyncStatus> SourceResults { get; init; } = new List<RemoteSourceSyncStatus>();
        public List<string> Notes { get; init; } = new List<string>();
        public int Copied { get; init; }
        public int Skipped { get; init; }
    }

    public sealed class SyncHeaderCacheEntry
    {
        [JsonPropertyName("Signature")]
        public string Signature { get; set; } = string.Empty;

        [JsonPropertyName("Die")]
        public string Die { get; set; } = string.Empty;

        [JsonPropertyName("Leaf")]
        public string Leaf { get; set; } = string.Empty;

        [JsonPropertyName("FirstEventTime")]
        public DateTime? FirstEventTime { get; set; }

        public SyncHeaderCacheEntry Clone() => new SyncHeaderCacheEntry
        {
            Signature = Signature,
            Die = Die,
            Leaf = Leaf,
            FirstEventTime = FirstEventTime
        };
    }

    public sealed class SyncCacheData
    {
        public int Version { get; set; } = 3;
        public string Scope { get; set; } = string.Empty;
        public string RootsDomain { get; set; } = string.Empty;
        public string BindingDomain { get; set; } = string.Empty;
        public Dictionary<string, string> Analyzed { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public Dictionary<string, SyncHeaderCacheEntry> Headers { get; set; } = new Dictionary<string, SyncHeaderCacheEntry>(StringComparer.Ordinal);

        public SyncCacheData Clone()
        {
            var analyzedCopy = new Dictionary<string, string>(Analyzed.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kvp in Analyzed) analyzedCopy[kvp.Key] = kvp.Value;

            var headersCopy = new Dictionary<string, SyncHeaderCacheEntry>(Headers.Count, StringComparer.Ordinal);
            foreach (KeyValuePair<string, SyncHeaderCacheEntry> kvp in Headers) headersCopy[kvp.Key] = kvp.Value.Clone();

            return new SyncCacheData
            {
                Version = Version,
                Scope = Scope,
                RootsDomain = RootsDomain,
                BindingDomain = BindingDomain,
                Analyzed = analyzedCopy,
                Headers = headersCopy
            };
        }
    }

    public sealed class SyncContinuationCheckResult
    {
        public bool Ok { get; init; }
        public string Reason { get; init; } = string.Empty;
        public NandPlanModel? Plan { get; init; }
        public NandTimingResult? Timing { get; init; }
    }

    public sealed class SyncTaskUpdate
    {
        public string? Due { get; init; }
        public string? LastEventTime { get; init; }
        public string? Eta { get; init; }
        public string? LastAutoUpdate { get; init; }
        public int? TimingVersion { get; init; }
        public string? EtaKind { get; init; }
        public string? ProvisionalEta { get; init; }
        public List<string> UnknownStages { get; init; } = new List<string>();
        public double? KnownSeconds { get; init; }
        public double? ExternalWaitSeconds { get; init; }
    }

    public sealed class SyncPendingUpdate
    {
        public string? Pending { get; init; }
        public string? PendingSession { get; init; }
        public bool PendingConflict { get; init; }
        public List<NandBindingSegment>? Segments { get; init; }
    }

    public sealed class SyncCompletedEvent
    {
        public string TaskId { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public string LastEventTime { get; init; } = string.Empty;
    }

    public sealed class SyncCandidateEvent
    {
        public string TaskId { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public string Die { get; init; } = string.Empty;
        public string Reason { get; init; } = string.Empty;
    }

    public sealed class SyncAutoMergedEvent
    {
        public string TaskId { get; init; } = string.Empty;
        public string Path { get; init; } = string.Empty;
        public string Die { get; init; } = string.Empty;
    }

    public sealed class SyncRoundResult
    {
        public bool Ok { get; init; } = true;
        public string? Message { get; init; }
        public string CheckedAt { get; init; } = string.Empty;
        public int Scanned { get; init; }
        public int Changed { get; init; }
        public List<string> Updated { get; init; } = new List<string>();
        public List<string> Notes { get; init; } = new List<string>();
        public List<SyncCandidateEvent> Candidates { get; init; } = new List<SyncCandidateEvent>();
        public List<SyncCompletedEvent> Completed { get; init; } = new List<SyncCompletedEvent>();
        public List<SyncAutoMergedEvent> AutoMerged { get; init; } = new List<SyncAutoMergedEvent>();
        public List<RemoteSourceSyncStatus> SourceResults { get; init; } = new List<RemoteSourceSyncStatus>();
        public Dictionary<string, SyncTaskUpdate> TaskUpdates { get; init; } = new Dictionary<string, SyncTaskUpdate>(StringComparer.Ordinal);
        public Dictionary<string, SyncPendingUpdate> Pending { get; init; } = new Dictionary<string, SyncPendingUpdate>(StringComparer.Ordinal);
        public List<string> Roots { get; init; } = new List<string>();
        public string StateDir { get; init; } = string.Empty;
        public string SourceFingerprint { get; init; } = string.Empty;
        public long Generation { get; init; }
        public SyncCacheData? UpdatedCache { get; init; }
        public string? Error { get; init; }
    }

    public sealed class SyncApplyResult
    {
        public bool IgnoredStale { get; init; }
        public bool SaveFailed { get; init; }
        public bool TaskStateChanged { get; init; }
        public bool SourceStatusChanged { get; init; }
        public int UpdatedTaskCount { get; init; }
        public string? ErrorMessage { get; init; }
        public List<ReminderNotificationItem> CompletionNotifications { get; init; } = new List<ReminderNotificationItem>();
    }

    public interface IRemoteSourceService
    {
        RemoteErrorInfo GetRemoteErrorInfo(Exception exception);
        bool TestTcpPort(string hostName, int port, int timeoutMs = 500);
        RemoteProbeResult TestSource(RemoteSessionSource source);
        RemoteCredentialAction GetCredentialAction(string? user, string? password, bool allowEmptyPassword = false);
        string[] GetCmdkeyArguments(string target, string user);
        RemoteCredentialResult SetCredential(string target, string user, string password = "");
        void ClearSession(string hostName);
        string GetRelativePath(string root, string fullPath);
        string GetHostName(string? uncRoot);
        string GetMirrorFolderName(RemoteSessionSource source);
        void MoveLegacyMirrorFolder(string mirrorRoot, string sourceId, string targetFolder);
        string GetSessionTestComputer(string? path, WorkbenchStateModel state);
        RemoteFileCopyResult CopyFileAtomic(string sourcePath, string destinationPath, byte[]? buffer = null);
        RemoteFileCopyResult CopyFileWithRetry(string sourcePath, string destinationPath, int retries = 2, byte[]? buffer = null);
        RemoteMirrorResult RunMirror(string? root, WorkbenchStateModel state, DateTimeOffset now);
        string BuildRdpFileContent(string hostAddress, string driveLetter);
        string GetRdpTargetPath(string logRoot, string hostAddress, string driveLetter = "");
        string GetRdpRegisterCommand(string scriptPathOnTester, string sourceDirOnTester, string targetUncOnTester, int intervalSeconds = 60, int maxDepth = 3, int recentDays = 14);
        string GetRdpOnceCommand(string scriptPathOnTester, string sourceDirOnTester, string targetUncOnTester, int maxDepth = 3, int recentDays = 14);
        string GetFileSignature(string path, bool probeOpenHandle = false);
        string GetPathKey(string? path);
    }

    public interface ISessionSyncService
    {
        string ComputeInputFingerprint(WorkbenchStateModel state, IReadOnlyList<string> roots, string? stateDir = null);
        SyncCacheData? LoadSyncCache(string dir);
        bool SaveSyncCache(string dir, SyncCacheData? cache, string scope = "");
        SyncContinuationCheckResult CheckContinuationCandidate(
            TaskModel task,
            NandSessionData session,
            DateTimeOffset now,
            IDictionary<string, NandPlanModel>? planCache = null,
            IDictionary<string, NandSessionData>? parsedSessions = null);

        Task<SyncRoundResult> RunSyncRoundAsync(
            IReadOnlyList<string> roots,
            string stateDir,
            WorkbenchStateModel stateSnapshot,
            SyncCacheData cacheSnapshot,
            DateTimeOffset now,
            string sourceFingerprint,
            long generation,
            CancellationToken cancellationToken = default);

        SyncApplyResult ApplySyncRound(
            ITaskStateCoordinator coordinator,
            SyncRoundResult round,
            IReadOnlyList<string> currentRoots,
            string currentStateDir,
            string currentFingerprint,
            long currentGeneration,
            ref SyncCacheData activeCache,
            ref string? activeCacheScope,
            ref DateTimeOffset lastSyncSaveUtc);
    }

    #endregion
}
