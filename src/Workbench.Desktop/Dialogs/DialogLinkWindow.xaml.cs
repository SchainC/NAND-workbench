using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Dialogs
{
    public partial class DialogLinkWindow : Window
    {
        private readonly ILinkStore? _store;
        private readonly ILinkUrlValidator _urlValidator;
        private readonly LinkItem? _existingItem;
        private readonly List<string> _groupNames = new List<string>();
        private bool _suppressLiveValidation;
        private bool _submitAttempted;

        public DialogLinkWindow()
            : this(WorkbenchServices.CreateDefault(), null)
        {
        }

        private DialogLinkWindow(WorkbenchServices services, LinkItem? existingItem)
            : this(services.LinkStore, services.LinkUrlValidator, existingItem)
        {
        }

        public DialogLinkWindow(ILinkStore store, ILinkUrlValidator urlValidator, LinkItem? existingItem = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _urlValidator = urlValidator ?? throw new ArgumentNullException(nameof(urlValidator));
            _existingItem = existingItem?.Clone();
            InitializeComponent();
            ThemeResources.Attach(this);
            RegisterAliasNames();
            HookEvents();
            InitializeGroups(null);
            InitializeFields();
        }

        public DialogLinkWindow(IEnumerable<string> groupNames, ILinkUrlValidator urlValidator, LinkItem? existingItem = null)
        {
            _urlValidator = urlValidator ?? throw new ArgumentNullException(nameof(urlValidator));
            _existingItem = existingItem?.Clone();
            InitializeComponent();
            ThemeResources.Attach(this);
            RegisterAliasNames();
            HookEvents();
            InitializeGroups(groupNames);
            InitializeFields();
        }

        public Border DialogPanel => LinkDialogPanel;
        public LinkItem? SavedLink { get; private set; }
        public LinkItem? ResultItem => SavedLink;
        public LinkItem? ResultLink => SavedLink;
        public bool Confirmed { get; private set; }
        public bool DialogResultValue { get; private set; }
        public bool IsUrlValid { get; private set; }

        public string NameText
        {
            get => LinkNameInput.Text ?? string.Empty;
            set => LinkNameInput.Text = value ?? string.Empty;
        }

        public string UrlText
        {
            get => LinkUrlInput.Text ?? string.Empty;
            set => LinkUrlInput.Text = value ?? string.Empty;
        }

        public string GroupText
        {
            get => LinkGroupCombo.Text ?? string.Empty;
            set => LinkGroupCombo.Text = value ?? string.Empty;
        }

        public string NoteText
        {
            get => LinkNoteInput.Text ?? string.Empty;
            set => LinkNoteInput.Text = value ?? string.Empty;
        }

        public string ErrorText
        {
            get => LinkError.Text ?? string.Empty;
            private set => LinkError.Text = value ?? string.Empty;
        }

        private void RegisterAliasNames()
        {
            RegisterName("DialogPanel", LinkDialogPanel);
            RegisterName("LinkGroupInput", LinkGroupCombo);
        }

        private void HookEvents()
        {
            LinkOk.Click += (_, _) => TrySave();
            LinkCancel.Click += (_, _) => CancelDialog();
            LinkNameInput.TextChanged += (_, _) => OnInputTextChanged();
            LinkUrlInput.TextChanged += (_, _) => OnUrlTextChanged();
            LinkGroupCombo.TextInput += (_, _) => Dispatcher.BeginInvoke(new Action(UpdateGroupHint));
            LinkGroupCombo.SelectionChanged += (_, _) => UpdateGroupHint();
            LinkDialogHeading.MouseLeftButtonDown += (_, e) =>
            {
                if (e.LeftButton == MouseButtonState.Pressed)
                {
                    try { DragMove(); } catch (InvalidOperationException) { }
                }
            };
            PreviewKeyDown += OnPreviewKeyDown;
            ContentRendered += (_, _) =>
            {
                LinkNameInput.Focus();
                LinkNameInput.SelectAll();
            };
        }

        private void InitializeGroups(IEnumerable<string>? explicitGroups)
        {
            _suppressLiveValidation = true;
            try
            {
                IEnumerable<string>? source = explicitGroups;
                if (source == null && _store != null)
                {
                    source = _store.GetGroupNames(_store.Load());
                }

                LinkGroupCombo.Items.Clear();
                _groupNames.Clear();
                if (source != null)
                {
                    foreach (string? g in source)
                    {
                        string trimmed = (g ?? string.Empty).Trim();
                        if (trimmed.Length == 0) continue;
                        if (!_groupNames.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                        {
                            _groupNames.Add(trimmed);
                            LinkGroupCombo.Items.Add(trimmed);
                        }
                    }
                }

                if (!_groupNames.Contains(LinkItem.DefaultGroup, StringComparer.OrdinalIgnoreCase))
                {
                    _groupNames.Insert(0, LinkItem.DefaultGroup);
                    LinkGroupCombo.Items.Insert(0, LinkItem.DefaultGroup);
                }
            }
            finally
            {
                _suppressLiveValidation = false;
            }
        }

        private void InitializeFields()
        {
            LinkDialogHeading.Text = _existingItem == null ? "新增网址" : "编辑网址";
            Title = LinkDialogHeading.Text;
            _suppressLiveValidation = true;
            try
            {
                if (_existingItem != null)
                {
                    LinkNameInput.Text = _existingItem.Name ?? string.Empty;
                    LinkUrlInput.Text = _existingItem.Url ?? string.Empty;
                    LinkGroupCombo.Text = _existingItem.DisplayGroup;
                    LinkNoteInput.Text = _existingItem.Note ?? string.Empty;
                }
                else
                {
                    LinkGroupCombo.Text = string.Empty;
                }
            }
            finally
            {
                _suppressLiveValidation = false;
            }

            LinkGroupCombo.ApplyTemplate();
            if (!string.IsNullOrEmpty(LinkGroupCombo.Text) && LinkGroupCombo.Text != GroupText)
            {
                LinkGroupCombo.Text = GroupText;
            }
            IsUrlValid = ValidateUrlOnly(showError: false);
            ErrorText = string.Empty;
            UpdateGroupHint();
        }

        private void OnUrlTextChanged()
        {
            if (_suppressLiveValidation) return;
            IsUrlValid = ValidateUrlOnly(showError: !string.IsNullOrWhiteSpace(UrlText) || _submitAttempted);
        }

        private void OnInputTextChanged()
        {
            if (_suppressLiveValidation) return;
            if (!_submitAttempted) return;
            ValidateInputs();
        }

        private bool ValidateUrlOnly(bool showError)
        {
            bool ok = _urlValidator.TryNormalizeUrl(UrlText, out _, out string error);
            if (showError)
            {
                ErrorText = ok ? string.Empty : (string.IsNullOrWhiteSpace(error) ? "请输入有效的 http:// 或 https:// 网址。" : error);
            }
            return ok;
        }

        private void UpdateGroupHint()
        {
            string group = GroupText.Trim();
            if (group.Length == 0)
            {
                LinkGroupHint.Text = "留空归入「常用网址」";
            }
            else if (_groupNames.Contains(group, StringComparer.OrdinalIgnoreCase))
            {
                LinkGroupHint.Text = "使用已有分组";
            }
            else
            {
                LinkGroupHint.Text = "保存时新建此分组";
            }
        }

        public bool ValidateInputs()
        {
            string name = NameText.Trim();
            if (name.Length == 0)
            {
                ErrorText = "请填写显示名称。";
                IsUrlValid = ValidateUrlOnly(showError: false);
                return false;
            }
            if (name.Length > 80)
            {
                ErrorText = "显示名称不能超过 80 个字符。";
                return false;
            }

            if (!_urlValidator.TryNormalizeUrl(UrlText, out _, out string urlError))
            {
                IsUrlValid = false;
                ErrorText = string.IsNullOrWhiteSpace(urlError) ? "请输入有效的 http:// 或 https:// 网址。" : urlError;
                return false;
            }
            IsUrlValid = true;

            string group = GroupText.Trim();
            if (group.Length > 40)
            {
                ErrorText = "分组名称不能超过 40 个字符。";
                return false;
            }

            ErrorText = string.Empty;
            return true;
        }

        public bool TrySave()
        {
            _submitAttempted = true;
            if (!ValidateInputs())
            {
                return false;
            }

            string url = _urlValidator.TryNormalizeUrl(UrlText, out string normalized, out _) ? normalized : UrlText.Trim();
            string group = GroupText.Trim();
            foreach (string existingGroup in _groupNames)
            {
                if (string.Equals(existingGroup, group, StringComparison.OrdinalIgnoreCase))
                {
                    group = existingGroup;
                    break;
                }
            }
            if (group.Length == 0)
            {
                group = LinkItem.DefaultGroup;
            }

            var candidate = new LinkItem
            {
                Id = _existingItem?.Id ?? string.Empty,
                Name = NameText.Trim(),
                Url = url,
                Group = group,
                Note = NoteText.Trim(),
                SortOrder = _existingItem?.SortOrder ?? 0,
                CreatedAt = _existingItem?.CreatedAt ?? string.Empty,
                UpdatedAt = _existingItem?.UpdatedAt ?? string.Empty
            };

            SavedLink = candidate;
            Confirmed = true;
            Tag = candidate;
            CompleteDialog(true);
            return true;
        }

        public void CancelDialog()
        {
            SavedLink = null;
            Confirmed = false;
            Tag = null;
            CompleteDialog(false);
        }

        public LinkItem? ShowModal(Window? owner = null)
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
            return SavedLink;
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
                // Not shown via ShowDialog (e.g. direct unit-test invocation or modeless Show()).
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
                if (LinkGroupCombo.IsDropDownOpen)
                {
                    LinkGroupCombo.IsDropDownOpen = false;
                }
                else
                {
                    CancelDialog();
                }
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                if (LinkGroupCombo.IsDropDownOpen) return;
                if (Keyboard.FocusedElement is TextBox || Keyboard.FocusedElement is ComboBox)
                {
                    TrySave();
                    e.Handled = true;
                }
            }
        }
    }
}
