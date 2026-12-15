# CC Switch usage logic attribution

This workbench's usage aggregation and API-equivalent pricing concepts are adapted in part from **CC Switch v4.0.53**. Adapted backend source files: `src-tauri/src/services/session_usage.rs`, `src-tauri/src/services/usage_stats.rs`, and `src-tauri/src/proxy/usage/calculator.rs`. The local implementation is in `app/UsageStore.ps1` and `app/UsageSqlite.cs`; it does not execute or bundle CC Switch code.

The UI structure and interaction patterns of the local AI usage page (`app/wpf/PageUsage.xaml`, `app/wpf/UsagePresentation.ps1`, `app/wpf/UsageHeatmap.ps1`) are adapted from CC Switch v4.0.53's usage page and shared usage components under `src/components/usage/` (for example `UsageDashboard.tsx`, `UsageHero.tsx`, `UsageTrendChart.tsx`, `UsageHeatmap.tsx`, `UsageDateRangePicker.tsx`, `RequestLogTable.tsx`, `TablePagination.tsx`, `RequestDetailPanel.tsx`, `UsageSettingsSheet.tsx`, `ChecklistMenu.tsx`, `rememberedChoice.ts`, `statsSort.ts`, `requestLogColumns.ts`) and token choices from `src/index.css`. The local implementation rewrites these interactions for WPF and the workbench theme; it does not execute or bundle CC Switch frontend code.

The upstream project's license is reproduced below in full. Pricing values are not copied as defaults; `app/UsagePricing.json` is an empty, user-managed override because this implementation has not independently verified current official API rates.

## MIT License

Copyright (c) 2025 Jason Young

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
