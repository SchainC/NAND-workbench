using System;
using System.IO;
using System.Threading;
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
