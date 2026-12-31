using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;
using Workbench.Core.Shell;

namespace Workbench.Core.Nand
{
    public sealed class NandFolderScanner : INandFolderScanner
    {
        private readonly INandSessionParser _sessionParser;

        public NandFolderScanner()
            : this(new NandSessionParser())
        {
        }

        public NandFolderScanner(INandSessionParser sessionParser)
        {
            _sessionParser = sessionParser ?? throw new ArgumentNullException(nameof(sessionParser));
        }

        public Task<NandFolderScanResult> ScanFolderAsync(
            string folderPath,
            IEnumerable<string>? existingPaths,
            string? selectedJsonPath,
            string? planRoot,
            CancellationToken cancellationToken = default)
        {
            string[] roots = string.IsNullOrWhiteSpace(folderPath)
                ? Array.Empty<string>()
                : new[] { folderPath };
            return ScanFoldersAsync(roots, existingPaths, selectedJsonPath, planRoot, cancellationToken);
        }

        public Task<NandFolderScanResult> ScanFoldersAsync(
            IReadOnlyList<string> folderPaths,
            IEnumerable<string>? existingPaths,
            string? selectedJsonPath,
            string? planRoot,
            CancellationToken cancellationToken = default)
        {
            return Task.Run(() => ScanCore(folderPaths, existingPaths, selectedJsonPath, planRoot, cancellationToken));
        }

        private sealed class RootDiscoveryResult
        {
            public List<string> Files { get; } = new List<string>();
            public List<string> SkippedDirs { get; } = new List<string>();
            public bool Cancelled { get; set; }
        }

        private static string? NormalizeFolderRoot(string? folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath))
            {
                return null;
            }

            string full;
            try
            {
                full = Path.GetFullPath(folderPath.Trim().Trim('"'));
            }
            catch
            {
                return null;
            }

            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root))
            {
                while (full.Length > root.Length && (full.EndsWith('\\') || full.EndsWith('/')))
                {
                    full = full.Substring(0, full.Length - 1);
                }
            }

            return full;
        }

        private static RootDiscoveryResult DiscoverFilesInRoot(string rootFull, CancellationToken cancellationToken)
        {
            var result = new RootDiscoveryResult();
            if (cancellationToken.IsCancellationRequested)
            {
                result.Cancelled = true;
                return result;
            }

            // Validate before probing Directory.Exists so we never follow a reparse ancestor or root link.
            try
            {
                ReparsePointGuard.ValidatePath(rootFull);
            }
            catch (IOException)
            {
                result.SkippedDirs.Add(rootFull);
                return result;
            }
            catch (UnauthorizedAccessException)
            {
                result.SkippedDirs.Add(rootFull);
                return result;
            }

            if (!Directory.Exists(rootFull))
            {
                return result;
            }

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>();
            visited.Add(rootFull);
            pending.Push(rootFull);

            while (pending.Count > 0)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    result.Cancelled = true;
                    break;
                }

                string dir = pending.Pop();
                try
                {
                    foreach (string file in Directory.GetFiles(dir, "session*.dat"))
                    {
                        result.Files.Add(Path.GetFullPath(file));
                    }
                }
                catch
                {
                    result.SkippedDirs.Add(dir);
                }

                try
                {
                    foreach (string child in Directory.GetDirectories(dir))
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            result.Cancelled = true;
                            break;
                        }

                        try
                        {
                            FileAttributes attrs = File.GetAttributes(child);
                            if ((attrs & FileAttributes.ReparsePoint) != 0)
                            {
                                continue;
                            }

                            string childFull = Path.GetFullPath(child);
                            if (visited.Add(childFull))
                            {
                                pending.Push(childFull);
                            }
                        }
                        catch
                        {
                            result.SkippedDirs.Add(child);
                        }
                    }
                }
                catch
                {
                    result.SkippedDirs.Add(dir);
                }
            }

            return result;
        }

        private NandFolderScanResult ScanCore(
            IReadOnlyList<string>? folderPaths,
            IEnumerable<string>? existingPaths,
            string? selectedJsonPath,
            string? planRoot,
            CancellationToken cancellationToken)
        {
            var cleanRoots = new List<string>();
            var seenRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (folderPaths != null)
            {
                foreach (string? raw in folderPaths)
                {
                    string? normalized = NormalizeFolderRoot(raw);
                    if (!string.IsNullOrEmpty(normalized) && seenRoots.Add(normalized))
                    {
                        cleanRoots.Add(normalized);
                    }
                }
            }

            var files = new List<string>();
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skippedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool cancelled = cancellationToken.IsCancellationRequested;

            if (!cancelled && cleanRoots.Count > 0)
            {
                var perRoot = new RootDiscoveryResult[cleanRoots.Count];
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(cleanRoots.Count, 4)
                };
                Parallel.For(0, cleanRoots.Count, options, i =>
                {
                    perRoot[i] = DiscoverFilesInRoot(cleanRoots[i], cancellationToken);
                });

                for (int i = 0; i < perRoot.Length; i++)
                {
                    RootDiscoveryResult? part = perRoot[i];
                    if (part == null)
                    {
                        continue;
                    }

                    if (part.Cancelled)
                    {
                        cancelled = true;
                    }

                    foreach (string f in part.Files)
                    {
                        if (seenFiles.Add(f))
                        {
                            files.Add(f);
                        }
                    }

                    foreach (string d in part.SkippedDirs)
                    {
                        skippedDirs.Add(d);
                    }
                }
            }

            if (cancelled || cancellationToken.IsCancellationRequested)
            {
                return new NandFolderScanResult
                {
                    Items = new List<NandImportedSegmentItem>(),
                    ScannedCount = files.Count,
                    SkippedDuplicates = 0,
                    SkippedDirs = skippedDirs.ToList(),
                    FirstJsonPath = !string.IsNullOrEmpty(selectedJsonPath) && File.Exists(selectedJsonPath) ? selectedJsonPath : null,
                    Cancelled = true
                };
            }

            files.Sort((a, b) => string.Compare(a.ToLowerInvariant(), b.ToLowerInvariant(), StringComparison.Ordinal));

            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (existingPaths != null)
            {
                foreach (string existing in existingPaths)
                {
                    if (string.IsNullOrWhiteSpace(existing))
                    {
                        continue;
                    }

                    try
                    {
                        known.Add(Path.GetFullPath(existing));
                    }
                    catch
                    {
                        // Ignore malformed pre-existing paths.
                    }
                }
            }

            var items = new List<NandImportedSegmentItem>();
            var lookups = new Dictionary<(string Script, string Dir, string Selected, string Root), string?>(EqualityComparer<(string, string, string, string)>.Default);
            string? firstJson = !string.IsNullOrEmpty(selectedJsonPath) && File.Exists(selectedJsonPath) ? selectedJsonPath : null;
            int skippedDuplicates = 0;

            foreach (string path in files)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                string full = Path.GetFullPath(path);
                if (!known.Add(full))
                {
                    skippedDuplicates++;
                    continue;
                }

                NandSessionHeader? header = null;
                string? headerError = null;
                try
                {
                    header = _sessionParser.ReadHeader(path);
                }
                catch (Exception ex)
                {
                    headerError = ex.Message;
                }

                string? foundJson = null;
                if (header != null && !string.IsNullOrEmpty(header.Script))
                {
                    var key = (header.Script, header.Dir, selectedJsonPath ?? string.Empty, planRoot ?? string.Empty);
                    if (!lookups.TryGetValue(key, out foundJson))
                    {
                        try
                        {
                            foundJson = _sessionParser.FindSessionPlanPath(header, selectedJsonPath, planRoot);
                        }
                        catch
                        {
                            foundJson = null;
                        }

                        lookups[key] = foundJson;
                    }

                    if (string.IsNullOrEmpty(firstJson) && !string.IsNullOrEmpty(foundJson))
                    {
                        firstJson = foundJson;
                    }
                }

                string? scriptName = null;
                if (header != null && !string.IsNullOrEmpty(header.Script))
                {
                    try
                    {
                        scriptName = Path.GetFileName(header.Script);
                    }
                    catch
                    {
                        scriptName = null;
                    }
                }

                items.Add(new NandImportedSegmentItem
                {
                    SessionPath = path,
                    JsonPath = foundJson,
                    Die = header?.Die,
                    ScriptName = scriptName,
                    HeaderError = headerError
                });
            }

            return new NandFolderScanResult
            {
                Items = items,
                ScannedCount = files.Count,
                SkippedDuplicates = skippedDuplicates,
                SkippedDirs = skippedDirs.ToList(),
                FirstJsonPath = firstJson,
                Cancelled = cancelled
            };
        }
    }
}
