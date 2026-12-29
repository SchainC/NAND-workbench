using System;
using System.IO;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;

namespace Workbench.Desktop.Shell
{
    public sealed class WorkbenchServices
    {
        public WorkbenchServices(
            IPreferencesStore preferences,
            ILinkStore linkStore,
            ILinkUrlValidator linkUrlValidator,
            ILinkLauncher linkLauncher,
            ILinkLayoutPlanner linkLayoutPlanner,
            ITaskRowSync taskRowSync,
            ILinkDialogService? dialogService = null)
        {
            Preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
            LinkStore = linkStore ?? throw new ArgumentNullException(nameof(linkStore));
            LinkUrlValidator = linkUrlValidator ?? throw new ArgumentNullException(nameof(linkUrlValidator));
            LinkLauncher = linkLauncher ?? throw new ArgumentNullException(nameof(linkLauncher));
            LinkLayoutPlanner = linkLayoutPlanner ?? throw new ArgumentNullException(nameof(linkLayoutPlanner));
            TaskRowSync = taskRowSync ?? throw new ArgumentNullException(nameof(taskRowSync));
            DialogService = dialogService;
        }

        public IPreferencesStore Preferences { get; }
        public ILinkStore LinkStore { get; }
        public ILinkUrlValidator LinkUrlValidator { get; }
        public ILinkLauncher LinkLauncher { get; }
        public ILinkLayoutPlanner LinkLayoutPlanner { get; }
        public ITaskRowSync TaskRowSync { get; }
        public ILinkDialogService? DialogService { get; set; }

        public static WorkbenchServices CreateDefault(string? stateDir = null)
        {
            string dir = string.IsNullOrWhiteSpace(stateDir)
                ? Path.Combine(Path.GetTempPath(), "wb-m1-desktop-default")
                : Path.GetFullPath(stateDir);

            return new WorkbenchServices(
                new Workbench.Core.Shell.PreferencesStore(dir),
                new Workbench.Core.Links.LinkStore(dir),
                Workbench.Core.Links.LinkValidation.Default,
                new Workbench.Core.Links.LinkLauncher(),
                new Workbench.Core.Links.LinkLayoutPlanner(),
                new Workbench.Core.TaskGrid.TaskRowSync(),
                null);
        }
    }
}
