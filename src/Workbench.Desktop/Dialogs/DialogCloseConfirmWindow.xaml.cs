using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Dialogs
{
    public enum DialogCloseChoice
    {
        Cancel = 0,
        MinimizeToTray = 1,
        Exit = 2
    }

    public partial class DialogCloseConfirmWindow : Window
    {
        private bool _trayAvailable = true;

        public DialogCloseConfirmWindow()
        {
            InitializeComponent();
            ThemeResources.Attach(this);
            RegisterName("DialogPanel", CloseConfirmDialogPanel);

            CloseConfirmCancel.Click += (_, _) => ChooseCancel();
            CloseConfirmExit.Click += (_, _) => ChooseExit();
            CloseConfirmTray.Click += (_, _) => ChooseMinimizeToTray();
            CloseConfirmHeading.MouseLeftButtonDown += (_, e) =>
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
                    ChooseCancel();
                    e.Handled = true;
                }
            };
        }

        public Border DialogPanel => CloseConfirmDialogPanel;
        public DialogCloseChoice Choice { get; private set; } = DialogCloseChoice.Cancel;
        public bool Confirmed { get; private set; }
        public bool DialogResultValue { get; private set; }

        public bool RememberChoice
        {
            get => CloseConfirmDontAsk.IsChecked == true;
            set => CloseConfirmDontAsk.IsChecked = value;
        }

        public bool DontAsk
        {
            get => RememberChoice;
            set => RememberChoice = value;
        }

        public string ChoiceName => Choice switch
        {
            DialogCloseChoice.Exit => "Exit",
            DialogCloseChoice.MinimizeToTray => "Tray",
            _ => "Cancel"
        };

        public bool TrayAvailable
        {
            get => _trayAvailable;
            set
            {
                _trayAvailable = value;
                CloseConfirmTray.IsEnabled = value;
                CloseConfirmTray.ToolTip = value ? null : "系统托盘不可用，请选择退出应用。";
            }
        }

        public void ChooseMinimizeToTray()
        {
            if (!_trayAvailable)
            {
                Choice = DialogCloseChoice.Exit;
            }
            else
            {
                Choice = DialogCloseChoice.MinimizeToTray;
            }

            Confirmed = true;
            CompleteDialog(true);
        }

        public void ChooseExit()
        {
            Choice = DialogCloseChoice.Exit;
            Confirmed = true;
            CompleteDialog(true);
        }

        public void ChooseCancel()
        {
            Choice = DialogCloseChoice.Cancel;
            Confirmed = false;
            CompleteDialog(false);
        }

        public DialogCloseChoice ShowModal(Window? owner = null)
        {
            if (owner != null && !ReferenceEquals(owner, this))
            {
                Owner = owner;
                WindowStartupLocation = WindowStartupLocation.CenterOwner;
            }
            else
            {
                Owner = null;
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }

            ShowDialog();
            return Choice;
        }

        private void CompleteDialog(bool value)
        {
            DialogResultValue = value;
            Tag = new DialogCloseDecision(Choice, RememberChoice);
            bool closedByDialogResult = false;
            try
            {
                DialogResult = value;
                closedByDialogResult = true;
            }
            catch (InvalidOperationException)
            {
            }

            if (!closedByDialogResult)
            {
                try { Close(); } catch (InvalidOperationException) { }
            }
        }

        public sealed record DialogCloseDecision(DialogCloseChoice Choice, bool RememberChoice);
    }
}
