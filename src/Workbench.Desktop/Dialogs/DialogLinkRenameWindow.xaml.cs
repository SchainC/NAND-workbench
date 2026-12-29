using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Dialogs
{
    public partial class DialogLinkRenameWindow : Window
    {
        public DialogLinkRenameWindow()
            : this(string.Empty)
        {
        }

        public DialogLinkRenameWindow(string oldGroupName)
        {
            OldGroupName = (oldGroupName ?? string.Empty).Trim();
            InitializeComponent();
            ThemeResources.Attach(this);
            RegisterName("DialogPanel", LinkRenameDialogPanel);
            LinkRenameInput.Text = OldGroupName;

            LinkRenameOk.Click += (_, _) => TrySave();
            LinkRenameCancel.Click += (_, _) => CancelDialog();
            LinkRenameInput.TextChanged += (_, _) =>
            {
                if (LinkRenameError.Text.Length > 0) ValidateInputs();
            };
            LinkRenameHeading.MouseLeftButtonDown += (_, e) =>
            {
                if (e.LeftButton == MouseButtonState.Pressed)
                {
                    try { DragMove(); } catch (InvalidOperationException) { }
                }
            };
            PreviewKeyDown += OnPreviewKeyDown;
            ContentRendered += (_, _) =>
            {
                LinkRenameInput.Focus();
                LinkRenameInput.SelectAll();
            };
        }

        public Border DialogPanel => LinkRenameDialogPanel;
        public string OldGroupName { get; }
        public bool Confirmed { get; private set; }
        public bool DialogResultValue { get; private set; }

        public string NewGroupName
        {
            get => (LinkRenameInput.Text ?? string.Empty).Trim();
            set => LinkRenameInput.Text = value ?? string.Empty;
        }

        public string ErrorText
        {
            get => LinkRenameError.Text ?? string.Empty;
            private set => LinkRenameError.Text = value ?? string.Empty;
        }

        public bool ValidateInputs()
        {
            string source = OldGroupName.Trim();
            string target = NewGroupName;

            if (source.Length == 0 || string.Equals(source, LinkItem.DefaultGroup, StringComparison.OrdinalIgnoreCase))
            {
                ErrorText = "默认分组「常用网址」不能重命名。";
                return false;
            }
            if (target.Length == 0 || target.Length > 40)
            {
                ErrorText = "请输入 1 到 40 个字符的分组名称。";
                return false;
            }
            if (string.Equals(target, LinkItem.DefaultGroup, StringComparison.OrdinalIgnoreCase))
            {
                ErrorText = "「常用网址」是默认分组名称，请换一个名称。";
                return false;
            }

            ErrorText = string.Empty;
            return true;
        }

        public bool TrySave()
        {
            if (!ValidateInputs())
            {
                return false;
            }

            Confirmed = true;
            Tag = NewGroupName;
            CompleteDialog(true);
            return true;
        }

        public void CancelDialog()
        {
            Confirmed = false;
            Tag = null;
            CompleteDialog(false);
        }

        public string? ShowModal(Window? owner = null)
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
            return Confirmed ? NewGroupName : null;
        }

        private void CompleteDialog(bool value)
        {
            DialogResultValue = value;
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

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CancelDialog();
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                TrySave();
                e.Handled = true;
            }
        }
    }
}
