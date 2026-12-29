using System;
using System.IO;
using System.Text;

namespace Workbench.Core.Infrastructure
{
    public static class AtomicJsonWriter
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static int _codePagesRegistered;

        public static void EnsureGbkCodePageRegistered()
        {
            if (System.Threading.Interlocked.Exchange(ref _codePagesRegistered, 1) == 0)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            }
        }

        public static void WriteAtomic(string targetPath, string jsonContent, string? backupPath = null)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                throw new ArgumentException("Target path cannot be empty.", nameof(targetPath));
            }

            string fullTarget = Path.GetFullPath(targetPath);
            string? dir = Path.GetDirectoryName(fullTarget);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = fullTarget + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                byte[] bytes = Utf8NoBom.GetBytes(jsonContent ?? string.Empty);
                using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(fullTarget))
                {
                    File.Replace(tmpPath, fullTarget, backupPath, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmpPath, fullTarget);
                }
            }
            finally
            {
                if (File.Exists(tmpPath))
                {
                    try { File.Delete(tmpPath); } catch { }
                }
            }
        }
    }
}
