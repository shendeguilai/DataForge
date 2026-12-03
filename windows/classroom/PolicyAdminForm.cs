using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DataForge.Classroom {
    internal sealed class PolicyAdminForm : Form {
        private readonly TextBox account = new TextBox();
        private readonly CheckBox appIdentity = new CheckBox {
            Text="需要软件策略时启动 Windows 应用程序标识服务", AutoSize=true
        };
        private readonly ListBox portable = new ListBox {DisplayMember="name"};
        private readonly Label status = new Label {AutoSize=true, MaximumSize=new Size(610, 0)};
        private readonly Label feedback = new Label {AutoSize=true, MaximumSize=new Size(610, 0)};
        private readonly FlowLayoutPanel actions = new FlowLayoutPanel {AutoSize=true, WrapContents=true, Width=620};
        private readonly FlowLayoutPanel catalogActions = new FlowLayoutPanel {AutoSize=true, WrapContents=false};
        private readonly List<PortableApp> applications = new List<PortableApp>();
        private readonly Timer timer = new Timer {Interval=3000};
        private bool busy;

        internal PolicyAdminForm() {
            Text="DataForge · 本机策略管理与恢复";
            ClientSize=new Size(650, 590);
            AutoScaleMode=AutoScaleMode.Dpi;
            StartPosition=FormStartPosition.CenterScreen;
            var layout = new FlowLayoutPanel {Dock=DockStyle.Fill, Padding=new Padding(16),
                FlowDirection=FlowDirection.TopDown, WrapContents=false, AutoScroll=true};
            layout.Controls.Add(new Label { Text="本机 Windows 标准学生用户名", AutoSize=true });
            account.Width=420;
            account.MaxLength=256;
            layout.Controls.Add(account);
            layout.Controls.Add(appIdentity);
            layout.Controls.Add(new Label {Text="管理员确认的便携程序", AutoSize=true, Margin=new Padding(3, 14, 3, 2)});
            layout.Controls.Add(new Label {Text="所选 .exe 必须位于管理员保护的本机目录。程序路径只保存在本机。", AutoSize=true});
            portable.Size=new Size(600, 112);
            layout.Controls.Add(portable);
            Button add = ButtonFor("添加或更新便携程序", (sender, args) => AddApplication());
            Button remove = ButtonFor("移除所选", (sender, args) => {
                var selected = portable.SelectedItem as PortableApp;
                if (selected == null) return;
                applications.Remove(selected);
                ReloadCatalog();
            });
            catalogActions.Controls.Add(add);
            catalogActions.Controls.Add(remove);
            layout.Controls.Add(catalogActions);

            var save = ButtonFor("保存本机授权", async (sender, args) => {
                string user = account.Text;
                bool service = appIdentity.Checked;
                var entries = applications.ToArray();
                await Run(() => PolicyHost.SaveSettings(StudentAccount.Resolve(user), service, entries),
                    "授权和程序清单已保存。策略将在该账户登录和同步后处理。");
            });
            actions.Controls.Add(save);
            actions.Controls.Add(ButtonFor("刷新已保存的清单", async (sender, args) => {
                await Run(PolicyHost.Refresh, "已请求重新扫描并上报软件清单。");
            }));
            actions.Controls.Add(ButtonFor("撤销授权并恢复", async (sender, args) => {
                await Run(() => PolicyHost.ClearAuthorization(false), "已撤销本机授权并恢复 DataForge 设置。");
                ReadSettings();
            }));
            actions.Controls.Add(ButtonFor("恢复并解除本机配对", async (sender, args) => {
                if (MessageBox.Show(this, "恢复课堂策略并删除本机设备凭据？重新连接时需要新的配对码。", Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                await Run(() => PolicyHost.ClearAuthorization(true), "已恢复 DataForge 设置并解除本机配对。");
                ReadSettings();
            }));
            layout.Controls.Add(actions);
            layout.Controls.Add(new Label {Text="本机状态", AutoSize=true, Margin=new Padding(3, 14, 3, 2)});
            layout.Controls.Add(status);
            layout.Controls.Add(feedback);
            Controls.Add(layout);
            AcceptButton=save;
            ReadSettings();
            ReadStatus();
            timer.Tick += (sender, args) => ReadStatus();
            timer.Start();
            FormClosed += (sender, args) => timer.Dispose();
        }

        private static Button ButtonFor(string text, EventHandler click) {
            var button = new Button {Text=text, AutoSize=true};
            button.Click += click;
            return button;
        }

        private void ReadSettings() {
            try {
                var settings = PolicyHost.Settings();
                account.Text = StudentAccount.Name(settings.studentSid) ?? "";
                appIdentity.Checked = settings.startAppIdentity;
                applications.Clear();
                applications.AddRange((settings.portable ?? new PortableApp[0]).Where(item => item != null));
                ReloadCatalog();
            } catch (Exception error) { feedback.Text=error.Message; }
        }

        private void ReadStatus() {
            if (IsDisposed) return;
            try {
                var result = PolicyStore.Read<LocalPolicyStatus>("LocalStatus");
                status.Text = result == null ? "等待策略服务" :
                    "软件：" + result.apps + "　浏览器：" + result.web + Environment.NewLine + result.detail;
            } catch (Exception error) { status.Text=error.Message; }
        }

        private void ReloadCatalog() {
            portable.Items.Clear();
            portable.Items.AddRange(applications.ToArray());
        }

        private void AddApplication() {
            using (var picker = new OpenFileDialog {Title="选择程序入口", Filter="Windows 程序 (*.exe)|*.exe",
                    CheckFileExists=true, DereferenceLinks=false, RestoreDirectory=true}) {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                string path = Inventory.ManagedExecutable(picker.FileName);
                if (path == null) {
                    feedback.Text="无法使用这个入口。请选择管理员保护的本机目录中的非系统、非管理 .exe 程序。";
                    return;
                }
                using (var form = new Form {Text="便携程序名称", Size=new Size(405, 150),
                        StartPosition=FormStartPosition.CenterParent, AutoScaleMode=AutoScaleMode.Dpi}) {
                    var entry = new TextBox {Text=Path.GetFileNameWithoutExtension(path), MaxLength=240, Width=350};
                    var button = new Button {Text="确认", DialogResult=DialogResult.OK, AutoSize=true};
                    var layout = new FlowLayoutPanel {Dock=DockStyle.Fill, Padding=new Padding(12)};
                    layout.Controls.Add(entry);
                    layout.Controls.Add(button);
                    form.Controls.Add(layout);
                    form.AcceptButton=button;
                    if (form.ShowDialog(this) != DialogResult.OK) return;
                    string name = Inventory.Metadata(entry.Text, 240);
                    if (name.Length == 0) {feedback.Text="请输入便携程序的显示名称。"; return;}
                    var current = applications.FirstOrDefault(item => String.Equals(item.name, name, StringComparison.OrdinalIgnoreCase));
                    if (current == null) {
                        if (applications.Count >= 256) {feedback.Text="最多可添加 256 个便携程序。"; return;}
                        applications.Add(new PortableApp {name=name, path=path});
                    } else current.path=path;
                    ReloadCatalog();
                    feedback.Text="请保存本机授权以提交程序清单。";
                }
            }
        }

        private async Task Run(Action action, string success) {
            if (busy) return;
            busy=true;
            catalogActions.Enabled=actions.Enabled=account.Enabled=appIdentity.Enabled=false;
            feedback.Text="正在处理…";
            try { await Task.Run(action); feedback.Text=success; }
            catch (Exception error) { feedback.Text=error.Message; }
            finally {
                if (!IsDisposed) {
                    busy=false;
                    catalogActions.Enabled=actions.Enabled=account.Enabled=appIdentity.Enabled=true;
                    ReadStatus();
                }
            }
        }
    }
}
