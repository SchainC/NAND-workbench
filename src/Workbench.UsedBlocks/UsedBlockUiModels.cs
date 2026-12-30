using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.RegularExpressions;

namespace Workbench.UsedBlocks
{
    public sealed class UsedBlockDataRow : INotifyPropertyChanged
    {
        private int _index;
        private string _dieText;
        private string _ceSummary;
        private string _state;

        public string Id { get; private set; }
        public string Kind { get; private set; }
        public string Path { get; private set; }
        public string ScanPath { get; private set; }
        public long? FallbackDie { get; private set; }
        public string InitialDieText { get; private set; }

        public string DisplayName { get { return Kind == "session" ? System.IO.Path.GetFileName(Path) : ShortDirName(ScanPath); } }

        public int Index
        {
            get { return _index; }
            set { if (_index != value) { _index = value; Raise("Index"); } }
        }

        public string DieText
        {
            get { return _dieText; }
            set { if (_dieText != value) { _dieText = value; Raise("DieText"); } }
        }

        public string CeSummary
        {
            get { return _ceSummary; }
            set { if (_ceSummary != value) { _ceSummary = value; Raise("CeSummary"); } }
        }

        public string State
        {
            get { return _state; }
            set { if (_state != value) { _state = value; Raise("State"); } }
        }

        public string Detail { get { return Path + "（扫描目录：" + ScanPath + "）"; } }

        public UsedBlockDataRow(string id, string kind, string path, string scanPath, long? fallbackDie, string initialDie)
        {
            Id = id;
            Kind = kind;
            Path = path ?? string.Empty;
            ScanPath = scanPath ?? string.Empty;
            FallbackDie = fallbackDie;
            InitialDieText = string.IsNullOrEmpty(initialDie) ? "自动" : initialDie;
            _dieText = InitialDieText;
            _ceSummary = "—";
            _state = "待解析";
        }

        private static string ShortDirName(string dir)
        {
            string trimmed = dir.TrimEnd('\\', '/');
            int i = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
            return i >= 0 && i + 1 < trimmed.Length ? trimmed.Substring(i + 1) : trimmed;
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void Raise(string name)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null) { handler(this, new PropertyChangedEventArgs(name)); }
        }
    }

    public sealed class UsedBlockJobRow : INotifyPropertyChanged
    {
        private string _dies;
        private string _state;
        private int _index;

        public string Id { get; private set; }
        public string Path { get; private set; }
        public string FileName { get { return System.IO.Path.GetFileName(Path); } }

        public int Index
        {
            get { return _index; }
            set { if (_index != value) { _index = value; Raise("Index"); } }
        }

        public string Dies
        {
            get { return _dies; }
            set
            {
                string next = value ?? string.Empty;
                if (_dies != next)
                {
                    _dies = next;
                    Raise("Dies");
                    Raise("DiesDisplay");
                }
            }
        }

        public string DiesDisplay { get { return string.IsNullOrEmpty(_dies) ? "双击填写" : _dies; } }

        public string State
        {
            get { return _state; }
            set { if (_state != value) { _state = value; Raise("State"); } }
        }

        public UsedBlockJobRow(string id, string path)
        {
            Id = id;
            Path = path ?? string.Empty;
            _dies = string.Empty;
            _state = "待解析";
        }

        public event PropertyChangedEventHandler PropertyChanged;

        private void Raise(string name)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler != null) { handler(this, new PropertyChangedEventArgs(name)); }
        }
    }

    public sealed class UsedBlockCaseRow
    {
        public string SourceScript { get; set; }
        public string CaseName { get; set; }
        public string Dies { get; set; }
        public string CeText { get; set; }
        public int BlockCount { get; set; }
        public string Blocks { get; set; }
    }

    public static class UsedBlockUiBuilder
    {
        private static readonly Regex DieInFileRegex = new Regex("Die[_\\s-]*([0-9]+)(?![0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex DieDirRegex = new Regex("^Die_([0-9]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static string GuessJsonDies(string path)
        {
            if (string.IsNullOrEmpty(path)) { return string.Empty; }
            string fileName = System.IO.Path.GetFileNameWithoutExtension(path);
            Match m = DieInFileRegex.Match(fileName ?? string.Empty);
            if (m.Success) { return m.Groups[1].Value; }
            string dir = System.IO.Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(dir))
            {
                string name = new System.IO.DirectoryInfo(dir).Name;
                Match dm = DieDirRegex.Match(name);
                if (dm.Success) { return dm.Groups[1].Value; }
                string parent = System.IO.Path.GetDirectoryName(dir);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) { break; }
                dir = parent;
            }
            return string.Empty;
        }

        public static List<UsedBlockCaseRow> BuildCaseRows(UsedBlockPlan plan)
        {
            return BuildCaseRows(plan, System.Threading.CancellationToken.None);
        }

        internal static List<UsedBlockCaseRow> BuildCaseRows(UsedBlockPlan plan, System.Threading.CancellationToken ct)
        {
            List<UsedBlockCaseRow> rows = new List<UsedBlockCaseRow>();
            if (plan == null || plan.Jobs == null) { return rows; }
            for (int i = 0; i < plan.Jobs.Count; i++)
            {
                UsedBlockScriptJob job = plan.Jobs[i];
                string source = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + ". " + job.Label;
                string dies = UblCommon.Compact(job.Dies);
                foreach (UsedBlockCase item in job.Script.Cases)
                {
                    ct.ThrowIfCancellationRequested();
                    List<string> ces = new List<string>();
                    foreach (long ce in item.Ces) { ces.Add("CE" + ce.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
                    rows.Add(new UsedBlockCaseRow
                    {
                        SourceScript = source,
                        CaseName = item.Name,
                        Dies = dies,
                        CeText = string.Join(", ", ces.ToArray()),
                        BlockCount = item.Blocks.Count,
                        Blocks = UblCommon.Compact(item.Blocks)
                    });
                }
            }
            return rows;
        }
    }
}
