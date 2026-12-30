using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("Claude 中文插件")]
[assembly: System.Reflection.AssemblyProduct("ClaudeI18n")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.0.0.0")]

namespace ClaudeI18n
{
    static class Program
    {
        const string Title = "Claude 中文插件";
        const string MutexName = "Local\\ClaudeI18n.Host";
        const string EvDisable = "Local\\ClaudeI18n.Disable";
        const string EvRetry = "Local\\ClaudeI18n.Retry";
        const string EvShow = "Local\\ClaudeI18n.Show";

        [STAThread]
        static int Main(string[] args)
        {
            string cmd = args.Length > 0 ? args[0].TrimStart('-', '/').ToLowerInvariant() : "run";
            bool quiet = Array.IndexOf(args, "--yes") >= 0;
            gui = Array.IndexOf(args, "--gui") >= 0;
            if (cmd != "run" && !gui) Native.AttachConsole(-1);
            try { Console.OutputEncoding = Encoding.UTF8; } catch (Exception) { }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            try
            {
                switch (cmd)
                {
                    case "run": return Run(quiet);
                    case "disable": return DisableCmd(quiet);
                    case "status": return StatusCmd();
                    case "discover": return DiscoverCmd();
                    case "reload": return Signal(EvRetry) ? 0 : 1;
                    default:
                        Console.WriteLine("用法: ClaudeI18n.exe [run|disable|status|discover|reload] [--yes]");
                        return cmd == "help" || cmd == "h" || cmd == "?" ? 0 : 2;
                }
            }
            catch (Exception e)
            {
                Host.Log("fatal " + e.GetType().Name);
                if ((cmd == "run" || gui) && !quiet) Dialog(e.Message, false);
                else Console.WriteLine("错误: " + e.Message);
                return 1;
            }
        }

        static bool gui;
        static void Say(string s, bool final)
        {
            if (!gui) Console.WriteLine(s);
            else if (final) Dialog(s, false);
        }

        static bool IsRunning()
        {
            Mutex m;
            if (!Mutex.TryOpenExisting(MutexName, out m)) return false;
            m.Dispose();
            return true;
        }

        static bool Signal(string name)
        {
            EventWaitHandle e;
            if (!EventWaitHandle.TryOpenExisting(name, out e)) return false;
            using (e) e.Set();
            return true;
        }

        static int DiscoverCmd()
        {
            var i = Discovery.FindInstall();
            var s = Discovery.FindLocaleStore(i.IonDistPath);
            Console.WriteLine("Claude 版本: " + i.Version);
            Console.WriteLine("安装目录: " + i.AppDir);
            Console.WriteLine("语言模块: " + s.ModuleUrl);
            Console.WriteLine("导出名称: " + s.StoreExport + (s.UnwrapExport == null ? "" : " / " + s.UnwrapExport));
            Console.WriteLine("模块哈希: " + s.ModuleSha256);
            Console.WriteLine("内置语言: " + string.Join(", ", s.OfficialLocales ?? new string[0]));
            Console.WriteLine("数据目录: " + (ProfileGuard.FindProfileDir() ?? "未找到"));
            return 0;
        }

        static int StatusCmd()
        {
            string p = ProfileGuard.FindProfileDir();
            Console.WriteLine("插件进程: " + (IsRunning() ? "运行中" : "未运行"));
            Console.WriteLine("启用记录: " + (ProfileGuard.HasPendingRestore(Host.StateDir) ? "有（原语言 " + ProfileGuard.PreviousLocale(Host.StateDir) + "）" : "无"));
            Console.WriteLine("Claude 语言: " + (p == null ? "未知" : ProfileGuard.ReadLocale(p) ?? "默认"));
            Console.WriteLine("开发者模式: " + (p != null && ProfileGuard.IsDevToolsEnabled(p) ? "开启" : "关闭"));
            string f = Path.Combine(Host.StateDir, "status.txt");
            if (IsRunning() && File.Exists(f)) Console.Write(File.ReadAllText(f, Encoding.UTF8));
            return 0;
        }

        static int DisableCmd(bool quiet)
        {
            if (IsRunning() && Signal(EvDisable))
            {
                Say("正在停用…", false);
                var sw = Stopwatch.StartNew();
                while (IsRunning() && sw.Elapsed.TotalSeconds < 180) Thread.Sleep(300);
                bool done = !ProfileGuard.HasPendingRestore(Host.StateDir);
                Say(done ? "已停用并还原。" : "停用尚未完成，请查看提示。", true);
                return done ? 0 : 1;
            }
            if (!Directory.Exists(Host.StateDir)) { Say("插件未启用，无需还原。", true); return 0; }
            var h = new Host { Quiet = quiet, Ask = AskBox };
            bool ok = h.Disable();
            Say(ok ? "已停用并还原。" : "停用未完成。", true);
            return ok ? 0 : 1;
        }

        static bool AskBox(string text) { return Dialog(text, true); }

        static bool Dialog(string text, bool ask)
        {
            bool result = false;
            var t = new Thread(delegate()
            {
                using (var f = new Form())
                using (var font = new Font("Microsoft YaHei UI", 10f))
                {
                    f.Text = Title; f.Font = font; f.TopMost = true; f.ShowInTaskbar = true;
                    f.FormBorderStyle = FormBorderStyle.FixedDialog; f.MaximizeBox = f.MinimizeBox = false;
                    f.StartPosition = FormStartPosition.CenterScreen; f.AutoScaleMode = AutoScaleMode.Dpi;
                    f.AutoSize = true; f.AutoSizeMode = AutoSizeMode.GrowAndShrink; f.Padding = new Padding(16);
                    var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
                    panel.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(420, 0), MinimumSize = new Size(360, 0), Margin = new Padding(0, 0, 0, 16) });
                    var row = new FlowLayoutPanel { FlowDirection = FlowDirection.LeftToRight, AutoSize = true };
                    var yes = new Button { Text = ask ? "重启 Claude" : "确定", AutoSize = true, DialogResult = DialogResult.Yes, Padding = new Padding(8, 2, 8, 2) };
                    row.Controls.Add(yes); f.AcceptButton = yes; f.CancelButton = yes;
                    if (ask)
                    {
                        var no = new Button { Text = "暂不", AutoSize = true, DialogResult = DialogResult.No, Padding = new Padding(8, 2, 8, 2) };
                        row.Controls.Add(no); f.CancelButton = no;
                    }
                    panel.Controls.Add(row); f.Controls.Add(panel);
                    f.Shown += delegate { Native.Activate(f.Handle); };
                    result = f.ShowDialog() == DialogResult.Yes;
                }
            });
            t.SetApartmentState(ApartmentState.STA);
            t.Start(); t.Join();
            return result;
        }

        static int Run(bool quiet)
        {
            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created) { Native.AllowSetForegroundWindow(-1); Signal(EvShow); return 0; }
                using (var evS = new EventWaitHandle(false, EventResetMode.AutoReset, EvShow))
                using (var evD = new EventWaitHandle(false, EventResetMode.AutoReset, EvDisable))
                using (var evR = new EventWaitHandle(false, EventResetMode.AutoReset, EvRetry))
                using (var tray = new Tray(quiet))
                {
                    var host = tray.Host;
                    int exit = 0;
                    var worker = new Thread(delegate()
                    {
                        try
                        {
                            if (host.Enable())
                            {
                                host.Watch();
                                if (host.DisableRequested)
                                {
                                    if (host.Disable()) tray.Tell("已停用中文插件并还原设置。", false);
                                    else exit = 1;
                                    Thread.Sleep(1500);
                                }
                            }
                        }
                        catch (Exception e)
                        {
                            exit = 1;
                            Host.Log("fatal " + e.GetType().Name);
                            if (!quiet) Dialog(e.Message, false);
                        }
                        finally { tray.Finish(); }
                    });
                    worker.IsBackground = true;
                    worker.SetApartmentState(ApartmentState.MTA);
                    var sig = new Thread(delegate()
                    {
                        while (true)
                        {
                            int i = WaitHandle.WaitAny(new WaitHandle[] { evD, evR, evS });
                            if (i == 0) host.DisableRequested = true; else if (i == 1) host.RetryRequested = true; else tray.ShowPanel();
                        }
                    });
                    sig.IsBackground = true;
                    sig.Start();
                    worker.Start();
                    Application.Run(tray);
                    return exit;
                }
            }
        }

        sealed class Tray : ApplicationContext
        {
            public readonly Host Host;
            readonly NotifyIcon icon;
            readonly ToolStripMenuItem status, disable;
            readonly System.Windows.Forms.Timer timer;
            readonly Control invoker = new Control();
            string last;

            public Tray(bool quiet)
            {
                invoker.CreateControl();
                var _ = invoker.Handle;
                Host = new Host { Quiet = quiet, Ask = AskBox, Notify = Tell };
                var menu = new ContextMenuStrip();
                status = new ToolStripMenuItem("正在启动") { Enabled = false };
                menu.Items.Add(status);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("重新应用中文", null, delegate { Host.RetryRequested = true; });
                disable = new ToolStripMenuItem("停用并还原", null, delegate { Host.DisableRequested = true; disable.Enabled = false; });
                menu.Items.Add(disable);
                icon = new NotifyIcon { Icon = MakeIcon(), Text = Title, ContextMenuStrip = menu, Visible = true };
                icon.MouseClick += delegate(object s, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ShowPanel(); };
                Microsoft.Win32.SystemEvents.SessionEnding += delegate { Host.StopRequested = true; };
                timer = new System.Windows.Forms.Timer { Interval = 500 };
                timer.Tick += delegate
                {
                    string s = Host.Status;
                    if (s == last) return;
                    last = s;
                    status.Text = s;
                    if (panelLabel != null) panelLabel.Text = "当前状态：" + s;
                    string t = Title + " - " + s;
                    icon.Text = t.Length > 63 ? t.Substring(0, 63) : t;
                    try { if (Directory.Exists(Host.StateDir)) File.WriteAllText(Path.Combine(Host.StateDir, "status.txt"), "状态: " + s + "\r\n", Encoding.UTF8); } catch (Exception) { }
                };
                timer.Start();
            }

            public void Tell(string s, bool warn)
            {
                try { invoker.BeginInvoke((Action)delegate { icon.ShowBalloonTip(5000, Title, s, warn ? ToolTipIcon.Warning : ToolTipIcon.Info); }); } catch (Exception) { }
            }

            Form panelForm; Label panelLabel;

            public void ShowPanel()
            {
                invoker.BeginInvoke((Action)delegate
                {
                    if (panelForm == null)
                    {
                        var f = new Form { Text = Title, Icon = icon.Icon, Font = new Font("Microsoft YaHei UI", 10f), TopMost = true, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterScreen, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16) };
                        var col = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };
                        panelLabel = new Label { Text = "当前状态：" + Host.Status, AutoSize = true, MinimumSize = new Size(340, 0), Margin = new Padding(0, 0, 0, 16) };
                        col.Controls.Add(panelLabel);
                        var row = new FlowLayoutPanel { AutoSize = true };
                        var again = new Button { Text = "重新应用中文", AutoSize = true };
                        again.Click += delegate { f.Close(); Host.RetryRequested = true; };
                        var off = new Button { Text = "停用并还原", AutoSize = true };
                        off.Click += delegate { f.Close(); Host.DisableRequested = true; disable.Enabled = false; };
                        var hide = new Button { Text = "关闭窗口", AutoSize = true };
                        hide.Click += delegate { f.Close(); };
                        row.Controls.AddRange(new Control[] { again, off, hide });
                        col.Controls.Add(row); f.Controls.Add(col); f.CancelButton = hide;
                        f.FormClosed += delegate { panelForm = null; panelLabel = null; };
                        panelForm = f;
                        f.Show();
                    }
                    Native.Activate(panelForm.Handle);
                });
            }

            public void Finish()
            {
                invoker.BeginInvoke((Action)delegate { timer.Stop(); if (panelForm != null) panelForm.Close(); icon.Visible = false; ExitThread(); });
            }

            static Icon MakeIcon()
            {
                using (var b = new Bitmap(32, 32))
                {
                    using (var g = Graphics.FromImage(b))
                    using (var br = new SolidBrush(Color.FromArgb(201, 100, 66)))
                    using (var f = new Font("Microsoft YaHei", 20, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.FillEllipse(br, 0, 0, 31, 31);
                        g.DrawString("中", f, Brushes.White, new RectangleF(0, 1, 32, 32), sf);
                    }
                    IntPtr h = b.GetHicon();
                    var ic = (Icon)Icon.FromHandle(h).Clone();
                    Native.DestroyIcon(h);
                    return ic;
                }
            }
        }
    }
}
