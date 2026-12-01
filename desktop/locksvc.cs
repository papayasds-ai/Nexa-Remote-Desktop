// NexaDesk lock-screen helper (separate from the admin input helper, which it does not touch).
// Compiled on this PC by "Enable lock-screen control" with csc.exe from .NET Framework 4 (C# 5 only).
//   --controller : runs as SYSTEM from a scheduled task and keeps one --agent running inside the active console session.
//   --agent      : runs as SYSTEM inside that session and serves the LOCKED Windows screen (picture + keyboard/mouse) to NexaDesk over a private pipe.
// Safety rules: the pipe is only open to the Windows account that enabled this plus administrators and SYSTEM; the helper only answers while the workstation is
// really LOCKED (never for UAC prompts, never for the normal desktop); input is limited to the same whitelist the admin input helper uses.
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

static class P
{
    const string PIPE = "NexaDeskLockAgent";
    static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexaDesk");
    static readonly Regex Ok = new Regex(@"^(M \d{1,5} \d{1,5}|[DU] [lrm]|W -?\d{1,4}|K \d{1,3} [01] [01]|T \d{1,5}|R -?\d{1,4} -?\d{1,4})$");

    // ---------- native ----------
    [DllImport("kernel32.dll")] static extern uint WTSGetActiveConsoleSessionId();
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr tok);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool DuplicateTokenEx(IntPtr tok, uint access, IntPtr attr, int level, int type, out IntPtr dup);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO { public int cb; public string lpReserved, lpDesktop, lpTitle; public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags; public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError; }
    [StructLayout(LayoutKind.Sequential)]
    struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public uint dwProcessId, dwThreadId; }
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessAsUser(IntPtr tok, string app, string cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQuerySessionInformation(IntPtr server, uint session, int cls, out IntPtr buf, out uint len);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr p);
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll", SetLastError = true)] static extern bool SetThreadDesktop(IntPtr desk);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desk);
    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr obj, int index, StringBuilder info, int len, out int needed);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr wnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr wnd, IntPtr dc);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("user32.dll")] static extern void mouse_event(uint f, int dx, int dy, int d, UIntPtr e);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, IN[] i, int size);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint type);
    [StructLayout(LayoutKind.Sequential)] struct MI { public int dx, dy; public uint data, flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct KI { public ushort vk, scan; public uint flags, time; public IntPtr extra; }
    [StructLayout(LayoutKind.Explicit)] struct IU { [FieldOffset(0)] public MI mi; [FieldOffset(0)] public KI ki; }
    [StructLayout(LayoutKind.Sequential)] struct IN { public uint type; public IU u; }

    static void Log(string m)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            string f = Path.Combine(Dir, "locksvc.log");
            try { if (File.Exists(f) && new FileInfo(f).Length > 200000) File.Delete(f); } catch { }
            File.AppendAllText(f, DateTime.UtcNow.ToString("o") + " " + m + "\r\n");
        }
        catch { }
    }

    static int Main(string[] a)
    {
        try
        {
            if (a.Length > 0 && a[0] == "--agent") Agent();
            else
            {
                bool created;
                using (Mutex mx = new Mutex(true, "Global\\NexaDeskLockSvc", out created))
                {
                    if (!created) return 0;
                    Controller();
                }
            }
        }
        catch (Exception e) { Log("fatal: " + e); }
        return 0;
    }

    // ---------- controller (session 0, SYSTEM) ----------
    static void Controller()
    {
        Log("controller started");
        uint last = 0xFFFFFFFF; Process agent = null;
        while (true)
        {
            try
            {
                uint sid = WTSGetActiveConsoleSessionId();
                bool dead = agent == null || agent.HasExited;
                if (sid != 0xFFFFFFFF && (dead || sid != last))
                {
                    if (!dead) { try { agent.Kill(); } catch { } }
                    agent = Spawn(sid); last = sid;
                    Log(agent == null ? "agent could not start in session " + sid : "agent started in session " + sid);
                    if (agent == null) Thread.Sleep(5000);
                }
            }
            catch (Exception e) { Log("controller: " + e.Message); }
            Thread.Sleep(3000);
        }
    }

    static Process Spawn(uint sid)
    {
        IntPtr tok = IntPtr.Zero, dup = IntPtr.Zero;
        try
        {
            foreach (Process p in Process.GetProcessesByName("winlogon"))
            {
                if ((uint)p.SessionId != sid) continue;
                IntPtr h = OpenProcess(0x0400, false, (uint)p.Id);
                if (h == IntPtr.Zero) continue;
                bool ok = OpenProcessToken(h, 0x0001 | 0x0002 | 0x0008, out tok);
                CloseHandle(h);
                if (ok) break; tok = IntPtr.Zero;
            }
            if (tok == IntPtr.Zero) return null;
            if (!DuplicateTokenEx(tok, 0x02000000, IntPtr.Zero, 2, 1, out dup)) return null;
            STARTUPINFO si = new STARTUPINFO(); si.cb = Marshal.SizeOf(typeof(STARTUPINFO)); si.lpDesktop = "winsta0\\default";
            PROCESS_INFORMATION pi;
            string exe = Process.GetCurrentProcess().MainModule.FileName;
            if (!CreateProcessAsUser(dup, exe, "\"" + exe + "\" --agent", IntPtr.Zero, IntPtr.Zero, false, 0x08000000, IntPtr.Zero, Dir, ref si, out pi))
            { Log("CreateProcessAsUser failed " + Marshal.GetLastWin32Error()); return null; }
            CloseHandle(pi.hThread); CloseHandle(pi.hProcess);
            return Process.GetProcessById((int)pi.dwProcessId);
        }
        catch (Exception e) { Log("spawn: " + e.Message); return null; }
        finally { if (tok != IntPtr.Zero) CloseHandle(tok); if (dup != IntPtr.Zero) CloseHandle(dup); }
    }

    // ---------- agent (console session, SYSTEM) ----------
    static IntPtr curDesk = IntPtr.Zero;

    static void Agent()
    {
        SetProcessDPIAware();
        SecurityIdentifier owner = null;
        try { owner = new SecurityIdentifier(File.ReadAllText(Path.Combine(Dir, "owner.sid")).Trim()); } catch { }
        if (owner == null) { Log("agent: owner.sid missing"); return; }
        PipeSecurity ps = new PipeSecurity();
        ps.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        Log("agent running in session " + Process.GetCurrentProcess().SessionId);
        while (true)
        {
            try
            {
                using (NamedPipeServerStream s = new NamedPipeServerStream(PIPE, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.None, 65536, 65536, ps))
                {
                    s.WaitForConnection();
                    Serve(s);
                }
            }
            catch (Exception e) { Log("pipe: " + e.Message); Thread.Sleep(1000); }
        }
    }

    static string ReadLine(Stream s)
    {
        StringBuilder b = new StringBuilder();
        while (true)
        {
            int c = s.ReadByte();
            if (c < 0) return null;
            if (c == 10) return b.ToString().TrimEnd('\r');
            if (b.Length > 100) return null;
            b.Append((char)c);
        }
    }

    static void Say(Stream s, string line) { byte[] d = Encoding.ASCII.GetBytes(line + "\n"); s.Write(d, 0, d.Length); s.Flush(); }

    static void Serve(Stream s)
    {
        while (true)
        {
            string cmd = ReadLine(s);
            if (cmd == null) return;
            bool secure = IsSecure();
            if (cmd == "S") Say(s, secure ? "secure" : "normal");
            else if (cmd == "F")
            {
                byte[] j = secure ? Snap() : null;
                if (j == null) Say(s, "N");
                else { Say(s, "J " + j.Length); s.Write(j, 0, j.Length); s.Flush(); }
            }
            else if (cmd.StartsWith("I ") && secure && Ok.IsMatch(cmd.Substring(2))) { Apply(cmd.Substring(2)); Say(s, "ok"); }
            else Say(s, "no");
        }
    }

    // Follow the lock-to-sign-in flow. Windows briefly reports the Default
    // desktop between the lock screen and Winlogon sign-in UI; require it to stay
    // there for three seconds before treating the workstation as unlocked.
    // UAC on Winlogon is rejected unless a lock flow was observed first.
    static bool lockFlow;
    static DateTime defaultSince = DateTime.MinValue;
    static string lastState = "";
    static bool IsSecure()
    {
        try
        {
            IntPtr buf; uint len;
            if (!WTSQuerySessionInformation(IntPtr.Zero, (uint)Process.GetCurrentProcess().SessionId, 25, out buf, out len)) return false;
            bool locked;
            try { locked = len >= 16 && Marshal.ReadInt32(buf, 12) == 0; } finally { WTSFreeMemory(buf); }
            string desk = Attach();
            bool secure = false;
            if (desk == "Winlogon")
            {
                defaultSince = DateTime.MinValue;
                if (locked) lockFlow = true;
                secure = locked || lockFlow;
            }
            else if (desk == "Default" && lockFlow)
            {
                if (defaultSince == DateTime.MinValue) defaultSince = DateTime.UtcNow;
                if (DateTime.UtcNow - defaultSince < TimeSpan.FromSeconds(3)) secure = true;
                else { lockFlow = false; defaultSince = DateTime.MinValue; }
            }
            else
            {
                defaultSince = DateTime.MinValue;
                if (desk == "Default") lockFlow = false;
            }
            string state = "state locked=" + locked + " desktop=" + (desk.Length == 0 ? "unknown" : desk) + " flow=" + lockFlow + " secure=" + secure;
            if (state != lastState) { Log(state); lastState = state; }
            return secure;
        }
        catch (Exception e) { Log("state: " + e.Message); return false; }
    }

    static string Attach()
    {
        IntPtr hd = OpenInputDesktop(0, false, 0x10000000);
        if (hd == IntPtr.Zero) return "";
        StringBuilder sb = new StringBuilder(256); int need;
        string name = GetUserObjectInformation(hd, 2, sb, 512, out need) ? sb.ToString() : "";
        if (!SetThreadDesktop(hd)) { CloseDesktop(hd); Log("SetThreadDesktop failed " + Marshal.GetLastWin32Error()); return ""; }
        if (curDesk != IntPtr.Zero) CloseDesktop(curDesk);
        curDesk = hd;
        return name;
    }

    static byte[] Snap()
    {
        int w = GetSystemMetrics(0), h = GetSystemMetrics(1);
        if (w < 100 || h < 100) return null;
        IntPtr sdc = GetDC(IntPtr.Zero);
        if (sdc == IntPtr.Zero) return null;
        IntPtr mdc = CreateCompatibleDC(sdc), bmp = CreateCompatibleBitmap(sdc, w, h);
        try
        {
            IntPtr old = SelectObject(mdc, bmp);
            bool ok = BitBlt(mdc, 0, 0, w, h, sdc, 0, 0, 0x00CC0020 | 0x40000000);
            SelectObject(mdc, old);
            if (!ok) return null;
            using (Bitmap full = Image.FromHbitmap(bmp))
            {
                int tw = w > 1280 ? 1280 : w, th = (int)((long)h * tw / w);
                using (Bitmap sm = new Bitmap(tw, th, PixelFormat.Format24bppRgb))
                {
                    using (Graphics g = Graphics.FromImage(sm)) { g.InterpolationMode = InterpolationMode.Bilinear; g.DrawImage(full, 0, 0, tw, th); }
                    ImageCodecInfo jc = null;
                    foreach (ImageCodecInfo c in ImageCodecInfo.GetImageEncoders()) if (c.MimeType == "image/jpeg") { jc = c; break; }
                    EncoderParameters ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 60L);
                    using (MemoryStream ms = new MemoryStream()) { sm.Save(ms, jc, ep); return ms.ToArray(); }
                }
            }
        }
        catch (Exception e) { Log("snap: " + e.Message); return null; }
        finally { DeleteObject(bmp); DeleteDC(mdc); ReleaseDC(IntPtr.Zero, sdc); }
    }

    // ---------- input (same commands as the admin input helper; typed characters always as Unicode so the sign-in screen's keyboard layout cannot change them) ----------
    static void Key(byte vk, uint f)
    {
        IN[] a = new IN[1];
        a[0].type = 1; a[0].u.ki.vk = vk; a[0].u.ki.scan = (ushort)MapVirtualKey(vk, 0); a[0].u.ki.flags = f;
        SendInput(1, a, Marshal.SizeOf(typeof(IN)));
    }

    static void Unicode(ushort ch)
    {
        IN[] a = new IN[2];
        a[0].type = 1; a[0].u.ki.scan = ch; a[0].u.ki.flags = 4;
        a[1].type = 1; a[1].u.ki.scan = ch; a[1].u.ki.flags = 6;
        SendInput(2, a, Marshal.SizeOf(typeof(IN)));
    }

    static void Apply(string line)
    {
        try
        {
            string[] p = line.Split(' ');
            switch (p[0])
            {
                case "M": mouse_event(0x8001, int.Parse(p[1]), int.Parse(p[2]), 0, UIntPtr.Zero); break;
                case "D": mouse_event(p[1] == "l" ? 2u : p[1] == "r" ? 8u : 32u, 0, 0, 0, UIntPtr.Zero); break;
                case "U": mouse_event(p[1] == "l" ? 4u : p[1] == "r" ? 16u : 64u, 0, 0, 0, UIntPtr.Zero); break;
                case "W": mouse_event(0x800, 0, 0, int.Parse(p[1]), UIntPtr.Zero); break;
                case "R": mouse_event(0x0001, int.Parse(p[1]), int.Parse(p[2]), 0, UIntPtr.Zero); break;
                case "K": { uint f = 0; if (p[2] == "0") f = 2; if (p[3] == "1") f |= 1; Key((byte)int.Parse(p[1]), f); break; }
                case "T": Unicode((ushort)int.Parse(p[1])); break;
            }
        }
        catch { }
    }
}
