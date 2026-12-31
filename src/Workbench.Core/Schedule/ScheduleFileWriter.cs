using System;
using System.IO;
using Workbench.Core.Shell;

namespace Workbench.Core.Schedule
{
    internal static class ScheduleFileWriter
    {
        internal static void WriteAtomically(string target, Action<FileStream> write, string? backup = null)
        {
            ValidateTargets(target, backup);
            string directory = Path.GetDirectoryName(target)
                ?? throw new ArgumentException("请选择文件路径。", nameof(target));
            string temporary = Path.Combine(directory, ".schedule-" + Guid.NewGuid().ToString("N") + ".tmp");
            ReparsePointGuard.ValidatePath(temporary);

            bool created = false;
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    write(stream);
                    stream.Flush(flushToDisk: true);
                }

                ValidateTargets(target, backup);
                ReparsePointGuard.ValidatePath(temporary);
                if (File.Exists(target))
                    File.Replace(temporary, target, backup);
                else
                    File.Move(temporary, target);
                created = false;
            }
            finally
            {
                if (created)
                {
                    try
                    {
                        ReparsePointGuard.ValidatePath(temporary);
                        File.Delete(temporary);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        private static void ValidateTargets(string target, string? backup)
        {
            ReparsePointGuard.ValidatePath(target);
            if (backup != null)
                ReparsePointGuard.ValidatePath(backup);
        }
    }
}
