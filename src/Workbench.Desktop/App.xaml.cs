using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Workbench.Core.Common;
using Workbench.Core.Contracts;
using Workbench.Core.Domain;
using Workbench.Core.Infrastructure;
using Workbench.Desktop.Shell;

namespace Workbench.Desktop
{
    public sealed class PrototypeLaunchOptions
    {
        public PrototypeRenderMode RenderMode { get; init; } = PrototypeRenderMode.SoftwareOnly;
        public PrototypeTheme InitialTheme { get; init; } = PrototypeTheme.Light;
        public bool ThemeExplicit { get; init; }
        public string StateDir { get; init; } = string.Empty;
        public string? BenchOutPath { get; init; }
        public int AutoCloseMs { get; init; }
        public bool SmokeMode { get; init; }
        public bool NoTray { get; init; }

        public static PrototypeLaunchOptions Parse(string[] args)
        {
            PrototypeRenderMode renderMode = PrototypeRenderMode.SoftwareOnly;
            PrototypeTheme theme = PrototypeTheme.Light;
            bool themeExplicit = false;
            string? stateDir = Environment.GetEnvironmentVariable("PERSONAL_WORKBENCH_STATE_DIR");
            string? benchOut = null;
            int autoCloseMs = 0;
            bool smoke = false;
            bool noTray = false;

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
                    stateDir = args[++i];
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
            }

            if (string.IsNullOrWhiteSpace(stateDir))
            {
                // 前置原型默认使用隔离临时目录，绝不触碰生产 data/。
                stateDir = Path.Combine(Path.GetTempPath(), "wb-cs-prototype-default");
            }

            return new PrototypeLaunchOptions
            {
                RenderMode = renderMode,
                InitialTheme = theme,
                ThemeExplicit = themeExplicit,
                StateDir = Path.GetFullPath(stateDir),
                BenchOutPath = benchOut,
                AutoCloseMs = autoCloseMs,
                SmokeMode = smoke,
                NoTray = noTray
            };
        }
    }

    public partial class App : System.Windows.Application
    {
        public const int ThemeSlotIndex = ThemeResources.ThemeSlotIndex;
        private static readonly IntPtr HwndBroadcast = new IntPtr(0xFFFF);

        private readonly Stopwatch _startupWatch = Stopwatch.StartNew();
        private Mutex? _singleInstanceMutex;
        private StateDirectoryLock? _dirLock;
        private uint _wakeMessageId;
        private bool _mutexOwned;

        public PrototypeLaunchOptions Options { get; private set; } = new PrototypeLaunchOptions();
        public WorkbenchTheme CurrentTheme { get; private set; } = WorkbenchTheme.Light;
        public WorkbenchServices? Services { get; set; }
        public uint WakeMessageId => _wakeMessageId;
        public double AppInitMs { get; private set; }
        public double MainWindowBamlMs { get; private set; }
        public Stopwatch StartupWatch => _startupWatch;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        public static new App Current => (App)System.Windows.Application.Current;

        protected override void OnStartup(StartupEventArgs e)
        {
            AtomicJsonWriter.EnsureGbkCodePageRegistered();
            Options = PrototypeLaunchOptions.Parse(e.Args);

            // 在创建任何窗口之前设定进程渲染模式（首版默认 SoftwareOnly，可通过 --render-mode Default 切换对照）。
            RenderOptions.ProcessRenderMode = Options.RenderMode == PrototypeRenderMode.Default
                ? RenderMode.Default
                : RenderMode.SoftwareOnly;

            string mutexName = SingleInstanceIdentity.GetMutexName(Options.StateDir);
            string wakeMsgName = SingleInstanceIdentity.GetWakeMessageName(Options.StateDir);
            _wakeMessageId = RegisterWindowMessage(wakeMsgName);

            _singleInstanceMutex = new Mutex(initiallyOwned: true, name: mutexName, createdNew: out bool createdNew);
            if (!createdNew)
            {
                bool acquired = false;
                try { acquired = _singleInstanceMutex.WaitOne(0); }
                catch (AbandonedMutexException) { acquired = true; }

                if (!acquired)
                {
                    if (_wakeMessageId != 0)
                    {
                        PostMessage(HwndBroadcast, _wakeMessageId, IntPtr.Zero, IntPtr.Zero);
                    }
                    Shutdown(SingleInstanceIdentity.DuplicateExitCode);
                    return;
                }
            }
            _mutexOwned = true;

            _dirLock = StateDirectoryLock.TryAcquire(Options.StateDir);
            if (_dirLock == null)
            {
                if (_wakeMessageId != 0)
                {
                    PostMessage(HwndBroadcast, _wakeMessageId, IntPtr.Zero, IntPtr.Zero);
                }
                Shutdown(SingleInstanceIdentity.DuplicateExitCode);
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

        protected override void OnExit(ExitEventArgs e)
        {
            try { Services?.LinkLauncher.Dispose(); } catch { }
            try { _dirLock?.Dispose(); } catch { }
            _dirLock = null;

            if (_singleInstanceMutex != null)
            {
                if (_mutexOwned)
                {
                    try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                }
                try { _singleInstanceMutex.Dispose(); } catch { }
                _singleInstanceMutex = null;
            }

            base.OnExit(e);
        }
    }
}
