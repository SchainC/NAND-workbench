using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Workbench.Core.Contracts;

namespace Workbench.Core.UsedBlocks
{
    public static class UsedBlockUiBuilder
    {
        public static List<UsedBlockCaseRow> BuildCaseRows(UsedBlockPlan? plan)
        {
            return BuildCaseRows(plan, CancellationToken.None);
        }

        internal static List<UsedBlockCaseRow> BuildCaseRows(UsedBlockPlan? plan, CancellationToken ct)
        {
            List<UsedBlockCaseRow> rows = new List<UsedBlockCaseRow>();
            if (plan == null || plan.Jobs == null) { return rows; }
            for (int i = 0; i < plan.Jobs.Count; i++)
            {
                UsedBlockScriptJob job = plan.Jobs[i];
                string source = (i + 1).ToString(CultureInfo.InvariantCulture) + ". " + job.Label;
                string dies = UblCommon.Compact(job.Dies);
                foreach (UsedBlockCase item in job.Script.Cases)
                {
                    ct.ThrowIfCancellationRequested();
                    List<string> ces = new List<string>(item.Ces.Length);
                    foreach (long ce in item.Ces) { ces.Add("CE" + ce.ToString(CultureInfo.InvariantCulture)); }
                    rows.Add(new UsedBlockCaseRow
                    {
                        SourceScript = source,
                        CaseName = item.Name,
                        Dies = dies,
                        CeText = string.Join(", ", ces.ToArray()),
                        BlockCount = item.Blocks.Count,
                        Blocks = UblCommon.Compact(item.Blocks)
                    });
                }
            }
            return rows;
        }
    }
}
