using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace AgentRoom
{
    // Single connection, owned and serialized by the room worker. UTF-16 bindings
    // preserve Windows paths and text without depending on the console code page.
    internal sealed class Database : IDisposable
    {
        const string Library = "winsqlite3.dll";
        const CallingConvention Cdecl = CallingConvention.Cdecl;
        const int Row = 100, Done = 101;
        const int ApplicationId = 0x41525731; // ARW1
        IntPtr db;

        [DllImport(Library, CallingConvention = Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int sqlite3_open16(string filename, out IntPtr handle);
        [DllImport(Library, CallingConvention = Cdecl, ExactSpelling = true)]
        static extern int sqlite3_open_v2(byte[] filename, out IntPtr handle, int flags, IntPtr vfs);
        [DllImport(Library, CallingConvention = Cdecl)] static extern int sqlite3_close(IntPtr handle);
        [DllImport(Library, CallingConvention = Cdecl)] static extern IntPtr sqlite3_errmsg16(IntPtr handle);
        [DllImport(Library, CallingConvention = Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int sqlite3_prepare16_v2(IntPtr handle, string sql, int length, out IntPtr stmt, IntPtr tail);
        [DllImport(Library, CallingConvention = Cdecl)] static extern int sqlite3_step(IntPtr stmt);
        [DllImport(Library, CallingConvention = Cdecl)] static extern int sqlite3_finalize(IntPtr stmt);
        [DllImport(Library, CallingConvention = Cdecl)] static extern int sqlite3_bind_int64(IntPtr stmt, int index, long value);
        [DllImport(Library, CallingConvention = Cdecl)] static extern int sqlite3_bind_null(IntPtr stmt, int index);
        [DllImport(Library, CallingConvention = Cdecl, CharSet = CharSet.Unicode, ExactSpelling = true)]
        static extern int sqlite3_bind_text16(IntPtr stmt, int index, string value, int bytes, IntPtr destructor);
        [DllImport(Library, CallingConvention = Cdecl)] static extern int sqlite3_column_count(IntPtr stmt);
        [DllImport(Library, CallingConvention = Cdecl)] static extern int sqlite3_column_type(IntPtr stmt, int index);
        [DllImport(Library, CallingConvention = Cdecl)] static extern IntPtr sqlite3_column_name16(IntPtr stmt, int index);
        [DllImport(Library, CallingConvention = Cdecl)] static extern IntPtr sqlite3_column_text16(IntPtr stmt, int index);
        [DllImport(Library, CallingConvention = Cdecl)] static extern long sqlite3_column_int64(IntPtr stmt, int index);
        [DllImport(Library, CallingConvention = Cdecl)] static extern long sqlite3_last_insert_rowid(IntPtr handle);
        [DllImport(Library, CallingConvention = Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)]
        static extern IntPtr sqlite3_backup_init(IntPtr dest, string destName, IntPtr source, string sourceName);
        [DllImport(Library, CallingConvention = Cdecl)] static extern int sqlite3_backup_step(IntPtr backup, int pages);
        [DllImport(Library, CallingConvention = Cdecl)] static extern int sqlite3_backup_finish(IntPtr backup);

        Database() {}

        // The connection can have a journal or a WAL. Copy the committed
        // SQLite snapshot, not the bytes of an open room.db.
        public void BackupTo(string file)
        {
            Paths.NoLinks(file);
            using (File.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {}
            using (var copy = new Database())
            {
                copy.Check(sqlite3_open16(file, out copy.db));
                var handle = sqlite3_backup_init(copy.db, "main", db, "main");
                if (handle == IntPtr.Zero) throw new IOException("无法创建房间数据快照。");
                int rc;
                try { rc = sqlite3_backup_step(handle, -1); }
                finally { copy.Check(sqlite3_backup_finish(handle)); }
                // Restoring a historical board must never deliver work that
                // might already have run since the archive was made.
                if (rc == Done && copy.Query("PRAGMA table_info(room_jobs)").Any(c => c.Text("name") == "inbox"))
                    copy.Query("UPDATE room_jobs SET inbox=NULL WHERE inbox IS NOT NULL");
                if (rc != Done || copy.One("PRAGMA application_id").Number("application_id") != ApplicationId ||
                    copy.One("PRAGMA quick_check(1)").Text("quick_check") != "ok")
                    throw new IOException("房间快照校验未完成，已保留原始数据。");
            }
        }

        // Codex owns this database. Never run the room constructor, migrations,
        // or a read/write open against it, even if it disappears while opening.
        public static Map ReadCodexProjects(string file, bool remote)
        {
            const int OpenReadOnly = 1;
            using (var source = new Database())
            {
                source.Check(sqlite3_open_v2(Shared.Utf8.GetBytes(file + "\0"), out source.db, OpenReadOnly, IntPtr.Zero));
                source.Query("PRAGMA query_only = ON");
                source.Query("PRAGMA trusted_schema = OFF");
                source.Query("PRAGMA busy_timeout = 300");
                var state = new Map();
                foreach (var item in source.Query(@"SELECT key,value FROM settings
                    WHERE scope='global' AND key IN ('local-projects','thread-project-assignments',?)
                    AND length(value) <= ?", remote ? "remote-projects" : "local-projects", Shared.MaxBytes))
                {
                    try { state[item.Text("key")] = Shared.Serializer().DeserializeObject(item.Text("value")); }
                    catch (ArgumentException) { } // One incompatible preference must not hide all projects.
                    catch (InvalidOperationException) { }
                }
                return state;
            }
        }

        public Database(Room room)
        {
            string file = room.FileAt("room.db");
            foreach (string suffix in new[] { "", "-journal", "-wal", "-shm" }) Paths.NoLinks(file + suffix);
            bool existing = File.Exists(file) && new FileInfo(file).Length > 0;
            try
            {
                Check(sqlite3_open16(file, out db));
                if (existing && One("PRAGMA application_id").Number("application_id") != ApplicationId)
                    throw new InvalidDataException("已有 room.db 无法识别，未写入。请使用新的空目录。");
                Query("PRAGMA busy_timeout = 3000");
                Query("PRAGMA trusted_schema = OFF");
                if (!existing) Initialize();
                if (One("PRAGMA user_version").Number("user_version") != 1)
                    throw new InvalidDataException("数据库版本不匹配，请使用相同版本的管理器。");
            }
            catch { Dispose(); throw; }
        }

        void Initialize()
        {
            Query("BEGIN IMMEDIATE");
            Query("PRAGMA application_id = " + ApplicationId);
            Query("PRAGMA user_version = 1");
            Query(@"CREATE TABLE agents (
                name TEXT COLLATE NOCASE PRIMARY KEY, token_hash TEXT NOT NULL,
                created_at INTEGER NOT NULL, last_seen INTEGER NOT NULL, cursor INTEGER NOT NULL DEFAULT 0)");
            Query(@"CREATE TABLE messages (
                id INTEGER PRIMARY KEY, agent TEXT NOT NULL, kind TEXT NOT NULL, body TEXT NOT NULL,
                created_at INTEGER NOT NULL)");
            Query(@"CREATE TABLE tasks (
                id INTEGER PRIMARY KEY, title TEXT NOT NULL, description TEXT NOT NULL,
                creator TEXT NOT NULL, owner TEXT, state TEXT NOT NULL DEFAULT 'todo',
                created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL)");
            Query(@"CREATE TABLE decisions (
                id INTEGER PRIMARY KEY, agent TEXT NOT NULL, title TEXT NOT NULL, body TEXT NOT NULL,
                created_at INTEGER NOT NULL)");
            Query(@"CREATE TABLE claims (
                id INTEGER PRIMARY KEY, agent TEXT NOT NULL, pattern TEXT NOT NULL COLLATE NOCASE,
                created_at INTEGER NOT NULL, released_at INTEGER)");
            Query("CREATE INDEX claims_active ON claims(released_at)");
            Query("CREATE INDEX messages_kind ON messages(kind, id)");
            Query("COMMIT");
        }

        public long LastId { get { return sqlite3_last_insert_rowid(db); } }

        void Check(int rc)
        {
            if (rc != 0)
                throw new IOException("SQLite " + rc + "：" + (db == IntPtr.Zero ? "无法打开数据文件" : Marshal.PtrToStringUni(sqlite3_errmsg16(db))));
        }

        public Map One(string sql, params object[] args)
        {
            var result = Query(sql, args);
            return result.Count == 0 ? null : result[0];
        }

        public List<Map> Query(string sql, params object[] args)
        {
            IntPtr stmt;
            Check(sqlite3_prepare16_v2(db, sql, -1, out stmt, IntPtr.Zero));
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == null) Check(sqlite3_bind_null(stmt, i + 1));
                    else if (args[i] is string)
                    {
                        var value = (string)args[i];
                        Check(sqlite3_bind_text16(stmt, i + 1, value, value.Length * 2, new IntPtr(-1)));
                    }
                    else Check(sqlite3_bind_int64(stmt, i + 1, Convert.ToInt64(args[i])));
                }
                var result = new List<Map>();
                int rc;
                while ((rc = sqlite3_step(stmt)) == Row)
                {
                    var row = new Map();
                    for (int i = 0; i < sqlite3_column_count(stmt); ++i)
                    {
                        string name = Marshal.PtrToStringUni(sqlite3_column_name16(stmt, i));
                        switch (sqlite3_column_type(stmt, i))
                        {
                            case 1: row[name] = sqlite3_column_int64(stmt, i); break;
                            case 5: row[name] = null; break;
                            default: row[name] = Marshal.PtrToStringUni(sqlite3_column_text16(stmt, i)); break;
                        }
                    }
                    result.Add(row);
                }
                if (rc != Done) Check(rc);
                return result;
            }
            finally { sqlite3_finalize(stmt); }
        }

        public void Dispose()
        {
            if (db != IntPtr.Zero) sqlite3_close(db);
            db = IntPtr.Zero;
        }
    }
}
