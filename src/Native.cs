using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ClaudeI18n
{
    static class Native
    {
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)] struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Sequential)] struct MOUSEINPUT { public int x, y; public uint data, flags, time; public IntPtr extra; }
        [StructLayout(LayoutKind.Explicit)] struct UNION { [FieldOffset(0)] public MOUSEINPUT m; [FieldOffset(0)] public KEYBDINPUT k; }
        [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public UNION u; }
        [StructLayout(LayoutKind.Sequential)] struct LASTINPUTINFO { public uint cb, time; }

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr h, EnumProc p, IntPtr l);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr h);
        [DllImport("user32.dll")] static extern bool AttachThreadInput(int a, int b, bool f);
        [DllImport("kernel32.dll")] static extern int GetCurrentThreadId();
        [DllImport("user32.dll")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
        [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, IntPtr l, uint f, uint t, out IntPtr r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, string l, uint f, uint t, out IntPtr r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, StringBuilder l, uint f, uint t, out IntPtr r);
        [DllImport("user32.dll")] public static extern int GetDlgCtrlID(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint c);
        [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] i, int size);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int k);
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO i);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte a, uint f);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("kernel32.dll")] public static extern bool AttachConsole(int pid);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint a, bool i, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int f, StringBuilder s, ref int n);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int a, out int v, int s);

        public static List<IntPtr> TopWindows(bool visibleOnly)
        {
            var l = new List<IntPtr>();
            EnumWindows(delegate(IntPtr h, IntPtr x) { if (!visibleOnly || IsWindowVisible(h)) l.Add(h); return true; }, IntPtr.Zero);
            return l;
        }
        public static List<IntPtr> Children(IntPtr p)
        {
            var l = new List<IntPtr>();
            EnumChildWindows(p, delegate(IntPtr h, IntPtr x) { l.Add(h); return true; }, IntPtr.Zero);
            return l;
        }
        public static int Pid(IntPtr h) { int p; GetWindowThreadProcessId(h, out p); return p; }
        public static string Title(IntPtr h) { var s = new StringBuilder(1024); GetWindowText(h, s, 1024); return s.ToString(); }
        public static string Cls(IntPtr h) { var s = new StringBuilder(256); GetClassName(h, s, 256); return s.ToString(); }
        public static bool Cloaked(IntPtr h) { int v; return DwmGetWindowAttribute(h, 14, out v, 4) == 0 && v != 0; }

        public static string ImagePath(int pid)
        {
            IntPtr h = OpenProcess(0x1000, false, pid);
            if (h == IntPtr.Zero) return null;
            try { var s = new StringBuilder(1024); int n = 1024; return QueryFullProcessImageName(h, 0, s, ref n) ? s.ToString() : null; }
            finally { CloseHandle(h); }
        }

        public static bool Activate(IntPtr h)
        {
            if (IsIconic(h)) ShowWindow(h, 9);
            for (int i = 0; i < 10; i++)
            {
                IntPtr fg = GetForegroundWindow();
                if (fg == h) return true;
                int dummy;
                int me = GetCurrentThreadId();
                int other = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out dummy);
                bool att = other != 0 && other != me && AttachThreadInput(me, other, true);
                BringWindowToTop(h);
                SetForegroundWindow(h);
                if (att) AttachThreadInput(me, other, false);
                Thread.Sleep(100);
            }
            return GetForegroundWindow() == h;
        }

        static INPUT Key(ushort vk, bool up)
        {
            var i = new INPUT(); i.type = 1; i.u.k.vk = vk; i.u.k.flags = up ? 2u : 0u; return i;
        }

        // Sends a chord only while the expected window owns the foreground.
        public static bool Chord(IntPtr target, params ushort[] keys)
        {
            for (int w = 0; w < 30 && AnyModifierDown(); w++) Thread.Sleep(100);
            if (AnyModifierDown() || GetForegroundWindow() != target) return false;
            var a = new List<INPUT>();
            foreach (var k in keys) a.Add(Key(k, false));
            for (int i = keys.Length - 1; i >= 0; i--) a.Add(Key(keys[i], true));
            return SendInput((uint)a.Count, a.ToArray(), Marshal.SizeOf(typeof(INPUT))) == a.Count;
        }
        static bool AnyModifierDown()
        {
            foreach (int k in new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C }) if ((GetAsyncKeyState(k) & 0x8000) != 0) return true;
            return false;
        }
        public static int IdleMs()
        {
            var i = new LASTINPUTINFO(); i.cb = 8;
            return GetLastInputInfo(ref i) ? unchecked(Environment.TickCount - (int)i.time) : 100000;
        }

        public static void Close(IntPtr h) { PostMessage(h, 0x10, IntPtr.Zero, IntPtr.Zero); }
        public static void Click(IntPtr h) { PostMessage(h, 0xF5, IntPtr.Zero, IntPtr.Zero); }
        public static void SetText(IntPtr h, string t) { IntPtr r; SendMessageTimeout(h, 0x0C, IntPtr.Zero, t, 2, 3000, out r); }
        public static string GetText(IntPtr h) { IntPtr r; var s = new StringBuilder(2048); SendMessageTimeout(h, 0x0D, (IntPtr)2048, s, 2, 3000, out r); return s.ToString(); }
        public static void Notify(IntPtr parent, int id, int code, IntPtr ctl) { IntPtr r; SendMessageTimeout(parent, 0x111, (IntPtr)((code << 16) | id), ctl, 2, 3000, out r); }

        public static void EndSession(IntPtr h)
        {
            IntPtr r;
            SendMessageTimeout(h, 0x11, IntPtr.Zero, (IntPtr)1, 2, 2000, out r);
            SendMessageTimeout(h, 0x16, (IntPtr)1, (IntPtr)1, 2, 2000, out r);
        }

        public static void Fade(IntPtr h)
        {
            int ex = GetWindowLong(h, -20);
            SetWindowLong(h, -20, ex | 0x80000);
            SetLayeredWindowAttributes(h, 0, 0, 2);
        }
    }
}
