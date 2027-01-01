using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Notifications
{
    public partial class ReminderPopupWindow : Window
    {
        private ObservableCollection<ReminderNotificationItem>? _batchItems;
        private bool _closingInternal;

        public ReminderPopupWindow()
            : this(null)
        {
        }

        public ReminderPopupWindow(ReminderNotificationItem? item)
        {
            Item = item ?? new ReminderNotificationItem();
            InitializeComponent();
            ThemeResources.Attach(this);
            RegisterName("DialogPanel", PopupPanel);

            string title = !string.IsNullOrWhiteSpace(Item.Title)
                ? Item.Title
                : (!string.IsNullOrWhiteSpace(Item.TaskTitle) ? Item.TaskTitle : "任务提醒");
            PopupTitle.Text = title;
            string detail = !string.IsNullOrWhiteSpace(Item.Detail)
                ? Item.Detail
                : (!string.IsNullOrWhiteSpace(Item.Status) ? Item.Status : "该待办已到期，请及时处理。");
            PopupDetail.Text = detail;
            PopupStatus.Text = !string.IsNullOrWhiteSpace(Item.Status) ? Item.Status : "到期";

            PopupLocate.Click += (_, _) => LocateTask();
            PopupDismiss.Click += (_, _) => Dismiss();
            Closed += (_, _) => { _closingInternal = true; };
            SizeChanged += (_, _) =>
            {
                if (IsVisible) PositionBottomRight();
            };
        }

        public ReminderNotificationItem Item { get; }
        public Border DialogPanel => PopupPanel;
        public Border PopupBorder => PopupPanel;
        public TextBlock TitleBlock => PopupTitle;
        public TextBlock DetailBlock => PopupDetail;
        public Button LocateButton => PopupLocate;
        public Button DismissButton => PopupDismiss;
        public string TitleText => PopupTitle.Text;
        public string DetailText => PopupDetail.Text;
        public bool IsDismissed { get; private set; }

        public event Action<string?>? LocateRequested;
        public event Action? Dismissed;
        public Action<string?>? LocateCallback { get; set; }
        public Action? DismissCallback { get; set; }

        internal void AppendDueReminders(IEnumerable<ReminderNotificationItem> items)
        {
            if (_batchItems == null)
            {
                _batchItems = new ObservableCollection<ReminderNotificationItem> { Item };
                PopupBatchItems.ItemsSource = _batchItems;
                PopupBatch.MaxHeight = Math.Max(80, SystemParameters.WorkArea.Height - 140);
                PopupSingle.Visibility = Visibility.Collapsed;
                PopupLocate.Visibility = Visibility.Collapsed;
                PopupBatch.Visibility = Visibility.Visible;
            }

            foreach (ReminderNotificationItem item in items)
            {
                _batchItems.Add(item);
            }
        }

        public void ShowBottomRight()
        {
            if (IsVisible || _closingInternal) return;
            PositionBottomRight();
            Loaded -= OnLoadedPosition;
            Loaded += OnLoadedPosition;
            Show();
        }

        public void LocateTask()
        {
            LocateItem(Item);
        }

        private void OnBatchLocateClick(object sender, RoutedEventArgs e)
        {
            if (sender is Button { DataContext: ReminderNotificationItem item }) LocateItem(item);
        }

        private void LocateItem(ReminderNotificationItem item)
        {
            if (_closingInternal) return;
            string? taskId = item.TaskId;
            try
            {
                LocateRequested?.Invoke(taskId);
                LocateCallback?.Invoke(taskId);
            }
            finally
            {
                _batchItems?.Remove(item);
                if (_batchItems == null || _batchItems.Count == 0) ClosePopup();
            }
        }

        public void Dismiss()
        {
            if (IsDismissed || _closingInternal) return;
            IsDismissed = true;
            try
            {
                Dismissed?.Invoke();
                DismissCallback?.Invoke();
            }
            finally
            {
                ClosePopup();
            }
        }

        public void ClosePopup()
        {
            if (_closingInternal) return;
            _closingInternal = true;
            try { Close(); } catch (InvalidOperationException) { }
        }

        public void PositionBottomRight()
        {
            Rect workArea = SystemParameters.WorkArea;
            double w = ActualWidth > 0 ? ActualWidth : (Width > 0 ? Width : 380);
            double h = ActualHeight > 0 ? ActualHeight : 140;
            Left = Math.Max(workArea.Left, workArea.Right - w - 12);
            Top = Math.Max(workArea.Top, workArea.Bottom - h - 12);
        }

        private void OnLoadedPosition(object sender, RoutedEventArgs e)
        {
            Loaded -= OnLoadedPosition;
            PositionBottomRight();
        }

    }
}
