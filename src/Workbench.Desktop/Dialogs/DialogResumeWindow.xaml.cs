using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Dialogs
{
    public sealed class NandResumeDialogResult
    {
        public string SessionPath { get; init; } = string.Empty;
        public string? Json { get; init; }
        public string Relation { get; init; } = "Continue";
        public string? JsonPath => Json;
    }

    public partial class DialogResumeWindow : Window
    {
        private readonly INandSessionParser? _sessionParser;
        private readonly string? _selectedPlanPath;
        private readonly string? _planRoot;

        public DialogResumeWindow()
            : this(null, null, null)
        {
        }

        public DialogResumeWindow(INandSessionParser? sessionParser, string? selectedPlanPath = null, string? planRoot = null)
        {
            _sessionParser = sessionParser;
            _selectedPlanPath = selectedPlanPath;
            _planRoot = planRoot;

            EnsureAppResources();
            InitializeComponent();
            ThemeResources.Attach(this);

            ResumeRelation.SelectedIndex = 0;
            ResumeSessionBrowse.Click += OnBrowseSessionClick;
            ResumeJsonBrowse.Click += OnBrowseJsonClick;
            ResumeOk.Click += (_, _) => TryConfirm();
            ResumeCancel.Click += (_, _) => ChooseCancel();
            ResumeHeading.MouseLeftButtonDown += (_, e) =>
            {
                if (e.LeftButton == MouseButtonState.Pressed)
                {
                    try { DragMove(); } catch (InvalidOperationException) { }
                }
            };
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    ChooseCancel();
                }
            };
            Loaded += (_, _) =>
            {
                try { ThemeResources.Attach(this); } catch (InvalidOperationException) { }
            };
        }

        public NandResumeDialogResult? Result { get; private set; }
        public bool Confirmed { get; private set; }
        public bool DialogResultValue { get; private set; }
        public Border DialogPanel => ResumeDialogPanel;
        public Func<string?>? PickSessionFileCallback { get; set; }
        public Func<string?>? PickJsonFileCallback { get; set; }
        public Func<string, bool>? FileExistsOverride { get; set; }

        public string SessionPath
        {
            get => ResumeSessionText.Text ?? string.Empty;
            set => ResumeSessionText.Text = value ?? string.Empty;
        }

        public string JsonPath
        {
            get => ResumeJsonText.Text ?? string.Empty;
            set => ResumeJsonText.Text = value ?? string.Empty;
        }

        public string Relation
        {
            get => ResumeRelation.SelectedIndex == 1 ? "NewSegment" : "Continue";
            set => ResumeRelation.SelectedIndex = string.Equals(value, "NewSegment", StringComparison.Ordinal) ? 1 : 0;
        }

        public string ErrorText => ResumeError.Text ?? string.Empty;

        public void ApplyTheme(WorkbenchTheme theme)
        {
            ThemeResources.SwapThemeSlot(Resources, theme);
        }

        public NandResumeDialogResult? ShowModal(Window? owner = null)
        {
            if (owner != null && !ReferenceEquals(owner, this))
            {
                Owner = owner;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            ResumeOk.IsDefault = true;
            ResumeCancel.IsCancel = false;
            ShowDialog();
            return DialogResultValue && Result != null ? Result : null;
        }

        public void SetSessionPath(string? path, bool autoFindJson = true)
        {
            SessionPath = path ?? string.Empty;
            if (autoFindJson && !string.IsNullOrWhiteSpace(SessionPath))
            {
                TryAutoFindJson();
            }
        }

        public bool TryConfirm()
        {
            try
            {
                string sess = SessionPath.Trim();
                Func<string, bool> exists = FileExistsOverride ?? File.Exists;
                if (sess.Length == 0 || !exists(sess))
                {
                    throw new InvalidOperationException("请选择存在的 session 文件。");
                }

                bool isSeg = Relation == "NewSegment";
                string json = JsonPath.Trim();
                if (!exists(json))
                {
                    string? found = FindPlanPath(sess);
                    json = found ?? string.Empty;
                    ResumeJsonText.Text = json;
                }
                if (isSeg && (json.Length == 0 || !exists(json)))
                {
                    throw new InvalidOperationException("新脚本段需要选择存在的 JSON。");
                }

                ResumeError.Text = string.Empty;
                Result = new NandResumeDialogResult
                {
                    SessionPath = sess,
                    Json = json.Length > 0 ? json : null,
                    Relation = isSeg ? "NewSegment" : "Continue"
                };
                Tag = Result;
                Confirmed = true;
                FinishDialog(true);
                return true;
            }
            catch (Exception ex)
            {
                ResumeError.Text = ex.Message;
                return false;
            }
        }

        public void ChooseCancel()
        {
            Confirmed = false;
            FinishDialog(false);
        }

        private void TryAutoFindJson()
        {
            try
            {
                string? found = FindPlanPath(SessionPath.Trim());
                ResumeJsonText.Text = found ?? string.Empty;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidOperationException || ex is System.Xml.XmlException || ex is ArgumentException)
            {
            }
        }

        private string? FindPlanPath(string sessionPath)
        {
            if (_sessionParser == null) return null;
            NandSessionHeader header = _sessionParser.ReadHeader(sessionPath);
            return _sessionParser.FindSessionPlanPath(header, _selectedPlanPath, _planRoot);
        }

        private void OnBrowseSessionClick(object sender, RoutedEventArgs e)
        {
            string? picked = PickSessionFileCallback != null
                ? PickSessionFileCallback()
                : PickSessionFileDefault();
            if (!string.IsNullOrWhiteSpace(picked)) SetSessionPath(picked, autoFindJson: true);
        }

        private void OnBrowseJsonClick(object sender, RoutedEventArgs e)
        {
            string? picked = PickJsonFileCallback != null
                ? PickJsonFileCallback()
                : PickJsonFileDefault();
            if (!string.IsNullOrWhiteSpace(picked)) JsonPath = picked;
        }

        private string? PickSessionFileDefault()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择 session 文件",
                Filter = "session 日志|session*.dat|所有文件|*.*",
                Multiselect = false
            };
            return dlg.ShowDialog(this) == true ? dlg.FileName : null;
        }

        private string? PickJsonFileDefault()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "选择测试 JSON",
                Filter = "测试 JSON|*.json|所有文件|*.*",
                Multiselect = false
            };
            return dlg.ShowDialog(this) == true ? dlg.FileName : null;
        }

        private void FinishDialog(bool value)
        {
            DialogResultValue = value;
            try { DialogResult = value; } catch (InvalidOperationException) { }
            try { Close(); } catch (InvalidOperationException) { }
        }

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
