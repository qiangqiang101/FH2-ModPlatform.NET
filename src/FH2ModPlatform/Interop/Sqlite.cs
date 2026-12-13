using System.Runtime.InteropServices;

namespace FH2ModPlatform.Interop;

// Reading the game's SQLite database with the SQLite that comes with Windows (winsqlite3.dll), read-only and without
// locking it (immutable): no package needed.
internal static unsafe partial class Sqlite
{
    private const int OpenReadOnly = 0x1, OpenUri = 0x40, Row = 100;

    /// <summary>Every row of <paramref name="sql"/>'s first two columns, as ints.</summary>
    public static List<(int, int)> IntPairs(string path, string sql)
    {
        var rows = new List<(int, int)>();
        var uri = "file:" + Uri.EscapeDataString(path.Replace('\\', '/')).Replace("%2F", "/").Replace("%3A", ":") + "?immutable=1";
        nint db = 0, stmt = 0;
        if (Open(uri, out db, OpenReadOnly | OpenUri, 0) != 0) { Close(db); return rows; }
        try
        {
            if (Prepare(db, sql, -1, out stmt, 0) != 0) return rows;
            while (Step(stmt) == Row) rows.Add((ColumnInt(stmt, 0), ColumnInt(stmt, 1)));
        }
        finally
        {
            if (stmt != 0) Finalize(stmt);
            Close(db);
        }
        return rows;
    }

    [LibraryImport("winsqlite3", EntryPoint = "sqlite3_open_v2", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string filename, out nint db, int flags, nint vfs);

    [LibraryImport("winsqlite3", EntryPoint = "sqlite3_prepare_v2", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Prepare(nint db, string sql, int bytes, out nint stmt, nint tail);

    [LibraryImport("winsqlite3", EntryPoint = "sqlite3_step")]
    private static partial int Step(nint stmt);

    [LibraryImport("winsqlite3", EntryPoint = "sqlite3_column_int")]
    private static partial int ColumnInt(nint stmt, int column);

    [LibraryImport("winsqlite3", EntryPoint = "sqlite3_finalize")]
    private static partial int Finalize(nint stmt);

    [LibraryImport("winsqlite3", EntryPoint = "sqlite3_close")]
    private static partial int Close(nint db);
}
