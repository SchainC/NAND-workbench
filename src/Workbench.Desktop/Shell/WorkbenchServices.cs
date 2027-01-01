using System;
using System.IO;
using Workbench.Core.Contracts;
using Workbench.Desktop.Dialogs;

namespace Workbench.Desktop.Shell
{
    public sealed class WorkbenchServices : IDisposable
    {
        private readonly Lazy<IPathProbeService> _pathProbe;
        private readonly Lazy<IShellFolderLauncher> _folderLauncher;
        private bool _disposed;

        public WorkbenchServices(
            IPreferencesStore preferences,
            ILinkStore linkStore,
            ILinkUrlValidator linkUrlValidator,
            ILinkLauncher linkLauncher,
            ILinkLayoutPlanner linkLayoutPlanner,
            ITaskRowSync taskRowSync,
            ILinkDialogService? dialogService = null,
            ITaskStateCoordinator? taskCoordinator = null,
            IBakeEngine? bakeEngine = null,
            IPathProbeService? pathProbe = null,
            IShellFolderLauncher? folderLauncher = null,
            ITaskDialogService? taskDialogService = null,
            IDppmEngine? dppmEngine = null,
            IDppmWorkbookStore? dppmWorkbookStore = null,
            INandPlanParser? nandPlanParser = null,
            INandSessionParser? nandSessionParser = null,
            INandTimingEngine? nandTimingEngine = null,
            INandFolderScanner? nandFolderScanner = null,
            IRemoteSourceService? remoteSourceService = null,
            ISessionSyncService? sessionSyncService = null,
            IDppmFileDialogService? dppmFileDialogs = null,
            INandDialogService? nandDialogs = null,
            IUsedBlocksService? usedBlocksService = null,
            IUsedBlocksDialogService? usedBlocksDialogs = null,
            IUsageStore? usageStore = null,
            IClaudeUsageScanner? claudeUsageScanner = null,
            ITraeCredentialStore? traeCredentialStore = null,
            ITraeSyncService? traeSyncService = null,
            IUsagePresentationEngine? usagePresentationEngine = null,
            IUsageDialogService? usageDialogs = null,
            Workbench.Core.Schedule.ScheduleStore? scheduleStore = null)
        {
            Preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
            LinkStore = linkStore ?? throw new ArgumentNullException(nameof(linkStore));
            LinkUrlValidator = linkUrlValidator ?? throw new ArgumentNullException(nameof(linkUrlValidator));
            LinkLauncher = linkLauncher ?? throw new ArgumentNullException(nameof(linkLauncher));
            LinkLayoutPlanner = linkLayoutPlanner ?? throw new ArgumentNullException(nameof(linkLayoutPlanner));
            TaskRowSync = taskRowSync ?? throw new ArgumentNullException(nameof(taskRowSync));
            DialogService = dialogService;
            TaskCoordinator = taskCoordinator ?? new Workbench.Core.Tasks.TaskStateCoordinator(
                new Workbench.Core.Tasks.TaskStateStore(
                    Path.Combine(Path.GetTempPath(), "wb-m2-default-" + Guid.NewGuid().ToString("N"))));
            BakeEngine = bakeEngine ?? new Workbench.Core.Bake.BakeEngine();
            _pathProbe = pathProbe != null
                ? new Lazy<IPathProbeService>(() => pathProbe)
                : new Lazy<IPathProbeService>(() => new Workbench.Core.Runtime.PathProbeService());
            _folderLauncher = folderLauncher != null
                ? new Lazy<IShellFolderLauncher>(() => folderLauncher)
                : new Lazy<IShellFolderLauncher>(() => new Workbench.Core.Runtime.ShellFolderLauncher());
            TaskDialogService = taskDialogService ?? new DefaultTaskDialogService();
            DppmEngine = dppmEngine ?? new Workbench.Core.Dppm.DppmEngine();
            DppmWorkbookStore = dppmWorkbookStore ?? new Workbench.Core.Dppm.DppmWorkbookStore();
            NandPlanParser = nandPlanParser ?? new Workbench.Core.Nand.NandPlanParser();
            NandSessionParser = nandSessionParser ?? new Workbench.Core.Nand.NandSessionParser();
            NandTimingEngine = nandTimingEngine ?? new Workbench.Core.Nand.NandTimingEngine(NandPlanParser, NandSessionParser);
            NandFolderScanner = nandFolderScanner ?? new Workbench.Core.Nand.NandFolderScanner(NandSessionParser);
            RemoteSourceService = remoteSourceService ?? new Workbench.Core.Sync.RemoteSourceService();
            SessionSyncService = sessionSyncService ?? new Workbench.Core.Sync.SessionSyncService(RemoteSourceService, NandPlanParser, NandSessionParser, NandTimingEngine);
            DppmFileDialogs = dppmFileDialogs ?? new DefaultDppmFileDialogService();
            NandDialogs = nandDialogs ?? new NandDialogService(NandSessionParser);
            UsedBlocksService = usedBlocksService ?? new Workbench.Core.UsedBlocks.UsedBlocksService();
            UsedBlocksDialogs = usedBlocksDialogs ?? new UsedBlocksDialogService();
            UsageStore = usageStore ?? new Workbench.Core.Usage.Storage.UsageStore();
            ClaudeUsageScanner = claudeUsageScanner ?? new Workbench.Core.Usage.Storage.ClaudeUsageScanner();
            TraeCredentialStore = traeCredentialStore ?? new Workbench.Core.Usage.Sync.TraeCredentialStore();
            TraeSyncService = traeSyncService ?? new Workbench.Core.Usage.Sync.TraeSyncService(UsageStore, TraeCredentialStore);
            UsagePresentationEngine = usagePresentationEngine ?? new Workbench.Core.Usage.Presentation.UsagePresentationEngine();
            UsageDialogs = usageDialogs ?? new UsageDialogService();
            ScheduleStore = scheduleStore ?? new Workbench.Core.Schedule.ScheduleStore(
                Path.Combine(Path.GetTempPath(), "wb-schedule-default-" + Guid.NewGuid().ToString("N")));
        }

        public IPreferencesStore Preferences { get; }
        public ILinkStore LinkStore { get; }
        public ILinkUrlValidator LinkUrlValidator { get; }
        public ILinkLauncher LinkLauncher { get; }
        public ILinkLayoutPlanner LinkLayoutPlanner { get; }
        public ITaskRowSync TaskRowSync { get; }
        public ILinkDialogService? DialogService { get; set; }
        public ITaskStateCoordinator TaskCoordinator { get; }
        public IBakeEngine BakeEngine { get; }
        public IPathProbeService PathProbe => _pathProbe.Value;
        public IShellFolderLauncher FolderLauncher => _folderLauncher.Value;
        public ITaskDialogService? TaskDialogService { get; set; }
        public IDppmEngine DppmEngine { get; }
        public IDppmWorkbookStore DppmWorkbookStore { get; }
        public INandPlanParser NandPlanParser { get; }
        public INandSessionParser NandSessionParser { get; }
        public INandTimingEngine NandTimingEngine { get; }
        public INandFolderScanner NandFolderScanner { get; }
        public IRemoteSourceService RemoteSourceService { get; }
        public ISessionSyncService SessionSyncService { get; }
        public IDppmFileDialogService DppmFileDialogs { get; set; }
        public INandDialogService NandDialogs { get; set; }
        public IUsedBlocksService UsedBlocksService { get; }
        public IUsedBlocksDialogService UsedBlocksDialogs { get; set; }
        public IUsageStore UsageStore { get; }
        public IClaudeUsageScanner ClaudeUsageScanner { get; }
        public ITraeCredentialStore TraeCredentialStore { get; }
        public ITraeSyncService TraeSyncService { get; }
        public IUsagePresentationEngine UsagePresentationEngine { get; }
        public IUsageDialogService UsageDialogs { get; set; }
        public Workbench.Core.Schedule.ScheduleStore ScheduleStore { get; }

        public static WorkbenchServices CreateDefault(string? stateDir = null)
        {
            string dir = string.IsNullOrWhiteSpace(stateDir)
                ? Path.Combine(Path.GetTempPath(), "wb-m1-desktop-default")
                : Path.GetFullPath(stateDir);

            var taskStore = new Workbench.Core.Tasks.TaskStateStore(dir);
            var taskCoordinator = new Workbench.Core.Tasks.TaskStateCoordinator(taskStore);
            taskCoordinator.Load();

            return new WorkbenchServices(
                new Workbench.Core.Shell.PreferencesStore(dir),
                new Workbench.Core.Links.LinkStore(dir),
                Workbench.Core.Links.LinkValidation.Default,
                new Workbench.Core.Links.LinkLauncher(),
                new Workbench.Core.Links.LinkLayoutPlanner(),
                new Workbench.Core.TaskGrid.TaskRowSync(),
                null,
                taskCoordinator: taskCoordinator,
                bakeEngine: new Workbench.Core.Bake.BakeEngine(),
                scheduleStore: new Workbench.Core.Schedule.ScheduleStore(dir));
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { LinkLauncher.Dispose(); } catch { }
            if (_pathProbe.IsValueCreated)
            {
                try { _pathProbe.Value.Dispose(); } catch { }
            }
            if (_folderLauncher.IsValueCreated)
            {
                try { _folderLauncher.Value.Dispose(); } catch { }
            }
        }
    }
}
