using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace AgentRoom
{
    internal abstract class View
    {
        public readonly Window Window;
        protected View(string resource)
        {
            string xaml = Shared.Resource(resource).Replace("<!--styles-->", Shared.Resource("Styles.xaml"));
            Window = (Window)XamlReader.Parse(xaml);
            Window.Icon = Icon();
            Window.MaxHeight = SystemParameters.WorkArea.Height;
        }

        public T Find<T>(string name) where T : FrameworkElement { return (T)Window.FindName(name); }
        public TextBox Input(string name) { return Find<TextBox>(name); }
        public TextBlock Label(string name) { return Find<TextBlock>(name); }
        public Button Button(string name) { return Find<Button>(name); }
        public void Show(string name, bool visible)
        {
            Find<FrameworkElement>(name).Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }

        protected static Brush Color(string hex) { return (Brush)new BrushConverter().ConvertFromString(hex); }

        protected static BitmapImage Icon()
        {
            using (var stream = typeof(View).Assembly.GetManifestResourceStream("icon.png"))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = stream;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
        }
    }

    internal sealed class CreateView : View
    {
        readonly int[] reserved;
        bool custom, setting, busy;
        public Room Created { get; private set; }
        public string StartupError { get; private set; }

        public CreateView(int[] reserved) : base("Create.xaml")
        {
            this.reserved = reserved;
            var preset = CodexLink.Default();
            if (preset != null && preset.inherit)
            {
                var primary = MemberId.Parse(preset.profile);
                string names = primary.Title + " · " + primary.Subtitle;
                if (preset.HasDelegate)
                {
                    var secondary = MemberId.Parse(preset.ag_profile);
                    names += " 和 " + secondary.Title + " · " + secondary.Subtitle;
                }
                Label("DefaultAdmins").Text = "自动关联 RoomAdmin　" + names;
                Show("DefaultAdmins", true);
            }
            Input("RoomName").TextChanged += delegate { UpdateFolder(); Validate(); };
            Input("Folder").TextChanged += delegate { if (!setting) custom = true; Validate(); };
            Input("Chat").TextChanged += delegate { Validate(); };
            Input("Port").TextChanged += delegate { Validate(); };
            Button("DefaultFolder").Click += delegate { custom = false; UpdateFolder(); Validate(); };
            Button("BrowseFolder").Click += delegate { PickFolder(); };
            Button("BrowseFile").Click += delegate { PickChat(); };
            Button("Suggest").Click += delegate { Suggest(); };
            Button("Create").Click += async delegate
            {
                if (await CreateAsync()) Window.DialogResult = true;
            };
            Window.Closing += (sender, e) => { if (busy) e.Cancel = true; };
            Window.ContentRendered += delegate { Input("RoomName").Focus(); };
            Suggest();
            UpdateFolder();
            Validate();
        }

        string Name { get { return Input("RoomName").Text.Trim(); } }
        string Chat { get { return Input("Chat").Text.Trim(); } }
        string Folder { get { return Input("Folder").Text.Trim(); } }

        void Suggest()
        {
            try { Input("Port").Text = Paths.Suggest(reserved).ToString(); }
            catch (Exception ex) { Label("Validation").Text = ex.Message; }
        }

        void UpdateFolder()
        {
            if (custom) return;
            setting = true;
            Input("Folder").Text = Paths.Same(Name, "main") ? Paths.Main : Paths.Root + "\\" + Name;
            Input("Folder").CaretIndex = Input("Folder").Text.Length;
            Input("Folder").Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!custom) Input("Folder").ScrollToHorizontalOffset(Input("Folder").ExtentWidth);
            }));
            setting = false;
        }

        internal void Validate()
        {
            Show("NameHint", Input("RoomName").Text.Length == 0);
            Show("ChatHint", Input("Chat").Text.Length == 0);
            Input("Folder").ToolTip = Folder;
            Input("Chat").ToolTip = Chat;
            Button("DefaultFolder").IsEnabled = custom;
            Button("Create").IsEnabled = false;
            Label("Validation").Text = "";
            if (Name.Length == 0 || busy) return;
            try
            {
                Paths.CheckName(Name);
                bool main = Paths.Same(Name, "main");
                int port;
                if (!int.TryParse(Input("Port").Text, out port)) throw new ArgumentException("请填写整数端口。");
                Paths.CheckPort(port);
                if (Folder.Length == 0 || !(Path.IsPathRooted(Folder) || Folder.StartsWith(@"~\")))
                    throw new ArgumentException("请填写绝对路径，或恢复默认目录。");
                string folder = Paths.Full(Folder);
                if (main && !Paths.Same(folder, Paths.Main)) throw new ArgumentException("请使用 main 的默认目录。");
                Paths.Validate(folder, main);
                if (File.Exists(folder) || Directory.Exists(folder) && ((!custom && !main) || Directory.EnumerateFileSystemEntries(folder).Any()))
                    throw new IOException("目录已存在，请更换名称或选择其他空目录。");
                if (Chat.Length > 0 && !File.Exists(Paths.Full(Chat))) throw new FileNotFoundException("找不到聊天源文件。");
                Button("Create").IsEnabled = true;
            }
            catch (Exception ex) { Label("Validation").Text = ex.Message; }
        }

        void PickFolder()
        {
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog { Description = "选择一个空目录作为房间数据目录" })
            {
                if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) Input("Folder").Text = dialog.SelectedPath;
            }
        }

        void PickChat()
        {
            var dialog = new OpenFileDialog { Title = "选择聊天源文件", Filter = "Markdown 文件|*.md|所有文件|*.*" };
            if (dialog.ShowDialog(Window) == true) Input("Chat").Text = dialog.FileName;
        }

        internal async Task<bool> CreateAsync()
        {
            Validate();
            if (busy || !Button("Create").IsEnabled) return false;
            string name = Name, folder = custom ? Folder : null, chat = Chat;
            int port = int.Parse(Input("Port").Text);
            bool start = Find<CheckBox>("AutoStart").IsChecked == true;
            busy = true;
            Find<StackPanel>("Surface").IsEnabled = false;
            Button("Create").Content = "正在创建…";
            try
            {
                Created = await Task.Run(() => Catalog.Create(name, port, folder, chat));
                if (start)
                {
                    try { await Task.Run(() => Lifecycle.Start(Created)); }
                    catch (Exception ex) { StartupError = ex.Message; }
                }
                return true;
            }
            catch (Exception ex)
            {
                Label("Validation").Text = ex.Message;
                Find<StackPanel>("Surface").IsEnabled = true;
                Button("Create").Content = "创建房间";
                return false;
            }
            finally { busy = false; }
        }
    }
}
