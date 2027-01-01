using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Usage;

internal sealed class UsageChartRenderer(Grid axis, UniformGrid plot, UniformGrid labels)
{
    internal void Render(UsagePresentationSnapshot data)
    {
        axis.Children.Clear();
        plot.Children.Clear();
        labels.Children.Clear();
        string bottomText = data.ChartYAxisLabels.Count > 0 ? data.ChartYAxisLabels[0] : "—";
        string topText = data.ChartYAxisLabels.Count > 2 ? data.ChartYAxisLabels[2] : "—";
        for (int index = 0; index < 3; index++)
        {
            string text = index < data.ChartYAxisLabels.Count ? data.ChartYAxisLabels[index] : "—";
            bool show = index switch
            {
                0 => true,
                1 => !string.IsNullOrEmpty(text) &&
                     !string.Equals(text, bottomText, StringComparison.Ordinal) &&
                     !string.Equals(text, topText, StringComparison.Ordinal),
                _ => !string.IsNullOrEmpty(text) &&
                     !string.Equals(text, bottomText, StringComparison.Ordinal)
            };
            var label = MakeLabel(show ? text : string.Empty);
            label.VerticalAlignment = index switch
            {
                0 => VerticalAlignment.Bottom,
                1 => VerticalAlignment.Center,
                _ => VerticalAlignment.Top
            };
            if (!show)
                label.Visibility = Visibility.Collapsed;
            axis.Children.Add(label);
        }

        foreach (var item in data.ChartBars)
        {
            double ratio = double.IsFinite(item.HeightRatio) ? Math.Clamp(item.HeightRatio, 0, 1) : 0;
            var slot = new Grid { ToolTip = item.Tooltip, Background = System.Windows.Media.Brushes.Transparent };
            var bar = new Border
            {
                Height = item.OutsideRange ? 0 : item.IsUnknown ? 4 : 116 * ratio,
                Margin = new Thickness(3, 0, 3, 0),
                MaxWidth = 34,
                CornerRadius = new CornerRadius(3, 3, 0, 0),
                VerticalAlignment = VerticalAlignment.Bottom
            };
            bar.SetResourceReference(Border.BackgroundProperty, item.IsUnknown ? "Brush.Orange" : "Brush.UsageChart");
            slot.Children.Add(bar);
            plot.Children.Add(slot);
            labels.Children.Add(MakeLabel(item.AxisLabel));
        }
    }

    internal static TextBlock MakeLabel(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis,
            TextAlignment = TextAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.TextMuted");
        return label;
    }
}
