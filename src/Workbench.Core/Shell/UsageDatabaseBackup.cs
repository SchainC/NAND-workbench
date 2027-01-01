using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Workbench.Core.Shell
{
    internal static class UsageDatabaseBackup
    {
        private const string Library = "winsqlite3.dll";
        private const int ReadOnly = 0x01;
        private const int ReadWrite = 0x02;
        private const int Ok = 0;
        private const int Done = 101;
        private static readonly string[] SidecarSuffixes = { "-wal", "-shm", "-journal" };

        internal static void Create(string source, string destination)
        {
            ValidateDatabasePaths(source);
            EnsureNewDestination(destination);
            if (!File.Exists(source))
            {
                throw new FileNotFoundException("Source usage database does not exist.", source);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            string staged = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            ValidateDatabasePaths(staged);
            using (File.Open(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
            }

            try
            {
                WriteSnapshot(source, staged);
                EnsureNewDestination(destination);
                ReparsePointGuard.ValidatePath(staged);
                File.Move(staged, destination);
            }
            finally
            {
                DeleteStagingFile(staged);
                foreach (string suffix in SidecarSuffixes)
                {
                    DeleteStagingFile(staged + suffix);
                }
            }
        }

        private static void WriteSnapshot(string source, string destination)
        {
            IntPtr sourceDb = IntPtr.Zero;
            IntPtr destinationDb = IntPtr.Zero;
            try
            {
                ValidateDatabasePaths(source);
                ValidateDatabasePaths(destination);
                Check(sqlite3_open_v2(source, out sourceDb, ReadOnly, IntPtr.Zero), Ok, "open source");
                Check(sqlite3_open_v2(destination, out destinationDb, ReadWrite, IntPtr.Zero), Ok, "open staging database");
                Check(sqlite3_busy_timeout(sourceDb, 5000), Ok, "set source busy timeout");
                Check(sqlite3_busy_timeout(destinationDb, 5000), Ok, "set staging busy timeout");
                IntPtr backup = sqlite3_backup_init(destinationDb, "main", sourceDb, "main");
                if (backup == IntPtr.Zero)
                {
                    throw new IOException($"Could not initialize usage database backup (SQLite code {sqlite3_errcode(destinationDb)}).");
                }

                int finishResult;
                try
                {
                    Check(sqlite3_backup_step(backup, -1), Done, "copy database pages");
                }
                finally
                {
                    finishResult = sqlite3_backup_finish(backup);
                }
                Check(finishResult, Ok, "finish backup");
            }
            finally
            {
                if (destinationDb != IntPtr.Zero)
                {
                    sqlite3_close(destinationDb);
                }
                if (sourceDb != IntPtr.Zero)
                {
                    sqlite3_close(sourceDb);
                }
            }
        }

        private static void ValidateDatabasePaths(string path)
        {
            ReparsePointGuard.ValidatePath(path);
            foreach (string suffix in SidecarSuffixes)
            {
                ReparsePointGuard.ValidatePath(path + suffix);
            }
        }

        private static void EnsureNewDestination(string path)
        {
            ValidateDatabasePaths(path);
            if (Path.Exists(path))
            {
                throw new IOException($"Usage database backup destination already exists: {path}");
            }
            foreach (string suffix in SidecarSuffixes)
            {
                if (Path.Exists(path + suffix))
                {
                    throw new IOException($"Usage database backup destination has a SQLite sidecar: {path + suffix}");
                }
            }
        }

        private static void DeleteStagingFile(string path)
        {
            try
            {
                ReparsePointGuard.ValidatePath(path);
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                // Best-effort cleanup of an unpublished snapshot.
            }
        }

        private static void Check(int result, int expected, string operation)
        {
            if (result != expected)
            {
                throw new IOException($"Could not {operation} for usage database backup (SQLite code {result}).");
            }
        }

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close(IntPtr db);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_errcode(IntPtr db);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_busy_timeout(IntPtr db, int milliseconds);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_backup_init(
            IntPtr destination, [MarshalAs(UnmanagedType.LPUTF8Str)] string destinationName,
            IntPtr source, [MarshalAs(UnmanagedType.LPUTF8Str)] string sourceName);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_backup_step(IntPtr backup, int pageCount);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_backup_finish(IntPtr backup);
    }
}
