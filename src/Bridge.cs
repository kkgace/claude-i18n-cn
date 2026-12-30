using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Automation;

namespace ClaudeI18n
{
    sealed class BridgeResult
    {
        public bool Ok;
        public string Code;
        public BridgeResult(bool ok, string code) { Ok = ok; Code = code; }
    }

    // Runs a prepared command in Claude's built-in DevTools console and reads back a status marker.
    sealed class Bridge
    {
        const string Origin = "app://localhost";
        const ushort CTRL = 0x11, ALT = 0x12, ENTER = 0x0D, KEY_I = 0x49;
        readonly string exePath;
        public bool HideDevTools = true;

        public Bridge(string exePath) { this.exePath = exePath; }

        public HashSet<int> ClaudePids()
        {
            var set = new HashSet<int>();
            foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)))
            {
                using (p)
                {
                    string img = Native.ImagePath(p.Id);
                    if (img != null && string.Equals(img, exePath, StringComparison.OrdinalIgnoreCase)) set.Add(p.Id);
                }
            }
            return set;
        }

        public bool ClaudeRunning() { return ClaudePids().Count > 0; }

        public bool QuitClaude(int timeoutMs)
        {
            var pids = ClaudePids();
            if (pids.Count == 0) return true;
            foreach (var h in Native.TopWindows(false))
                if (pids.Contains(Native.Pid(h)) && Native.Cls(h).StartsWith("Chrome_WidgetWin")) Native.EndSession(h);
            return WaitFor(delegate { return !ClaudeRunning(); }, timeoutMs);
        }

        static bool IsDevTools(IntPtr h) { return Native.Title(h).IndexOf(" - " + Origin, StringComparison.Ordinal) > 0; }

        public List<IntPtr> AppWindows()
        {
            var res = new List<IntPtr>();
            var pids = ClaudePids();
            if (pids.Count == 0) return res;
            foreach (var h in Native.TopWindows(true))
            {
                if (!pids.Contains(Native.Pid(h))) continue;
                if (!Native.Cls(h).StartsWith("Chrome_WidgetWin") || IsDevTools(h) || Native.Cloaked(h)) continue;
                Native.RECT r; Native.GetWindowRect(h, out r);
                if (!Native.IsIconic(h) && (r.R - r.L < 300 || r.B - r.T < 200)) continue;
                res.Add(h);
            }
            return res;
        }

        public bool ClaudeForeground()
        {
            IntPtr fg = Native.GetForegroundWindow();
            return fg != IntPtr.Zero && ClaudePids().Contains(Native.Pid(fg));
        }

        static bool WaitFor(Func<bool> f, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (true)
            {
                try { if (f()) return true; } catch (ElementNotAvailableException) { } catch (System.Runtime.InteropServices.COMException) { }
                if (sw.ElapsedMilliseconds > ms) return false;
                Thread.Sleep(120);
            }
        }

        static AutomationElement ById(AutomationElement root, string id)
        {
            return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
        }

        // Returns the path of the app document shown in the window, or null. Only the URL is inspected.
        public static string AppPath(IntPtr h) { string id; return AppPath(h, out id); }

        // docId identifies the loaded document instance and changes on a full reload.
        public static string AppPath(IntPtr h, out string docId)
        {
            docId = null;
            try
            {
                var root = AutomationElement.FromHandle(h);
                var docs = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
                foreach (AutomationElement d in docs)
                {
                    object o;
                    if (!d.TryGetCurrentPattern(ValuePattern.Pattern, out o)) continue;
                    string u = ((ValuePattern)o).Current.Value ?? "";
                    if (!u.StartsWith(Origin + "/", StringComparison.Ordinal)) continue;
                    docId = string.Join(".", d.GetRuntimeId());
                    string path = u.Substring(Origin.Length);
                    int q = path.IndexOfAny(new[] { '?', '#' });
                    return q >= 0 ? path.Substring(0, q) : path;
                }
            }
            catch (Exception) { }
            return null;
        }

        // Marker format: ci18n|<run>|<state>[|<code>]
        public static string[] Marker(IntPtr h)
        {
            try
            {
                var e = ById(AutomationElement.FromHandle(h), "claude-i18n-marker");
                if (e == null) return null;
                var parts = (e.Current.Name ?? "").Split('|');
                return parts.Length >= 3 && parts[0] == "ci18n" ? parts : null;
            }
            catch (Exception) { return null; }
        }

        static AutomationElement FindPrompt(AutomationElement root)
        {
            var edits = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
            AutomationElement found = null;
            foreach (AutomationElement e in edits)
                if ((e.Current.ClassName ?? "").StartsWith("cm-content")) found = e; // the prompt is the last editor
            return found;
        }

        List<IntPtr> DevToolsWindows(int pid)
        {
            var l = new List<IntPtr>();
            foreach (var h in Native.TopWindows(true)) if (Native.Pid(h) == pid && IsDevTools(h)) l.Add(h);
            return l;
        }

        List<IntPtr> Dialogs()
        {
            var l = new List<IntPtr>();
            foreach (var h in Native.TopWindows(true)) if (Native.Cls(h) == "#32770" && ClaudePids().Contains(Native.Pid(h))) l.Add(h);
            return l;
        }

        public BridgeResult Run(IntPtr win, string command, string dataFile, int timeoutMs)
        {
            int pid = Native.Pid(win);
            if (Dialogs().Count > 0) return new BridgeResult(false, "dialog-open");
            var before = Marker(win);
            string prevRun = before == null ? null : before[1];

            var existing = DevToolsWindows(pid);
            if (existing.Count > 0) return new BridgeResult(false, "devtools-busy");

            if (!Native.Activate(win)) return new BridgeResult(false, "no-focus");
            Thread.Sleep(150);
            IntPtr dev = IntPtr.Zero;
            for (int attempt = 0; attempt < 2 && dev == IntPtr.Zero; attempt++)
            {
                if (!Native.Activate(win) || !Native.Chord(win, CTRL, ALT, KEY_I)) return new BridgeResult(false, "no-focus");
                WaitFor(delegate { var d = DevToolsWindows(pid); if (d.Count > 0) dev = d[0]; return dev != IntPtr.Zero; }, attempt == 0 ? 6000 : 4000);
            }
            if (dev == IntPtr.Zero) return new BridgeResult(false, "devtools-unavailable");
            if (HideDevTools) Native.Fade(dev);

            bool picked = false;
            try
            {
                string err = Submit(dev, command, win, prevRun);
                if (err != null) return new BridgeResult(false, err);

                var sw = Stopwatch.StartNew();
                
                while (sw.ElapsedMilliseconds < timeoutMs)
                {
                    if (!Native.IsWindow(win)) return new BridgeResult(false, "window-closed");
                    var m = Marker(win);
                    if (m != null && m[1] != prevRun)
                    {
                        string st = m[2], code = m.Length > 3 ? m[3] : st;
                        if (st == "ok" || st == "done") return new BridgeResult(true, code);
                        if (st == "fail") return new BridgeResult(false, code);
                        if (st == "pick" && !picked)
                        {
                            picked = true;
                            string perr = dataFile == null ? "no-data" : PickFile(dataFile);
                            if (perr != null) return new BridgeResult(false, perr);
                            sw.Restart();
                        }
                    }
                    Thread.Sleep(120);
                }
                return new BridgeResult(false, "timeout");
            }
            catch (Exception) { return new BridgeResult(false, "ui-error"); }
            finally
            {
                if (picked) foreach (var d in Dialogs()) Native.Close(d);
                Native.Close(dev);
                WaitFor(delegate { return !Native.IsWindow(dev) || !Native.IsWindowVisible(dev); }, 3000);
                if (Native.IsWindow(win) && Native.IsWindowVisible(win)) Native.Activate(win);
            }
        }

        string Submit(IntPtr dev, string command, IntPtr win, string prevRun)
        {
            var root = AutomationElement.FromHandle(dev);
            AutomationElement prompt = null;
            WaitFor(delegate
            {
                var tab = ById(root, "tab-console");
                if (tab == null) return false;
                object o;
                if (tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out o))
                {
                    var s = (SelectionItemPattern)o;
                    if (!s.Current.IsSelected) { s.Select(); Thread.Sleep(300); }
                }
                prompt = FindPrompt(root);
                return prompt != null;
            }, 15000);
            if (prompt == null) return "console-not-found";

            var vp = (ValuePattern)prompt.GetCurrentPattern(ValuePattern.Pattern);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (!Native.Activate(dev)) return "no-focus";
                try { prompt.SetFocus(); } catch (InvalidOperationException) { }
                Thread.Sleep(200);
                if ((vp.Current.Value ?? "").Trim().Length == 0 || attempt == 0) vp.SetValue(command);
                WaitFor(delegate { return (vp.Current.Value ?? "").Trim().Length > 0; }, 2000);
                Thread.Sleep(250);
                if (!prompt.Current.HasKeyboardFocus) { try { prompt.SetFocus(); } catch (InvalidOperationException) { } Thread.Sleep(150); }
                if (!Native.Chord(dev, CTRL, ENTER)) return "no-focus";
                bool started = WaitFor(delegate { var m = Marker(win); return (m != null && m[1] != prevRun) || Dialogs().Count > 0; }, 4000);
                if (started) return null;
                prompt = FindPrompt(root);
                if (prompt == null) return "console-not-found";
                vp = (ValuePattern)prompt.GetCurrentPattern(ValuePattern.Pattern);
            }
            return "no-ack";
        }

        string PickFile(string file)
        {
            IntPtr dlg = IntPtr.Zero;
            if (!WaitFor(delegate { var d = Dialogs(); if (d.Count > 0) dlg = d[0]; return dlg != IntPtr.Zero; }, 10000)) return "picker-missing";
            if (HideDevTools) Native.Fade(dlg);
            IntPtr edit = IntPtr.Zero, ok = IntPtr.Zero;
            WaitFor(delegate
            {
                edit = ok = IntPtr.Zero;
                foreach (var c in Native.Children(dlg))
                {
                    string cls = Native.Cls(c);
                    int id = Native.GetDlgCtrlID(c);
                    if (cls == "Edit" && (id == 1148 || Native.GetDlgCtrlID(Native.GetParent(c)) == 1148 || Native.GetDlgCtrlID(Native.GetParent(Native.GetParent(c))) == 1148)) edit = c;
                    if (cls == "Button" && id == 1) ok = c;
                }
                return edit != IntPtr.Zero && ok != IntPtr.Zero && Native.IsWindowEnabled(ok);
            }, 8000);
            if (edit == IntPtr.Zero || ok == IntPtr.Zero) { Native.Close(dlg); return "picker-unsupported"; }

            for (int attempt = 0; attempt < 4; attempt++)
            {
                Thread.Sleep(attempt == 0 ? 300 : 700);
                Native.SetText(edit, file);
                Native.Notify(Native.GetParent(edit), Native.GetDlgCtrlID(edit), 0x300, edit);
                if (Native.GetText(edit) != file) continue;
                Thread.Sleep(150);
                Native.Click(ok);
                if (WaitFor(delegate { return !Native.IsWindow(dlg) || !Native.IsWindowVisible(dlg); }, 3000)) return null;
            }
            Native.Close(dlg);
            return "picker-failed";
        }
    }
}
