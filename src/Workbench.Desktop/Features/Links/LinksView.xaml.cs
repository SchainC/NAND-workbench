using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Links
{
    public partial class LinksView : UserControl, IDisposable
    {
        private Window? _hostWindow;
        private bool _syncingSearch;
        private bool _syncingMenuClose;
        private bool _disposed;
        private readonly DependencyPropertyDescriptor? _menuIsOpenDescriptor;

        public LinksView()
            : this(CreateDefaultViewModel())
        {
        }

        public LinksView(LinksViewModel viewModel)
        {
            InitializeComponent();
            ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

            ThemeResources.Attach(this);
            ThemeResources.Attach(SharedContextMenu);
            RegisterName("ColumnsHost", LinksColumnsHost);

            DataContext = ViewModel;
            LinksColumnsHost.ContextMenu = SharedContextMenu;
            SharedContextMenu.PlacementTarget = LinksColumnsHost;

            ViewModel.PropertyChanged += OnViewModelPropertyChanged;
            ViewModel.ContextMenuInvalidated += OnContextMenuInvalidated;

            LinksSearch.TextChanged += (_, _) =>
            {
                if (_syncingSearch || _disposed) return;
                UpdateSearchChrome();
                ViewModel.OnSearchTextChanged(LinksSearch.Text);
            };
            LinksSearchClear.Click += (_, _) =>
            {
                ViewModel.SetSearchImmediate(string.Empty);
                LinksSearch.Focus();
            };
            LinksResetSearch.Click += (_, _) =>
            {
                ViewModel.SetSearchImmediate(string.Empty);
                LinksSearch.Focus();
            };
            LinksAdd.Click += (_, _) => ViewModel.AddLink();
            LinksEmptyAdd.Click += (_, _) => ViewModel.AddLink();
            LinksOpenData.Click += (_, _) => ViewModel.OpenDataFolder();
            LinksNoticeClose.Click += (_, _) => ViewModel.DismissNotice();

            MenuItem[] items =
            {
                ContextMenuOpenItem, ContextMenuCopyItem, ContextMenuEditItem,
                ContextMenuUpItem, ContextMenuDownItem, ContextMenuDeleteItem
            };
            foreach (MenuItem item in items)
            {
                item.Click += OnContextMenuItemClick;
            }

            SharedContextMenu.Opened += (_, _) => SyncContextMenuItemEnablement();
            SharedContextMenu.Closed += (_, _) => ViewModel.ClearContextMenuRow();
            _menuIsOpenDescriptor = DependencyPropertyDescriptor.FromProperty(ContextMenu.IsOpenProperty, typeof(ContextMenu));
            _menuIsOpenDescriptor?.AddValueChanged(SharedContextMenu, OnSharedMenuIsOpenChanged);
            LinksColumnsHost.ContextMenuOpening += OnColumnsHostContextMenuOpening;
            LinksColumnsHost.ContextMenuClosing += (_, _) => ViewModel.ClearContextMenuRow();
            LinksColumnsHost.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnColumnsHostButtonClick), true);
            LinksColumnsHost.MouseLeftButtonUp += OnColumnsHostMouseLeftButtonUp;
            LinksColumnsHost.PreviewKeyDown += OnColumnsHostPreviewKeyDown;
            PreviewKeyDown += OnViewPreviewKeyDown;

            LinksScrollViewer.SizeChanged += (_, _) => SyncViewportWidth();
            Loaded += OnLoaded;
            Unloaded += OnUnloaded;

            SyncAllFromViewModel();
        }

        public LinksViewModel ViewModel { get; }
        public ItemsControl ColumnsHost => LinksColumnsHost;
        public ItemsControl LinksColumnsHostControl => LinksColumnsHost;
        public ContextMenu SharedMenu => SharedContextMenu;
        public TextBox SearchBox => LinksSearch;

        private static LinksViewModel CreateDefaultViewModel()
        {
            WorkbenchServices services = WorkbenchServices.CreateDefault();
            return new LinksViewModel(
                services.LinkStore,
                services.LinkUrlValidator,
                services.LinkLauncher,
                services.LinkLayoutPlanner,
                services.DialogService);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Window? win = Window.GetWindow(this);
            if (!ReferenceEquals(_hostWindow, win))
            {
                if (_hostWindow != null) _hostWindow.Closed -= OnHostWindowClosed;
                _hostWindow = win;
                if (_hostWindow != null) _hostWindow.Closed += OnHostWindowClosed;
            }
            SyncViewportWidth();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            // Keep-alive page cache unloads views when switching pages; dispose only on host window Closed.
        }

        private void OnHostWindowClosed(object? sender, EventArgs e) => Dispose();

        private void SyncViewportWidth()
        {
            if (_disposed) return;
            double w = LinksScrollViewer.ViewportWidth;
            if (w <= 0.0) w = LinksScrollViewer.ActualWidth;
            if (w <= 0.0) w = LinksRoot.ActualWidth;
            if (w > 0.0) ViewModel.UpdateViewportWidth(w);
        }

        public void OpenContextMenuForRow(LinkRowView row, FrameworkElement? placementTarget = null)
        {
            if (_disposed || row == null) return;
            ViewModel.InvalidateContextMenu();
            if (ViewModel.FlushSearchIfPending()) LinksColumnsHost.UpdateLayout();

            LinkRowView? target = ResolveCurrentRowInstance(row);
            if (target == null || !ViewModel.TryPrepareContextMenu(target))
            {
                SharedContextMenu.IsOpen = false;
                return;
            }

            ApplyContextMenuState(target);
            SharedContextMenu.PlacementTarget = placementTarget ?? LinksColumnsHost;
            SharedContextMenu.Placement = PlacementMode.MousePoint;
            SharedContextMenu.IsOpen = true;
        }

        private LinkRowView? ResolveCurrentRowInstance(LinkRowView row)
        {
            if (ViewModel.IsRowInCurrentLayout(row)) return row;
            if (ViewModel.LastLayout == null) return null;
            foreach (LinkColumnView col in ViewModel.LastLayout.Columns)
            {
                foreach (LinkGroupCardView card in col.Cards)
                {
                    foreach (LinkRowView r in card.Rows)
                    {
                        if (string.Equals(r.Id, row.Id, StringComparison.Ordinal)) return r;
                    }
                }
            }
            return null;
        }

        private void OnColumnsHostContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            if (_disposed)
            {
                e.Handled = true;
                return;
            }

            ViewModel.InvalidateContextMenu();
            if (ViewModel.FlushSearchIfPending())
            {
                LinksColumnsHost.UpdateLayout();
            }

            LinkRowView? rv = FindRowViewFromSource(e.OriginalSource, LinksColumnsHost);
            if (rv == null || !ViewModel.TryPrepareContextMenu(rv))
            {
                e.Handled = true;
                SharedContextMenu.IsOpen = false;
                return;
            }

            ApplyContextMenuState(rv);
            SharedContextMenu.PlacementTarget = LinksColumnsHost;
            // Let WPF ContextMenuService open the shared menu (e.Handled stays false).
        }

        private void ApplyContextMenuState(LinkRowView rv)
        {
            bool canMutate = ViewModel.CanMutate;
            ContextMenuUpItem.IsEnabled = canMutate && rv.CanMoveUp;
            ContextMenuDownItem.IsEnabled = canMutate && rv.CanMoveDown;
            ContextMenuEditItem.IsEnabled = canMutate;
            ContextMenuDeleteItem.IsEnabled = canMutate;
            ContextMenuOpenItem.IsEnabled = true;
            ContextMenuCopyItem.IsEnabled = true;
            SharedContextMenu.Tag = ViewModel.ContextMenuMeta;
        }

        private void SyncContextMenuItemEnablement()
        {
            bool canMutate = ViewModel.CanMutate;
            LinkRowView? row = ViewModel.ContextMenuRow;
            ContextMenuEditItem.IsEnabled = canMutate;
            ContextMenuDeleteItem.IsEnabled = canMutate;
            ContextMenuUpItem.IsEnabled = canMutate && row != null && row.CanMoveUp;
            ContextMenuDownItem.IsEnabled = canMutate && row != null && row.CanMoveDown;
        }

        private void OnContextMenuItemClick(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            if (_disposed || sender is not MenuItem mi) return;

            string action = mi.Tag as string ?? string.Empty;
            string? targetId = ViewModel.ContextMenuTargetId;
            long gen = ViewModel.ContextMenuOpenGeneration;
            if (SharedContextMenu.Tag is LinksContextMenuMeta meta)
            {
                targetId = meta.Id;
                gen = meta.Gen;
            }

            ViewModel.ExecuteContextMenuAction(action, targetId, gen);
            ViewModel.InvalidateContextMenu();
        }

        private void OnSharedMenuIsOpenChanged(object? sender, EventArgs e)
        {
            if (!SharedContextMenu.IsOpen) ViewModel.ClearContextMenuRow();
        }

        private void OnContextMenuInvalidated()
        {
            if (_syncingMenuClose) return;
            _syncingMenuClose = true;
            try
            {
                SharedContextMenu.Tag = null;
                if (SharedContextMenu.IsOpen) SharedContextMenu.IsOpen = false;
            }
            finally
            {
                _syncingMenuClose = false;
            }
        }

        private void OnColumnsHostButtonClick(object sender, RoutedEventArgs e)
        {
            if (_disposed) return;
            ButtonBase? btn = FindButtonFromSource(e.OriginalSource, LinksColumnsHost);
            if (btn == null) return;
            string action = btn.Tag as string ?? string.Empty;
            if (string.IsNullOrEmpty(action)) return;

            if (action == "RenameGroup" && btn.DataContext is LinkGroupCardView card)
            {
                e.Handled = true;
                if (card.CanRename && ViewModel.CanMutate) ViewModel.RenameGroup(card.GroupName);
                return;
            }

            if (btn.DataContext is LinkRowView rv)
            {
                switch (action)
                {
                    case "Open":
                        e.Handled = true;
                        ViewModel.OpenLink(rv.Id);
                        break;
                    case "Copy":
                        e.Handled = true;
                        ViewModel.CopyLink(rv.Id);
                        break;
                    case "Edit":
                        e.Handled = true;
                        if (ViewModel.CanMutate) ViewModel.EditLink(rv.Id);
                        break;
                    case "Delete":
                        e.Handled = true;
                        if (ViewModel.CanMutate) ViewModel.DeleteLink(rv.Id);
                        break;
                }
            }
        }

        private void OnColumnsHostMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_disposed || IsInsideButton(e.OriginalSource, LinksColumnsHost)) return;
            LinkRowView? rv = FindRowViewFromSource(e.OriginalSource, LinksColumnsHost);
            if (rv != null)
            {
                e.Handled = true;
                ViewModel.OpenLink(rv.Id);
            }
        }

        private void OnColumnsHostPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_disposed) return;
            if (e.Key == Key.Enter || e.Key == Key.Space)
            {
                Border? card = e.OriginalSource as Border ?? Keyboard.FocusedElement as Border;
                if (card != null && card.Name == "LinkRowCard" && card.DataContext is LinkRowView rv)
                {
                    e.Handled = true;
                    ViewModel.OpenLink(rv.Id);
                }
            }
            else if (e.Key == Key.Escape)
            {
                HandleEscape();
            }
        }

        private void OnViewPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (_disposed || e.Handled || e.Key != Key.Escape) return;
            if (SharedContextMenu.IsOpen || ViewModel.ContextMenuRow != null)
            {
                HandleEscape();
            }
        }

        private void HandleEscape()
        {
            if (SharedContextMenu.IsOpen || ViewModel.ContextMenuRow != null)
            {
                ViewModel.InvalidateContextMenu();
            }
            else if (LinksRoot.IsKeyboardFocusWithin || IsKeyboardFocusWithin)
            {
                Keyboard.ClearFocus();
            }
        }

        private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (_disposed) return;
            switch (e.PropertyName)
            {
                case nameof(ViewModel.SearchText):
                case nameof(ViewModel.HasSearchText):
                    if (LinksSearch.Text != ViewModel.SearchText)
                    {
                        _syncingSearch = true;
                        try { LinksSearch.Text = ViewModel.SearchText; }
                        finally { _syncingSearch = false; }
                    }
                    UpdateSearchChrome();
                    break;
                case nameof(ViewModel.CountText):
                    LinksCountText.Text = ViewModel.CountText;
                    break;
                case nameof(ViewModel.ShowEmptyCard):
                    LinksEmptyCard.Visibility = ViewModel.ShowEmptyCard ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case nameof(ViewModel.ShowNoMatchCard):
                    LinksNoMatchCard.Visibility = ViewModel.ShowNoMatchCard ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case nameof(ViewModel.ShowColumnsHost):
                    LinksColumnsHost.Visibility = ViewModel.ShowColumnsHost ? Visibility.Visible : Visibility.Collapsed;
                    break;
                case nameof(ViewModel.NoticeText):
                case nameof(ViewModel.NoticeVisible):
                case nameof(ViewModel.NoticeTone):
                    SyncNoticeBar();
                    break;
                case nameof(ViewModel.RecoveryRequired):
                case nameof(ViewModel.CanMutate):
                case nameof(ViewModel.RecoveryNoticeText):
                    SyncRecoveryState();
                    break;
            }
        }

        private void SyncAllFromViewModel()
        {
            LinksSearch.Text = ViewModel.SearchText;
            UpdateSearchChrome();
            LinksCountText.Text = ViewModel.CountText;
            LinksEmptyCard.Visibility = ViewModel.ShowEmptyCard ? Visibility.Visible : Visibility.Collapsed;
            LinksNoMatchCard.Visibility = ViewModel.ShowNoMatchCard ? Visibility.Visible : Visibility.Collapsed;
            LinksColumnsHost.Visibility = ViewModel.ShowColumnsHost ? Visibility.Visible : Visibility.Collapsed;
            SyncNoticeBar();
            SyncRecoveryState();
        }

        private void UpdateSearchChrome()
        {
            bool hasText = !string.IsNullOrEmpty(LinksSearch.Text);
            LinksSearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
            LinksSearchClear.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
        }

        private void SyncNoticeBar()
        {
            LinksNoticeBar.Visibility = ViewModel.NoticeVisible ? Visibility.Visible : Visibility.Collapsed;
            LinksNoticeText.Text = ViewModel.NoticeText;
            string dotKey = ViewModel.NoticeTone switch
            {
                NoticeTone.Error => "Brush.Red",
                NoticeTone.Warning => "Brush.Orange",
                NoticeTone.Success => "Brush.Green",
                _ => "Brush.Accent"
            };
            LinksNoticeDot.SetResourceReference(Border.BackgroundProperty, dotKey);
        }

        private void SyncRecoveryState()
        {
            LinksRecoveryBanner.Visibility = ViewModel.RecoveryRequired ? Visibility.Visible : Visibility.Collapsed;
            LinksRecoveryText.Text = ViewModel.RecoveryNoticeText;
            LinksAdd.IsEnabled = ViewModel.CanMutate;
            LinksEmptyAdd.IsEnabled = ViewModel.CanMutate;
            SyncContextMenuItemEnablement();
        }

        private static ButtonBase? FindButtonFromSource(object? source, DependencyObject boundary)
        {
            DependencyObject? cur = source as DependencyObject;
            while (cur != null && !ReferenceEquals(cur, boundary))
            {
                if (cur is ButtonBase bb) return bb;
                cur = GetParent(cur);
            }
            return null;
        }

        private static bool IsInsideButton(object? source, DependencyObject boundary) =>
            FindButtonFromSource(source, boundary) != null;

        private static LinkRowView? FindRowViewFromSource(object? source, DependencyObject boundary)
        {
            DependencyObject? cur = source as DependencyObject;
            while (cur != null && !ReferenceEquals(cur, boundary))
            {
                if (cur is FrameworkElement fe && fe.DataContext is LinkRowView feRow) return feRow;
                if (cur is FrameworkContentElement fce && fce.DataContext is LinkRowView fceRow) return fceRow;
                cur = GetParent(cur);
            }
            return null;
        }

        private static DependencyObject? GetParent(DependencyObject node)
        {
            if (node is Visual || node is System.Windows.Media.Media3D.Visual3D)
            {
                return VisualTreeHelper.GetParent(node);
            }
            return LogicalTreeHelper.GetParent(node);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_hostWindow != null)
            {
                _hostWindow.Closed -= OnHostWindowClosed;
                _hostWindow = null;
            }
            _menuIsOpenDescriptor?.RemoveValueChanged(SharedContextMenu, OnSharedMenuIsOpenChanged);
            ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            ViewModel.ContextMenuInvalidated -= OnContextMenuInvalidated;
            ViewModel.Dispose();
        }
    }
}
