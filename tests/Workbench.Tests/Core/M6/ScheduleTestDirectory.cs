using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Xunit;

namespace Workbench.Tests.Core.M6
{
    internal sealed class ScheduleTestDirectory : System.IDisposable
    {
        internal static readonly UTF8Encoding Utf8NoBom = new(false, true);
        private readonly List<string> junctions = new();

        internal string Root { get; } = Directory.CreateTempSubdirectory("wb-schedule-").FullName;

        internal string PathFor(string name) => Path.Combine(Root, name);

        internal void CreateJunction(string link, string target)
        {
            var start = new ProcessStartInfo("cmd.exe", $"/d /c chcp 65001 >nul & mklink /J \"{link}\" \"{target}\" >nul 2>&1")
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom,
                CreateNoWindow = true
            };

            using Process process = Process.Start(start)!;
            process.StandardInput.Close();
            junctions.Add(link);
            Assert.True(process.WaitForExit(10000), "Timed out creating junction.");
            Assert.True(process.ExitCode == 0, $"mklink exited with code {process.ExitCode} for {link}.");
            Assert.True(File.GetAttributes(link).HasFlag(FileAttributes.ReparsePoint));
        }

        public void Dispose()
        {
            foreach (string link in junctions)
            {
                if (Directory.Exists(link))
                    Directory.Delete(link);
            }
            Directory.Delete(Root, recursive: true);
        }
    }
}
