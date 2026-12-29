using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Workbench.UsedBlocks
{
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

        public string DiesDisplay { get { return string.IsNullOrEmpty(_dies) ? "未设置" : _dies; } }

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
