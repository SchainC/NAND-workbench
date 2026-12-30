using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Workbench.Desktop;
using Xunit;

namespace Workbench.Tests
{
    [Trait("Category", "UI")]
    public sealed class DesktopPrototypeTests
    {
        [Fact]
        public void LaunchOptions_DefaultsToSoftwareOnlyAndIsolatedTempStateDir()
        {
            PrototypeLaunchOptions opts = PrototypeLaunchOptions.Parse(Array.Empty<string>());
            Assert.Equal(Workbench.Core.Domain.PrototypeRenderMode.SoftwareOnly, opts.RenderMode);
            Assert.Equal(Workbench.Core.Domain.PrototypeTheme.Light, opts.InitialTheme);
            Assert.False(string.IsNullOrWhiteSpace(opts.StateDir));
            Assert.False(opts.ExpectExistingData);
        }

        [Fact]
        public void LaunchOptions_ParsesExpectExistingDataWithoutChangingOtherFlags()
        {
            string path = Path.Combine(Path.GetTempPath(), "wb-desktop-options");
            PrototypeLaunchOptions opts = PrototypeLaunchOptions.Parse(new[]
            {
                "--state-dir", path, "--expect-existing-data", "--no-tray", "--smoke"
            });
            Assert.Equal(path, opts.StateDir);
            Assert.True(opts.ExpectExistingData);
            Assert.True(opts.NoTray);
            Assert.True(opts.SmokeMode);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task App_RefusesMissingExpectedDataOrReparsePathWithoutCreatingState(bool expectExisting)
        {
            string root = Path.Combine(Path.GetTempPath(), "wb-desktop-startup-" + Guid.NewGuid().ToString("N"));
            string stateDir = Path.Combine(root, "state");
            string junction = Path.Combine(root, "junction");
            string target = Path.Combine(root, "target");
            Directory.CreateDirectory(root);
            try
            {
                if (!expectExisting)
                {
                    Directory.CreateDirectory(target);
                    var mklink = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{junction}\" \"{target}\"")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    using Process command = Process.Start(mklink)!;
                    await command.WaitForExitAsync();
                    Assert.Equal(0, command.ExitCode);
                    stateDir = Path.Combine(junction, "state");
                }

                var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "Workbench.Desktop.exe"))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };
                foreach (string arg in new[] { "--state-dir", stateDir, "--no-tray", "--smoke" })
                {
                    psi.ArgumentList.Add(arg);
                }
                if (expectExisting)
                {
                    psi.ArgumentList.Add("--expect-existing-data");
                }
                using Process app = Process.Start(psi)!;
                Task<string> stderr = app.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                try
                {
                    await app.WaitForExitAsync(timeout.Token);
                }
                finally
                {
                    if (!app.HasExited)
                    {
                        app.Kill(entireProcessTree: true);
                        await app.WaitForExitAsync();
                    }
                }
                string diagnostic = await stderr;
                Assert.True(app.ExitCode == Workbench.Core.Shell.StartupPathGuard.RefusedExitCode,
                    $"Expected startup refusal, got exit code {app.ExitCode}: {diagnostic}");
                Assert.Contains(expectExisting ? "state.json" : "reparse point", diagnostic, StringComparison.Ordinal);
                Assert.False(Directory.Exists(stateDir));
                if (!expectExisting)
                {
                    Assert.Empty(Directory.EnumerateFileSystemEntries(target));
                }
            }
            finally
            {
                if (Directory.Exists(junction))
                {
                    Directory.Delete(junction);
                }
                Directory.Delete(root, recursive: true);
            }
        }

        [Fact]
        public void CompiledBamlResources_LoadLightAndDarkThemesAndHarmonyFontOnSta()
        {
            Exception? captured = null;
            var thread = new Thread(() =>
            {
                try
                {
                    if (System.Windows.Application.Current == null)
                    {
                        var app = new System.Windows.Application
                        {
                            ShutdownMode = ShutdownMode.OnExplicitShutdown
                        };
                        _ = app;
                    }

                    var light = new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/Workbench.Desktop;component/Resources/Theme.Light.xaml", UriKind.Absolute)
                    };
                    var dark = new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/Workbench.Desktop;component/Resources/Theme.Dark.xaml", UriKind.Absolute)
                    };
                    var controls = new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/Workbench.Desktop;component/Resources/Controls.xaml", UriKind.Absolute)
                    };

                    var lightCanvas = Assert.IsType<SolidColorBrush>(light["Brush.Canvas"]);
                    var darkCanvas = Assert.IsType<SolidColorBrush>(dark["Brush.Canvas"]);
                    Assert.NotEqual(lightCanvas.Color, darkCanvas.Color);

                    var fontUi = Assert.IsType<FontFamily>(controls["Font.UI"]);
                    Assert.Contains("HarmonyOS Sans SC", fontUi.Source, StringComparison.OrdinalIgnoreCase);

                    // 验证编译后的 Pack URI 字体资源可直接解析 Medium(500) 与 Regular(400)
                    var resolved = new FontFamily(
                        new Uri("pack://application:,,,/Workbench.Desktop;component/Assets/Fonts/", UriKind.Absolute),
                        "./#HarmonyOS Sans SC");
                    Assert.True(new Typeface(resolved, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal).TryGetGlyphTypeface(out GlyphTypeface? med));
                    Assert.NotNull(med);
                    Assert.Equal(500, med!.Weight.ToOpenTypeWeight());
                    Assert.Contains("HarmonyOS_Sans_SC", Path.GetFileName(med.FontUri.ToString()), StringComparison.OrdinalIgnoreCase);

                    Assert.True(new Typeface(resolved, FontStyles.Normal, FontWeights.Regular, FontStretches.Normal).TryGetGlyphTypeface(out GlyphTypeface? reg));
                    Assert.NotNull(reg);
                    Assert.Equal(400, reg!.Weight.ToOpenTypeWeight());

                    // 同时验证 Controls.xaml 编译出来的 Font.UI 在 BAML 中直接命中 HarmonyOS Sans SC 500/400
                    Assert.True(new Typeface(fontUi, FontStyles.Normal, FontWeights.Medium, FontStretches.Normal).TryGetGlyphTypeface(out GlyphTypeface? bamlMed));
                    Assert.NotNull(bamlMed);
                    Assert.Equal(500, bamlMed!.Weight.ToOpenTypeWeight());
                    Assert.Contains("HarmonyOS_Sans_SC", Path.GetFileName(bamlMed.FontUri.ToString()), StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception ex)
                {
                    captured = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            if (captured != null)
            {
                throw new Exception("STA BAML/Resource check failed: " + captured.Message, captured);
            }
        }
    }
}
