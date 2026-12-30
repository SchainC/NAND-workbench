using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;

namespace Workbench.Desktop.Features.Links
{
    public sealed class LinksContextMenuMeta
    {
        public LinksContextMenuMeta(string id, long gen)
        {
            Id = id ?? string.Empty;
            Gen = gen;
        }

        public string Id { get; }
        public long Gen { get; }
    }

    public sealed class LinksViewModel : INotifyPropertyChanged, IDisposable
    {
        public static readonly TimeSpan SearchDebounceInterval = TimeSpan.FromMilliseconds(120);
        public static readonly TimeSpan LaunchDrainInterval = TimeSpan.FromMilliseconds(50);

        private readonly ILinkStore _store;
        private readonly ILinkUrlValidator _urlValidator;
        private readonly ILinkLauncher _launcher;
        private readonly ILinkLayoutPlanner _layoutPlanner;
        private readonly Dispatcher _dispatcher;
        private readonly DispatcherTimer _searchDebounceTimer;
        private readonly DispatcherTimer _launchTimer;

        private List<LinkItem> _items = new List<LinkItem>();
        private bool _disposed;
        private bool _hasLoadedOnce;
        private bool _suppressSearchDebounce;

        private string _searchText = string.Empty;
        private bool _searchDebounceEnabled = true;
        private bool _searchDebouncePending;

        private long _layoutGeneration;
        private HashSet<string> _visibleRowIds = new HashSet<string>(StringComparer.Ordinal);
        private LinkLayoutResult? _lastLayout;
        private string _lastLayoutSignature = string.Empty;
        private int _lastAvailableColumns;
        private int _lastColumnCount;
        private int _actualColumns = 1;
        private IEnumerable<LinkColumnView>? _columnsItemsSource;

        private string _countText = "0 项";
        private bool _showEmptyCard;
        private bool _showNoMatchCard;
        private bool _showColumnsHost;

        private bool _recoveryRequired;
        private bool _recoveredFromBackup;
        private string _recoveryNoticeText = string.Empty;

        private bool _launchFailureNoticeActive;
        private long _lastLaunchSeq;
        private long _lastFailureSeq = -1;
        private string _noticeText = string.Empty;
        private bool _noticeVisible;
        private NoticeTone _noticeTone = NoticeTone.Info;
        private string _statusMessage = string.Empty;
        private string _lastDialogError = string.Empty;

        private LinkRowView? _contextMenuRow;
        private string _contextMenuTargetId = string.Empty;
        private long _contextMenuOpenGeneration = -1;
        private LinksContextMenuMeta? _contextMenuMeta;

        private double _viewportWidth = 900.0;
        private ILinkDialogService _dialogService;

        public LinksViewModel(
            ILinkStore store,
            ILinkUrlValidator urlValidator,
            ILinkLauncher launcher,
            ILinkLayoutPlanner layoutPlanner,
            ILinkDialogService? dialogService = null,
            Dispatcher? dispatcher = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _urlValidator = urlValidator ?? throw new ArgumentNullException(nameof(urlValidator));
            _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
            _layoutPlanner = layoutPlanner ?? throw new ArgumentNullException(nameof(layoutPlanner));
            _dialogService = dialogService ?? new LinkDialogService();
            _dispatcher = dispatcher ?? Dispatcher.CurrentDispatcher;

            _searchDebounceTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = SearchDebounceInterval
            };
            _searchDebounceTimer.Tick += (_, _) =>
            {
                _searchDebounceTimer.Stop();
                SearchDebouncePending = false;
                RebuildLayout();
            };

            _launchTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = LaunchDrainInterval
            };
            _launchTimer.Tick += (_, _) => DrainLaunchResults();

            ClipboardWriter = text => Clipboard.SetText(text);
            ReloadFromStore();
            _launchTimer.Start();
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        public event Action? ContextMenuInvalidated;

        public ILinkStore Store => _store;
        public ILinkLauncher Launcher => _launcher;
        public ILinkLayoutPlanner LayoutPlanner => _layoutPlanner;
        public ILinkUrlValidator UrlValidator => _urlValidator;

        public ILinkDialogService DialogService
        {
            get => _dialogService;
            set => _dialogService = value ?? throw new ArgumentNullException(nameof(value));
        }

        public Window? OwnerWindow { get; set; }
        public Action<string>? ClipboardWriter { get; set; }
        public Func<LinkItem, bool>? ConfirmDeleteOverride { get; set; }

        public DispatcherTimer SearchDebounceTimer => _searchDebounceTimer;
        public DispatcherTimer LaunchTimer => _launchTimer;

        public IReadOnlyList<LinkItem> Items => _items;

        public string SearchText
        {
            get => _searchText;
            set => OnSearchTextChanged(value);
        }

        public bool HasSearchText => !string.IsNullOrEmpty(_searchText);

        public bool SearchDebounceEnabled
        {
            get => _searchDebounceEnabled;
            set
            {
                if (_searchDebounceEnabled == value) return;
                _searchDebounceEnabled = value;
                RaisePropertyChanged(nameof(SearchDebounceEnabled));
                if (!value && (_searchDebouncePending || _searchDebounceTimer.IsEnabled))
                {
                    CancelSearchDebounce();
                    RebuildLayout();
                }
            }
        }

        public bool SearchDebouncePending
        {
            get => _searchDebouncePending;
            private set => SetField(ref _searchDebouncePending, value, nameof(SearchDebouncePending));
        }

        public long LayoutGeneration
        {
            get => _layoutGeneration;
            private set => SetField(ref _layoutGeneration, value, nameof(LayoutGeneration));
        }

        public HashSet<string> VisibleRowIds
        {
            get => _visibleRowIds;
            private set => SetField(ref _visibleRowIds, value, nameof(VisibleRowIds));
        }

        public LinkLayoutResult? LastLayout
        {
            get => _lastLayout;
            private set => SetField(ref _lastLayout, value, nameof(LastLayout));
        }

        public string LastLayoutSignature
        {
            get => _lastLayoutSignature;
            private set => SetField(ref _lastLayoutSignature, value, nameof(LastLayoutSignature));
        }

        public int LastAvailableColumns
        {
            get => _lastAvailableColumns;
            private set => SetField(ref _lastAvailableColumns, value, nameof(LastAvailableColumns));
        }

        public int LastColumnCount
        {
            get => _lastColumnCount;
            private set => SetField(ref _lastColumnCount, value, nameof(LastColumnCount));
        }

        public int ActualColumns
        {
            get => _actualColumns;
            private set => SetField(ref _actualColumns, value, nameof(ActualColumns));
        }

        public IEnumerable<LinkColumnView>? ColumnsItemsSource
        {
            get => _columnsItemsSource;
            private set
            {
                _columnsItemsSource = value;
                RaisePropertyChanged(nameof(ColumnsItemsSource));
            }
        }

        public string CountText
        {
            get => _countText;
            private set => SetField(ref _countText, value, nameof(CountText));
        }

        public bool ShowEmptyCard
        {
            get => _showEmptyCard;
            private set => SetField(ref _showEmptyCard, value, nameof(ShowEmptyCard));
        }

        public bool ShowNoMatchCard
        {
            get => _showNoMatchCard;
            private set => SetField(ref _showNoMatchCard, value, nameof(ShowNoMatchCard));
        }

        public bool ShowColumnsHost
        {
            get => _showColumnsHost;
            private set => SetField(ref _showColumnsHost, value, nameof(ShowColumnsHost));
        }

        public bool RecoveryRequired
        {
            get => _recoveryRequired;
            private set
            {
                if (SetField(ref _recoveryRequired, value, nameof(RecoveryRequired)))
                {
                    RaisePropertyChanged(nameof(CanMutate));
                }
            }
        }

        public bool RecoveredFromBackup
        {
            get => _recoveredFromBackup;
            private set => SetField(ref _recoveredFromBackup, value, nameof(RecoveredFromBackup));
        }

        public bool CanMutate => !RecoveryRequired && !_disposed;

        public string RecoveryNoticeText
        {
            get => _recoveryNoticeText;
            private set => SetField(ref _recoveryNoticeText, value, nameof(RecoveryNoticeText));
        }

        public bool LaunchFailureNoticeActive
        {
            get => _launchFailureNoticeActive;
            private set => SetField(ref _launchFailureNoticeActive, value, nameof(LaunchFailureNoticeActive));
        }

        public long LastLaunchSeq
        {
            get => _lastLaunchSeq;
            private set => SetField(ref _lastLaunchSeq, value, nameof(LastLaunchSeq));
        }

        public long LastFailureSeq
        {
            get => _lastFailureSeq;
            private set => SetField(ref _lastFailureSeq, value, nameof(LastFailureSeq));
        }

        public string NoticeText
        {
            get => _noticeText;
            private set => SetField(ref _noticeText, value, nameof(NoticeText));
        }

        public bool NoticeVisible
        {
            get => _noticeVisible;
            private set => SetField(ref _noticeVisible, value, nameof(NoticeVisible));
        }

        public NoticeTone NoticeTone
        {
            get => _noticeTone;
            private set => SetField(ref _noticeTone, value, nameof(NoticeTone));
        }

        public string StatusMessage
        {
            get => _statusMessage;
            set => SetField(ref _statusMessage, value ?? string.Empty, nameof(StatusMessage));
        }

        public string LastDialogError
        {
            get => _lastDialogError;
            private set => SetField(ref _lastDialogError, value ?? string.Empty, nameof(LastDialogError));
        }

        public LinkRowView? ContextMenuRow
        {
            get => _contextMenuRow;
            private set => SetField(ref _contextMenuRow, value, nameof(ContextMenuRow));
        }

        public string ContextMenuTargetId
        {
            get => _contextMenuTargetId;
            private set => SetField(ref _contextMenuTargetId, value ?? string.Empty, nameof(ContextMenuTargetId));
        }

        public long ContextMenuOpenGeneration
        {
            get => _contextMenuOpenGeneration;
            private set => SetField(ref _contextMenuOpenGeneration, value, nameof(ContextMenuOpenGeneration));
        }

        public LinksContextMenuMeta? ContextMenuMeta
        {
            get => _contextMenuMeta;
            private set => SetField(ref _contextMenuMeta, value, nameof(ContextMenuMeta));
        }

        public double ViewportWidth
        {
            get => _viewportWidth;
            set => UpdateViewportWidth(value);
        }

        public void OnSearchTextChanged(string? text)
        {
            if (_disposed) return;
            _searchText = text ?? string.Empty;
            RaisePropertyChanged(nameof(SearchText));
            RaisePropertyChanged(nameof(HasSearchText));

            if (_suppressSearchDebounce) return;

            if (string.IsNullOrEmpty(_searchText) || !_searchDebounceEnabled)
            {
                CancelSearchDebounce();
                RebuildLayout();
            }
            else
            {
                SearchDebouncePending = true;
                _searchDebounceTimer.Stop();
                _searchDebounceTimer.Start();
            }
        }

        public void CancelSearchDebounce()
        {
            _searchDebounceTimer.Stop();
            SearchDebouncePending = false;
        }

        public void FlushSearch() => FlushSearchIfPending();

        public bool FlushSearchIfPending()
        {
            if (_disposed) return false;
            if (_searchDebouncePending || _searchDebounceTimer.IsEnabled)
            {
                _searchDebounceTimer.Stop();
                SearchDebouncePending = false;
                RebuildLayout();
                return true;
            }
            return false;
        }

        public void SetSearchImmediate(string? text)
        {
            if (_disposed) return;
            bool prev = _suppressSearchDebounce;
            _suppressSearchDebounce = true;
            try
            {
                CancelSearchDebounce();
                _searchText = text ?? string.Empty;
                RaisePropertyChanged(nameof(SearchText));
                RaisePropertyChanged(nameof(HasSearchText));
                RebuildLayout();
            }
            finally
            {
                _suppressSearchDebounce = prev;
            }
        }

        public void UpdateViewportWidth(double viewportWidth)
        {
            if (_disposed || double.IsNaN(viewportWidth) || double.IsInfinity(viewportWidth) || viewportWidth <= 0.0)
            {
                return;
            }

            int available = _layoutPlanner.CalculateAvailableColumns(viewportWidth);
            _viewportWidth = viewportWidth;
            RaisePropertyChanged(nameof(ViewportWidth));
            if (available != LastAvailableColumns || (LastLayout == null && _items.Count > 0))
            {
                RebuildLayout(viewportWidth);
            }
        }

        public void UpdateView() => RebuildLayout();

        public void RebuildLayout()
        {
            RebuildLayout(_viewportWidth);
        }

        public void RebuildLayout(double viewportWidth)
        {
            if (_disposed) return;
            if (!double.IsNaN(viewportWidth) && !double.IsInfinity(viewportWidth) && viewportWidth > 0.0)
            {
                _viewportWidth = viewportWidth;
                RaisePropertyChanged(nameof(ViewportWidth));
            }

            double effectiveWidth = _viewportWidth;
            int availableCols = _layoutPlanner.CalculateAvailableColumns(effectiveWidth);
            LastAvailableColumns = availableCols;

            string query = _searchText ?? string.Empty;
            bool isFiltered = !string.IsNullOrWhiteSpace(query);
            List<LinkGroupSection> sections = _store.BuildGroups(_items, query) ?? new List<LinkGroupSection>();
            LinkLayoutResult layout = _layoutPlanner.Build(sections, availableCols, isFiltered);

            if (_items.Count == 0)
            {
                CountText = "0 项";
                ShowEmptyCard = true;
                ShowNoMatchCard = false;
                ShowColumnsHost = false;
                InvalidateContextMenu();
                LayoutGeneration = LayoutGeneration + 1;
                VisibleRowIds = new HashSet<string>(StringComparer.Ordinal);
                LastLayout = layout;
                LastLayoutSignature = layout.Signature;
                LastColumnCount = 0;
                ActualColumns = 1;
                ColumnsItemsSource = null;
                return;
            }

            ShowEmptyCard = false;
            CountText = isFiltered ? (layout.ShownCount + " / " + _items.Count + " 项") : (_items.Count + " 项");

            if (layout.ShownCount == 0)
            {
                ShowNoMatchCard = true;
                ShowColumnsHost = false;
                InvalidateContextMenu();
                LayoutGeneration = LayoutGeneration + 1;
                VisibleRowIds = new HashSet<string>(StringComparer.Ordinal);
                LastLayout = layout;
                LastLayoutSignature = layout.Signature;
                LastColumnCount = 0;
                ActualColumns = 1;
                ColumnsItemsSource = null;
                return;
            }

            ShowNoMatchCard = false;
            ShowColumnsHost = true;

            if (string.Equals(layout.Signature, LastLayoutSignature, StringComparison.Ordinal) && ColumnsItemsSource != null)
            {
                LastColumnCount = layout.ActualColumns;
                ActualColumns = layout.ActualColumns > 0 ? layout.ActualColumns : 1;
                return;
            }

            InvalidateContextMenu();
            var nextVisibleIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (LinkColumnView col in layout.Columns)
            {
                if (col == null) continue;
                foreach (LinkGroupCardView card in col.Cards)
                {
                    if (card == null) continue;
                    foreach (LinkRowView row in card.Rows)
                    {
                        if (row != null && !string.IsNullOrEmpty(row.Id)) nextVisibleIds.Add(row.Id);
                    }
                }
            }

            LayoutGeneration = LayoutGeneration + 1;
            VisibleRowIds = nextVisibleIds;
            LastLayout = layout;
            LastLayoutSignature = layout.Signature;
            LastColumnCount = layout.ActualColumns;
            ActualColumns = layout.ActualColumns > 0 ? layout.ActualColumns : 1;
            ColumnsItemsSource = layout.Columns;
        }

        public void RefreshRecoveryState() => SyncStoreProtectionState();

        public void SyncStoreProtectionState()
        {
            bool recoveryRequired = _store.RecoveryRequired;
            bool recoveredFromBackup = _store.RecoveredFromBackup;
            string detail = _store.LastLoadError ?? string.Empty;
            string recoveryNotice;
            if (recoveryRequired)
            {
                recoveryNotice = string.IsNullOrWhiteSpace(detail)
                    ? "网址数据文件和备份均无法读取，已暂停写入以保护原文件。"
                    : "网址数据文件和备份均无法读取，已暂停写入以保护原文件：" + detail;
            }
            else if (recoveredFromBackup)
            {
                recoveryNotice = string.IsNullOrWhiteSpace(detail)
                    ? "主数据文件异常，已从备份恢复网址数据。"
                    : "主数据文件异常，已从备份恢复网址数据：" + detail;
            }
            else
            {
                recoveryNotice = string.Empty;
            }

            _recoveryRequired = recoveryRequired;
            _recoveredFromBackup = recoveredFromBackup;
            _recoveryNoticeText = recoveryNotice;
            RaisePropertyChanged(nameof(RecoveryRequired));
            RaisePropertyChanged(nameof(RecoveredFromBackup));
            RaisePropertyChanged(nameof(RecoveryNoticeText));
            RaisePropertyChanged(nameof(CanMutate));

            if (recoveryRequired)
            {
                InvalidateContextMenu();
            }
        }

        public void ReloadFromStore()
        {
            if (_disposed) return;
            if (_store.RecoveryRequired)
            {
                SyncStoreProtectionState();
                if (!string.IsNullOrWhiteSpace(RecoveryNoticeText))
                {
                    ShowNotice(RecoveryNoticeText, NoticeTone.Error, force: true);
                }
                _hasLoadedOnce = true;
                RebuildLayout();
                return;
            }

            CancelSearchDebounce();
            List<LinkItem>? loaded = _store.Load();
            _items = loaded ?? new List<LinkItem>();
            RaisePropertyChanged(nameof(Items));

            bool prevRecovery = RecoveryRequired;
            SyncStoreProtectionState();
            if (RecoveryRequired && (!_hasLoadedOnce || !prevRecovery))
            {
                ShowNotice(RecoveryNoticeText, NoticeTone.Error, force: true);
            }
            else if (RecoveredFromBackup && !_hasLoadedOnce)
            {
                ShowNotice(RecoveryNoticeText, NoticeTone.Warning, force: true);
            }

            _hasLoadedOnce = true;
            RebuildLayout();
        }

        public LinkItem? FindById(string? id)
        {
            if (string.IsNullOrEmpty(id) || _disposed) return null;
            foreach (LinkItem item in _items)
            {
                if (item != null && string.Equals(item.Id, id, StringComparison.Ordinal)) return item;
            }
            return null;
        }

        public List<string> GetGroupNamesWithDefault()
        {
            List<string> names;
            try
            {
                names = _store.GetGroupNames(_items) ?? new List<string>();
            }
            catch
            {
                names = new List<string>();
            }

            if (names.Count == 0 && _items.Count > 0)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (LinkItem item in _items)
                {
                    if (item == null) continue;
                    string g = item.DisplayGroup;
                    if (seen.Add(g)) names.Add(g);
                }
            }

            if (!names.Any(n => string.Equals(n, LinkItem.DefaultGroup, StringComparison.OrdinalIgnoreCase)))
            {
                names.Insert(0, LinkItem.DefaultGroup);
            }
            return names;
        }

        public bool IsRowInCurrentLayout(LinkRowView? row)
        {
            if (_disposed || row == null) return false;
            string id = row.Id;
            if (string.IsNullOrEmpty(id) || !VisibleRowIds.Contains(id)) return false;
            LinkLayoutResult? layout = LastLayout;
            if (layout == null || layout.Columns == null) return false;

            foreach (LinkColumnView col in layout.Columns)
            {
                if (col?.Cards == null) continue;
                foreach (LinkGroupCardView card in col.Cards)
                {
                    if (card?.Rows == null) continue;
                    foreach (LinkRowView r in card.Rows)
                    {
                        if (ReferenceEquals(r, row)) return true;
                    }
                }
            }
            return false;
        }

        public bool TryPrepareContextMenu(LinkRowView? row)
        {
            if (_disposed || row == null) return false;
            InvalidateContextMenu();
            if (!IsRowInCurrentLayout(row)) return false;

            row.IsContextMenuActive = true;
            ContextMenuRow = row;
            ContextMenuTargetId = row.Id;
            ContextMenuOpenGeneration = LayoutGeneration;
            ContextMenuMeta = new LinksContextMenuMeta(row.Id, LayoutGeneration);
            return true;
        }

        public void ClearContextMenuRow()
        {
            LinkRowView? current = ContextMenuRow;
            if (current != null)
            {
                current.IsContextMenuActive = false;
            }
            ContextMenuRow = null;
        }

        public void InvalidateContextMenu()
        {
            ClearContextMenuRow();
            ContextMenuTargetId = string.Empty;
            ContextMenuOpenGeneration = -1;
            ContextMenuMeta = null;
            ContextMenuInvalidated?.Invoke();
        }

        public bool ExecuteContextMenuAction(string action, string? id = null, long? generation = null)
        {
            if (_disposed || string.IsNullOrWhiteSpace(action)) return false;
            string targetId = id ?? ContextMenuTargetId;
            long gen = generation ?? ContextMenuOpenGeneration;

            FlushSearch();
            if (string.IsNullOrEmpty(targetId)) return false;
            if (gen != LayoutGeneration || !VisibleRowIds.Contains(targetId)) return false;

            LinkItem? item = FindById(targetId);
            if (item == null) return false;

            switch (action)
            {
                case "Open":
                    OpenLink(targetId);
                    return true;
                case "Copy":
                    CopyLink(targetId);
                    return true;
                case "Edit":
                    if (!CanMutate) return false;
                    EditLink(targetId);
                    return true;
                case "Up":
                case "MoveUp":
                    if (!CanMutate) return false;
                    MoveLink(targetId, -1);
                    return true;
                case "Down":
                case "MoveDown":
                    if (!CanMutate) return false;
                    MoveLink(targetId, 1);
                    return true;
                case "Delete":
                    if (!CanMutate) return false;
                    DeleteLink(targetId);
                    return true;
                default:
                    return false;
            }
        }

        public void OpenLink(string? id)
        {
            LinkItem? item = FindById(id);
            if (item != null) StartLaunch(item);
        }

        public void OpenDataFolder() => StartLaunch(null);

        private void StartLaunch(LinkItem? item)
        {
            if (_disposed) return;
            long seq = 0;
            string reason = string.Empty;
            string target = "links.json";
            string name = item?.Name ?? "数据目录";
            bool accepted;

            try
            {
                if (item != null)
                {
                    accepted = _launcher.EnqueueOpenUrl(item.Url, item.Name, out seq, out reason);
                    if (!accepted) target = _urlValidator.SanitizeUrlForLog(item.Url);
                }
                else
                {
                    accepted = _launcher.EnqueueOpenDataFolder(_store.FilePath, _store.StateDir, out seq, out reason);
                }
            }
            catch
            {
                LastLaunchSeq = _launcher.LastRequestSeq;
                ShowLaunchFailure(LastLaunchSeq, string.Empty, "无法打开，请检查网址格式或默认浏览器设置。", NoticeTone.Error);
                return;
            }

            LastLaunchSeq = seq;
            if (!accepted)
            {
                ShowLaunchFailure(seq, target, string.IsNullOrWhiteSpace(reason) ? "启动请求被拒绝。" : reason, NoticeTone.Warning);
                return;
            }

            if (LaunchFailureNoticeActive)
            {
                DismissNotice();
            }

            StatusMessage = "正在打开：" + name + "…";
            if (_launcher.HasPendingWork && !_launchTimer.IsEnabled)
            {
                _launchTimer.Start();
            }
        }

        public void CopyLink(string? id)
        {
            LinkItem? item = FindById(id);
            if (item == null || _disposed) return;
            try
            {
                Action<string>? writer = ClipboardWriter;
                if (writer != null) writer(item.Url);
                else Clipboard.SetText(item.Url);
                StatusMessage = "已复制网址：" + item.Url;
                ShowNotice("已复制「" + item.Name + "」链接：" + item.Url, NoticeTone.Info);
            }
            catch (Exception ex)
            {
                ShowNotice("复制链接失败：" + ex.Message, NoticeTone.Warning);
            }
        }

        public void EditLink(string? id)
        {
            FlushSearch();
            if (!CanMutate || _disposed) return;
            LinkItem? item = FindById(id);
            if (item == null) return;

            try
            {
                LinkItem? result = DialogService.ShowAddEditDialog(OwnerWindow, item.Clone(), GetGroupNamesWithDefault(), _urlValidator);
                if (result != null)
                {
                    if (string.IsNullOrWhiteSpace(result.Id)) result.Id = item.Id;
                    SaveLink(result);
                }
            }
            catch (Exception ex)
            {
                LastDialogError = ex.Message;
                ShowNotice("编辑失败：" + ex.Message, NoticeTone.Error);
            }
        }

        public void AddLink()
        {
            FlushSearch();
            if (!CanMutate || _disposed) return;

            try
            {
                LinkItem? result = DialogService.ShowAddEditDialog(OwnerWindow, null, GetGroupNamesWithDefault(), _urlValidator);
                if (result != null) SaveLink(result);
            }
            catch (Exception ex)
            {
                LastDialogError = ex.Message;
                ShowNotice("新增失败：" + ex.Message, NoticeTone.Error);
            }
        }

        public bool SaveLink(LinkItem? item)
        {
            if (item == null || !CanMutate || _disposed) return false;
            bool isNew = string.IsNullOrWhiteSpace(item.Id) || FindById(item.Id) == null;
            try
            {
                LinkItem? saved = _store.Upsert(item);
                SyncStoreProtectionState();
                if (!RecoveryRequired)
                {
                    ReloadFromStore();
                }
                LastDialogError = string.Empty;
                string displayName = saved != null && !string.IsNullOrWhiteSpace(saved.Name) ? saved.Name : item.Name;
                StatusMessage = (isNew ? "已新增网址：" : "已更新网址：") + displayName;
                if (RecoveryRequired)
                {
                    ShowNotice(RecoveryNoticeText, NoticeTone.Warning);
                }
                return true;
            }
            catch (Exception ex)
            {
                SyncStoreProtectionState();
                LastDialogError = ex.Message;
                ShowNotice("保存失败：" + ex.Message, NoticeTone.Error);
                return false;
            }
        }

        public bool DeleteLink(string? id)
        {
            FlushSearch();
            if (!CanMutate || _disposed) return false;
            LinkItem? item = FindById(id);
            if (item == null) return false;

            bool confirmed;
            try
            {
                confirmed = ConfirmDeleteOverride != null
                    ? ConfirmDeleteOverride(item)
                    : DialogService.ConfirmDelete(OwnerWindow, item);
            }
            catch (Exception ex)
            {
                SyncStoreProtectionState();
                LastDialogError = ex.Message;
                ShowNotice("删除确认失败：" + ex.Message, NoticeTone.Error);
                return false;
            }

            if (!confirmed) return false;

            try
            {
                if (_store.Delete(item.Id))
                {
                    SyncStoreProtectionState();
                    if (!RecoveryRequired)
                    {
                        ReloadFromStore();
                    }
                    StatusMessage = "已删除网址：" + item.Name;
                    if (RecoveryRequired)
                    {
                        ShowNotice(RecoveryNoticeText, NoticeTone.Warning);
                    }
                    return true;
                }
                SyncStoreProtectionState();
                return false;
            }
            catch (Exception ex)
            {
                SyncStoreProtectionState();
                LastDialogError = ex.Message;
                ShowNotice("删除失败：" + ex.Message, NoticeTone.Error);
                return false;
            }
        }

        public bool MoveLink(string? id, int delta)
        {
            FlushSearch();
            if (!CanMutate || _disposed) return false;
            if (!string.IsNullOrWhiteSpace(_searchText)) return false;
            if (string.IsNullOrEmpty(id)) return false;

            try
            {
                if (_store.MoveInGroup(id, delta))
                {
                    SyncStoreProtectionState();
                    if (!RecoveryRequired)
                    {
                        ReloadFromStore();
                    }
                    StatusMessage = delta < 0 ? "已上移网址" : "已下移网址";
                    if (RecoveryRequired)
                    {
                        ShowNotice(RecoveryNoticeText, NoticeTone.Warning);
                    }
                    return true;
                }
                SyncStoreProtectionState();
                return false;
            }
            catch (Exception ex)
            {
                SyncStoreProtectionState();
                LastDialogError = ex.Message;
                ShowNotice("调整排序失败：" + ex.Message, NoticeTone.Error);
                return false;
            }
        }

        public string? RenameGroup(string? oldGroup, string? newName = null)
        {
            FlushSearch();
            if (!CanMutate || _disposed) return null;
            string source = (oldGroup ?? string.Empty).Trim();
            if (source.Length == 0 || string.Equals(source, LinkItem.DefaultGroup, StringComparison.OrdinalIgnoreCase))
            {
                LastDialogError = "默认分组「常用网址」不能重命名。";
                ShowNotice(LastDialogError, NoticeTone.Warning);
                return null;
            }

            string? rawTarget = newName;
            try
            {
                if (rawTarget == null)
                {
                    rawTarget = DialogService.ShowRenameGroupDialog(OwnerWindow, source);
                    if (rawTarget == null) return null;
                }
            }
            catch (Exception ex)
            {
                SyncStoreProtectionState();
                LastDialogError = ex.Message;
                ShowNotice("重命名失败：" + ex.Message, NoticeTone.Error);
                return null;
            }

            string target = rawTarget.Trim();
            if (target.Length == 0 || target.Length > 40)
            {
                LastDialogError = "请输入 1 到 40 个字符的分组名称。";
                ShowNotice(LastDialogError, NoticeTone.Warning);
                return null;
            }
            if (string.Equals(target, LinkItem.DefaultGroup, StringComparison.OrdinalIgnoreCase))
            {
                LastDialogError = "「常用网址」是默认分组名称，请换一个名称。";
                ShowNotice(LastDialogError, NoticeTone.Warning);
                return null;
            }

            try
            {
                _store.RenameGroup(source, target);
                SyncStoreProtectionState();
                if (!RecoveryRequired)
                {
                    ReloadFromStore();
                }
                LastDialogError = string.Empty;
                if (!string.Equals(source, target, StringComparison.Ordinal))
                {
                    StatusMessage = "分组已重命名为「" + target + "」";
                }
                if (RecoveryRequired)
                {
                    ShowNotice(RecoveryNoticeText, NoticeTone.Warning);
                }
                return target;
            }
            catch (Exception ex)
            {
                SyncStoreProtectionState();
                string msg = ex.GetBaseException().Message;
                LastDialogError = msg;
                ShowNotice(msg, NoticeTone.Warning);
                return null;
            }
        }

        public void ShowNotice(string? message, NoticeTone tone = NoticeTone.Info, bool force = false)
        {
            if (_disposed) return;
            if (LaunchFailureNoticeActive && !force)
            {
                return;
            }

            NoticeText = message ?? string.Empty;
            NoticeTone = tone;
            NoticeVisible = true;
        }

        public void DismissNotice()
        {
            LaunchFailureNoticeActive = false;
            NoticeVisible = false;
        }

        private void ShowLaunchFailure(long seq, string target, string message, NoticeTone tone)
        {
            LastFailureSeq = seq;
            NoticeText = string.IsNullOrWhiteSpace(message) ? "打开失败，请稍后重试。" : message;
            NoticeTone = tone;
            NoticeVisible = true;
            LaunchFailureNoticeActive = true;
            StatusMessage = NoticeText;
        }

        public void DrainLaunchResults()
        {
            if (_disposed) return;
            List<LinkLaunchResult>? results;
            try
            {
                results = _launcher.DrainResults();
            }
            catch
            {
                return;
            }

            if (results == null) return;
            foreach (LinkLaunchResult? res in results)
            {
                if (res == null || _disposed) continue;
                if (res.RequestSeq < LastLaunchSeq || (LastFailureSeq >= 0 && res.RequestSeq <= LastFailureSeq))
                {
                    continue;
                }

                if (res.Status == LinkLaunchStatus.RejectedQueueFull)
                {
                    if (LaunchFailureNoticeActive && (res.RequestSeq <= LastFailureSeq || res.RequestSeq < LastLaunchSeq))
                    {
                        continue;
                    }
                    string message = string.IsNullOrWhiteSpace(res.Message)
                        ? "启动队列已满，请稍后重试。"
                        : res.Message;
                    ShowLaunchFailure(res.RequestSeq, res.SanitizedTarget, message, NoticeTone.Warning);
                }
                else if (res.Status == LinkLaunchStatus.Failed)
                {
                    NoticeTone tone = res.Kind == LinkLaunchKind.DataFolder
                        ? NoticeTone.Warning
                        : NoticeTone.Error;
                    ShowLaunchFailure(res.RequestSeq, res.SanitizedTarget, res.Message, tone);
                }
                else if (res.Kind == LinkLaunchKind.DataFolder)
                {
                    if (!string.IsNullOrEmpty(res.Message)) ShowNotice(res.Message, NoticeTone.Info);
                    StatusMessage = !string.IsNullOrEmpty(res.Message) ? res.Message : "已打开数据目录";
                }
                else
                {
                    StatusMessage = "已在默认浏览器打开：" + res.DisplayName;
                }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CancelSearchDebounce();
            _launchTimer.Stop();
            InvalidateContextMenu();
            RaisePropertyChanged(nameof(CanMutate));
            try { _launcher.Dispose(); } catch { }
        }

        private bool SetField<T>(ref T field, T value, string propertyName)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;
            field = value;
            RaisePropertyChanged(propertyName);
            return true;
        }

        private void RaisePropertyChanged(string propertyName)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
