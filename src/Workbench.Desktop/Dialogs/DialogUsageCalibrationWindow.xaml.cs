using System;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Dialogs
{
    public partial class DialogUsageCalibrationWindow : Window
    {
        private static readonly Regex DateLikePrefixRegex = new Regex(
            @"^\d{4}[-/.年]\d{1,2}|^\d{1,2}[-/]\d{1,2}",
            RegexOptions.CultureInvariant | RegexOptions.Compiled);

        public DialogUsageCalibrationWindow()
            : this(null)
        {
        }

        public DialogUsageCalibrationWindow(TraeQuotaSnapshot? existing)
        {
            EnsureAppResources();
            InitializeComponent();
            ThemeResources.Attach(this);

            Unit.Text = existing?.Unit ?? string.Empty;
            Total.Text = existing?.Total ?? string.Empty;
            Used.Text = existing?.Used ?? string.Empty;
            PeriodStart.Text = existing?.PeriodStart ?? string.Empty;
            PeriodEnd.Text = existing?.PeriodEnd ?? string.Empty;
            ResetText.Text = existing?.ResetText ?? string.Empty;

            Save.Click += (_, _) => TryConfirm();
            Cancel.Click += (_, _) => ChooseCancel();
            CalibrationHeading.MouseLeftButtonDown += (_, e) =>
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

        public TraeQuotaSnapshot? Result { get; private set; }
        public bool Confirmed { get; private set; }
        public bool DialogResultValue { get; private set; }
        public Border DialogPanel => CalibrationDialogPanel;
        public Border CalibrationPanel => CalibrationDialogPanel;
        public Button CalibrationOk => Save;
        public Button CalibrationCancel => Cancel;
        public TextBox UnitInput => Unit;
        public TextBox TotalInput => Total;
        public TextBox UsedInput => Used;
        public TextBox PeriodStartInput => PeriodStart;
        public TextBox PeriodEndInput => PeriodEnd;
        public TextBox ResetTextInput => ResetText;

        public string UnitText { get => Unit.Text ?? string.Empty; set => Unit.Text = value ?? string.Empty; }
        public string TotalText { get => Total.Text ?? string.Empty; set => Total.Text = value ?? string.Empty; }
        public string UsedText { get => Used.Text ?? string.Empty; set => Used.Text = value ?? string.Empty; }
        public string PeriodStartText { get => PeriodStart.Text ?? string.Empty; set => PeriodStart.Text = value ?? string.Empty; }
        public string PeriodEndText { get => PeriodEnd.Text ?? string.Empty; set => PeriodEnd.Text = value ?? string.Empty; }
        public string ResetTextValue { get => ResetText.Text ?? string.Empty; set => ResetText.Text = value ?? string.Empty; }
        public string ResetDateText { get => ResetText.Text ?? string.Empty; set => ResetText.Text = value ?? string.Empty; }
        public string ResetDate { get => ResetText.Text ?? string.Empty; set => ResetText.Text = value ?? string.Empty; }
        public string ErrorText => CalibrationError.Text ?? string.Empty;

        public void ApplyTheme(WorkbenchTheme theme)
        {
            ThemeResources.SwapThemeSlot(Resources, theme);
        }

        public TraeQuotaSnapshot? ShowModal(Window? owner = null)
        {
            if (owner != null && !ReferenceEquals(owner, this))
            {
                Owner = owner;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            Save.IsDefault = true;
            Cancel.IsCancel = false;
            ShowDialog();
            return DialogResultValue && Confirmed ? Result : null;
        }

        public bool TryConfirm()
        {
            string unit = Unit.Text.Trim();
            if (unit.Length == 0 ||
                !TryParseDecimal(Total.Text, out decimal total) || !TryParseDecimal(Used.Text, out decimal used) ||
                total < 0m || used < 0m || used > total)
            {
                CalibrationError.Text = "请填写额度单位。总量和已用额度须为非负数字，且已用不能超过总量。";
                return false;
            }

            string periodStart = (PeriodStart.Text ?? string.Empty).Trim();
            string periodEnd = (PeriodEnd.Text ?? string.Empty).Trim();
            bool hasStart = TryParseDate(periodStart, out DateTimeOffset startDate);
            bool hasEnd = TryParseDate(periodEnd, out DateTimeOffset endDate);
            if ((periodStart.Length > 0 && !hasStart) || (periodEnd.Length > 0 && !hasEnd))
            {
                CalibrationError.Text = "周期日期格式无效，请使用可识别的日期（如 2026-12-01）或 ISO 时间格式。";
                return false;
            }

            if (hasStart && hasEnd && startDate > endDate)
            {
                CalibrationError.Text = "周期开始日期不能晚于周期结束日期。";
                return false;
            }

            string resetText = (ResetText.Text ?? string.Empty).Trim();
            if (!IsValidResetText(resetText))
            {
                CalibrationError.Text = "重置日期格式无效，请填写可识别的日期或文字说明（如 月底重置）。";
                return false;
            }

            CalibrationError.Text = string.Empty;
            Result = new TraeQuotaSnapshot
            {
                CapturedUtc = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                Unit = unit,
                Total = total.ToString("0.############################", CultureInfo.InvariantCulture),
                Used = used.ToString("0.############################", CultureInfo.InvariantCulture),
                PeriodStart = periodStart,
                PeriodEnd = periodEnd,
                ResetText = resetText,
                Source = "manual"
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

        private static bool TryParseDecimal(string? text, out decimal value)
        {
            text = (text ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                value = 0m;
                return false;
            }
            return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value) ||
                   decimal.TryParse(text, NumberStyles.Number, CultureInfo.CurrentCulture, out value);
        }

        private static bool TryParseDate(string text, out DateTimeOffset value)
        {
            if (text.Length == 0)
            {
                value = default;
                return false;
            }
            return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out value) ||
                   DateTimeOffset.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out value);
        }

        private static bool IsValidResetText(string resetText)
        {
            if (resetText.Length == 0 || TryParseDate(resetText, out _))
            {
                return true;
            }

            for (int i = 0; i < resetText.Length; i++)
            {
                if (!char.IsWhiteSpace(resetText[i])) continue;
                string prefix = resetText.Substring(0, i);
                if (prefix.Length > 0 && TryParseDate(prefix, out _)) return true;
                break;
            }

            if (resetText.EndsWith("重置", StringComparison.Ordinal))
            {
                string head = resetText.Substring(0, resetText.Length - 2).Trim();
                if (head.Length > 0 && TryParseDate(head, out _)) return true;
            }

            if (!char.IsDigit(resetText[0]))
            {
                return true;
            }

            if (DateLikePrefixRegex.IsMatch(resetText))
            {
                int end = 0;
                while (end < resetText.Length && !char.IsWhiteSpace(resetText[end])) end++;
                string token = resetText.Substring(0, end);
                if (token.EndsWith("重置", StringComparison.Ordinal))
                    token = token.Substring(0, token.Length - 2);
                return TryParseDate(token, out _);
            }

            return true;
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
