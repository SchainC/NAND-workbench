using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Workbench.Core.Contracts;

namespace Workbench.Core.Usage.Storage
{
    public sealed class ClaudeUsageScanner : IClaudeUsageScanner
    {
        public const int CanonicalVersion = 4;
        internal const int MaxLineBytes = 4 * 1024 * 1024;
        internal const int MaxWarnings = 100;

        private const int BoundaryBytes = 4096;
        private const int StreamBufferSize = 65536;
        private const uint ReadDirectory = 0x81; // FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES
        private const uint GenericRead = 0x80000000;
        private const uint OpenExisting = 3;
        private const uint BackupSemantics = 0x02000000;
        private const uint OpenReparsePoint = 0x00200000;

        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        public string GetDefaultRoot()
        {
            string? config = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (!string.IsNullOrWhiteSpace(config))
            {
                return Path.Combine(config, "projects");
            }

            string? profile = Environment.GetEnvironmentVariable("USERPROFILE");
            if (string.IsNullOrWhiteSpace(profile))
            {
                return string.Empty;
            }

            return Path.Combine(profile, ".claude", "projects");
        }

        public UsageEventRecord? ParseUsageLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!root.TryGetProperty("type", out JsonElement typeEl) ||
                typeEl.ValueKind != JsonValueKind.String ||
                !string.Equals(typeEl.GetString(), "assistant", StringComparison.Ordinal))
            {
                return null;
            }

            if (!root.TryGetProperty("message", out JsonElement messageEl) || messageEl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? id = GetNonWhitespaceString(messageEl, "id");
            string? timestamp = GetNonWhitespaceString(root, "timestamp");
            string? model = GetNonWhitespaceString(messageEl, "model");
            if (id == null || timestamp == null || model == null ||
                !messageEl.TryGetProperty("usage", out JsonElement usageEl) ||
                usageEl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!DateTimeOffset.TryParse(timestamp, Invariant, DateTimeStyles.RoundtripKind, out DateTimeOffset parsedTime))
            {
                return null;
            }

            DateTimeOffset utcTime = parsedTime.ToUniversalTime();

            if (!TryGetTokenCount(usageEl, "input_tokens", allowNull: false, out long? inputTokens) ||
                !TryGetTokenCount(usageEl, "output_tokens", allowNull: false, out long? outputTokens) ||
                !TryGetTokenCount(usageEl, "cache_creation_input_tokens", allowNull: true, out long? cacheWrite) ||
                !TryGetTokenCount(usageEl, "cache_read_input_tokens", allowNull: true, out long? cacheRead))
            {
                return null;
            }

            bool knownBreakdown = cacheWrite.HasValue && cacheRead.HasValue;
            long? write1h = null;

            if (usageEl.TryGetProperty("cache_creation", out JsonElement creationEl) &&
                creationEl.ValueKind != JsonValueKind.Null &&
                creationEl.ValueKind != JsonValueKind.Undefined)
            {
                if (creationEl.ValueKind == JsonValueKind.Object)
                {
                    bool hasShort = creationEl.TryGetProperty("ephemeral_5m_input_tokens", out JsonElement shortEl) &&
                        shortEl.ValueKind != JsonValueKind.Null;
                    bool hasLong = creationEl.TryGetProperty("ephemeral_1h_input_tokens", out JsonElement longEl) &&
                        longEl.ValueKind != JsonValueKind.Null;

                    if (hasShort || hasLong)
                    {
                        long? shortVal = null;
                        long? longVal = null;
                        if (hasShort && !TryParseStrictNonNegativeTokenCount(shortEl, allowNull: false, out shortVal))
                        {
                            return null;
                        }

                        if (hasLong && !TryParseStrictNonNegativeTokenCount(longEl, allowNull: false, out longVal))
                        {
                            return null;
                        }

                        if (cacheWrite is long writeTotal)
                        {
                            // The store represents the 5m split as the total minus the 1h split.
                            if (longVal is long longTokens && longTokens <= writeTotal &&
                                (shortVal == null || shortVal == writeTotal - longTokens))
                            {
                                write1h = longTokens;
                            }
                            else if (longVal == null && shortVal is long shortTokens && shortTokens <= writeTotal)
                            {
                                write1h = writeTotal - shortTokens;
                            }
                        }
                    }
                }
            }

            decimal total = (decimal)inputTokens!.Value + outputTokens!.Value + (cacheWrite ?? 0L) + (cacheRead ?? 0L);
            if (total == 0m)
            {
                return null;
            }

            string sessionId = string.Empty;
            if (root.TryGetProperty("sessionId", out JsonElement sidEl) && sidEl.ValueKind == JsonValueKind.String)
            {
                sessionId = sidEl.GetString() ?? string.Empty;
            }

            string? stopReason = null;
            if (messageEl.TryGetProperty("stop_reason", out JsonElement stopEl) && stopEl.ValueKind == JsonValueKind.String)
            {
                stopReason = stopEl.GetString();
            }

            return new UsageEventRecord
            {
                Id = id,
                SessionId = sessionId,
                SessionIdKnown = !string.IsNullOrWhiteSpace(sessionId),
                TimestampUtc = utcTime.ToString("o", Invariant),
                Model = model,
                InputTokens = inputTokens.Value,
                OutputTokens = outputTokens.Value,
                CacheWriteTokens = cacheWrite,
                CacheReadTokens = cacheRead,
                CacheWrite1hTokens = write1h,
                StopReason = stopReason,
                CacheBreakdownKnown = knownBreakdown,
                IsFinal = !string.IsNullOrWhiteSpace(stopReason)
            };
        }

        public UsageClaudeScanResult Scan(
            string root,
            IReadOnlyDictionary<string, UsageCursorState> cursors,
            CancellationToken cancellationToken = default)
        {
            if (cursors == null)
            {
                throw new ArgumentNullException(nameof(cursors));
            }

            var nextCursors = new Dictionary<string, UsageCursorState>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, UsageCursorState> kv in cursors)
            {
                nextCursors[kv.Key] = kv.Value;
            }

            var rowsById = new Dictionary<string, UsageEventRecord>(StringComparer.Ordinal);
            var warnings = new List<string>();

            using ScanRoot? scanRoot = TryOpenScanRoot(root, out bool reparsePointRejected);
            if (scanRoot == null)
            {
                warnings.Add(reparsePointRejected
                    ? "Claude projects directory was rejected for safety: a reparse point (symbolic link or directory junction) was detected in its path or ancestor directories. 检测到路径或祖先目录包含重解析点（符号链接/目录联接），已出于安全原因拒绝扫描。"
                    : "Claude projects directory is missing or unavailable.");
                return new UsageClaudeScanResult
                {
                    Rows = new List<UsageEventRecord>(),
                    Cursors = nextCursors,
                    Files = 0,
                    Warnings = warnings,
                    Available = false
                };
            }

            List<string> files = DiscoverJsonlFiles(scanRoot);
            foreach (string path in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    using var directories = new DirectoryHandles();
                    scanRoot.PinDescendants(Path.GetDirectoryName(path)!, directories);
                    EnsureOrdinaryComponent(path, directory: false);
                    using SafeFileHandle handle = OpenPath(path, GenericRead, FileShare.ReadWrite | FileShare.Delete, OpenReparsePoint);
                    ValidateJsonlHandle(handle, scanRoot.PhysicalPath);
                    using var stream = new FileStream(handle, FileAccess.Read);
                    long snapshotSize = stream.Length;

                    long mtime = File.GetLastWriteTimeUtc(handle).Ticks;
                    nextCursors.TryGetValue(path, out UsageCursorState? oldCursor);
                    long offset = oldCursor?.Offset ?? 0L;

                    // Replay older cursors once so equal-rank cache facts reach the store.
                    bool rewritten = oldCursor == null
                        || oldCursor.CanonicalVersion < CanonicalVersion
                        || offset < 0
                        || offset > snapshotSize;

                    if (!rewritten && offset > 0 && !string.IsNullOrWhiteSpace(oldCursor!.Boundary))
                    {
                        string boundary = ComputeBoundaryHash(stream, offset);
                        if (!string.Equals(boundary, oldCursor.Boundary, StringComparison.Ordinal))
                        {
                            rewritten = true;
                        }
                    }

                    if (rewritten)
                    {
                        offset = 0L;
                    }

                    if (!rewritten &&
                        oldCursor != null &&
                        oldCursor.Size == snapshotSize &&
                        oldCursor.MtimeUtcTicks == mtime &&
                        offset == snapshotSize)
                    {
                        continue;
                    }

                    long committed = ScanStreamFromOffset(stream, offset, snapshotSize, rowsById, warnings, cancellationToken);
                    string boundaryAfter = ComputeBoundaryHash(stream, committed);
                    nextCursors[path] = new UsageCursorState
                    {
                        CanonicalVersion = CanonicalVersion,
                        Offset = committed,
                        Size = snapshotSize,
                        MtimeUtcTicks = mtime,
                        Boundary = boundaryAfter,
                        UpdatedUtcTicks = DateTime.UtcNow.Ticks
                    };
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    AddWarning(warnings, "A Claude JSONL file could not be read; its previous cursor was retained.");
                }
            }

            List<UsageEventRecord> rows = rowsById.Values
                .OrderBy(r => r.TimestampUtc, StringComparer.Ordinal)
                .ThenBy(r => r.Id, StringComparer.Ordinal)
                .ToList();

            return new UsageClaudeScanResult
            {
                Rows = rows,
                Cursors = nextCursors,
                Files = files.Count,
                Warnings = warnings,
                Available = true
            };
        }

        private long ScanStreamFromOffset(
            FileStream stream,
            long offset,
            long snapshotSize,
            Dictionary<string, UsageEventRecord> rowsById,
            List<string> warnings,
            CancellationToken cancellationToken)
        {
            long remaining = snapshotSize - offset;
            if (remaining <= 0)
            {
                return offset;
            }

            stream.Seek(offset, SeekOrigin.Begin);
            byte[] buffer = new byte[Math.Min(StreamBufferSize, remaining)];
            using var lineBuffer = new MemoryStream();
            long committed = offset;
            long position = offset;
            bool oversized = false;

            void AppendChunk(int start, int length)
            {
                if (oversized || length == 0)
                {
                    return;
                }

                int required = (int)lineBuffer.Length + length;
                if (required > MaxLineBytes)
                {
                    oversized = true;
                    lineBuffer.SetLength(0);
                    return;
                }

                if (required > lineBuffer.Capacity)
                {
                    lineBuffer.Capacity = Math.Max(required, Math.Min(MaxLineBytes, Math.Max(256, 2 * lineBuffer.Capacity)));
                }

                lineBuffer.Write(buffer, start, length);
            }

            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = stream.Read(buffer, 0, toRead);
                if (read <= 0)
                {
                    break;
                }

                remaining -= read;
                int chunkStart = 0;

                for (int i = 0; i < read; i++)
                {
                    if (buffer[i] != (byte)'\n')
                    {
                        continue;
                    }

                    int chunkLen = i - chunkStart;
                    if (!oversized && lineBuffer.Length == 0)
                    {
                        ProcessIfNonEmpty(buffer, chunkStart, chunkLen);
                    }
                    else
                    {
                        AppendChunk(chunkStart, chunkLen);
                        if (oversized)
                        {
                            AddWarning(warnings, "An oversized Claude JSONL line was skipped at its newline.");
                        }
                        else
                        {
                            ProcessIfNonEmpty(lineBuffer.GetBuffer(), 0, (int)lineBuffer.Length);
                        }

                        lineBuffer.SetLength(0);
                        oversized = false;
                    }

                    committed = position + i + 1;
                    chunkStart = i + 1;
                }

                AppendChunk(chunkStart, read - chunkStart);
                position += read;
            }

            if (oversized)
            {
                AddWarning(warnings, "An oversized Claude JSONL line is pending a newline; its cursor was retained at the start of the line.");
            }

            return committed;

            void ProcessIfNonEmpty(byte[] bytes, int start, int length)
            {
                if (length > 0 && bytes[start + length - 1] == (byte)'\r')
                {
                    length--;
                }

                if (length > 0)
                {
                    ProcessLineBytes(bytes, start, length, rowsById, warnings);
                }
            }
        }

        private void ProcessLineBytes(
            byte[] bytes,
            int offset,
            int length,
            Dictionary<string, UsageEventRecord> rowsById,
            List<string> warnings)
        {
            try
            {
                string line = StrictUtf8.GetString(bytes, offset, length);
                UsageEventRecord? row = ParseUsageLine(line);
                if (row == null)
                {
                    return;
                }

                if (!rowsById.TryGetValue(row.Id, out UsageEventRecord? existing) ||
                    (row.IsFinal && !existing.IsFinal) ||
                    (row.IsFinal == existing.IsFinal && row.OutputTokens > existing.OutputTokens))
                {
                    rowsById[row.Id] = row;
                }
                else if (existing.IsFinal == row.IsFinal && existing.OutputTokens == row.OutputTokens &&
                    (existing.CacheWriteTokens ?? 0L) == (row.CacheWriteTokens ?? 0L) &&
                    (existing.CacheReadTokens ?? 0L) == (row.CacheReadTokens ?? 0L) &&
                    (existing.CacheWrite1hTokens == null || row.CacheWrite1hTokens == null ||
                        existing.CacheWrite1hTokens == row.CacheWrite1hTokens))
                {
                    // Keep the winning event. Only merge compatible cache facts, matching the store.
                    existing.CacheWrite1hTokens ??= row.CacheWrite1hTokens;
                    if (row.CacheBreakdownKnown)
                    {
                        existing.CacheWriteTokens ??= row.CacheWriteTokens;
                        existing.CacheReadTokens ??= row.CacheReadTokens;
                        existing.CacheBreakdownKnown = true;
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
            {
                AddWarning(warnings, "A malformed Claude JSONL record was skipped.");
            }
        }

        private static void AddWarning(List<string> warnings, string message)
        {
            if (warnings.Count < MaxWarnings)
            {
                warnings.Add(message);
            }
        }

        private static List<string> DiscoverJsonlFiles(ScanRoot root)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string projectDir in EnumerateEntriesSafe(root, root.FullPath, directories: true))
            {
                foreach (string entry in EnumerateEntriesSafe(root, projectDir, directories: null))
                {
                    FileAttributes attrs;
                    try
                    {
                        attrs = File.GetAttributes(entry);
                    }
                    catch
                    {
                        continue;
                    }

                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        continue;
                    }

                    if ((attrs & FileAttributes.Directory) == 0)
                    {
                        if (string.Equals(Path.GetExtension(entry), ".jsonl", StringComparison.OrdinalIgnoreCase))
                        {
                            found.Add(entry);
                        }

                        continue;
                    }

                    string subagentsDir = Path.Combine(entry, "subagents");
                    AddJsonlFiles(subagentsDir);

                    string workflowsDir = Path.Combine(subagentsDir, "workflows");
                    foreach (string wfDir in EnumerateEntriesSafe(root, workflowsDir, directories: true))
                    {
                        AddJsonlFiles(wfDir);
                    }
                }
            }

            return found.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();

            void AddJsonlFiles(string directory)
            {
                foreach (string file in EnumerateEntriesSafe(root, directory, directories: false))
                {
                    if (string.Equals(Path.GetExtension(file), ".jsonl", StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add(file);
                    }
                }
            }
        }

        private static string[] EnumerateEntriesSafe(ScanRoot root, string directory, bool? directories)
        {
            try
            {
                using var handles = new DirectoryHandles();
                root.PinDescendants(directory, handles);
                return directories switch
                {
                    true => Directory.GetDirectories(directory),
                    false => Directory.GetFiles(directory),
                    null => Directory.GetFileSystemEntries(directory)
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Array.Empty<string>();
            }
        }

        private sealed class ScanRoot(string fullPath, string physicalPath, DirectoryHandles ancestors) : IDisposable
        {
            public string FullPath { get; } = fullPath;
            public string PhysicalPath { get; } = physicalPath;

            public void PinDescendants(string directory, DirectoryHandles handles)
            {
                if (string.Equals(directory, FullPath, StringComparison.Ordinal))
                {
                    return;
                }

                string prefix = DirectoryPrefix(FullPath);
                if (!directory.StartsWith(prefix, StringComparison.Ordinal))
                {
                    throw new IOException("Claude JSONL directory is outside the scan root.");
                }

                handles.PinPath(FullPath, directory[prefix.Length..]);
            }

            public void Dispose() => ancestors.Dispose();
        }

        private static ScanRoot? TryOpenScanRoot(string root, out bool reparsePointRejected)
        {
            reparsePointRejected = false;
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            DirectoryHandles? ancestors = new DirectoryHandles();
            try
            {
                string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                // Device paths can bypass ordinary Win32 path normalization.
                if (fullPath.StartsWith(@"\\?\", StringComparison.Ordinal) || fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
                {
                    return null;
                }

                string volumeRoot = Path.GetPathRoot(fullPath)!;
                SafeFileHandle handle = ancestors.PinDirectory(volumeRoot);
                if (fullPath.Length > volumeRoot.Length)
                {
                    handle = ancestors.PinPath(volumeRoot, fullPath[volumeRoot.Length..]);
                }

                var result = new ScanRoot(fullPath, GetPhysicalPath(handle), ancestors);
                ancestors = null; // Ownership transferred to the scan root.
                return result;
            }
            catch (ReparsePointRejectedException)
            {
                reparsePointRejected = true;
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
            finally
            {
                ancestors?.Dispose();
            }
        }

        private sealed class DirectoryHandles : IDisposable
        {
            private readonly List<SafeFileHandle> _handles = new();

            public SafeFileHandle PinPath(string parent, string relative)
            {
                foreach (string component in relative.Split(Path.DirectorySeparatorChar))
                {
                    parent = Path.Combine(parent, component);
                    PinDirectory(parent);
                }

                return _handles[^1];
            }

            public SafeFileHandle PinDirectory(string directory)
            {
                EnsureOrdinaryComponent(directory, directory: true);
                // Open each component without following its final link, then deny delete sharing
                // so the validated ancestor cannot be swapped out during a descent or read.
                SafeFileHandle handle = OpenPath(directory, ReadDirectory, FileShare.Read, BackupSemantics | OpenReparsePoint);
                try
                {
                    _ = GetOrdinaryHandleInfo(handle, directory: true);
                    _handles.Add(handle);
                    return handle;
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                for (int i = _handles.Count - 1; i >= 0; i--)
                {
                    _handles[i].Dispose();
                }
            }
        }

        private static void EnsureOrdinaryComponent(string path, bool directory)
        {
            EnsureOrdinaryAttributes(File.GetAttributes(path), directory);
        }

        private static void EnsureOrdinaryAttributes(FileAttributes attributes, bool directory)
        {
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new ReparsePointRejectedException("Claude JSONL path contains a reparse point.");
            }

            if (attributes.HasFlag(FileAttributes.Directory) != directory)
            {
                throw new IOException("Claude JSONL path contains an unexpected file type.");
            }
        }

        private sealed class ReparsePointRejectedException(string message) : IOException(message);

        internal static void ValidateJsonlHandle(SafeFileHandle handle, string physicalRoot)
        {
            HandleInfo info = GetOrdinaryHandleInfo(handle, directory: false);
            if (!GetPhysicalPath(handle).StartsWith(DirectoryPrefix(physicalRoot), StringComparison.Ordinal))
            {
                throw new IOException("Claude JSONL file resolves outside the scan root.");
            }

            // A hard link can report an in-root name even though the same file has an outside alias.
            if (info.NumberOfLinks != 1)
            {
                throw new IOException("Claude JSONL file has multiple hard links.");
            }
        }

        private static string DirectoryPrefix(string directory) => Path.EndsInDirectorySeparator(directory)
            ? directory
            : directory + Path.DirectorySeparatorChar;

        internal static string GetPhysicalPath(SafeFileHandle handle)
        {
            // FILE_NAME_NORMALIZED and VOLUME_NAME_DOS (the same namespace for root and files).
            var path = new StringBuilder(512);
            uint length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0);
            if (length >= path.Capacity)
            {
                path = new StringBuilder(checked((int)length + 1));
                length = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0);
            }

            if (length == 0 || length >= path.Capacity)
            {
                throw new IOException("Unable to resolve a Claude JSONL handle.", new Win32Exception());
            }

            return path.ToString();
        }

        private static HandleInfo GetOrdinaryHandleInfo(SafeFileHandle handle, bool directory)
        {
            if (!GetFileInformationByHandle(handle, out HandleInfo info))
            {
                throw new IOException("Unable to validate a Claude JSONL handle.", new Win32Exception());
            }

            EnsureOrdinaryAttributes(info.Attributes, directory);
            return info;
        }

        private static SafeFileHandle OpenPath(string path, uint access, FileShare share, uint flags)
        {
            SafeFileHandle handle = CreateFile(path, access, share, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = new Win32Exception();
                handle.Dispose();
                throw new IOException("Unable to open a Claude JSONL path.", error);
            }

            return handle;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HandleInfo
        {
            public FileAttributes Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr securityAttributes,
            uint creationDisposition, uint flags, IntPtr templateFile);

        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);

        [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

        private static string ComputeBoundaryHash(FileStream stream, long offset)
        {
            int count = (int)Math.Min(BoundaryBytes, Math.Max(0L, offset));
            if (count == 0)
            {
                return Convert.ToHexString(SHA256.HashData(ReadOnlySpan<byte>.Empty));
            }

            byte[] bytes = new byte[count];
            stream.Seek(offset - count, SeekOrigin.Begin);
            int totalRead = 0;
            while (totalRead < count)
            {
                int n = stream.Read(bytes, totalRead, count - totalRead);
                if (n <= 0)
                {
                    throw new IOException("boundary read interrupted");
                }

                totalRead += n;
            }

            return Convert.ToHexString(SHA256.HashData(bytes));
        }

        private static string? GetNonWhitespaceString(JsonElement obj, string propertyName)
        {
            if (!obj.TryGetProperty(propertyName, out JsonElement el) || el.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string? value = el.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static bool TryGetTokenCount(JsonElement obj, string propertyName, bool allowNull, out long? value)
        {
            if (!obj.TryGetProperty(propertyName, out JsonElement el))
            {
                value = null;
                return allowNull;
            }

            return TryParseStrictNonNegativeTokenCount(el, allowNull, out value);
        }

        private static bool TryParseStrictNonNegativeTokenCount(JsonElement el, bool allowNull, out long? value)
        {
            value = null;
            if (el.ValueKind == JsonValueKind.Null)
            {
                return allowNull;
            }

            if (el.ValueKind != JsonValueKind.Number)
            {
                return false;
            }

            if (el.TryGetInt64(out long longVal))
            {
                if (longVal < 0)
                {
                    return false;
                }

                value = longVal;
                return true;
            }

            if (el.TryGetDecimal(out decimal decVal))
            {
                if (decVal < 0m || decimal.Truncate(decVal) != decVal || decVal > long.MaxValue)
                {
                    return false;
                }

                value = (long)decVal;
                return true;
            }

            return false;
        }
    }
}
