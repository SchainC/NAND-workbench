using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Workbench.Core.Usage.Storage
{
    public static class UsageSqliteClient
    {
        private const int SqliteOk = 0;
        private const int SqliteRow = 100;
        private const int SqliteDone = 101;
        private const int SqliteOpenReadWrite = 0x00000002;
        private const int SqliteOpenCreate = 0x00000004;
        private const int SqliteOpenFullMutex = 0x00010000;
        private const int SqliteInteger = 1;
        private const int SqliteFloat = 2;
        private const int SqliteNull = 5;
        private const int BusyTimeoutMs = 5000;
        private const int MaxErrorBytes = 65536;

        private static readonly IntPtr SqliteTransient = new IntPtr(-1);
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly UTF8Encoding LossyUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);
        private static readonly byte[] EmptyBuffer = new byte[1];

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_close_v2(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_errmsg(IntPtr db);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, IntPtr tail);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_step(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_finalize(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_null(IntPtr stmt, int index);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_double(IntPtr stmt, int index, double value);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_bind_text(IntPtr stmt, int index, byte[] value, int nByte, IntPtr destructor);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_count(IntPtr stmt);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_name(IntPtr stmt, int col);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_type(IntPtr stmt, int col);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern long sqlite3_column_int64(IntPtr stmt, int col);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern double sqlite3_column_double(IntPtr stmt, int col);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);

        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int sqlite3_column_bytes(IntPtr stmt, int col);

        private sealed class SqliteConnection : IDisposable
        {
            public IntPtr Handle;

            public SqliteConnection(string path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    throw new ArgumentException("SQLite path is required.", nameof(path));
                }

                byte[] pathBytes = EncodeNullTerminatedUtf8(path);
                int rc = sqlite3_open_v2(
                    pathBytes,
                    out Handle,
                    SqliteOpenReadWrite | SqliteOpenCreate | SqliteOpenFullMutex,
                    IntPtr.Zero);
                if (rc != SqliteOk)
                {
                    string message = GetError();
                    Dispose();
                    throw new InvalidOperationException("SQLite open failed: " + message);
                }

                sqlite3_busy_timeout(Handle, BusyTimeoutMs);
            }

            public string GetError()
            {
                return Handle == IntPtr.Zero ? "no handle" : ReadUtf8Z(sqlite3_errmsg(Handle), strict: false);
            }

            public void Dispose()
            {
                if (Handle != IntPtr.Zero)
                {
                    sqlite3_close_v2(Handle);
                    Handle = IntPtr.Zero;
                }
            }
        }

        public static void Execute(string path, string sql, object?[]? args = null)
        {
            RunNative(() =>
            {
                using var db = new SqliteConnection(path);
                RunNonQuery(db, sql, args, "SQLite execute failed");
            });
        }

        public static void Batch(string path, IReadOnlyList<string> sql, IReadOnlyList<object?[]?>? args = null)
        {
            if (sql == null)
            {
                throw new ArgumentNullException(nameof(sql));
            }

            RunNative(() =>
            {
                using var db = new SqliteConnection(path);
                RunNonQuery(db, "BEGIN IMMEDIATE", null, "SQLite transaction failed");
                try
                {
                    for (int i = 0; i < sql.Count; i++)
                    {
                        object?[]? statementArgs = args == null || i >= args.Count ? null : args[i];
                        RunNonQuery(db, sql[i], statementArgs, "SQLite transaction failed");
                    }

                    RunNonQuery(db, "COMMIT", null, "SQLite transaction failed");
                }
                catch
                {
                    TryRollback(db);
                    throw;
                }
            });
        }

        public static List<Dictionary<string, object?>> Query(string path, string sql, object?[]? args = null)
        {
            return RunNative(() =>
            {
                using var db = new SqliteConnection(path);
                return QueryOne(db, sql, args);
            });
        }

        public static List<Dictionary<string, object?>>[] QueryBatch(
            string path,
            IReadOnlyList<string> sql,
            IReadOnlyList<object?[]?>? args = null)
        {
            if (sql == null)
            {
                throw new ArgumentNullException(nameof(sql));
            }

            return RunNative(() =>
            {
                using var db = new SqliteConnection(path);
                RunNonQuery(db, "BEGIN", null, "SQLite transaction failed");
                try
                {
                    var results = new List<Dictionary<string, object?>>[sql.Count];
                    for (int i = 0; i < sql.Count; i++)
                    {
                        object?[]? statementArgs = args == null || i >= args.Count ? null : args[i];
                        results[i] = QueryOne(db, sql[i], statementArgs);
                    }

                    RunNonQuery(db, "COMMIT", null, "SQLite transaction failed");
                    return results;
                }
                catch
                {
                    TryRollback(db);
                    throw;
                }
            });
        }

        private static void RunNative(Action action)
        {
            try
            {
                action();
            }
            catch (DllNotFoundException ex)
            {
                throw new InvalidOperationException(
                    "Windows inbox SQLite library winsqlite3.dll is unavailable; usage storage is disabled.",
                    ex);
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new InvalidOperationException(
                    "Windows inbox SQLite library winsqlite3.dll is incompatible; usage storage is disabled.",
                    ex);
            }
        }

        private static T RunNative<T>(Func<T> func)
        {
            try
            {
                return func();
            }
            catch (DllNotFoundException ex)
            {
                throw new InvalidOperationException(
                    "Windows inbox SQLite library winsqlite3.dll is unavailable; usage storage is disabled.",
                    ex);
            }
            catch (EntryPointNotFoundException ex)
            {
                throw new InvalidOperationException(
                    "Windows inbox SQLite library winsqlite3.dll is incompatible; usage storage is disabled.",
                    ex);
            }
        }

        private static void TryRollback(SqliteConnection db)
        {
            try
            {
                RunNonQuery(db, "ROLLBACK", null, "SQLite rollback failed");
            }
            catch
            {
                // Preserve the original failure.
            }
        }

        private static IntPtr Prepare(SqliteConnection db, string sql)
        {
            byte[] sqlBytes = StrictUtf8.GetBytes(sql);
            int rc = sqlite3_prepare_v2(db.Handle, sqlBytes, sqlBytes.Length, out IntPtr stmt, IntPtr.Zero);
            if (rc != SqliteOk)
            {
                throw new InvalidOperationException("SQLite prepare failed: " + db.GetError());
            }

            return stmt;
        }

        private static void Bind(SqliteConnection db, IntPtr stmt, object?[]? args)
        {
            if (args == null)
            {
                return;
            }

            for (int i = 0; i < args.Length; i++)
            {
                object? value = args[i];
                int rc;
                if (value == null || value == DBNull.Value)
                {
                    rc = sqlite3_bind_null(stmt, i + 1);
                }
                else if (value is bool b)
                {
                    rc = sqlite3_bind_int64(stmt, i + 1, b ? 1L : 0L);
                }
                else if (value is byte or sbyte or short or ushort or int or uint or long)
                {
                    rc = sqlite3_bind_int64(stmt, i + 1, Convert.ToInt64(value, CultureInfo.InvariantCulture));
                }
                else if (value is float or double or decimal)
                {
                    rc = sqlite3_bind_double(stmt, i + 1, Convert.ToDouble(value, CultureInfo.InvariantCulture));
                }
                else
                {
                    string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                    byte[] bytes = text.Length == 0 ? EmptyBuffer : StrictUtf8.GetBytes(text);
                    int byteCount = text.Length == 0 ? 0 : bytes.Length;
                    rc = sqlite3_bind_text(stmt, i + 1, bytes, byteCount, SqliteTransient);
                }

                if (rc != SqliteOk)
                {
                    throw new InvalidOperationException("SQLite bind failed: " + db.GetError());
                }
            }
        }

        private static void RunNonQuery(SqliteConnection db, string sql, object?[]? args, string errorPrefix)
        {
            IntPtr stmt = Prepare(db, sql);
            try
            {
                Bind(db, stmt, args);
                int rc = sqlite3_step(stmt);
                if (rc != SqliteDone)
                {
                    string count = args == null ? "null" : args.Length.ToString(CultureInfo.InvariantCulture);
                    throw new InvalidOperationException($"{errorPrefix}: {db.GetError()} [args={count}]");
                }
            }
            finally
            {
                sqlite3_finalize(stmt);
            }
        }

        private static List<Dictionary<string, object?>> QueryOne(SqliteConnection db, string sql, object?[]? args)
        {
            IntPtr stmt = Prepare(db, sql);
            try
            {
                Bind(db, stmt, args);
                var rows = new List<Dictionary<string, object?>>();
                int rc;
                while ((rc = sqlite3_step(stmt)) == SqliteRow)
                {
                    int columnCount = sqlite3_column_count(stmt);
                    var row = new Dictionary<string, object?>(columnCount, StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < columnCount; i++)
                    {
                        int type = sqlite3_column_type(stmt, i);
                        object? value = type switch
                        {
                            SqliteNull => null,
                            SqliteInteger => sqlite3_column_int64(stmt, i),
                            SqliteFloat => sqlite3_column_double(stmt, i),
                            _ => ReadUtf8(sqlite3_column_text(stmt, i), sqlite3_column_bytes(stmt, i), strict: true)
                        };
                        string name = ReadUtf8Z(sqlite3_column_name(stmt, i), strict: true);
                        row[name] = value;
                    }

                    rows.Add(row);
                }

                if (rc != SqliteDone)
                {
                    throw new InvalidOperationException("SQLite query failed: " + db.GetError());
                }

                return rows;
            }
            finally
            {
                sqlite3_finalize(stmt);
            }
        }

        private static byte[] EncodeNullTerminatedUtf8(string value)
        {
            int count = StrictUtf8.GetByteCount(value);
            byte[] bytes = new byte[count + 1];
            StrictUtf8.GetBytes(value, 0, value.Length, bytes, 0);
            bytes[count] = 0;
            return bytes;
        }

        private static string ReadUtf8(IntPtr ptr, int byteCount, bool strict)
        {
            if (ptr == IntPtr.Zero || byteCount <= 0)
            {
                return string.Empty;
            }

            byte[] buffer = new byte[byteCount];
            Marshal.Copy(ptr, buffer, 0, byteCount);
            return (strict ? StrictUtf8 : LossyUtf8).GetString(buffer);
        }

        private static string ReadUtf8Z(IntPtr ptr, bool strict)
        {
            if (ptr == IntPtr.Zero)
            {
                return string.Empty;
            }

            int length = 0;
            while (length < MaxErrorBytes && Marshal.ReadByte(ptr, length) != 0)
            {
                length++;
            }

            return ReadUtf8(ptr, length, strict);
        }
    }
}
