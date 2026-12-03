using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace DataForge.Classroom {
    internal sealed class PairForm : Form {
        private readonly TextBox site = new TextBox(), code = new TextBox();
        private readonly Label result = new Label {AutoSize=true, MaximumSize=new Size(440,0)};
        private readonly Button pair = new Button {Text="绑定设备", AutoSize=true};
        internal PairForm() {
            Text="DataForge · 设备配对"; AutoScaleMode=AutoScaleMode.Dpi; ClientSize=new Size(490,300);
            StartPosition=FormStartPosition.CenterScreen;
            var layout = new FlowLayoutPanel {Dock=DockStyle.Fill,Padding=new Padding(18),
                FlowDirection=FlowDirection.TopDown,WrapContents=false,AutoScroll=true};
            site.Width=425; code.Width=300; code.MaxLength=16; site.Text=Station.Website() ?? "https://";
            layout.Controls.Add(new Label {Text="DataForge 网站地址",AutoSize=true}); layout.Controls.Add(site);
            layout.Controls.Add(new Label {Text="管理员为本座位生成的配对码",AutoSize=true}); layout.Controls.Add(code);
            layout.Controls.Add(pair); layout.Controls.Add(result); Controls.Add(layout);
            var policy = new Button {Text="本机策略管理与恢复",AutoSize=true};
            policy.Click += delegate { using (var form = new PolicyAdminForm()) form.ShowDialog(this); };
            layout.Controls.Add(policy);
            AcceptButton=pair;
            pair.Click += async delegate {
                string origin=site.Text.Trim(), pairing=code.Text.Trim();
                pair.Enabled=false; result.Text="正在配对…";
                try {
                    var bound=await Task.Run(() => Station.Pair(origin,pairing));
                    code.Clear(); result.Text="已绑定到 "+bound.room+" · "+bound.seat+" 号。学生登录后即可接收课堂邀请。";
                } catch (Exception e) {result.Text="配对失败。"+e.Message;}
                finally {pair.Enabled=true;}
            };
        }
    }

    internal sealed class StudentTray : ApplicationContext {
        private readonly NotifyIcon icon;
        private readonly Timer timer = new Timer {Interval=1800};
        private readonly ToolStripMenuItem open, stop, status;
        private NamedPipeClientStream pipe;
        private StreamReader reader;
        private bool busy, closing;
        private volatile bool cancel;
        private Offer current;
        private string lastPrompt, suppressed;
        private Form prompt;

        internal StudentTray() {
            var menu=new ContextMenuStrip();
            status=new ToolStripMenuItem("正在连接设备服务") {Enabled=false}; menu.Items.Add(status);
            open=new ToolStripMenuItem("查看共享邀请",null,(s,e)=>OpenInvitation()); menu.Items.Add(open);
            stop=new ToolStripMenuItem("结束本次共享",null,(s,e)=>EndLocal()); menu.Items.Add(stop);
            menu.Items.Add("退出课堂界面",null,(s,e)=>ExitThread());
            icon=new NotifyIcon {Text="DataForge 课堂共享",Icon=SystemIcons.Information,ContextMenuStrip=menu,Visible=true};
            icon.DoubleClick += (s,e)=>ShowStatus();
            icon.BalloonTipClicked += (s,e)=>ShowStatus();
            open.Enabled=stop.Enabled=false;
            timer.Tick += async (s,e)=>await Poll(); timer.Start();
        }
        private LocalView ReadStatus() {
            if (pipe==null) {
                pipe=new NamedPipeClientStream(".",Station.Pipe,PipeDirection.InOut,PipeOptions.None,TokenImpersonationLevel.Identification);
                pipe.Connect(750);
                reader=new StreamReader(pipe,new UTF8Encoding(false),false,1024,true);
            }
            bool end=cancel; cancel=false;
            pipe.WriteByte((byte)(end?'X':'?')); pipe.Flush();
            string line=reader.ReadLine();
            if (line==null) throw new IOException();
            return Station.Decode<LocalView>(line);
        }
        private void Disconnect() {
            if (pipe!=null) pipe.Dispose();
            pipe=null; reader=null;
        }
        private async Task Poll() {
            if (busy || closing) return;
            busy=true;
            try {
                var state=await Task.Run((Func<LocalView>)ReadStatus);
                if (closing) return;
                current=state.offer;
                status.Text=current==null?state.status:current.room+" · "+current.seat+" 号 · "+current.teacher;
                open.Enabled=current!=null && current.state=="PENDING" && current.id!=suppressed;
                stop.Enabled=current!=null;
                if (!open.Enabled && prompt!=null) prompt.Close();
                if (open.Enabled && current.id!=lastPrompt) {
                    lastPrompt=current.id;
                    ShowPrompt();
                }
                icon.Text=current!=null && current.state=="SHARING" ? "DataForge · 正在共享屏幕" : "DataForge 课堂共享";
            } catch {
                Disconnect();
                if (closing) return;
                current=null; open.Enabled=stop.Enabled=false; status.Text="未连接到设备服务";
                if (prompt!=null) prompt.Close();
            } finally {busy=false;}
        }
        private void ShowStatus() {
            if (open.Enabled) ShowPrompt();
            else icon.ShowBalloonTip(3500,"DataForge 课堂共享",status.Text,ToolTipIcon.Info);
        }
        private void ShowPrompt() {
            if (prompt!=null) {prompt.Activate();return;}
            if (current==null || current.state!="PENDING") return;
            var shown=current;
            var form=new Form {Text="DataForge · 课堂邀请",ClientSize=new Size(400,150),
                AutoScaleMode=AutoScaleMode.Dpi,StartPosition=FormStartPosition.CenterScreen};
            var layout=new FlowLayoutPanel {Dock=DockStyle.Fill,Padding=new Padding(14)};
            layout.Controls.Add(new Label {Width=365,Height=55,Text=shown.teacher+" 邀请你共享屏幕。"+Environment.NewLine+
                shown.room+" · "+shown.seat+" 号座位"});
            var accept=new Button {Text="查看邀请并选择画面",AutoSize=true};
            var decline=new Button {Text="拒绝",AutoSize=true};
            accept.Click+=(s,e)=>OpenInvitation();
            decline.Click+=async (s,e)=>{
                suppressed=shown.id; form.Close();
                try {
                    string origin=Station.Website();
                    await Task.Run(()=>Station.Post<object>(origin,"/api/classroom/share/decline",new {},shown.ticket));
                } catch {EndLocal();}
            };
            layout.Controls.Add(accept);layout.Controls.Add(decline);form.Controls.Add(layout);
            prompt=form;form.FormClosed+=(s,e)=>prompt=null;form.Show();
        }
        private void OpenInvitation() {
            if (current==null || current.state!="PENDING" || current.ticket==null ||
                    !Regex.IsMatch(current.ticket,"^[A-Za-z0-9_-]{43}$")) return;
            try {
                string url=Station.Origin(Station.Website())+"/classroom-share.html#"+current.ticket;
                Process.Start(new ProcessStartInfo(url) {UseShellExecute=true});
                if (prompt!=null) prompt.Close();
            } catch (Exception e) {MessageBox.Show(e.Message,"无法打开课堂邀请");}
        }
        private void EndLocal() {
            if (current!=null) suppressed=current.id;
            cancel=true; if (prompt!=null) prompt.Close();
        }
        protected override void ExitThreadCore() {
            closing=true;timer.Stop();Disconnect();if (prompt!=null) prompt.Close();
            icon.Visible=false;icon.Dispose();timer.Dispose();base.ExitThreadCore();
        }
    }
}
