using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Workbench.Core.Contracts;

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
            return Task.Run(() => ScanCore(folderPath, existingPaths, selectedJsonPath, planRoot, cancellationToken));
        }

        private NandFolderScanResult ScanCore(
            string folderPath,
            IEnumerable<string>? existingPaths,
            string? selectedJsonPath,
            string? planRoot,
            CancellationToken cancellationToken)
        {
            var files = new List<string>();
            var skippedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool cancelled = false;

            if (!string.IsNullOrEmpty(folderPath) && Directory.Exists(folderPath))
            {
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var pending = new Stack<string>();
                string rootFull = Path.GetFullPath(folderPath);
                visited.Add(rootFull);
                pending.Push(rootFull);

                while (pending.Count > 0)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        cancelled = true;
                        break;
                    }

                    string dir = pending.Pop();
                    try
                    {
                        foreach (string file in Directory.GetFiles(dir, "session*.dat"))
                        {
                            files.Add(Path.GetFullPath(file));
                        }
                    }
                    catch
                    {
                        skippedDirs.Add(dir);
                    }

                    try
                    {
                        foreach (string child in Directory.GetDirectories(dir))
                        {
                            if (cancellationToken.IsCancellationRequested)
                            {
                                cancelled = true;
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
                                skippedDirs.Add(child);
                            }
                        }
                    }
                    catch
                    {
                        skippedDirs.Add(dir);
                    }
                }
            }

            if (cancelled)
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
