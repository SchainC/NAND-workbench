using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Dialogs
{
    public sealed class NandEtaDialogResult
    {
        public string Title { get; init; } = string.Empty;
        public bool AutoSync { get; init; } = true;
        public string Notes { get; init; } = string.Empty;
    }

    public partial class DialogEtaWindow : Window
    {
        public DialogEtaWindow()
            : this(null, null)
        {
        }

        public DialogEtaWindow(NandTimingResult? timing, string? defaultTitle = null, INandTimingEngine? timingEngine = null)
        {
            Timing = timing;
            EnsureAppResources();
            InitializeComponent();
            ThemeResources.Attach(this);

            EtaTitleInput.Text = defaultTitle ?? string.Empty;
            EtaInfo.Text = BuildInfoText(timing, timingEngine);
            EtaAutoSync.IsChecked = true;

            EtaOk.Click += (_, _) => TryConfirm();
            EtaCancel.Click += (_, _) => ChooseCancel();
            EtaHeading.MouseLeftButtonDown += (_, e) =>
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

        public NandTimingResult? Timing { get; }
        public NandEtaDialogResult? Result { get; private set; }
        public bool Confirmed { get; private set; }
        public bool DialogResultValue { get; private set; }
        public Border DialogPanel => EtaDialogPanel;

        public string TitleText
        {
            get => EtaTitleInput.Text ?? string.Empty;
            set => EtaTitleInput.Text = value ?? string.Empty;
        }

        public string Notes
        {
            get => EtaNotesInput.Text ?? string.Empty;
            set => EtaNotesInput.Text = value ?? string.Empty;
        }

        public bool AutoSync
        {
            get => EtaAutoSync.IsChecked == true;
            set => EtaAutoSync.IsChecked = value;
        }

        public string InfoText => EtaInfo.Text ?? string.Empty;
        public string ErrorText => EtaError.Text ?? string.Empty;

        public static bool IsProvisional(NandTimingResult? timing) =>
            timing != null && string.Equals(timing.Status, "Partial", StringComparison.Ordinal) && timing.ProvisionalEta.HasValue;

        public void ApplyTheme(WorkbenchTheme theme)
        {
            ThemeResources.SwapThemeSlot(Resources, theme);
        }

        public NandEtaDialogResult? ShowModal(Window? owner = null)
        {
            if (owner != null && !ReferenceEquals(owner, this))
            {
                Owner = owner;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            EtaOk.IsDefault = true;
            EtaCancel.IsCancel = false;
            ShowDialog();
            return DialogResultValue && Result != null ? Result : null;
        }

        public bool TryConfirm()
        {
            string title = (EtaTitleInput.Text ?? string.Empty).Trim();
            if (title.Length == 0)
            {
                EtaError.Text = "请填写标题。";
                return false;
            }

            EtaError.Text = string.Empty;
            Result = new NandEtaDialogResult
            {
                Title = title,
                AutoSync = EtaAutoSync.IsChecked == true,
                Notes = EtaNotesInput.Text ?? string.Empty
            };
            Tag = Result;
            Confirmed = true;
            FinishDialog(true);
            return true;
        }

        public void ChooseCancel()
        {
            Confirmed = false;
            FinishDialog(false);
        }

        private static string BuildInfoText(NandTimingResult? timing, INandTimingEngine? engine)
        {
            if (timing == null) return string.Empty;
            string checkpoint = FormatTime(timing.LastEventTime, engine);
            if (IsProvisional(timing))
            {
                return "缺少未知阶段：" + string.Join("、", timing.Unknown) +
                       "\r\n暂不写入截止时间，数据补齐后自动写入并计入统计" +
                       "\r\n最近检查点：" + checkpoint;
            }
            return "截止：" + FormatTime(timing.Eta, engine) + "    最近检查点：" + checkpoint;
        }

        private static string FormatTime(DateTime? value, INandTimingEngine? engine)
        {
            if (!value.HasValue) return "—";
            if (engine != null)
            {
                try { return engine.FormatTime(value.Value, includeSeconds: true); } catch (InvalidOperationException) { }
            }
            DateTime local = value.Value.Kind == DateTimeKind.Utc ? value.Value.ToLocalTime() : value.Value;
            return local.ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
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
