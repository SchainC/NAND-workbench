using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Workbench.Core.Common;
using Workbench.Core.Contracts;
using Workbench.Core.Domain;
using Workbench.Core.Infrastructure;
using Workbench.Core.Shell;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop
{
    public sealed class PrototypeLaunchOptions
    {
        public PrototypeRenderMode RenderMode { get; init; } = PrototypeRenderMode.SoftwareOnly;
        public PrototypeTheme InitialTheme { get; init; } = PrototypeTheme.Light;
        public bool ThemeExplicit { get; init; }
        internal static string DefaultStateDir => Path.Combine(Path.GetTempPath(), "wb-cs-prototype-default");
        internal string? CliStateDir { get; init; }
        public string StateDir { get; internal set; } = string.Empty;
        public string? BenchOutPath { get; init; }
        public int AutoCloseMs { get; init; }
        public bool SmokeMode { get; init; }
        public bool NoTray { get; init; }
        public bool ExpectExistingData { get; init; }

        public static PrototypeLaunchOptions Parse(string[] args) =>
            Parse(args, Environment.GetEnvironmentVariable(StartupPathGuard.StateDirEnvironmentVariable));

        internal static PrototypeLaunchOptions Parse(string[] args, string? envStateDir)
        {
            PrototypeRenderMode renderMode = PrototypeRenderMode.SoftwareOnly;
            PrototypeTheme theme = PrototypeTheme.Light;
            bool themeExplicit = false;
            string? cliStateDir = null;
            string? benchOut = null;
            int autoCloseMs = 0;
            bool smoke = false;
            bool noTray = false;
            bool expectExistingData = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--render-mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (Enum.TryParse(args[++i], ignoreCase: true, out PrototypeRenderMode parsed))
                    {
                        renderMode = parsed;
                    }
                }
                else if (string.Equals(a, "--theme", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (Enum.TryParse(args[++i], ignoreCase: true, out PrototypeTheme parsedTheme))
                    {
                        theme = parsedTheme;
                        themeExplicit = true;
                    }
                }
                else if (string.Equals(a, "--state-dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    cliStateDir = args[++i];
                }
                else if (string.Equals(a, "--bench-out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    benchOut = args[++i];
                }
                else if (string.Equals(a, "--auto-close-ms", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int ms) && ms >= 0)
                    {
                        autoCloseMs = ms;
                    }
                }
                else if (string.Equals(a, "--smoke", StringComparison.OrdinalIgnoreCase))
                {
                    smoke = true;
                }
                else if (string.Equals(a, "--no-tray", StringComparison.OrdinalIgnoreCase))
                {
                    noTray = true;
                }
                else if (string.Equals(a, "--expect-existing-data", StringComparison.OrdinalIgnoreCase))
                {
                    expectExistingData = true;
                }
            }

            return new PrototypeLaunchOptions
            {
                RenderMode = renderMode,
                InitialTheme = theme,
                ThemeExplicit = themeExplicit,
                CliStateDir = cliStateDir,
                StateDir = StartupPathGuard.ResolveStateDirectory(cliStateDir, envStateDir, previewDefaultDir: DefaultStateDir).CanonicalStateDir,
                BenchOutPath = benchOut,
                AutoCloseMs = autoCloseMs,
                SmokeMode = smoke,
                NoTray = noTray,
                ExpectExistingData = expectExistingData
            };
        }
    }

    public partial class App : System.Windows.Application
    {
        public const int ThemeSlotIndex = ThemeResources.ThemeSlotIndex;
        private static readonly IntPtr HwndBroadcast = new IntPtr(0xFFFF);

        private readonly Stopwatch _startupWatch = Stopwatch.StartNew();
        private CrossSessionLockCoordinator? _lockCoordinator;
        private uint _wakeMessageId;
        private string[] _launchArguments = Array.Empty<string>();
        private string _launchWorkingDirectory = string.Empty;
        private ProcessStartInfo? _restartStartInfo;

        public PrototypeLaunchOptions Options { get; private set; } = new PrototypeLaunchOptions();
        public WorkbenchTheme CurrentTheme { get; private set; } = WorkbenchTheme.Light;
        public WorkbenchServices? Services { get; set; }
        public uint WakeMessageId => _wakeMessageId;
        public double AppInitMs { get; private set; }
        public double MainWindowBamlMs { get; private set; }
        public Stopwatch StartupWatch => _startupWatch;
        internal bool CanRestart => !Options.SmokeMode && Options.AutoCloseMs == 0 &&
            string.IsNullOrWhiteSpace(Options.BenchOutPath);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        public static new App Current => (App)System.Windows.Application.Current;

        protected override void OnStartup(StartupEventArgs e)
        {
            _launchArguments = (string[])e.Args.Clone();
            _launchWorkingDirectory = Environment.CurrentDirectory;
            AtomicJsonWriter.EnsureGbkCodePageRegistered();
            string? envStateDir = Environment.GetEnvironmentVariable(StartupPathGuard.StateDirEnvironmentVariable);
            StartupPathCheckResult check;
            try
            {
                Options = PrototypeLaunchOptions.Parse(e.Args, envStateDir);
                check = StartupPathGuard.Evaluate(
                    Options.CliStateDir, envStateDir, explicitProductionDir: null,
                    expectExistingData: Options.ExpectExistingData, previewDefaultDir: PrototypeLaunchOptions.DefaultStateDir);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is IOException || ex is NotSupportedException)
            {
                Console.Error.WriteLine(ex.Message);
                Shutdown(StartupPathGuard.RefusedExitCode);
                return;
            }
            if (!check.CanProceed)
            {
                Console.Error.WriteLine(check.MissingExpectedDataWarning ?? check.DiagnosticSummary);
                Shutdown(StartupPathGuard.RefusedExitCode);
                return;
            }
            Options.StateDir = check.CanonicalStateDir;

            // 在创建任何窗口之前设定进程渲染模式（首版默认 SoftwareOnly，可通过 --render-mode Default 切换对照）。
            RenderOptions.ProcessRenderMode = Options.RenderMode == PrototypeRenderMode.Default
                ? RenderMode.Default
                : RenderMode.SoftwareOnly;

            string wakeMsgName = SingleInstanceIdentity.GetWakeMessageName(Options.StateDir);
            _wakeMessageId = RegisterWindowMessage(wakeMsgName);

            if (!CrossSessionLockCoordinator.TryAcquire(Options.StateDir, out _lockCoordinator, out LockAcquireFailure? failure))
            {
                if (_wakeMessageId != 0)
                {
                    PostMessage(HwndBroadcast, _wakeMessageId, IntPtr.Zero, IntPtr.Zero);
                }
                Console.Error.WriteLine(failure?.Message);
                Shutdown(failure?.ExitCode ?? CrossSessionLockCoordinator.DuplicateExitCode);
                return;
            }

            base.OnStartup(e);
            ApplyTheme(Options.InitialTheme);
            AppInitMs = Math.Round(_startupWatch.Elapsed.TotalMilliseconds, 2);

            double tBeforeWindow = _startupWatch.Elapsed.TotalMilliseconds;
            Services ??= WorkbenchServices.CreateDefault(Options.StateDir);
            var mainWindow = new MainWindow(this, Services);
            MainWindowBamlMs = Math.Round(_startupWatch.Elapsed.TotalMilliseconds - tBeforeWindow, 2);
            MainWindow = mainWindow;
            mainWindow.Show();
        }

        public void ApplyTheme(WorkbenchTheme theme)
        {
            CurrentTheme = theme;
            ThemeResources.ApplyGlobalTheme(theme, Resources);
            ThemeResources.SwapThemeSlot(Resources, theme);
        }

        public void ApplyTheme(PrototypeTheme theme)
        {
            ApplyTheme(theme == PrototypeTheme.Dark ? WorkbenchTheme.Dark : WorkbenchTheme.Light);
        }

        internal void QueueRestart()
        {
            string? processPath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(processPath) || !File.Exists(processPath))
                throw new InvalidOperationException("无法找到当前工作台的启动程序。");

            _restartStartInfo = CreateRestartStartInfo(processPath, typeof(App).Assembly.Location, _launchArguments,
                _launchWorkingDirectory, Options.StateDir);
        }

        internal static ProcessStartInfo CreateRestartStartInfo(string processPath, string assemblyPath,
            string[] arguments, string workingDirectory, string stateDir)
        {
            var info = new ProcessStartInfo
            {
                FileName = processPath,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(assemblyPath);
            foreach (string argument in arguments) info.ArgumentList.Add(argument);
            info.Environment[StartupPathGuard.StateDirEnvironmentVariable] = stateDir;
            return info;
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { Services?.Dispose(); } catch { }
            _lockCoordinator?.Dispose();
            _lockCoordinator = null;

            base.OnExit(e);

            if (_restartStartInfo != null)
            {
                try
                {
                    using Process? restarted = Process.Start(_restartStartInfo);
                    if (restarted == null) throw new InvalidOperationException("未能启动工作台。");
                }
                catch (Exception ex)
                {
                    MessageBox.Show("重新启动失败：" + ex.Message, "个人工作台", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }
    }
}
