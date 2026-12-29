using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        // Track the Windows room client, not a browser tab, model, or
        // independently upgraded listener. The floor is local to this DB.
        void InitializeClientVersion(bool existing)
        {
            db.Query(@"CREATE TABLE IF NOT EXISTS room_client_version (
                id INTEGER PRIMARY KEY CHECK(id=1), oldest_client_version TEXT,
                observed_version TEXT NOT NULL, last_full_sync_at INTEGER)");
            db.Query(@"CREATE TABLE IF NOT EXISTS room_full_sync_members (
                contact TEXT PRIMARY KEY,received_at INTEGER NOT NULL)");
            var row = db.One("SELECT * FROM room_client_version WHERE id=1");
            if (row == null)
            {
                db.Query("DELETE FROM room_full_sync_members");
                object last = null;
                string earliest = existing ? LegacyClientVersion(out last) : Shared.Version;
                db.Query(@"INSERT INTO room_client_version(id,oldest_client_version,observed_version,last_full_sync_at)
                    VALUES(1,?,?,?)", earliest, Shared.Version, last);
                return;
            }
            string previous = row.Text("observed_version");
            if (previous == Shared.Version) return;
            Version oldest, observed;
            // Compare numeric components, retaining an unknown pre-migration
            // baseline until the first successful manual sync.
            if (Version.TryParse(row.Text("oldest_client_version"), out oldest) &&
                Version.TryParse(previous, out observed) && observed < oldest)
                db.Query("UPDATE room_client_version SET oldest_client_version=? WHERE id=1", previous);
            db.Query("UPDATE room_client_version SET observed_version=? WHERE id=1", Shared.Version);
            db.Query("DELETE FROM room_full_sync_members");
        }

        // Before 2.0.4 only archive manifests recorded a client version.
        // Walk back to the last fully acknowledged snapshot. A preview,
        // archive-only operation, interrupted sync or a lone recipient is
        // not evidence that every member has received the update.
        string LegacyClientVersion(out object last)
        {
            last = null;
            Version earliest = null, epoch = null;
            var members = Speakers();
            var delivered = new HashSet<string>();
            long receivedAt = 0;
            foreach (var row in db.Query("SELECT folder,reason,created_at FROM room_board_archives ORDER BY rowid DESC"))
            {
                string folder = row.Text("folder");
                if (!Regex.IsMatch(folder, @"\A[0-9]{8}-[0-9]{6}-(upgrade|manual|sync)-[0-9a-f]{10}\z")) continue;
                var file = room.FileAt(Path.Combine("archives", folder, "snapshot.json"));
                try
                {
                    Paths.NoLinks(file);
                    var info = new FileInfo(file);
                    if (!info.Exists || info.Length > 16384) continue;
                    var record = Map.Parse(File.ReadAllText(file, Shared.Utf8));
                    Version version;
                    if (record.Text("room") != room.id || record.Text("folder") != folder ||
                        record.Text("reason") != row.Text("reason") || record.Text("created_at") != row.Text("created_at") ||
                        !Version.TryParse(record.Text("version"), out version)) continue;
                    if (earliest == null || version < earliest) earliest = version;
                    if (epoch != version)
                    {
                        epoch = version;
                        delivered.Clear();
                        receivedAt = 0;
                    }
                }
                catch (InvalidDataException) { continue; }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                catch (ArgumentException) { continue; }
                catch (InvalidOperationException) { continue; }
                if (row.Text("reason") != "sync" || members.Count == 0) continue;
                var complete = db.Query(@"SELECT j.id,j.note,j.updated_at FROM room_board_sync b JOIN room_jobs j ON j.id=b.job_id
                    WHERE b.archive=? AND b.parts>0 AND b.parts=b.received AND j.stage='done' AND j.ended=1", folder);
                // A user may have selected different members in separate
                // snapshots of the same release, including after a retry.
                foreach (var job in complete)
                {
                    string reader = job.Text("note");
                    if (members.Any(m => m.Text("reader") == reader && job.Number("id") > m.Number("membership")))
                    {
                        delivered.Add(reader);
                        receivedAt = Math.Max(receivedAt, Convert.ToInt64(job["updated_at"]));
                    }
                }
                if (delivered.Count == members.Count)
                {
                    last = receivedAt;
                    break;
                }
            }
            return earliest == null ? null : earliest.ToString();
        }

        List<Map> AwaitingFullSync(List<Map> members)
        {
            var confirmed = new HashSet<string>(db.Query("SELECT contact FROM room_full_sync_members")
                .Select(r => r.Text("contact")));
            return members.Where(m => !confirmed.Contains(TaskContact(m))).ToList();
        }

        Map ClientSyncStatus()
        {
            var info = db.One("SELECT oldest_client_version,last_full_sync_at FROM room_client_version WHERE id=1");
            bool needed = info.Text("oldest_client_version") != Shared.Version;
            info["current_client_version"] = Shared.Version;
            info["needs_full_sync"] = needed;
            info["remaining"] = needed ? AwaitingFullSync(Speakers()).Select(m => names.Display(m.Text("reader"))).ToArray()
                : new string[0];
            return info;
        }

        // Called in the transaction accepting the final page of an explicit
        // board.sync. Partial batches, task deltas and previews never count.
        void ConfirmClientVersion(Map member)
        {
            if (!CurrentMember(member)) return;
            db.Query("INSERT OR REPLACE INTO room_full_sync_members(contact,received_at) VALUES(?,?)",
                TaskContact(member), Shared.Now);
            ReconcileClientVersion();
        }

        // Removing the last pending member should not force the remaining
        // members to receive the same snapshot again. An empty roster never
        // counts as a successful sync.
        void ReconcileClientVersion()
        {
            var members = Speakers();
            if (members.Count == 0 || AwaitingFullSync(members).Count != 0) return;
            db.Query(@"UPDATE room_client_version SET oldest_client_version=?,
                last_full_sync_at=(SELECT max(received_at) FROM room_full_sync_members) WHERE id=1", Shared.Version);
        }
    }
}
