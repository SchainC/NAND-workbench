using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using Workbench.Core.Contracts;

namespace Workbench.Core.Usage.Storage
{
    public sealed class ClaudeUsageScanner : IClaudeUsageScanner
    {
        public const int CanonicalVersion = 3;

        private const int BoundaryBytes = 4096;
        private const int StreamBufferSize = 65536;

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

                        if (shortVal.HasValue && longVal.HasValue && cacheWrite.HasValue)
                        {
                            decimal ttlSum = (decimal)shortVal.Value + longVal.Value;
                            if (ttlSum == cacheWrite.Value)
                            {
                                write1h = longVal.Value;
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

            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root) || IsReparsePoint(root))
            {
                warnings.Add("Claude projects directory is missing or unavailable.");
                return new UsageClaudeScanResult
                {
                    Rows = new List<UsageEventRecord>(),
                    Cursors = nextCursors,
                    Files = 0,
                    Warnings = warnings,
                    Available = false
                };
            }

            List<string> files = DiscoverJsonlFiles(root);
            foreach (string path in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (IsReparsePoint(path))
                    {
                        throw new IOException("reparse point");
                    }

                    using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    long snapshotSize = stream.Length;
                    if (IsReparsePoint(path))
                    {
                        throw new IOException("reparse point");
                    }

                    long mtime = File.GetLastWriteTimeUtc(path).Ticks;
                    nextCursors.TryGetValue(path, out UsageCursorState? oldCursor);
                    long offset = oldCursor?.Offset ?? 0L;

                    // Replay v1/v2 cursors once so equal-rank cache facts reach the store.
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
                    warnings.Add("A Claude JSONL file could not be read; its previous cursor was retained.");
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
            long lineStartOffset = offset;
            long position = offset;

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
                    if (lineBuffer.Length == 0)
                    {
                        int trimmedLen = chunkLen;
                        if (trimmedLen > 0 && buffer[chunkStart + trimmedLen - 1] == (byte)'\r')
                        {
                            trimmedLen--;
                        }

                        if (trimmedLen > 0)
                        {
                            ProcessLineBytes(buffer, chunkStart, trimmedLen, rowsById, warnings);
                        }
                    }
                    else
                    {
                        if (chunkLen > 0)
                        {
                            lineBuffer.Write(buffer, chunkStart, chunkLen);
                        }

                        byte[] lineBytes = lineBuffer.GetBuffer();
                        int trimmedLen = (int)lineBuffer.Length;
                        if (trimmedLen > 0 && lineBytes[trimmedLen - 1] == (byte)'\r')
                        {
                            trimmedLen--;
                        }

                        if (trimmedLen > 0)
                        {
                            ProcessLineBytes(lineBytes, 0, trimmedLen, rowsById, warnings);
                        }

                        lineBuffer.SetLength(0);
                    }

                    committed = position + i + 1;
                    lineStartOffset = committed;
                    chunkStart = i + 1;
                }

                if (chunkStart < read)
                {
                    lineBuffer.Write(buffer, chunkStart, read - chunkStart);
                }

                position += read;
            }

            _ = lineStartOffset;
            return committed;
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
            }
            catch
            {
                warnings.Add("A malformed Claude JSONL record was skipped.");
            }
        }

        private static List<string> DiscoverJsonlFiles(string root)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (IsReparsePoint(root))
            {
                return new List<string>();
            }

            foreach (string projectDir in EnumerateEntriesSafe(root, directories: true))
            {
                if (IsReparsePoint(projectDir))
                {
                    continue;
                }

                foreach (string entry in EnumerateFileSystemEntriesSafe(projectDir))
                {
                    if (IsReparsePoint(entry))
                    {
                        continue;
                    }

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
                    if (!Directory.Exists(subagentsDir) || IsReparsePoint(subagentsDir))
                    {
                        continue;
                    }

                    foreach (string agentFile in EnumerateEntriesSafe(subagentsDir, directories: false))
                    {
                        if (!IsReparsePoint(agentFile) &&
                            string.Equals(Path.GetExtension(agentFile), ".jsonl", StringComparison.OrdinalIgnoreCase))
                        {
                            found.Add(agentFile);
                        }
                    }

                    string workflowsDir = Path.Combine(subagentsDir, "workflows");
                    if (!Directory.Exists(workflowsDir) || IsReparsePoint(workflowsDir))
                    {
                        continue;
                    }

                    foreach (string wfDir in EnumerateEntriesSafe(workflowsDir, directories: true))
                    {
                        if (IsReparsePoint(wfDir))
                        {
                            continue;
                        }

                        foreach (string wfFile in EnumerateEntriesSafe(wfDir, directories: false))
                        {
                            if (!IsReparsePoint(wfFile) &&
                                string.Equals(Path.GetExtension(wfFile), ".jsonl", StringComparison.OrdinalIgnoreCase))
                            {
                                found.Add(wfFile);
                            }
                        }
                    }
                }
            }

            return found.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static IEnumerable<string> EnumerateEntriesSafe(string dir, bool directories)
        {
            try
            {
                return directories ? Directory.GetDirectories(dir) : Directory.GetFiles(dir);
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        private static IEnumerable<string> EnumerateFileSystemEntriesSafe(string dir)
        {
            try
            {
                return Directory.GetFileSystemEntries(dir);
            }
            catch
            {
                return Array.Empty<string>();
            }
        }

        private static bool IsReparsePoint(string path)
        {
            try
            {
                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return true;
            }
        }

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
