using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace AgentRoom
{
    internal static class DesktopTests
    {
        static string output;
        static int passed;

        static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("FAILED: " + name);
            Console.WriteLine("ok  " + name);
            passed++;
        }

        static void Rejected(Action action, string name)
        {
            try { action(); }
            catch (Exception) { Check(true, name); return; }
            Check(false, name);
        }

        static void Render(View view, string name, int width, int height)
        {
            var root = (FrameworkElement)view.Window.Content;
            var size = new Size(width, height);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(Path.Combine(output, name + ".png"))) encoder.Save(file);
        }

        [STAThread]
        public static int Main(string[] args)
        {
            try
            {
                output = AppDomain.CurrentDomain.BaseDirectory;
                var sandbox = Path.Combine(output, "desktop-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(sandbox);
                Environment.SetEnvironmentVariable("ROOM_MANAGER_DEFAULT_HOME", Path.Combine(sandbox, "main"));
                Environment.SetEnvironmentVariable("ROOM_MANAGER_ROOMS_ROOT", Path.Combine(sandbox, "rooms"));
                Environment.SetEnvironmentVariable("ROOM_MANAGER_REGISTRY", Path.Combine(sandbox, "manager", "registry.json"));
                Environment.SetEnvironmentVariable("ROOM_MANAGER_CLI", Path.Combine(output, "room.exe"));
                var app = new Application();
                var manager = new Manager();
                Room main = Catalog.Load(Paths.Main);
                manager.SetRows(new[] { new RoomRow(main) }, main.Home);
                Render(manager, "initial", 994, 680);
                Check(!Directory.Exists(Paths.Main), "opening the manager leaves the main room untouched");
                Check(!manager.Button("OpenBoard").IsEnabled && !manager.Button("Delete").IsEnabled, "main protected and board disabled");
                Check(manager.Input("Snippet").Text.Contains(Paths.Cli), "first launch snippet");
                var create = new CreateView(new[] { 8749, 8750 });
                Check(!create.Button("Create").IsEnabled, "creation disabled for empty name");
                create.Input("RoomName").Text = "NUL";
                Check(!create.Button("Create").IsEnabled, "reserved name rejected");
                create.Input("RoomName").Text = "project-b";
                Check(create.Button("Create").IsEnabled && create.Input("Folder").Text.EndsWith("project-b"), "folder preview and validation");
                Render(create, "new-room", 554, 510);
                var room = Catalog.Create("project-b", 8751, "", "");
                create.Validate();
                Check(!create.Button("Create").IsEnabled, "existing folder disabled");
                var rooms = Catalog.Discover();
                manager.SetRows(rooms.Select(r => new RoomRow(r)), room.Home);
                Check(manager.Button("Delete").IsEnabled, "managed named room can be recycled");
                manager.Input("Search").Text = "nonexistent";
                Check(manager.Find<ListBox>("Rooms").Items.Count == 0, "search can return empty result");
                manager.Input("Search").Text = "PROJECT-B";
                Check(manager.Find<ListBox>("Rooms").Items.Count == 1, "case insensitive filter");
                manager.Input("Search").Clear();
                manager.Button("McpTab").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(Map.Parse(manager.Input("Snippet").Text).Child("mcpServers").ContainsKey("room-project-b"), "MCP sample matches selected room");
                manager.Input("Alias").Text = "bad name";
                Check(!manager.Button("Copy").IsEnabled, "invalid alias blocks copying");
                manager.Input("Alias").Text = "codex";
                Render(manager, "mcp", 846, 552);
                manager.Button("CodexTab").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                string config = manager.Input("Snippet").Text;
                Check(config.Contains("[mcp_servers.room-project-b]") && config.Contains(Shared.Json(room.Home))
                    && config.Contains(Shared.Json(Paths.Cli)), "Codex TOML uses the room's own paths");
                File.WriteAllText(Path.Combine(output, "sample-config.toml"), config, Shared.Utf8);
                manager.Button("AntigravityTab").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                string google = manager.Input("Snippet").Text;
                var server = Map.Parse(google).Child("mcpServers").Child("room-project-b");
                Check(manager.Input("Alias").Text == "gemini" && google.Contains("\"--as\", \"gemini\"") &&
                    server.Number("timeoutSeconds") == 620 && server.Text("command") == Paths.Cli &&
                    server.Child("env").Text("ROOM_HOME") == room.Home, "Antigravity uses Gemini in the same room");
                File.WriteAllText(Path.Combine(output, "sample-mcp_config.json"), google, Shared.Utf8);
                Render(manager, "antigravity", 994, 680);
                manager.Input("Alias").Text = "gemini-review";
                manager.Button("CodexTab").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(manager.Input("Alias").Text == "codex" && manager.Input("Snippet").Text == config,
                    "switching clients preserves the Codex alias");
                manager.Button("AntigravityTab").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(manager.Input("Snippet").Text.Contains("\"gemini-review\""), "custom Antigravity alias persists");
                manager.Button("ShellTab").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Rejected(() => Catalog.Recycle(main, _ => {}), "main cannot be recycled");
                Rejected(() => Catalog.Create("nested", 8752, Path.Combine(room.Home, "child"), ""), "cannot nest rooms");
                Rejected(() => Paths.Validate(sandbox, false), "cannot use parent of main room");
                Rejected(() => Paths.Validate(Paths.Root, false), "cannot use room root");
                Rejected(() => Paths.Validate(Path.GetPathRoot(Paths.Root), false), "cannot use drive root");
                Rejected(() => Paths.Validate(Environment.GetFolderPath(Environment.SpecialFolder.Windows), false), "cannot use Windows directory");
                var readme = room.FileAt("README.md");
                File.WriteAllText(readme, "# Custom guide");
                RoomDocs.Ensure(room);
                Check(File.ReadAllText(readme) == "# Custom guide", "preserve user guide");
                File.Delete(room.FileAt("room.cmd"));
                RoomDocs.Backfill(room);
                Check(File.Exists(room.FileAt("room.cmd")) && File.ReadAllText(readme) == "# Custom guide",
                    "backfill missing launcher without overwriting an edited guide");
                Directory.CreateDirectory(Path.GetDirectoryName(Paths.Registry));
                File.WriteAllText(Paths.Registry, "{broken");
                string warning = null;
                Check(Catalog.Discover(message => warning = message).Count == 2 && warning != null,
                    "bad registry leaves main and named rooms visible");
                Rejected(() => Catalog.Create("other", 8755, Path.Combine(sandbox, "new folder"), null),
                    "invalid registry blocks overwriting custom entries");
                Check(File.ReadAllText(Paths.Registry) == "{broken" && !Directory.Exists(Path.Combine(sandbox, "new folder")),
                    "registry failure leaves no partial custom room");
                File.WriteAllText(Paths.Registry, "[]");
                if (!args.Contains("--offline")) Live(manager, room, sandbox, args.Contains("--recycle-test"));
                app.Shutdown();
                Console.WriteLine("Passed " + passed + " desktop assertions");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        }

        // Pump WPF callbacks without putting a window on the user's desktop.
        static void Pump(Task task)
        {
            var frame = new DispatcherFrame();
            var dispatcher = Dispatcher.CurrentDispatcher;
            task.ContinueWith(t => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)));
            Dispatcher.PushFrame(frame);
            task.GetAwaiter().GetResult();
        }

        static void Live(Manager manager, Room room, string sandbox, bool binTest)
        {
            try
            {
                System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                var dialog = new CreateView(new[] { room.port });
                dialog.Input("RoomName").Text = "ui-check";
                var created = dialog.CreateAsync();
                Pump(created);
                Check(created.Result && dialog.Created != null && dialog.StartupError == null,
                    "new-room form submits and starts service");
                try
                {
                    Check(Paths.Same(dialog.Created.Home, Path.Combine(Paths.Root, "ui-check")) &&
                        Lifecycle.Probe(dialog.Created) != null, "new-room path and live status");
                }
                finally { Lifecycle.Stop(dialog.Created); }
                var offline = new CreateView(new[] { room.port, dialog.Created.port });
                offline.Input("RoomName").Text = "custom-ui";
                offline.Input("Folder").Text = Path.Combine(sandbox, "自定义目录");
                offline.Find<CheckBox>("AutoStart").IsChecked = false;
                var saved = offline.CreateAsync();
                Pump(saved);
                Check(saved.Result && offline.Created.Home == offline.Input("Folder").Text &&
                    !File.Exists(offline.Created.FileAt("room.db")), "new-room custom path and no autostart");
                Pump(manager.RefreshAsync());
                Check(manager.Find<ListBox>("Rooms").Items.Count == 4, "discover form-created rooms on refresh");
                Pump(manager.ToggleAsync());
                Check(Lifecycle.Probe(room) != null && manager.Button("OpenBoard").IsEnabled, "start through GUI handler");
                Render(manager, "running", 994, 680);
                Pump(manager.ToggleAsync());
                Check(Lifecycle.Probe(room) == null && !manager.Button("OpenBoard").IsEnabled, "stop through GUI handler");
                var custom = Catalog.Create("archive-test", 8752, Path.Combine(sandbox, "custom room"), null);
                Lifecycle.Start(custom);
                try
                {
                    Catalog.Recycle(custom, path =>
                    {
                        Check(Lifecycle.Probe(custom) == null, "stop running room before moving");
                        Directory.Move(path, Path.Combine(sandbox, "recoverable"));
                    });
                    Check(!Catalog.Discover().Any(r => r.id == custom.id) && !Shared.Read(Paths.Registry).Contains(custom.name),
                        "unregister custom path only after successful move");
                }
                finally { if (Directory.Exists(custom.Home)) Lifecycle.Stop(custom); }
                if (binTest)
                {
                    string name = "recycle-test-" + Guid.NewGuid().ToString("N").Substring(0, 10);
                    Room disposable = Catalog.Create(name, 8753, null, null);
                    Check(Paths.Contains(sandbox, disposable.Home), "real recycle fixture is isolated");
                    Catalog.Recycle(disposable, RecycleBin.Move);
                    Check(!Directory.Exists(disposable.Home), "Windows Recycle Bin accepted " + name);
                }
            }
            finally { Lifecycle.Stop(room); }
        }
    }
}
