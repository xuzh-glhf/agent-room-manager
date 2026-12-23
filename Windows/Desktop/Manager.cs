using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace AgentRoom
{
    internal sealed class RoomRow
    {
        public Room Room { get; private set; }
        public Map Ping { get; private set; }
        public Map Stats { get; private set; }
        public string Name { get { return Room.name; } }
        public string Symbol { get { return Room.Main ? "\uE80F" : "\uE8BD"; } }
        public string Label { get { return Room.Main ? "主房间" : ""; } }
        public bool Running { get { return Ping != null; } }
        public int Port { get { return Running ? Ping.Number("web_port") : Room.port; } }
        public string Url { get { return Running && Port > 0 ? "http://127.0.0.1:" + Port + "/" : ""; } }
        public string Dot { get { return Room.Error != null ? "#CC753D" : Running ? "#18A179" : "#9CA3B5"; } }
        public string Summary
        {
            get
            {
                if (Room.Error != null) return "配置异常";
                return (Running ? "运行中" : "已停止") + (Port == 0 ? "  ·  无看板" : "  ·  " + Port);
            }
        }

        public RoomRow(Room room)
        {
            Room = room;
            try
            {
                var state = Lifecycle.Probe(room);
                if (state != null)
                {
                    Ping = state.Child("ping");
                    Stats = state.Child("stats");
                }
            }
            catch (Exception ex) { room.Error = ex.Message; }
        }
    }

    internal sealed class Manager : View
    {
        readonly DispatcherTimer refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        readonly DispatcherTimer hide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        List<RoomRow> rows = new List<RoomRow>();
        readonly HashSet<string> busy = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, string[]> profiles = new Dictionary<string, string[]>
        {
            { "ShellTab", Fields(MemberId.Codex) }, { "CodexTab", Fields(MemberId.Codex) },
            { "AntigravityTab", Fields(MemberId.Antigravity) }, { "McpTab", Fields(MemberId.Codex) }
        };
        bool updating, again, binding, dialogOpen;
        string snippetTab = "ShellTab";
        string preferred, lastWarning;
        RoomRow selected;

        public Manager() : base("Main.xaml")
        {
            Find<Image>("Logo").Source = Icon();
            Show("Details", false);
            Show("Delete", false);
            Button("Refresh").Click += async delegate { await RefreshAsync(); };
            Button("New").Click += delegate { NewRoom(); };
            Button("Clear").Click += delegate { Input("Search").Clear(); };
            Button("Reset").Click += delegate { Input("Search").Clear(); };
            Button("Dismiss").Click += delegate { Show("Banner", false); };
            Button("OpenFolder").Click += delegate { Open(false); };
            Button("OpenBoard").Click += delegate { Open(true); };
            Button("CopyAddress").Click += delegate { Copy(selected.Url, "已复制看板地址"); };
            Button("Power").Click += async delegate { await ToggleAsync(); };
            Button("Delete").Click += async delegate { await DeleteAsync(); };
            Button("GeminiModels").Click += delegate { GeminiMenu(true); };
            Button("GeminiEfforts").Click += delegate { GeminiMenu(false); };
            DisplayProfile();
            foreach (string tab in profiles.Keys)
                Button(tab).Click += delegate
                {
                    profiles[snippetTab] = new[] { Input("Model").Text, Input("Effort").Text };
                    snippetTab = tab;
                    DisplayProfile();
                    Snippet();
                };
            Button("Copy").Click += delegate { Copy(Input("Snippet").Text,
                snippetTab == "ShellTab" ? "已复制 PowerShell 命令" : "已复制 " + Button(snippetTab).Content + " 配置"); };
            Button("CopyTrial").Click += delegate
            {
                Copy(TrialPrompt(), "已复制测试提示。粘贴到 " + Button(snippetTab).Content + " 的新对话中即可检查连接。");
            };
            Input("Search").TextChanged += delegate { Bind(); };
            foreach (string field in new[] { "Model", "Effort" })
                Input(field).TextChanged += delegate { Snippet(); };
            List.SelectionChanged += delegate
            {
                if (binding) return;
                selected = (RoomRow)List.SelectedItem;
                Details();
            };
            refresh.Tick += async delegate { await RefreshAsync(); };
            hide.Tick += delegate { hide.Stop(); Show("Banner", false); };
            Window.KeyDown += async (sender, e) =>
            {
                if (Keyboard.Modifiers != ModifierKeys.Control) return;
                if (e.Key == Key.N) NewRoom();
                else if (e.Key == Key.R) await RefreshAsync();
                else if (e.Key == Key.F) { Input("Search").Focus(); Input("Search").SelectAll(); }
            };
            Window.Loaded += async delegate { refresh.Start(); await RefreshAsync(); };
            Window.Closed += delegate { refresh.Stop(); hide.Stop(); };
            Window.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e)
            {
                if (busy.Count > 0) { e.Cancel = true; Notify("请等待当前房间操作完成。", true); }
            };
        }

        ListBox List { get { return Find<ListBox>("Rooms"); } }

        public async Task RefreshAsync()
        {
            if (updating) { again = true; return; }
            updating = true;
            try
            {
                do
                {
                    again = false;
                    string warning = null;
                    rows = await Task.Run(() =>
                    {
                        var rooms = Catalog.Discover(message => warning = message);
                        foreach (var room in rooms)
                        {
                            try { RoomDocs.Backfill(room); }
                            catch (Exception ex) { warning = "未能补齐房间说明文件。" + ex.Message; }
                        }
                        return rooms.AsParallel().AsOrdered().WithDegreeOfParallelism(4)
                            .Select(r => new RoomRow(r)).ToList();
                    });
                    if (warning != null && warning != lastWarning) Notify(warning, true);
                    lastWarning = warning;
                    Bind();
                    Label("LastRefresh").Text = string.Format("{0} 个房间运行中   ·   每 3 秒刷新   ·   {1:HH:mm:ss}",
                        rows.Count(r => r.Running), DateTime.Now);
                } while (again);
            }
            catch (Exception ex) { Notify(ex.GetBaseException().Message, true); }
            finally { updating = false; }
        }

        internal void SetRows(IEnumerable<RoomRow> source, string home)
        {
            rows = source.ToList();
            preferred = home;
            Bind();
        }

        void Bind()
        {
            string query = Input("Search").Text.Trim();
            Show("SearchHint", Input("Search").Text.Length == 0);
            Show("Clear", Input("Search").Text.Length != 0);
            var visible = rows.Where(r => r.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                r.Room.Home.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            string home = preferred ?? (selected == null ? null : selected.Room.Home);
            bool scroll = preferred != null;
            preferred = null;
            var next = visible.FirstOrDefault(r => Paths.Same(r.Room.Home, home)) ?? visible.FirstOrDefault();
            Label("RoomCount").Text = (query == "" ? "全部房间" : "搜索结果") + "  ·  " + visible.Count;
            var old = List.ItemsSource as List<RoomRow>;
            if (old == null || old.Count != visible.Count ||
                visible.Where((r, i) => r.Room.Home != old[i].Room.Home || r.Name != old[i].Name ||
                    r.Summary != old[i].Summary || r.Room.id != old[i].Room.id).Any())
            {
                binding = true;
                List.ItemsSource = visible;
                List.SelectedItem = next;
                binding = false;
            }
            else if (next != null && !Paths.Same(((RoomRow)List.SelectedItem ?? next).Room.Home, next.Room.Home))
                List.SelectedItem = old.First(r => Paths.Same(r.Room.Home, next.Room.Home));
            selected = next;
            if (scroll && List.SelectedItem != null) List.ScrollIntoView(List.SelectedItem);
            Details();
        }

        void Details()
        {
            var row = selected;
            Show("Empty", row == null);
            Show("Details", row != null);
            Show("Delete", row != null);
            Label("EmptyText").Text = rows.Count == 0 ? "暂无房间，点击左侧新建房间" : "没有匹配的房间";
            Show("Reset", rows.Count > 0);
            if (row == null) return;
            var room = row.Room;
            bool working = busy.Contains(room.Home);
            bool valid = room.Error == null;
            bool running = row.Running;
            bool board = row.Url.Length > 0;
            Label("Name").Text = row.Name;
            Label("Name").ToolTip = row.Name;
            Find<System.Windows.Shapes.Ellipse>("StatusDot").Fill = Color(row.Dot);
            string status = running ? "运行中   ·   PID " + row.Ping["pid"] + "   ·   v" + row.Ping["version"]
                : room.Ready ? "已停止   ·   启动后可打开看板" : "已停止   ·   首次启动将创建主房间";
            Label("Status").Text = working ? "正在处理…" : valid ? status : "配置异常   ·   已保留原始目录";
            Label("Messages").Text = running ? row.Stats.Text("messages") : "—";
            Label("Agents").Text = running ? row.Stats.Text("agents") : "—";
            Label("Tasks").Text = running ? row.Stats.Text("active_tasks") + " / " + row.Stats.Text("tasks") : "—";
            Label("Home").Text = room.Home;
            Label("Home").ToolTip = room.Home;
            Label("Address").Text = board ? row.Url + (row.Port == room.port ? "" : "   （配置端口 " + room.port + "）")
                : !valid ? "不可用" : running ? "端口被占用，当前看板不可用" : "127.0.0.1:" + room.port + "   （预设端口）";
            Label("Source").Text = room.chat_src ?? "";
            Label("Source").ToolTip = room.chat_src;
            Show("SourceRow", !string.IsNullOrWhiteSpace(room.chat_src));
            Button("Power").IsEnabled = valid && !working;
            Button("OpenBoard").IsEnabled = board && !working;
            Button("CopyAddress").IsEnabled = board;
            Button("OpenFolder").IsEnabled = Directory.Exists(room.Home) && !working;
            Button("Delete").IsEnabled = valid && !working;
            Button("Power").Background = Color(running ? "#FFFFFF" : "#5154D9");
            Button("Power").BorderBrush = Color(running ? "#D9DEEA" : "#5154D9");
            Button("Power").Foreground = Color(running ? "#33384B" : "#FFFFFF");
            Button("OpenBoard").Background = Color(board ? "#5154D9" : "#FFFFFF");
            Button("OpenBoard").BorderBrush = Color(board ? "#5154D9" : "#D9DEEA");
            Button("OpenBoard").Foreground = Color(board ? "#FFFFFF" : "#33384B");
            Label("PowerText").Text = running ? "停止房间" : "启动房间";
            Label("PowerIcon").Text = running ? "\uE71A" : "\uE768";
            Snippet();
        }

        static string[] Fields(string name)
        {
            var id = MemberId.Parse(name);
            return new[] { id.Model, id.Subtitle };
        }

        void DisplayProfile()
        {
            var profile = profiles[snippetTab];
            Show("GeminiModels", snippetTab == "AntigravityTab");
            Show("GeminiEfforts", snippetTab == "AntigravityTab");
            Input("Model").Text = profile[0];
            Input("Effort").Text = profile[1];
        }

        void GeminiMenu(bool models)
        {
            var current = GeminiModel.Find(Input("Model").Text);
            if (!models && current == null) return;
            var menu = new ContextMenu {
                PlacementTarget = Button(models ? "GeminiModels" : "GeminiEfforts"),
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
            };
            if (models)
            {
                foreach (var option in GeminiModel.Catalog)
                {
                    var item = new MenuItem { Header = option.Title, IsChecked = current == option };
                    item.Click += delegate {
                        Input("Model").Text = option.Title;
                        if (current != option)
                            Input("Effort").Text = GeminiModel.EffortLabel(option.DefaultEffort);
                    };
                    menu.Items.Add(item);
                }
            }
            else
            {
                string selectedEffort = Input("Effort").Text.Trim().ToLowerInvariant();
                if (selectedEffort == "extra") selectedEffort = "xhigh";
                foreach (string value in current.Efforts)
                {
                    string label = GeminiModel.EffortLabel(value);
                    var item = new MenuItem { Header = label, IsChecked = value == selectedEffort };
                    item.Click += delegate { Input("Effort").Text = label; };
                    menu.Items.Add(item);
                }
            }
            menu.IsOpen = true;
        }

        internal string TrialPrompt()
        {
            var server = RoomDocs.ServerName(selected.Room);
            var request = "请只通过 MCP 服务 " + server + " 调用 room_status。";
            if (snippetTab == "AntigravityTab")
                request += "如果工具按需加载，请直接使用 call_mcp_tool，传入 ServerName=\"" +
                    server + "\", ToolName=\"room_status\", Arguments={}。";
            return request + "请报告实际返回的房间名和消息、成员、任务数。不发言、不修改配置或文件。失败时告诉我具体错误。";
        }

        void Snippet()
        {
            if (selected == null) return;
            Room room = selected.Room;
            string text, tip;
            bool enabled = true;
            var gemini = snippetTab == "AntigravityTab" ? GeminiModel.Find(Input("Model").Text) : null;
            Button("GeminiEfforts").IsEnabled = gemini != null;
            try
            {
                if (room.Error != null) throw new IOException(room.Error);
                var member = gemini == null ? MemberId.Create(Input("Model").Text, Input("Effort").Text) :
                    gemini.Profile(Input("Effort").Text);
                string agent = member.Name;
                Label("MemberTitle").Text = member.Title;
                Label("MemberTitle").ToolTip = "@" + agent;
                Label("MemberEffort").Text = gemini == null ? member.Subtitle : GeminiModel.EffortLabel(member.Effort);
                if (snippetTab == "CodexTab")
                {
                    text = RoomDocs.Codex(room, agent);
                    tip = @"合入 %USERPROFILE%\.codex\config.toml 的对应条目，或使用项目内的 .codex\config.toml。";
                }
                else if (snippetTab == "AntigravityTab")
                {
                    text = RoomDocs.Mcp(room, agent, true);
                    tip = @"用下拉按钮选择 Gemini 模型和强度，也可手填。请与实际对话保持一致。项目配置放入 .agents\mcp_config.json。";
                }
                else if (snippetTab == "McpTab")
                {
                    text = RoomDocs.Mcp(room, agent);
                    tip = "将房间条目加入客户端的 mcpServers。同名会话共用阅读进度。";
                }
                else
                {
                    text = room.Ready ? RoomDocs.Join(room, agent) : "& " + RoomDocs.Quote(Paths.Cli) +
                        " --home " + RoomDocs.Quote(room.Home) + " post --as " + agent + " \"大家好，我是 " + agent + "，已加入。\"";
                    tip = "在 PowerShell 执行即可发言，房间会自动启动。看板上输入 @ 可以选择成员。";
                }
            }
            catch (Exception ex)
            {
                text = ex.Message; tip = ""; enabled = false;
                Label("MemberTitle").Text = "";
                Label("MemberTitle").ToolTip = null;
                Label("MemberEffort").Text = "";
            }
            if (Input("Snippet").Text != text) Input("Snippet").Text = text;
            Label("Tip").Text = tip;
            Button("Copy").IsEnabled = enabled;
            bool trial = enabled && (snippetTab == "CodexTab" || snippetTab == "AntigravityTab");
            Show("CopyTrial", trial);
            Button("CopyTrial").ToolTip = trial ? TrialPrompt() : null;
            Label("CopyLabel").Text = snippetTab == "ShellTab" ? "复制命令" : "复制配置";
            foreach (string name in profiles.Keys)
            {
                bool active = name == snippetTab;
                Button(name).Background = Color(active ? "#ECEEFF" : "#FFFFFF");
                Button(name).Foreground = Color(active ? "#484DC6" : "#676E85");
            }
        }

        void Notify(string message, bool error = false)
        {
            Label("Notice").Text = message;
            Label("Notice").Foreground = Color(error ? "#A13828" : "#116950");
            Find<Border>("Banner").Background = Color(error ? "#FDEAE6" : "#DCF5ED");
            Show("Banner", true);
            hide.Stop();
            hide.Start();
        }

        void Copy(string text, string message)
        {
            try { Clipboard.SetText(text); Notify(message); }
            catch (Exception ex) { Notify("无法写入剪贴板。" + ex.Message, true); }
        }

        void Open(bool board)
        {
            var row = selected;
            try
            {
                if (!board && Directory.Exists(row.Room.Home))
                    Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), "\"" + row.Room.Home + "\"");
                else if (board && row.Url.Length > 0)
                {
                    var live = new RoomRow(row.Room);
                    if (live.Url != row.Url) throw new IOException("房间状态已改变，请刷新后重试。");
                    Process.Start(new ProcessStartInfo(row.Url) { UseShellExecute = true });
                }
            }
            catch (Exception ex) { Notify(ex.Message, true); }
        }

        async void NewRoom()
        {
            if (dialogOpen) return;
            dialogOpen = true;
            try
            {
                var view = new CreateView(rows.SelectMany(r => new[] { r.Room.port, r.Port }).ToArray());
                view.Window.Owner = Window;
                if (view.Window.ShowDialog() != true) return;
                Input("Search").Clear();
                preferred = view.Created.Home;
                Notify("已创建「" + view.Created.name + "」" + (view.StartupError == null ? "" : "，启动失败，可重试。" + view.StartupError),
                    view.StartupError != null);
                await RefreshAsync();
            }
            catch (Exception ex) { Notify(ex.Message, true); }
            finally { dialogOpen = false; }
        }

        internal async Task ToggleAsync()
        {
            var row = selected;
            if (row == null || !busy.Add(row.Room.Home)) return;
            Details();
            try
            {
                if (row.Running) await Task.Run(() => Lifecycle.Stop(row.Room));
                else await Task.Run(() => Lifecycle.Start(row.Room));
                Notify((row.Running ? "已停止「" : "已启动「") + row.Name + "」");
            }
            catch (Exception ex) { Notify(ex.Message, true); }
            finally { busy.Remove(row.Room.Home); }
            await RefreshAsync();
        }

        async Task DeleteAsync()
        {
            var row = selected;
            if (row == null || busy.Contains(row.Room.Home)) return;
            string prompt = "将「" + row.Name + "」的整个数据目录移到 Windows 回收站？\n\n" + row.Room.Home +
                "\n\n运行中的房间会先停止。目录中的消息、任务、令牌、附件和其他文件会一起移走。";
            if (!row.Room.Ready) prompt = "移除尚未创建的 main 入口？以后可用「新建房间」重新创建 main。";
            if (MessageBox.Show(Window, prompt, "移到回收站", MessageBoxButton.OKCancel, MessageBoxImage.Warning,
                MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            if (!busy.Add(row.Room.Home)) return;
            Details();
            try
            {
                await Task.Run(() => Catalog.Recycle(row.Room, RecycleBin.Move));
                Notify(row.Room.Ready ? "已把「" + row.Name + "」移到回收站" : "已移除 main 入口");
            }
            catch (Exception ex) { Notify(ex.Message, true); }
            finally { busy.Remove(row.Room.Home); }
            await RefreshAsync();
        }
    }

    internal static class Desktop
    {
        [STAThread]
        public static void Main()
        {
            try
            {
                var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                var view = new Manager();
                app.Run(view.Window);
            }
            catch (Exception ex) { MessageBox.Show(ex.GetBaseException().Message, "Agent Room 启动失败", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
    }
}
