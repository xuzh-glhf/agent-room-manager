using System;
using System.Drawing;
using System.Windows.Forms;

namespace AgentRoom
{
    // Only an explicit local interaction can approve. Nothing in the browser
    // request or a room message determines the decision or edits the command.
    internal static class NativeCommandDialog
    {
        public static bool Confirm(string title, string directory, string command, Func<bool> expired)
        {
            using (var window = new Form())
            using (var font = new Font("Microsoft YaHei UI", 10))
            using (var mono = new Font(FontFamily.GenericMonospace, 10))
            using (var timer = new Timer { Interval = 350 })
            {
                window.Text = "Agent Room · Codex 命令审核";
                window.Font = font;
                window.StartPosition = FormStartPosition.CenterScreen;
                window.MinimumSize = new Size(530, 345);
                window.ClientSize = new Size(730, 470);
                window.BackColor = Color.White;
                var layout = new TableLayoutPanel {
                    Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 5
                };
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                for (int i = 0; i < 5; i++)
                    layout.RowStyles.Add(i == 3 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(new Label { Text = title, AutoSize = true, UseMnemonic = false });
                layout.Controls.Add(new Label {
                    Text = "允许后，Codex 可在沙箱外执行下方整条命令，可能访问网络及项目外的文件。请核对所有参数、路径和目标主机。",
                    AutoSize = true, Dock = DockStyle.Fill, ForeColor = Color.DarkRed, Padding = new Padding(0, 10, 0, 8)
                });
                layout.Controls.Add(new Label {
                    Text = "工作目录  " + directory, AutoSize = true, UseMnemonic = false, Padding = new Padding(0, 0, 0, 6)
                });
                layout.Controls.Add(new TextBox {
                    Multiline = true, ReadOnly = true, Font = mono, Dock = DockStyle.Fill, WordWrap = true,
                    ScrollBars = ScrollBars.Vertical, BackColor = Color.WhiteSmoke,
                    Text = command.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n")
                });
                var buttons = new FlowLayoutPanel {
                    FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true,
                    Padding = new Padding(0, 8, 0, 0)
                };
                var deny = new Button { Text = "拒绝", AutoSize = true, DialogResult = DialogResult.Cancel };
                var allow = new Button { Text = "仅允许这一次", AutoSize = true, DialogResult = DialogResult.Yes };
                buttons.Controls.Add(deny);
                buttons.Controls.Add(allow);
                layout.Controls.Add(buttons);
                window.Controls.Add(layout);
                window.CancelButton = deny;
                window.Shown += (s, e) => deny.Focus();
                timer.Tick += (s, e) => { if (expired()) window.Close(); };
                timer.Start();
                return !expired() && window.ShowDialog() == DialogResult.Yes && !expired();
            }
        }
    }
}
