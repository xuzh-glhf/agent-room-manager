using System;
using System.Collections.Generic;
using System.IO;

namespace AgentRoom
{
    // This binding is created by a local CLI command only. It is deliberately
    // separate from the portable room data and is never returned to the board.
    internal sealed partial class CodexLink
    {
        public string room_id { get; set; }
        public string project { get; set; }
        public string program { get; set; }
        public string thread { get; set; }
        public string profile { get; set; }
        public string title { get; set; }
        public string key { get; set; }
        public string ag_thread { get; set; }
        public string ag_profile { get; set; }
        public string ag_project { get; set; }
        public string ag_title { get; set; }
        public string ag_existing { get; set; }
        public string ag_existing_title { get; set; }
        public string ag_existing_profile { get; set; }

        public const string Admin = "RoomAdmin";
        public bool HasAdmin { get { return !string.IsNullOrEmpty(thread); } }
        public bool HasDelegate { get { return HasAdmin && !string.IsNullOrEmpty(ag_thread); } }

        internal static string Location(Room room)
        {
            return Path.Combine(Path.GetDirectoryName(Paths.Registry), "connections",
                Shared.Digest(room.Home.ToUpperInvariant() + "|" + room.id) + ".json");
        }

        public static CodexLink Load(Room room)
        {
            string file = Location(room);
            if (!File.Exists(file)) return null;
            Paths.NoLinks(file);
            var setup = Shared.Serializer().Deserialize<CodexLink>(Shared.Read(file));
            if (setup == null || setup.room_id != room.id || string.IsNullOrEmpty(setup.key) || !setup.HasAdmin)
                throw new InvalidDataException("本机对话绑定已变化，请重新连接。");
            return setup;
        }

        public static void Save(Room room, CodexLink setup)
        {
            string file = Location(room);
            Paths.NoLinks(file);
            if (setup == null) { if (File.Exists(file)) File.Delete(file); return; }
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            Shared.Write(file, Shared.Json(setup));
        }

        public string team { get; set; }
        public bool inherit { get; set; }
        public bool SharedTeam { get { return !string.IsNullOrEmpty(team); } }

        static string DefaultPath
        {
            get { return Path.Combine(Path.GetDirectoryName(Paths.Registry), "connections", "defaults.json"); }
        }

        public static CodexLink Default()
        {
            if (!File.Exists(DefaultPath)) return null;
            Paths.NoLinks(DefaultPath);
            var setup = Shared.Serializer().Deserialize<CodexLink>(Shared.Read(DefaultPath));
            if (setup == null || !setup.SharedTeam || !setup.HasAdmin || setup.room_id != "")
                throw new InvalidDataException("默认管理对话配置无效，请重新设置。");
            return setup;
        }

        public static void SetDefault(CodexLink setup)
        {
            using (new Gate(DefaultPath))
            {
                Paths.NoLinks(DefaultPath);
                Directory.CreateDirectory(Path.GetDirectoryName(DefaultPath));
                // Keep room-specific invitation lists out of the shared template.
                var template = Shared.Serializer().Deserialize<CodexLink>(Shared.Json(setup));
                template.room_id = "";
                template.ag_existing = template.ag_existing_title = template.ag_existing_profile = null;
                Shared.Write(DefaultPath, Shared.Json(template));
            }
        }

        public static void Inherit(Room room, List<string> written)
        {
            var setup = Default();
            if (setup == null || !setup.inherit) return;
            setup.room_id = room.id;
            setup.key = Guid.NewGuid().ToString("N");
            string file = Location(room);
            Paths.NoLinks(file);
            Shared.Write(file, Shared.Json(setup), false);
            written.Add(file);
        }

        public static IEnumerable<Room> TeamRooms(CodexLink team)
        {
            if (team == null || !team.SharedTeam) yield break;
            foreach (var candidate in Catalog.Discover(_ => {}))
            {
                if (!candidate.Ready || !string.IsNullOrEmpty(candidate.Error)) continue;
                CodexLink local;
                try { local = Load(candidate); }
                catch (Exception) { continue; }
                if (local != null && local.team == team.team && local.thread == team.thread &&
                    local.ag_thread == team.ag_thread && Paths.Same(local.project, team.project))
                    yield return candidate;
            }
        }
    }
}
