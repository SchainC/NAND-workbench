using System;
using System.Collections.Generic;
using System.IO;

namespace Workbench.Core.Shell
{
    public sealed class SafeStateCopyResult
    {
        public IReadOnlyList<string> CopiedFiles { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> SkippedEntries { get; init; } = Array.Empty<string>();
        public bool VerifiedClean { get; init; }
        public IReadOnlyList<string> Violations { get; init; } = Array.Empty<string>();
    }

    public static class SafeStateCopier
    {
        private const string UsageDirectoryName = "usage";
        private const string SchedulesDirectoryName = "schedules";
        private const string BackupSuffix = ".backup.json";

        private static readonly HashSet<string> AllowedRelativeFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "state.json",
            "links.json",
            "preferences.json",
            "wpf-theme.json",
            "sync-cache.json",
            "usage/trae-usage-latest.json",
            "usage/settings.json"
        };

        private static readonly HashSet<string> ForbiddenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "trae-credentials.json",
            "trae-browser-profile"
        };

        public static SafeStateCopyResult Copy(
            string sourceDir,
            string destinationDir,
            bool includeBackups = false)
        {
            if (string.IsNullOrWhiteSpace(sourceDir))
            {
                throw new ArgumentException("Source directory cannot be empty.", nameof(sourceDir));
            }

            if (string.IsNullOrWhiteSpace(destinationDir))
            {
                throw new ArgumentException("Destination directory cannot be empty.", nameof(destinationDir));
            }

            string fullSource = StartupPathGuard.NormalizeStateDirectory(sourceDir);
            string fullDestination = StartupPathGuard.NormalizeStateDirectory(destinationDir);
            ReparsePointGuard.ValidatePath(fullSource);
            ReparsePointGuard.ValidatePath(fullDestination);

            if (!Directory.Exists(fullSource))
            {
                throw new DirectoryNotFoundException($"Source state directory does not exist: {fullSource}");
            }

            if (IsSameOrSubdirectory(fullSource, fullDestination))
            {
                throw new ArgumentException(
                    "Destination directory cannot be the same as or inside the source directory.",
                    nameof(destinationDir));
            }

            Directory.CreateDirectory(fullDestination);

            var copied = new List<string>();
            var skipped = new List<string>();

            CopyDirectoryFiltered(new DirectoryInfo(fullSource), prefix: string.Empty, fullDestination, includeBackups, copied, skipped);

            var violations = new List<string>();
            VerifyDestinationClean(new DirectoryInfo(fullDestination), prefix: string.Empty, violations);

            copied.Sort(StringComparer.OrdinalIgnoreCase);
            skipped.Sort(StringComparer.OrdinalIgnoreCase);
            violations.Sort(StringComparer.OrdinalIgnoreCase);

            return new SafeStateCopyResult
            {
                CopiedFiles = copied.AsReadOnly(),
                SkippedEntries = skipped.AsReadOnly(),
                VerifiedClean = violations.Count == 0,
                Violations = violations.AsReadOnly()
            };
        }

        /// <summary>Creates a SQLite snapshot at destinationDir/usage/usage.db.</summary>
        /// <remarks>The destination database must be new. SQLite opens the source database read-only.</remarks>
        public static void BackupUsageDatabase(string sourceDir, string destinationDir)
        {
            string source = Path.Combine(StartupPathGuard.NormalizeStateDirectory(sourceDir), UsageDirectoryName, "usage.db");
            string destination = Path.Combine(StartupPathGuard.NormalizeStateDirectory(destinationDir), UsageDirectoryName, "usage.db");
            UsageDatabaseBackup.Create(source, destination);
        }

        private static void CopyDirectoryFiltered(
            DirectoryInfo currentDir,
            string prefix,
            string fullDestination,
            bool includeBackups,
            List<string> copied,
            List<string> skipped)
        {
            ReparsePointGuard.ValidatePath(currentDir.FullName);
            foreach (FileSystemInfo entry in currentDir.EnumerateFileSystemInfos())
            {
                string relativePath = string.IsNullOrEmpty(prefix)
                    ? entry.Name
                    : prefix + "/" + entry.Name;

                if (IsReparsePoint(entry))
                {
                    skipped.Add(relativePath);
                    continue;
                }

                if (entry is DirectoryInfo subDir)
                {
                    if (IsForbiddenName(entry.Name))
                    {
                        skipped.Add(relativePath);
                        continue;
                    }

                    if (string.IsNullOrEmpty(prefix) &&
                        string.Equals(entry.Name, UsageDirectoryName, StringComparison.OrdinalIgnoreCase))
                    {
                        CopyDirectoryFiltered(subDir, UsageDirectoryName, fullDestination, includeBackups, copied, skipped);
                        continue;
                    }

                    if (string.IsNullOrEmpty(prefix) &&
                        string.Equals(entry.Name, SchedulesDirectoryName, StringComparison.OrdinalIgnoreCase))
                    {
                        CopyDirectoryFiltered(subDir, SchedulesDirectoryName, fullDestination, includeBackups, copied, skipped);
                        continue;
                    }

                    skipped.Add(relativePath);
                    continue;
                }

                if (IsForbiddenRelativePath(relativePath) || !IsAllowListedRelativePath(relativePath, includeBackups))
                {
                    skipped.Add(relativePath);
                    continue;
                }

                string targetPath = Path.Combine(fullDestination, relativePath);
                ReparsePointGuard.ValidatePath(targetPath);
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                ReparsePointGuard.ValidatePath(entry.FullName);
                ReparsePointGuard.ValidatePath(targetPath);
                File.Copy(entry.FullName, targetPath, overwrite: true);
                copied.Add(relativePath);
            }
        }

        private static void VerifyDestinationClean(
            DirectoryInfo currentDir,
            string prefix,
            List<string> violations)
        {
            ReparsePointGuard.ValidatePath(currentDir.FullName);
            if (!currentDir.Exists)
            {
                return;
            }

            foreach (FileSystemInfo entry in currentDir.EnumerateFileSystemInfos())
            {
                string relativePath = string.IsNullOrEmpty(prefix)
                    ? entry.Name
                    : prefix + "/" + entry.Name;

                if (IsReparsePoint(entry) || IsForbiddenRelativePath(relativePath))
                {
                    violations.Add(relativePath);
                    continue;
                }

                if (entry is DirectoryInfo subDir)
                {
                    VerifyDestinationClean(subDir, relativePath, violations);
                }
            }
        }

        private static bool IsAllowListedRelativePath(string relativePath, bool includeBackups)
        {
            if (AllowedRelativeFiles.Contains(relativePath))
            {
                return true;
            }

            const string schedulePrefix = SchedulesDirectoryName + "/";
            if (relativePath.StartsWith(schedulePrefix, StringComparison.OrdinalIgnoreCase))
            {
                const string scheduleBackupSuffix = ".bak";
                string name = relativePath.Substring(schedulePrefix.Length);
                if (name.Contains('/'))
                    return false;
                if (IsAllowListedScheduleFileName(name))
                    return true;
                return includeBackups && name.EndsWith(scheduleBackupSuffix, StringComparison.OrdinalIgnoreCase) &&
                    IsAllowListedScheduleFileName(name.Substring(0, name.Length - scheduleBackupSuffix.Length));
            }

            if (includeBackups && relativePath.EndsWith(BackupSuffix, StringComparison.OrdinalIgnoreCase))
            {
                int slashIndex = relativePath.IndexOf('/');
                if (slashIndex < 0)
                {
                    return true;
                }

                string dirPart = relativePath.Substring(0, slashIndex);
                bool singleLevel = relativePath.IndexOf('/', slashIndex + 1) < 0;
                return singleLevel && string.Equals(dirPart, UsageDirectoryName, StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }

        private static bool IsAllowListedScheduleFileName(string name)
        {
            return name.Length > 0 && !name.Contains('/') &&
                (string.Equals(name, "current.json", StringComparison.OrdinalIgnoreCase) ||
                 (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                  (name.StartsWith("plan-", StringComparison.OrdinalIgnoreCase) ||
                   name.StartsWith("template-", StringComparison.OrdinalIgnoreCase))));
        }

        private static bool IsForbiddenRelativePath(string relativePath)
        {
            string[] segments = relativePath.Split('/');
            foreach (string segment in segments)
            {
                if (IsForbiddenName(segment))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsForbiddenName(string name)
        {
            if (ForbiddenNames.Contains(name))
            {
                return true;
            }

            if (name.Contains("credential", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".lock.info", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".db-journal", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static bool IsReparsePoint(FileSystemInfo entry)
        {
            return (entry.Attributes & FileAttributes.ReparsePoint) != 0;
        }

        private static bool IsSameOrSubdirectory(string rootDir, string candidateDir)
        {
            if (string.Equals(rootDir, candidateDir, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string rootWithSeparator = Path.EndsInDirectorySeparator(rootDir)
                ? rootDir
                : rootDir + Path.DirectorySeparatorChar;
            return candidateDir.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
        }
    }
}
