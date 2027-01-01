using System;
using System.Collections.Generic;
using System.Linq;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;

namespace Workbench.Desktop.Features.Nand
{
    internal sealed class NandBindOutcome
    {
        public bool Success { get; init; }
        public TaskModel? AffectedTask { get; init; }
        public string? ErrorMessage { get; init; }
    }

    internal static class NandBindingController
    {
        public static NandBindOutcome BindAll(ITaskStateCoordinator coordinator, NandViewModel viewModel)
        {
            List<NandTimingResult> timings = viewModel.GetBindableTimings();
            if (timings.Count == 0)
                return new NandBindOutcome();

            List<TaskModel> originalList = coordinator.State.Tasks;
            var working = new List<TaskModel>(originalList);
            var saved = new List<TaskModel>();
            try
            {
                foreach (NandTimingResult t in timings)
                {
                    TaskModel? existing = NandViewModel.FindBoundTask(working, NandViewModel.GetNandKey(t));
                    TaskModel task;
                    if (existing != null)
                    {
                        task = NandViewModel.UpdateTaskFromTiming(existing, t);
                        for (int i = 0; i < working.Count; i++)
                        {
                            if (string.Equals(working[i].Id, existing.Id, StringComparison.Ordinal))
                            {
                                working[i] = task;
                                break;
                            }
                        }
                    }
                    else
                    {
                        task = NandViewModel.CreateTaskFromTiming(t, $"Die{t.Die} {t.FlowName}（{t.Plan.Name}）", true, string.Empty);
                        working.Add(task);
                    }
                    saved.Add(task);
                }

                coordinator.State.Tasks = working;
                coordinator.Save();
                return new NandBindOutcome
                {
                    Success = true,
                    AffectedTask = saved.Count > 0 ? saved[0] : null
                };
            }
            catch (Exception ex)
            {
                coordinator.State.Tasks = originalList;
                return new NandBindOutcome { ErrorMessage = "待办保存失败：" + ex.Message };
            }
        }

        public static NandBindOutcome BindExisting(ITaskStateCoordinator coordinator, TaskModel existing, NandTimingResult timing)
        {
            List<TaskModel> originalList = coordinator.State.Tasks;
            try
            {
                TaskModel updated = NandViewModel.UpdateTaskFromTiming(existing, timing);
                coordinator.State.Tasks = originalList
                    .Select(x => string.Equals(x.Id, existing.Id, StringComparison.Ordinal) ? updated : x)
                    .ToList();
                coordinator.Save();
                return new NandBindOutcome { Success = true, AffectedTask = updated };
            }
            catch (Exception ex)
            {
                coordinator.State.Tasks = originalList;
                return new NandBindOutcome { ErrorMessage = "待办更新失败：" + ex.Message };
            }
        }

        public static NandBindOutcome CreateNew(
            ITaskStateCoordinator coordinator,
            NandTimingResult timing,
            NandEtaDialogResult options)
        {
            List<TaskModel> originalList = coordinator.State.Tasks;
            try
            {
                TaskModel created = NandViewModel.CreateTaskFromTiming(timing, options.Title, options.AutoSync, options.Notes);
                coordinator.State.Tasks = new List<TaskModel>(originalList) { created };
                coordinator.Save();
                return new NandBindOutcome { Success = true, AffectedTask = created };
            }
            catch (Exception ex)
            {
                coordinator.State.Tasks = originalList;
                return new NandBindOutcome { ErrorMessage = "待办保存失败：" + ex.Message };
            }
        }
    }
}
