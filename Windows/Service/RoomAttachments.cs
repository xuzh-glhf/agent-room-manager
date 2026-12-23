using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentRoom
{
    internal sealed partial class RoomStore
    {
        internal const int MaxFileBytes = 16 * 1024 * 1024;
        internal const int MaxUploadBytes = 32 * 1024 * 1024;
        static readonly Dictionary<string, string> FileTypes = new Dictionary<string, string> {
            { ".png", "image/png" }, { ".jpg", "image/jpeg" }, { ".jpeg", "image/jpeg" },
            { ".webp", "image/webp" }, { ".gif", "image/gif" }, { ".pdf", "application/pdf" },
            { ".txt", "text/plain" }, { ".md", "text/markdown" }, { ".csv", "text/csv" },
            { ".tsv", "text/tab-separated-values" }, { ".json", "application/json" }, { ".rtf", "application/rtf" },
            { ".doc", "application/msword" }, { ".xls", "application/vnd.ms-excel" },
            { ".ppt", "application/vnd.ms-powerpoint" },
            { ".docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document" },
            { ".xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" },
            { ".pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation" },
            { ".odt", "application/vnd.oasis.opendocument.text" },
            { ".ods", "application/vnd.oasis.opendocument.spreadsheet" },
            { ".odp", "application/vnd.oasis.opendocument.presentation" }
        };

        void InitializeAttachments()
        {
            db.Query(@"CREATE TABLE IF NOT EXISTS room_attachments (
                file_id TEXT PRIMARY KEY, message_id INTEGER NOT NULL, filename TEXT NOT NULL,
                size INTEGER NOT NULL, mime TEXT NOT NULL)");
            db.Query("CREATE INDEX IF NOT EXISTS room_message_files ON room_attachments(message_id)");
        }

        static string FileType(string name)
        {
            string mime;
            if (name.Length == 0 || name.Length > 180 || name != name.Trim() || name[0] == '.' ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Any(char.IsControl) ||
                Regex.IsMatch(name, @"[\u202a-\u202e\u2066-\u2069]|\A(?:con|prn|aux|nul|com[0-9]|lpt[0-9])\.", RegexOptions.IgnoreCase) ||
                !FileTypes.TryGetValue(Path.GetExtension(name).ToLowerInvariant(), out mime))
                throw new ArgumentException("不支持的文件名或类型。请选择常用图片、PDF、办公文档或文本文件。");
            return mime;
        }

        string FileLocation(string id, string name)
        {
            Guid parsed;
            if (!Guid.TryParseExact(id, "N", out parsed)) throw new ArgumentException("附件编号无效。");
            FileType(name);
            string path = Path.Combine(room.FileAt("attachments"), parsed.ToString("N") + Path.GetExtension(name).ToLowerInvariant());
            Paths.NoLinks(path);
            return path;
        }

        static bool ValidSignature(string name, byte[] header, int length)
        {
            string prefix = BitConverter.ToString(header, 0, Math.Min(length, 12));
            switch (Path.GetExtension(name).ToLowerInvariant())
            {
                case ".png": return prefix.StartsWith("89-50-4E-47-0D-0A-1A-0A");
                case ".jpg": case ".jpeg": return prefix.StartsWith("FF-D8-FF");
                case ".gif": return prefix.StartsWith("47-49-46-38-37-61") || prefix.StartsWith("47-49-46-38-39-61");
                case ".webp": return prefix.StartsWith("52-49-46-46") && prefix.EndsWith("57-45-42-50") && length >= 12;
                case ".pdf": return prefix.StartsWith("25-50-44-46-2D");
                case ".doc": case ".ppt": case ".xls": return prefix.StartsWith("D0-CF-11-E0-A1-B1-1A-E1");
                case ".docx": case ".pptx": case ".xlsx": case ".odt": case ".ods": case ".odp":
                    return prefix.StartsWith("50-4B-03-04");
                case ".rtf": return prefix.StartsWith("7B-5C-72-74-66");
                default: return !prefix.StartsWith("4D-5A") && !prefix.StartsWith("7F-45-4C-46");
            }
        }

        // Framed binary upload. A bounded JSON header is followed by each
        // file's exact bytes. Never read a user-supplied path or base64-wrap
        // the entire upload. No database lock is held during network reads.
        public Map Upload(Stream input, int length)
        {
            var reader = new BinaryReader(input, Shared.Utf8, true);
            int headerSize = reader.ReadInt32();
            if (headerSize < 2 || headerSize > 65536 || headerSize + 4 >= length) throw new InvalidDataException();
            var request = Map.Parse(new UTF8Encoding(false, true).GetString(reader.ReadBytes(headerSize)));
            var files = request.Rows("files").ToList();
            if (files.Count < 1 || files.Count > 6) throw new ArgumentException("每条消息可附加 1–6 个文件。");
            long total = 0;
            foreach (var file in files)
            {
                int size = file.Number("size");
                if (size < 1 || size > MaxFileBytes) throw new ArgumentException("单个文件不能为空且不能超过 16 MiB。");
                total += size;
                file["mime"] = FileType(file.Text("name"));
                file["id"] = Guid.NewGuid().ToString("N");
            }
            if (total > MaxUploadBytes || total + headerSize + 4 != length) throw new ArgumentException("附件总大小有误或超过 32 MiB。");
            request["op"] = "post";
            if (string.IsNullOrWhiteSpace(request.Text("body")))
            {
                if (request.Text("kind", "msg") != "msg") throw new ArgumentException("请为这类消息填写正文。");
                request["body"] = "";
            }
            var created = new List<string>();
            try
            {
                string folder = room.FileAt("attachments");
                Paths.NoLinks(folder);
                Directory.CreateDirectory(folder);
                var buffer = new byte[65536];
                foreach (var file in files)
                {
                    string path = FileLocation(file.Text("id"), file.Text("name"));
                    using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        created.Add(path);
                        int left = file.Number("size");
                        var prefix = reader.ReadBytes(Math.Min(12, left));
                        if (!ValidSignature(file.Text("name"), prefix, prefix.Length))
                            throw new ArgumentException("文件格式与扩展名不一致，请核对后再发送。");
                        output.Write(prefix, 0, prefix.Length);
                        left -= prefix.Length;
                        while (left > 0)
                        {
                            int count = input.Read(buffer, 0, Math.Min(buffer.Length, left));
                            if (count == 0) throw new EndOfStreamException();
                            output.Write(buffer, 0, count);
                            left -= count;
                        }
                    }
                }
                var result = Execute(request, true, files);
                created.Clear();
                return result;
            }
            finally
            {
                foreach (string path in created)
                    try { Paths.NoLinks(path); File.Delete(path); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
            }
        }

        void SaveAttachments(int message, List<Map> files)
        {
            foreach (var file in files)
                db.Query("INSERT INTO room_attachments(file_id,message_id,filename,size,mime) VALUES(?,?,?,?,?)",
                    file.Text("id"), message, file.Text("name"), file.Number("size"), file.Text("mime"));
        }

        void WithAttachments(List<Map> messages)
        {
            if (messages.Count == 0) return;
            var items = messages.ToDictionary(m => m.Number("id"));
            var sql = "SELECT file_id AS id,message_id,filename AS name,size,mime FROM room_attachments WHERE message_id IN (" +
                string.Join(",", Enumerable.Repeat("?", items.Count)) + ") ORDER BY rowid";
            foreach (var file in db.Query(sql, items.Keys.Cast<object>().ToArray()))
            {
                var row = items[file.Number("message_id")];
                if (!row.ContainsKey("attachments")) row["attachments"] = new List<Map>();
                ((List<Map>)row["attachments"]).Add(file);
            }
        }

        public Map Attachment(string id)
        {
            lock (sync)
            {
                if (closed) throw new IOException("房间正在关闭。");
                var file = db.One(@"SELECT file_id AS id,message_id,filename AS name,size,mime
                    FROM room_attachments WHERE file_id=? AND message_id IN (SELECT id FROM messages)", id);
                if (file == null) throw new ArgumentException("当前房间找不到这个附件。");
                string path = FileLocation(id, file.Text("name"));
                var info = new FileInfo(path);
                if (!info.Exists || info.Length != file.Number("size") || info.Length > MaxFileBytes ||
                    FileType(file.Text("name")) != file.Text("mime"))
                    throw new ArgumentException("附件已移走或发生变化。");
                file["path"] = path;
                return file;
            }
        }
    }
}
