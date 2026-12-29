using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Workbench.Core.Common
{
    public static class SingleInstanceIdentity
    {
        public const int DuplicateExitCode = 5;

        public static string ComputeSuffix(string stateDir)
        {
            if (string.IsNullOrWhiteSpace(stateDir))
            {
                throw new ArgumentException("State directory cannot be empty.", nameof(stateDir));
            }

            // 对齐旧版 WorkbenchWpf.ps1：原始状态目录字符串转大写 UTF-8，取 SHA-256 前 16 位大写十六进制。
            byte[] utf8 = Encoding.UTF8.GetBytes(stateDir.ToUpperInvariant());
            byte[] hash = SHA256.HashData(utf8);
            return Convert.ToHexString(hash).Substring(0, 16);
        }

        public static string GetMutexName(string stateDir)
            => "Local\\PersonalWorkbench_" + ComputeSuffix(stateDir);

        public static string GetWakeMessageName(string stateDir)
            => "PersonalWorkbench.Activate." + ComputeSuffix(stateDir);
    }

    public sealed class StateDirectoryLock : IDisposable
    {
        private FileStream? _stream;
        public string LockFilePath { get; }

        private StateDirectoryLock(string lockFilePath, FileStream stream)
        {
            LockFilePath = lockFilePath;
            _stream = stream;
        }

        public static StateDirectoryLock? TryAcquire(string stateDir)
        {
            if (string.IsNullOrWhiteSpace(stateDir))
            {
                throw new ArgumentException("State directory cannot be empty.", nameof(stateDir));
            }

            Directory.CreateDirectory(stateDir);
            string lockPath = Path.Combine(stateDir, ".workbench.lock");
            try
            {
                var fs = new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.DeleteOnClose);
                return new StateDirectoryLock(lockPath, fs);
            }
            catch (IOException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            FileStream? s = _stream;
            _stream = null;
            if (s != null)
            {
                try { s.Dispose(); } catch { }
            }
        }
    }
}
