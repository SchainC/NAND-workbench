using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Workbench.Core.Common
{
    public sealed class MetricSummary
    {
        public int N { get; init; }
        public double P50 { get; init; }
        public double P95 { get; init; }
        public double Max { get; init; }

        public static MetricSummary FromSamples(IReadOnlyList<double> samples)
        {
            if (samples == null || samples.Count == 0)
            {
                return new MetricSummary();
            }

            var sorted = new double[samples.Count];
            for (int i = 0; i < samples.Count; i++)
            {
                sorted[i] = samples[i];
            }
            Array.Sort(sorted);

            return new MetricSummary
            {
                N = sorted.Length,
                P50 = Math.Round(Percentile(sorted, 0.50), 2),
                P95 = Math.Round(Percentile(sorted, 0.95), 2),
                Max = Math.Round(sorted[sorted.Length - 1], 2)
            };
        }

        private static double Percentile(double[] sorted, double p)
        {
            if (sorted.Length == 1) return sorted[0];
            double idx = (sorted.Length - 1) * p;
            int lo = (int)Math.Floor(idx);
            int hi = (int)Math.Ceiling(idx);
            if (lo == hi) return sorted[lo];
            double frac = idx - lo;
            return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
        }
    }

    public sealed class MonitorSnapshot
    {
        public string DeviceName { get; init; } = string.Empty;
        public bool Primary { get; init; }
        public string Bounds { get; init; } = string.Empty;
        public string WorkingArea { get; init; } = string.Empty;
    }

    public sealed class PrototypeBenchmarkReport
    {
        public string OsVersion { get; init; } = string.Empty;
        public string DotNetVersion { get; init; } = string.Empty;
        public string RenderMode { get; init; } = string.Empty;
        public int WpfRenderTier { get; init; }
        public bool IsRemoteSession { get; init; }
        public string DpiScale { get; init; } = string.Empty;
        public string StateDir { get; init; } = string.Empty;
        public string SingleInstanceSuffix { get; init; } = string.Empty;
        public bool TrayInitialized { get; init; }
        public bool FontMediumVerified { get; init; }
        public bool FontRegularVerified { get; init; }
        public string FontMediumFamily { get; init; } = string.Empty;
        public string FontRegularFamily { get; init; } = string.Empty;
        public bool RenderingLeakFree { get; init; }
        public string RenderingLeakCounts { get; init; } = string.Empty;
        public int RealizedDataGridRows { get; init; }
        public int TotalTaskRows { get; init; }
        public int TotalLinkRows { get; init; }
        public bool ThemeSwitchZeroSourceSwap { get; init; }
        public double AppInitMs { get; init; }
        public double MainWindowBamlMs { get; init; }
        public double FirstFrameMs { get; init; }
        public double TotalStartupMs { get; init; }
        public MetricSummary ThemeSwitchMs { get; init; } = new MetricSummary();
        public MetricSummary FilterSwitchMs { get; init; } = new MetricSummary();
        public List<MonitorSnapshot> Monitors { get; init; } = new List<MonitorSnapshot>();
        public List<string> Errors { get; init; } = new List<string>();
        public bool Passed => Errors.Count == 0 && RenderingLeakFree && FontMediumVerified && FontRegularVerified && ThemeSwitchZeroSourceSwap;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public void WriteToFile(string path)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(path, ToJson(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }
}
