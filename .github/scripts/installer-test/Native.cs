// What run.ps1 needs from Windows and PowerShell does not have: windows of a process, a start as another user with that user's own environment, screen size and scaling.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

public static class Native
{
    delegate bool EnumProc(IntPtr hwnd, IntPtr p);
    [DllImport("user32")] static extern bool EnumWindows(EnumProc f, IntPtr p);
    [DllImport("user32")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32")] public static extern bool SetProcessDpiAwarenessContext(IntPtr c);
    [DllImport("user32")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

    public static int[] Rect(IntPtr h) { GetWindowRect(h, out var r); return new[] { r.L, r.T, r.R, r.B }; }

    /// "handle|class|title" of the visible windows of a process (0: of all).
    public static string[] Windows(int pid)
    {
        var all = new List<string>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var owner);
            if ((pid == 0 || owner == pid) && IsWindowVisible(h))
            {
                var title = new StringBuilder(300); var name = new StringBuilder(300);
                GetWindowText(h, title, 300); GetClassName(h, name, 300);
                all.Add(h + "|" + name + "|" + title);
            }
            return true;
        }, IntPtr.Zero);
        return all.ToArray();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO { public int cb; public string r, desktop, title; public int x, y, w, h, cx, cy, fill, flags; public short show, r2; public IntPtr r3, i, o, e; }
    [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr process, thread; public int pid, tid; }
    [DllImport("advapi32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessWithLogonW(string user, string domain, string password, int flags, string app, StringBuilder line, int creation, IntPtr env, string dir, ref STARTUPINFO s, out PROCESS_INFORMATION p);

    /// As a real sign-in would start it: the user's profile is loaded and the environment is his.
    public static int StartAs(string user, string password, string line, string dir)
    {
        var s = new STARTUPINFO(); s.cb = Marshal.SizeOf(s);
        if (!CreateProcessWithLogonW(user, ".", password, 1, null, new StringBuilder(line), 0x400, IntPtr.Zero, dir, ref s, out var p)) throw new Win32Exception();
        return p.pid;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string name;
        public short spec, driver, size, extra; public int fields, x, y, orientation, output; public short color, duplex, yres, tt, collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string form;
        public short log; public int bpp, w, h, flags, hz, a, b, c, d, e, f, g, i;
    }
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettings(string dev, int n, ref DEVMODE m);
    [DllImport("user32", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettings(ref DEVMODE m, int flags);

    public static string[] Modes()
    {
        var all = new SortedSet<string>(); var m = new DEVMODE(); m.size = (short)Marshal.SizeOf(m);
        for (int n = 0; EnumDisplaySettings(null, n, ref m); n++) all.Add(m.w + "x" + m.h);
        var list = new string[all.Count]; all.CopyTo(list); return list;
    }

    public static int SetMode(int w, int h)
    {
        var m = new DEVMODE(); m.size = (short)Marshal.SizeOf(m); m.w = w; m.h = h; m.fields = 0x80000 | 0x100000;
        return ChangeDisplaySettings(ref m, 0);
    }

    [DllImport("user32")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32")] static extern int QueryDisplayConfig(uint flags, ref uint paths, byte[] p, ref uint modes, byte[] m, IntPtr t);
    [DllImport("user32")] static extern int DisplayConfigSetDeviceInfo(int[] packet);
    [DllImport("user32")] static extern int DisplayConfigGetDeviceInfo(int[] packet);
    static readonly int[] Steps = { 100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500 };

    /// The scaling slider of Windows' display settings, without signing out (what the Settings app itself calls). Returns why it did not work, or "".
    public static string SetScale(int percent)
    {
        GetDisplayConfigBufferSizes(2, out var np, out var nm);
        var paths = new byte[np * 72]; var modes = new byte[nm * 64];
        int e = QueryDisplayConfig(2, ref np, paths, ref nm, modes, IntPtr.Zero);
        if (e != 0 || np == 0) return "QueryDisplayConfig " + e;
        int low = BitConverter.ToInt32(paths, 0), high = BitConverter.ToInt32(paths, 4), id = BitConverter.ToInt32(paths, 8);
        var get = new[] { -3, 32, low, high, id, 0, 0, 0 }; // smallest, current and largest step, counted from the recommended one
        e = DisplayConfigGetDeviceInfo(get);
        if (e != 0) return "get " + e;
        int want = Array.IndexOf(Steps, percent), recommended = -get[5];
        if (want - recommended > get[7]) return "Windows offers at most " + Steps[recommended + get[7]] + " % at this screen size";
        e = DisplayConfigSetDeviceInfo(new[] { -4, 24, low, high, id, want - recommended });
        return e == 0 ? "" : "set " + e;
    }
}
