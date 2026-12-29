using System;
using System.Windows;
using System.Windows.Controls;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Shell
{
    public interface IShellRefreshable
    {
        void RefreshPage();
    }

    public sealed class PlaceholderPageView : UserControl, IShellRefreshable
    {
        private readonly TextBlock _refreshStatus;

        public PlaceholderPageView(WorkbenchPageId pageId, string title, string subtitle)
        {
            PageId = pageId;
            Heading = title ?? string.Empty;
            Subtitle = subtitle ?? string.Empty;

            ThemeResources.Attach(this);
            SetResourceReference(BackgroundProperty, "Brush.Canvas");
            Margin = new Thickness(16, 12, 16, 12);

            var root = new StackPanel();
            root.Children.Add(new TextBlock
            {
                Text = Heading,
                Style = (Style)Resources["Text.H1"],
                Margin = new Thickness(0, 0, 0, 10)
            });

            var card = new Border
            {
                Style = (Style)Resources["Card"],
                Padding = new Thickness(24, 22, 24, 22)
            };
            var cardStack = new StackPanel();

            _headingBlock = new TextBlock
            {
                Name = "HeadingText",
                Text = Heading,
                Style = (Style)Resources["Text.H2"]
            };
            cardStack.Children.Add(_headingBlock);

            _subtitleBlock = new TextBlock
            {
                Text = Subtitle,
                Style = (Style)Resources["Text.Wrap"],
                Margin = new Thickness(0, 10, 0, 0)
            };
            cardStack.Children.Add(_subtitleBlock);

            _refreshStatus = new TextBlock
            {
                Text = "尚未手动刷新（按 F5 刷新当前页面）",
                Style = (Style)Resources["Text.Caption"],
                Margin = new Thickness(0, 14, 0, 0)
            };
            cardStack.Children.Add(_refreshStatus);

            card.Child = cardStack;
            root.Children.Add(card);
            Content = root;
            NameScope.SetNameScope(this, new NameScope());
            RegisterName("HeadingText", _headingBlock);
        }

        private readonly TextBlock _headingBlock;
        private readonly TextBlock _subtitleBlock;

        public WorkbenchPageId PageId { get; }
        public string Heading { get; }
        public string Subtitle { get; }
        public TextBlock HeadingBlock => _headingBlock;
        public TextBlock SubtitleBlock => _subtitleBlock;
        public TextBlock RefreshStatusBlock => _refreshStatus;
        public int RefreshCount { get; private set; }

        public void RefreshPage()
        {
            RefreshCount++;
            _refreshStatus.Text = "上次刷新：" + DateTime.Now.ToString("HH:mm:ss") + "（第 " + RefreshCount + " 次）";
        }
    }
}
