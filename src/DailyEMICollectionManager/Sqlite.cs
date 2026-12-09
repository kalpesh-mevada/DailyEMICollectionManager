using System.IO;
using System.Runtime.InteropServices;

namespace DailyEMICollectionManager;

internal sealed class SqliteException(int result, string message) : IOException(message)
{
    public int Result { get; } = result;
}

internal sealed class Sqlite : IDisposable
{
    private IntPtr handle;
    private const int Row = 100, Done = 101;

    public Sqlite(string path, bool readOnly = false, bool create = false)
    {
        var result = Native.Open(path, out handle, readOnly ? 1 : create ? 6 : 2, IntPtr.Zero);
        try
        {
            Check(result);
            Check(Native.Timeout(handle, 5000));
            Script("PRAGMA foreign_keys=ON; PRAGMA trusted_schema=OFF;");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (handle == IntPtr.Zero) return;
        Native.Close(handle);
        handle = IntPtr.Zero;
    }

    public void Script(string sql)
    {
        int result = Native.Exec(handle, sql, IntPtr.Zero, IntPtr.Zero, out var error);
        if (error != IntPtr.Zero) Native.Free(error);
        Check(result);
    }

    public void Transaction(Action action)
    {
        Script("BEGIN IMMEDIATE");
        try
        {
            action();
            Script("COMMIT");
        }
        catch
        {
            if (Native.Autocommit(handle) == 0) Script("ROLLBACK");
            throw;
        }
    }

    public void Run(string sql, params object?[] values) => Query(sql, values);
    public long LastId => Native.LastId(handle);
    public object? Scalar(string sql, params object?[] values) => Query(sql, values).FirstOrDefault()?.FirstOrDefault();

    public List<object?[]> Query(string sql, params object?[] values)
    {
        Check(Native.Prepare(handle, sql, -1, out var statement, IntPtr.Zero));
        try
        {
            for (int i = 0; i < values.Length; i++)
                Check(values[i] switch
                {
                    null => Native.BindNull(statement, i + 1),
                    int number => Native.BindInt(statement, i + 1, number),
                    long number => Native.BindInt(statement, i + 1, number),
                    string value => Native.BindText(statement, i + 1, value, -1, new IntPtr(-1)),
                    _ => throw new ArgumentException("Unsupported SQLite parameter.")
                });
            var rows = new List<object?[]>();
            int result;
            while ((result = Native.Step(statement)) == Row)
            {
                var row = new object?[Native.Columns(statement)];
                for (int i = 0; i < row.Length; i++)
                    row[i] = Native.ColumnType(statement, i) switch
                    {
                        1 => Native.ColumnInt(statement, i),
                        5 => null,
                        _ => Marshal.PtrToStringUTF8(Native.ColumnText(statement, i), Native.ColumnBytes(statement, i))
                    };
                rows.Add(row);
            }
            if (result != Done) Check(result);
            return rows;
        }
        finally
        {
            Native.Finalize(statement);
        }
    }

    public void CopyTo(Sqlite destination)
    {
        var backup = Native.BackupInit(destination.handle, "main", handle, "main");
        if (backup == IntPtr.Zero) destination.Check(Native.ErrorCode(destination.handle));
        int result;
        int finish;
        try { result = Native.BackupStep(backup, -1); }
        finally { finish = Native.BackupFinish(backup); }
        if (result != Done) destination.Check(result);
        destination.Check(finish);
    }

    private void Check(int result)
    {
        if (result != 0)
        {
            int extended = handle == IntPtr.Zero ? result : Native.ExtendedError(handle);
            if ((extended & 255) != (result & 255)) extended = result;
            throw new SqliteException(extended, $"SQLite error {extended}. {Marshal.PtrToStringUTF8(Native.Error(handle))}");
        }
    }

    private static class Native
    {
        private const string Dll = "winsqlite3.dll";
        [DllImport(Dll, EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Dll, EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Close(IntPtr db);
        [DllImport(Dll, EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Timeout(IntPtr db, int milliseconds);
        [DllImport(Dll, EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr Error(IntPtr db);
        [DllImport(Dll, EntryPoint = "sqlite3_errcode", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ErrorCode(IntPtr db);
        [DllImport(Dll, EntryPoint = "sqlite3_extended_errcode", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ExtendedError(IntPtr db);
        [DllImport(Dll, EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Exec(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, IntPtr callback, IntPtr state, out IntPtr error);
        [DllImport(Dll, EntryPoint = "sqlite3_free", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void Free(IntPtr pointer);
        [DllImport(Dll, EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Prepare(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int bytes, out IntPtr statement, IntPtr tail);
        [DllImport(Dll, EntryPoint = "sqlite3_bind_null", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindNull(IntPtr statement, int index);
        [DllImport(Dll, EntryPoint = "sqlite3_bind_int64", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindInt(IntPtr statement, int index, long value);
        [DllImport(Dll, EntryPoint = "sqlite3_bind_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BindText(IntPtr statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int bytes, IntPtr destructor);
        [DllImport(Dll, EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Step(IntPtr statement);
        [DllImport(Dll, EntryPoint = "sqlite3_column_count", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Columns(IntPtr statement);
        [DllImport(Dll, EntryPoint = "sqlite3_column_type", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ColumnType(IntPtr statement, int column);
        [DllImport(Dll, EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
        internal static extern long ColumnInt(IntPtr statement, int column);
        [DllImport(Dll, EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr ColumnText(IntPtr statement, int column);
        [DllImport(Dll, EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int ColumnBytes(IntPtr statement, int column);
        [DllImport(Dll, EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Finalize(IntPtr statement);
        [DllImport(Dll, EntryPoint = "sqlite3_last_insert_rowid", CallingConvention = CallingConvention.Cdecl)]
        internal static extern long LastId(IntPtr db);
        [DllImport(Dll, EntryPoint = "sqlite3_get_autocommit", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int Autocommit(IntPtr db);
        [DllImport(Dll, EntryPoint = "sqlite3_backup_init", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr BackupInit(IntPtr destination, [MarshalAs(UnmanagedType.LPUTF8Str)] string destinationName,
            IntPtr source, [MarshalAs(UnmanagedType.LPUTF8Str)] string sourceName);
        [DllImport(Dll, EntryPoint = "sqlite3_backup_step", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BackupStep(IntPtr backup, int pages);
        [DllImport(Dll, EntryPoint = "sqlite3_backup_finish", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int BackupFinish(IntPtr backup);
    }
}
