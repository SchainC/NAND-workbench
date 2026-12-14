using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

// Small, parameterized wrapper over the Windows inbox SQLite API.
public static class WbUsageSqlite
{
    private const int SQLITE_OK = 0, SQLITE_ROW = 100, SQLITE_DONE = 101;
    private const int SQLITE_OPEN_READWRITE = 0x00000002, SQLITE_OPEN_CREATE = 0x00000004, SQLITE_OPEN_FULLMUTEX = 0x00010000;
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_close_v2(IntPtr db);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_errmsg(IntPtr db);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_busy_timeout(IntPtr db, int ms);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_prepare_v2(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out IntPtr stmt, IntPtr tail);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_step(IntPtr stmt);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_finalize(IntPtr stmt);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_null(IntPtr stmt, int index);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_double(IntPtr stmt, int index, double value);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_bind_text(IntPtr stmt, int index, byte[] value, int bytes, IntPtr destructor);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_count(IntPtr stmt);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_name(IntPtr stmt, int col);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_type(IntPtr stmt, int col);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern long sqlite3_column_int64(IntPtr stmt, int col);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern double sqlite3_column_double(IntPtr stmt, int col);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] private static extern int sqlite3_column_bytes(IntPtr stmt, int col);

    private static string Utf8(IntPtr p, int n) { if (p == IntPtr.Zero || n <= 0) return ""; byte[] b = new byte[n]; Marshal.Copy(p, b, 0, n); return System.Text.Encoding.UTF8.GetString(b); }
    private static string Utf8z(IntPtr p) { if (p == IntPtr.Zero) return ""; int n=0; while(n<4096 && Marshal.ReadByte(p,n)!=0) n++; return Utf8(p,n); }
    private sealed class Db : IDisposable {
        public IntPtr Handle;
        public Db(string path) { int rc = sqlite3_open_v2(path, out Handle, SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_FULLMUTEX, IntPtr.Zero); if (rc != SQLITE_OK) { string e = Error; Dispose(); throw new InvalidOperationException("SQLite open failed: " + e); } sqlite3_busy_timeout(Handle, 5000); }
        public string Error { get { return Utf8z(sqlite3_errmsg(Handle)); } }
        public void Dispose() { if (Handle != IntPtr.Zero) { sqlite3_close_v2(Handle); Handle = IntPtr.Zero; } }
    }
    private static void Bind(Db db, IntPtr stmt, object[] args) {
        if (args == null) return;
        for (int i=0;i<args.Length;i++) { object v=args[i]; int rc;
            if (v == null || v == DBNull.Value) rc=sqlite3_bind_null(stmt,i+1);
            else if (v is bool) rc=sqlite3_bind_int64(stmt,i+1,(bool)v?1:0);
            else if (v is byte || v is short || v is int || v is long) rc=sqlite3_bind_int64(stmt,i+1,Convert.ToInt64(v));
            else if (v is float || v is double || v is decimal) rc=sqlite3_bind_double(stmt,i+1,Convert.ToDouble(v,System.Globalization.CultureInfo.InvariantCulture));
            else { byte[] b=System.Text.Encoding.UTF8.GetBytes(Convert.ToString(v,System.Globalization.CultureInfo.InvariantCulture)); rc=sqlite3_bind_text(stmt,i+1,b,b.Length,new IntPtr(-1)); }
            if (rc != SQLITE_OK) throw new InvalidOperationException("SQLite bind failed: "+db.Error);
        }
    }
    public static void Execute(string path, string sql, object[] args) { using (Db db=new Db(path)) { IntPtr s; Check(db,sqlite3_prepare_v2(db.Handle,sql,-1,out s,IntPtr.Zero)); try { Bind(db,s,args); int rc=sqlite3_step(s); if(rc!=SQLITE_DONE) throw new InvalidOperationException("SQLite execute failed: "+db.Error); } finally { sqlite3_finalize(s); } } }
    public static void Batch(string path, string[] sql, object[][] args) { using (Db db=new Db(path)) { RunOne(db,"BEGIN IMMEDIATE",null); try { for(int i=0;i<sql.Length;i++) RunOne(db,sql[i],args==null||i>=args.Length?null:args[i]); RunOne(db,"COMMIT",null); } catch { try { RunOne(db,"ROLLBACK",null); } catch {} throw; } } }
    private static void RunOne(Db db,string sql,object[] args) { IntPtr s; Check(db,sqlite3_prepare_v2(db.Handle,sql,-1,out s,IntPtr.Zero)); try { Bind(db,s,args); int rc=sqlite3_step(s); if(rc!=SQLITE_DONE) throw new InvalidOperationException("SQLite transaction failed: "+db.Error+" [args="+(args==null?"null":args.Length.ToString())+"]"); } finally { sqlite3_finalize(s); } }
    public static List<Dictionary<string,object>> Query(string path, string sql, object[] args) { using (Db db=new Db(path)) return QueryOne(db,sql,args); }
    public static List<Dictionary<string,object>>[] QueryBatch(string path,string[] sql,object[][] args) { using (Db db=new Db(path)) { RunOne(db,"BEGIN",null); try { var result=new List<Dictionary<string,object>>[sql.Length]; for(int i=0;i<sql.Length;i++) result[i]=QueryOne(db,sql[i],args==null||i>=args.Length?null:args[i]); RunOne(db,"COMMIT",null); return result; } catch { try { RunOne(db,"ROLLBACK",null); } catch {} throw; } } }
    private static List<Dictionary<string,object>> QueryOne(Db db,string sql,object[] args) { IntPtr s; Check(db,sqlite3_prepare_v2(db.Handle,sql,-1,out s,IntPtr.Zero)); try { Bind(db,s,args); var rows=new List<Dictionary<string,object>>(); int rc; while((rc=sqlite3_step(s))==SQLITE_ROW) { var row=new Dictionary<string,object>(StringComparer.OrdinalIgnoreCase); int n=sqlite3_column_count(s); for(int i=0;i<n;i++) { int t=sqlite3_column_type(s,i); object v=t==5?null:(t==1?(object)sqlite3_column_int64(s,i):(t==2?(object)sqlite3_column_double(s,i):(object)Utf8(sqlite3_column_text(s,i),sqlite3_column_bytes(s,i)))); row[Utf8z(sqlite3_column_name(s,i))]=v; } rows.Add(row); } if(rc!=SQLITE_DONE) throw new InvalidOperationException("SQLite query failed: "+db.Error); return rows; } finally { sqlite3_finalize(s); } }
    private static void Check(Db db,int rc) { if(rc!=SQLITE_OK) throw new InvalidOperationException("SQLite prepare failed: "+db.Error); }
}
