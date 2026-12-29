using System;
using System.IO;
using System.Linq;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Created before the first schema edit or cancellation of stale jobs.
        // Only the local user can see this inventory. Never export room keys,
        // native credentials or the members' token files with a snapshot.
        Map BeforeBoardUpgrade()
        {
            if (db.One("SELECT name FROM sqlite_master WHERE type='table' AND name='room_board_archives'") != null)
                return null;
            var row = db.One(@"SELECT EXISTS(SELECT 1 FROM messages) OR EXISTS(SELECT 1 FROM tasks)
                OR EXISTS(SELECT 1 FROM decisions) AS populated");
            return row.Number("populated") == 0 ? null : CreateArchive("upgrade");
        }

        Map CreateArchive(string reason)
        {
            var record = db.One(@"SELECT (SELECT count(*) FROM messages) AS messages,
                (SELECT count(*) FROM tasks) AS tasks,(SELECT count(*) FROM decisions) AS decisions");
            var key = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + reason + "-" + Guid.NewGuid().ToString("N").Substring(0, 10);
            var folder = room.FileAt(Path.Combine("archives", key));
            Paths.NoLinks(folder);
            Directory.CreateDirectory(folder);
            db.BackupTo(Path.Combine(folder, "room.db"));
            int files = 0, missing = 0;
            // Files are immutable and named by the room-generated file ID.
            // Share a single copy across snapshots of this room.
            if (db.One("SELECT name FROM sqlite_master WHERE type='table' AND name='room_attachments'") != null)
            {
                var assets = room.FileAt(Path.Combine("archives", "attachments"));
                Paths.NoLinks(assets);
                foreach (var item in db.Query("SELECT file_id,filename,size FROM room_attachments"))
                {
                    string source;
                    try { source = FileLocation(item.Text("file_id"), item.Text("filename")); }
                    catch (ArgumentException) { missing++; continue; }
                    var dest = Path.Combine(assets, Path.GetFileName(source));
                    Paths.NoLinks(dest);
                    if (!File.Exists(dest))
                    {
                        if (!File.Exists(source) || new FileInfo(source).Length != item.Number("size"))
                        { missing++; continue; }
                        Directory.CreateDirectory(assets);
                        File.Copy(source, dest, false);
                    }
                    if (new FileInfo(dest).Length == item.Number("size")) files++; else missing++;
                }
            }
            record["folder"] = key;
            record["reason"] = reason;
            record["created_at"] = Shared.Now;
            record["files"] = files;
            record["missing"] = missing;
            record["room"] = room.id;
            record["version"] = Shared.Version;
            File.WriteAllText(Path.Combine(folder, "snapshot.json"), Shared.Json(record), Shared.Utf8);
            return record;
        }

        void RecordArchive(Map archive)
        {
            db.Query(@"INSERT INTO room_board_archives(folder,reason,created_at,messages,tasks,decisions,files,missing)
                VALUES(?,?,?,?,?,?,?,?)", archive["folder"], archive["reason"], archive["created_at"],
                archive["messages"], archive["tasks"], archive["decisions"], archive["files"], archive["missing"]);
            revision++;
        }

        void InitializeHistory(Map backup)
        {
            bool existing = backup != null ||
                db.One("SELECT name FROM sqlite_master WHERE type='table' AND name='room_board_archives'") != null;
            Atomic(() => {
                db.Query(@"CREATE TABLE IF NOT EXISTS room_board_archives (
                    folder TEXT PRIMARY KEY,reason TEXT NOT NULL,created_at INTEGER NOT NULL,
                    messages INTEGER NOT NULL,tasks INTEGER NOT NULL,decisions INTEGER NOT NULL,
                    files INTEGER NOT NULL,missing INTEGER NOT NULL)");
                db.Query(@"CREATE TABLE IF NOT EXISTS room_board_sync (
                    job_id INTEGER PRIMARY KEY,archive TEXT NOT NULL,parts INTEGER NOT NULL,
                    received INTEGER NOT NULL DEFAULT 0,tasks INTEGER NOT NULL,decisions INTEGER NOT NULL)");
                db.Query(@"CREATE TABLE IF NOT EXISTS room_board_suggestions (
                    id INTEGER PRIMARY KEY,job_id INTEGER NOT NULL,reader TEXT NOT NULL,source INTEGER NOT NULL,
                    card TEXT NOT NULL,card_id INTEGER NOT NULL,version INTEGER NOT NULL,proposal TEXT NOT NULL,
                    status TEXT NOT NULL DEFAULT 'pending',created_at INTEGER NOT NULL)");
                db.Query("CREATE INDEX IF NOT EXISTS board_suggestion_pending ON room_board_suggestions(status,id)");
                InitializeClientVersion(existing);
                if (backup != null) RecordArchive(backup);
            });
        }

        Map HistorySummary()
        {
            var last = db.One(@"SELECT folder,reason,created_at,messages,tasks,decisions,files,missing
                FROM room_board_archives ORDER BY created_at DESC,rowid DESC LIMIT 1");
            var jobs = db.Query(@"SELECT j.source,j.profile,j.stage,j.detail,j.ended,j.updated_at,
                b.parts,b.received,b.tasks,b.decisions FROM room_board_sync b JOIN room_jobs j ON j.id=b.job_id
                WHERE j.ended=0 OR j.source=(SELECT max(x.source) FROM room_board_sync h JOIN room_jobs x ON x.id=h.job_id)
                ORDER BY j.source DESC,j.id");
            return new Map { { "last", last }, { "jobs", jobs }, { "client_sync", ClientSyncStatus() }, { "pending",
                db.One("SELECT count(*) AS n FROM room_board_suggestions WHERE status='pending'").Number("n") } };
        }

        Map ArchiveNow()
        {
            var archive = CreateArchive("manual");
            RecordArchive(archive);
            return new Map { { "archive", archive } };
        }
    }
}
