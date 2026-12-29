using System;
using System.Windows;
using System.Windows.Controls;
using Workbench.Core.Contracts;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop.Features.Notifications
{
    public partial class ReminderPopupWindow : Window
    {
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
            if (_closingInternal) return;
            string? taskId = Item.TaskId;
            try
            {
                LocateRequested?.Invoke(taskId);
                LocateCallback?.Invoke(taskId);
            }
            finally
            {
                ClosePopup();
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
