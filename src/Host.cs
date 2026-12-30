using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace ClaudeI18n
{
    // Owns the enable/watch/disable lifecycle. All methods except the flags run on one worker thread.
    sealed class Host
    {
        public static readonly string StateDir = Environment.GetEnvironmentVariable("CLAUDE_I18N_STATE")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClaudeI18n");

        sealed class Win
        {
            public bool Applied, GaveUp;
            public string Doc;
            public int Fails, Misses;
            public DateTime Next = DateTime.MinValue, Seen = DateTime.UtcNow;
            public readonly List<DateTime> Runs = new List<DateTime>();
        }

        readonly Dictionary<IntPtr, Win> wins = new Dictionary<IntPtr, Win>();
        public ClaudeInstall Install;
        public LocaleStoreInfo Info;
        Bridge bridge;
        Payload payload;
        string profile;
        public volatile bool StopRequested, DisableRequested, RetryRequested, ForceOnce;
        public volatile string Status = "正在启动";
        public Func<string, bool> Ask;
        public Action<string, bool> Notify;
        public bool Quiet;

        public static void Log(string code)
        {
            try
            {
                if (!Directory.Exists(StateDir)) return;
                string f = Path.Combine(StateDir, "status.log");
                if (File.Exists(f) && new FileInfo(f).Length > 100000) File.Delete(f);
                File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + code + "\r\n");
            }
            catch (Exception) { }
        }

        void Set(string s) { Status = s; }
        void Tell(string s, bool warn) { if (Notify != null) Notify(s, warn); }
        bool Confirm(string s) { return Quiet || (Ask != null && Ask(s)); }

        void Locate()
        {
            Install = Discovery.FindInstall();
            bridge = new Bridge(Install.ExePath);
            if (Environment.GetEnvironmentVariable("CLAUDE_I18N_SHOW_DEVTOOLS") == "1") bridge.HideDevTools = false;
            profile = ProfileGuard.FindProfileDir();
            if (profile == null) throw new DiscoveryException("未找到 Claude 第三方推理（3P）模式的数据目录。请先以 3P 模式启动一次 Claude，再运行本插件。");
        }

        void Launch()
        {
            if (!string.IsNullOrEmpty(Install.AppUserModelId)) Process.Start("explorer.exe", "shell:AppsFolder\\" + Install.AppUserModelId);
            else Process.Start(new ProcessStartInfo(Install.ExePath) { UseShellExecute = true, WorkingDirectory = Install.AppDir });
        }

        bool RestartClaude()
        {
            Set("正在重启 Claude");
            if (!bridge.QuitClaude(30000)) { Tell("Claude 未能退出。请从 Claude 菜单选择“文件 → 退出”后重试。", true); return false; }
            Thread.Sleep(1000);
            return true;
        }

        // Returns false when the user cancelled.
        public bool Enable()
        {
            Locate();
            Info = Discovery.FindLocaleStore(Install.IonDistPath);
            if (Info.OfficialLocales != null && Array.IndexOf(Info.OfficialLocales, "zh-Hans") >= 0)
                throw new DiscoveryException("当前 Claude 已内置简体中文，请直接在 Claude 设置中切换语言。");

            bool running = bridge.ClaudeRunning();
            bool needRestart = running && !ProfileGuard.IsDevToolsEnabled(profile);
            if (needRestart)
            {
                if (!Confirm("首次启用需要重启一次 Claude，以开启 Claude 自带的开发者模式。\n\n请先保存正在进行的工作。现在重启 Claude 吗？")) return false;
                if (!RestartClaude()) return false;
            }
            Directory.CreateDirectory(StateDir);
            string prev = ProfileGuard.Begin(profile, StateDir);
            payload = new Payload(Info, prev, StateDir);
            Log("enabled " + Install.Version);
            if (!bridge.ClaudeRunning() || bridge.AppWindows().Count == 0) Launch();
            ForceOnce = true;
            Set("等待 Claude 窗口");
            return true;
        }

        static bool Eligible(string path)
        {
            if (path == null) return false;
            foreach (var p in new[] { "/quick", "/about", "/buddy", "/mobile/", "/device-code-verify", "/frame-", "/find-in-page" })
                if (path.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        public void Watch()
        {
            bool announced = false;
            while (!StopRequested && !DisableRequested)
            {
                try
                {
                    if (RetryRequested) { RetryRequested = false; wins.Clear(); ForceOnce = true; }
                    if (Tick() && !announced) { announced = true; Tell("已切换为简体中文。点击托盘图标或再次运行本程序即可停用。", false); }
                }
                catch (Exception e) { Log("watch-error " + e.GetType().Name); }
                for (int i = 0; i < 10 && !StopRequested && !DisableRequested && !RetryRequested; i++) Thread.Sleep(150);
            }
        }

        bool Tick()
        {
            var list = bridge.AppWindows();
            foreach (var k in new List<IntPtr>(wins.Keys)) if (!Native.IsWindow(k)) wins.Remove(k);
            if (list.Count == 0) { Set("等待 Claude 窗口"); return false; }

            bool any = false;
            foreach (var h in list)
            {
                if (StopRequested || DisableRequested) break;
                Win w;
                if (!wins.TryGetValue(h, out w)) { w = new Win(); wins[h] = w; }
                if (Native.IsIconic(h) || w.GaveUp || DateTime.UtcNow < w.Next) continue;

                var m = Bridge.Marker(h);
                string doc;
                if (m != null && m[2] == "ok")
                {
                    if (!w.Applied || w.Doc == null) { Bridge.AppPath(h, out doc); w.Doc = doc; }
                    w.Applied = true; w.Misses = 0; w.Fails = 0; any = true; continue;
                }
                if (m != null && m[2] == "off") { w.Applied = false; w.GaveUp = true; Log("stepped-aside"); continue; }
                if (m != null && (m[2] == "load" || m[2] == "pick") && w.Fails == 0 && (DateTime.UtcNow - w.Seen).TotalSeconds < 60) continue;

                string path = Bridge.AppPath(h, out doc);
                if (!Eligible(path)) continue;

                if (w.Applied)
                {
                    if (m == null && doc == w.Doc) continue; // same document, marker merely hidden
                    if (++w.Misses < 2) continue;            // confirm the page really reloaded
                }
                if (!w.Applied && (DateTime.UtcNow - w.Seen).TotalSeconds < 2) continue;
                if (!ForceOnce && (!bridge.ClaudeForeground() || Native.IdleMs() < 600)) continue;

                w.Runs.RemoveAll(delegate(DateTime t) { return (DateTime.UtcNow - t).TotalMinutes > 2; });
                if (w.Runs.Count >= 5) { w.GaveUp = true; Log("too-many-reloads"); Tell("页面频繁刷新，已暂停自动切换。可在托盘菜单中选择“重新应用”。", true); continue; }
                w.Runs.Add(DateTime.UtcNow);
                w.Applied = false;

                bool peers = false;
                foreach (var kv in wins) if (kv.Key != h && kv.Value.Applied) peers = true;
                Set("正在切换为中文");
                var r = bridge.Run(h, payload.Apply(peers), payload.DataFile, 45000);
                if (!r.Ok && r.Code == "no-peer") r = bridge.Run(h, payload.Apply(false), payload.DataFile, 45000);
                Log("apply " + r.Code);
                Payload.ForgetRecent();
                if (r.Ok) { Bridge.AppPath(h, out doc); w.Doc = doc; w.Applied = true; w.Misses = 0; w.Fails = 0; any = true; ForceOnce = false; continue; }

                w.Fails++;
                w.Next = DateTime.UtcNow.AddSeconds(3 * w.Fails);
                bool fatal = r.Code == "module-mismatch" || r.Code == "wrong-origin";
                if (r.Code == "devtools-unavailable" && w.Fails == 1 && bridge.ClaudeRunning())
                {
                    // Claude may have been started before Developer Mode was switched on.
                    if (!ProfileGuard.IsDevToolsEnabled(profile)) ProfileGuard.Begin(profile, StateDir);
                    if (Confirm("无法打开 Claude 的开发者工具，可能需要重启 Claude 才能生效。\n\n现在重启 Claude 吗？") && RestartClaude())
                    { wins.Clear(); Launch(); ForceOnce = true; return false; }
                }
                if (fatal || w.Fails >= 3)
                {
                    w.GaveUp = true; ForceOnce = false;
                    Tell(Explain(r.Code), true);
                }
            }
            int applied = 0, failed = 0;
            foreach (var h in list) { Win w; if (wins.TryGetValue(h, out w)) { if (w.Applied) applied++; if (w.GaveUp) failed++; } }
            Set(applied > 0 ? "已启用（" + applied + " 个窗口）" : failed > 0 ? "未能应用，可重试" : "等待切换");
            return any;
        }

        static string Explain(string code)
        {
            switch (code)
            {
                case "devtools-unavailable": return "无法打开 Claude 开发者工具。组织策略可能禁用了开发者模式，或需要重启 Claude。";
                case "module-mismatch": return "Claude 已更新，请退出插件后重新运行。";
                case "devtools-busy": return "请先关闭已打开的 Claude 开发者工具窗口，再从托盘菜单选择“重新应用”。";
                case "no-focus": return "未能切换到 Claude 窗口。请点击 Claude 窗口后从托盘菜单选择“重新应用”。";
                default: return "切换中文失败（" + code + "）。可从托盘菜单选择“重新应用”。";
            }
        }

        // Returns true when everything was restored and removed.
        public bool Disable()
        {
            if (!Directory.Exists(StateDir)) return true;
            if (bridge == null) Locate();
            Set("正在恢复原语言");

            if (bridge.ClaudeRunning() && ProfileGuard.IsDevToolsEnabled(profile))
            {
                if (payload == null)
                {
                    try { payload = new Payload(Info ?? Discovery.FindLocaleStore(Install.IonDistPath), ProfileGuard.PreviousLocale(StateDir) ?? "en-US", StateDir); }
                    catch (DiscoveryException) { }
                }
                if (payload != null)
                {
                    var list = bridge.AppWindows();
                    if (list.Count == 0 && ProfileGuard.NeedsOfflineRestore(profile, StateDir))
                    {
                        Launch();
                        for (int i = 0; i < 20 && list.Count == 0; i++) { Thread.Sleep(500); list = bridge.AppWindows(); }
                        Thread.Sleep(1500);
                    }
                    foreach (var h in list)
                    {
                        if (Native.IsIconic(h)) { Native.ShowWindow(h, 9); Thread.Sleep(800); }
                        var m = Bridge.Marker(h);
                        Win w;
                        bool known = wins.TryGetValue(h, out w) && w.Applied;
                        if (m != null ? m[2] != "ok" : !(known || (wins.Count == 0 && ProfileGuard.NeedsOfflineRestore(profile, StateDir) && Eligible(Bridge.AppPath(h))))) continue;
                        for (int i = 0; i < 2; i++)
                        {
                            var r = bridge.Run(h, payload.Restore(), null, 40000);
                            Log("restore " + r.Code);
                            if (r.Ok) break;
                        }
                    }
                    for (int i = 0; i < 20 && ProfileGuard.NeedsOfflineRestore(profile, StateDir); i++) Thread.Sleep(300);
                }
            }

            bool relaunch = false;
            if (bridge.ClaudeRunning() && ProfileGuard.NeedsOfflineRestore(profile, StateDir))
            {
                if (!Confirm("需要重启 Claude 才能还原语言设置。现在重启 Claude 吗？\n\n选择“暂不”将在 Claude 下次完全退出后自动完成。"))
                {
                    Set("等待 Claude 退出以完成还原");
                    Tell("将在 Claude 完全退出后自动完成还原。", false);
                    while (bridge.ClaudeRunning()) { if (StopRequested) return false; Thread.Sleep(1000); }
                    Thread.Sleep(1500);
                }
                else
                {
                    if (!RestartClaude()) return false;
                    relaunch = true;
                }
            }
            ProfileGuard.End(profile, StateDir);
            Payload.ForgetRecent();
            try { if (Directory.Exists(StateDir)) Directory.Delete(StateDir, true); } catch (IOException) { Thread.Sleep(500); Directory.Delete(StateDir, true); }
            if (relaunch) Launch();
            Set("已停用");
            return true;
        }
    }
}
