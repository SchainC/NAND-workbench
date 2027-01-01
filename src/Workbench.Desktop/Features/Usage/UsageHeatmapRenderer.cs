using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Usage;

internal sealed class UsageHeatmapRenderer(UsageView view, Action<DateTime, bool> select)
{
    private const int Weeks = 53;
    private const int Days = 7;
    private readonly Button[] _buttons = new Button[Weeks * Days];

    internal void Render(UsageHeatmapViewModelData data)
    {
        view.UsageHeatmapSelection.Text = data.SelectionLabel;
        view.UsageHeatmapClear.Visibility = UsageView.VisibleWhen(data.ShowClearButton);
        view.UsageHeatmapUnknown.Visibility = UsageView.VisibleWhen(data.HasUnknown && data.Cells.Count > 0);
        view.UsageHeatmapEmpty.Text = data.EmptyText;
        view.UsageHeatmapEmpty.Visibility = UsageView.VisibleWhen(data.Cells.Count == 0);
        bool showGrid = data.IsVisible && data.Cells.Count > 0;
        view.UsageHeatmapMatrix.Visibility = UsageView.VisibleWhen(showGrid);
        view.UsageHeatmapLegend.Visibility = UsageView.VisibleWhen(showGrid);
        if (!showGrid)
            return;

        EnsureGrid();
        view.UsageHeatmapMonths.Children.Clear();
        foreach (UsageHeatmapMonthLabel month in data.MonthLabels)
        {
            var label = UsageChartRenderer.MakeLabel(month.Text);
            label.TextAlignment = TextAlignment.Left;
            int column = Math.Clamp(month.Column, 0, Weeks - 1);
            Grid.SetColumn(label, column);
            Grid.SetColumnSpan(label, Math.Clamp(month.ColumnSpan, 1, Weeks - column));
            view.UsageHeatmapMonths.Children.Add(label);
        }

        foreach (Button button in _buttons)
            button.Visibility = Visibility.Hidden;
        foreach (UsageHeatmapCellItem cell in data.Cells)
        {
            if (cell.Row is < 0 or >= Days || cell.Column is < 0 or >= Weeks)
                continue;
            Button button = _buttons[cell.Column * Days + cell.Row];
            button.Visibility = cell.IsVisible ? Visibility.Visible : Visibility.Hidden;
            button.IsEnabled = cell.IsEnabled;
            button.Tag = cell.Date;
            button.ToolTip = cell.Tooltip;
            AutomationProperties.SetName(button, string.IsNullOrEmpty(cell.AutomationName)
                ? cell.Date.ToString("yyyy-MM-dd") : cell.AutomationName);
            button.SetResourceReference(Control.BackgroundProperty, cell.IsUnknown ? "Brush.Orange" : "Brush.UsageChart");
            button.Content = cell.IsUnknown ? 0.7 : Math.Clamp(cell.Intensity, 0, 1);
            button.SetResourceReference(Control.BorderBrushProperty, cell.IsSelected ? "Brush.Text" : "Brush.Border");
            button.BorderThickness = new Thickness(cell.IsSelected ? 1.5 : 0.5);
        }
    }

    private void EnsureGrid()
    {
        if (view.UsageHeatmapDays.Children.Count != 0)
            return;

        for (int row = 0; row < Days; row++)
            view.UsageHeatmapDays.RowDefinitions.Add(new RowDefinition { Height = new GridLength(13) });
        for (int column = 0; column < Weeks; column++)
        {
            view.UsageHeatmapDays.ColumnDefinitions.Add(new ColumnDefinition());
            view.UsageHeatmapMonths.ColumnDefinitions.Add(new ColumnDefinition());
            for (int row = 0; row < Days; row++)
            {
                var button = new Button { Style = (Style)view.FindResource("Usage.HeatmapDay") };
                ToolTipService.SetShowOnDisabled(button, true);
                Grid.SetColumn(button, column);
                Grid.SetRow(button, row);
                button.Click += (_, _) =>
                {
                    if (button.IsEnabled && button.Visibility == Visibility.Visible && button.Tag is DateTime date)
                        select(date, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                };
                _buttons[column * Days + row] = button;
                view.UsageHeatmapDays.Children.Add(button);
            }
        }
    }
}
