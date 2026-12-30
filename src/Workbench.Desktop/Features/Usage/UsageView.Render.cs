using System;
using System.Globalization;
using Workbench.Core.Contracts;

namespace Workbench.Desktop.Features.Usage;

public partial class UsageView
{
    private void Render()
    {
        UsagePresentationSnapshot data = ViewModel.Snapshot;
        UsageRangeLabel.Text = TextOr(data.RangeLabel, ViewModel.Query.Range switch
        {
            UsageRangeNames.Days7 => "近 7 天", UsageRangeNames.Days30 => "近 30 天",
            UsageRangeNames.Heatmap => "年度热力图", _ => "当天"
        });
        UsageModelLabel.Text = TextOr(data.ModelLabel, ViewModel.Query.Model ?? "全部模型");
        UsageStatus.Text = TextOr(ViewModel.Status, data.StatusText);
        UsageSyncLabel.Text = ViewModel.Busy ? "正在同步 Claude…" : TextOr(data.SyncLabelText, "立即同步");
        UsageSync.IsEnabled = !ViewModel.Busy || ViewModel.Query.App != UsageAppNames.Claude;

        UsageQuotaBannerData quota = data.QuotaBanner;
        UsageQuotaCard.Visibility = VisibleWhen(quota.IsVisible || ViewModel.Query.App != UsageAppNames.Claude);
        UsageQuotaSummary.Text = quota.HasQuota ? TextOr(quota.SummaryText, MissingQuota) : MissingQuota;
        UsageQuotaSource.Text = quota.HasQuota ? quota.DetailText : string.Empty;
        UsageQuotaReset.Text = quota.HasQuota ? quota.ResetText : string.Empty;
        UsageQuotaProgress.Visibility = VisibleWhen(quota.HasQuota);
        UsageQuotaProgress.Value = double.IsFinite(quota.ProgressRatio) ? Math.Clamp(quota.ProgressRatio, 0, 1) : 0;
        UsageSettingsQuota.Text = UsageQuotaSummary.Text;

        RenderKpi(UsageKpiTokens, UsageTokensLabel, UsageTokens, UsageTokensSecondary, "总 Token");
        RenderKpi(UsageKpiCost, UsageCostLabel, UsageCost, UsageCostSecondary, "总成本 · USD");
        RenderKpi(UsageKpiRequests, UsageRequestLabel, UsageRequests, UsageRequestsSecondary, "总请求数");
        RenderKpi(UsageKpiCache, UsageCacheLabel, UsageCacheRate, UsageCacheSecondary, "缓存命中率");
        UsageSubInput.Text = data.SubInputText;
        UsageSubOutput.Text = data.SubOutputText;
        UsageSubCacheWrite.Text = data.SubCacheWriteText;
        UsageSubCacheRead.Text = data.SubCacheReadText;

        bool isHeatmap = ViewModel.Query.Range == UsageRangeNames.Heatmap;
        UsageChartTitle.Text = TextOr(data.ChartTitle, isHeatmap ? "年度用量热力图" : "用量趋势");
        UsageChartPanel.Visibility = VisibleWhen(!isHeatmap);
        UsageHeatmap.Visibility = VisibleWhen(isHeatmap);
        if (isHeatmap)
        {
            UsageHeatmapViewModelData heatmap = ViewModel.GetHeatmap();
            if (!string.IsNullOrWhiteSpace(heatmap.Title)) UsageChartTitle.Text = heatmap.Title;
            _heatmap.Render(heatmap);
        }
        else
        {
            bool showChart = data.ShowChart && data.ChartBars.Count > 0;
            UsageChart.Visibility = VisibleWhen(showChart);
            UsageChartEmpty.Visibility = VisibleWhen(!showChart);
            UsageChartEmpty.Text = TextOr(data.ChartEmptyText, "此范围暂无趋势数据");
            if (showChart) _chart.Render(data);
        }
        RenderPager();
    }

    private void RenderKpi(System.Windows.Controls.RadioButton button, System.Windows.Controls.TextBlock label,
        System.Windows.Controls.TextBlock value, System.Windows.Controls.TextBlock secondary, string fallback)
    {
        var card = ViewModel.Snapshot.KpiCards.Find(item => item.MetricKey == (string)button.Tag);
        button.Visibility = VisibleWhen(card?.IsVisible ?? true);
        label.Text = TextOr(card?.Label, fallback);
        value.Text = TextOr(card?.PrimaryValue, "—");
        secondary.Text = card?.SecondaryText ?? string.Empty;
        secondary.Visibility = VisibleWhen(secondary.Text.Length > 0);
    }

    private void RenderPager()
    {
        UsageTabRowsCount.Text = ViewModel.Snapshot.TotalRows.ToString(CultureInfo.CurrentCulture);
        UsageTabModelsCount.Text = ViewModel.Snapshot.ModelRows.Count.ToString(CultureInfo.CurrentCulture);
        UsagePageText.Text = $"共 {ViewModel.TotalItems:N0} {(ViewModel.IsModels ? "个模型" : "条记录")}";
        UsagePageInput.Text = ViewModel.CurrentPage.ToString(CultureInfo.CurrentCulture);
        UsagePageTotalPages.Text = $"/ {ViewModel.TotalPages}";
        UsagePagePrev.IsEnabled = ViewModel.CurrentPage > 1;
        UsagePageNext.IsEnabled = ViewModel.CurrentPage < ViewModel.TotalPages;
        UsageGridEmpty.Visibility = VisibleWhen(ViewModel.TotalItems == 0);
    }
}
