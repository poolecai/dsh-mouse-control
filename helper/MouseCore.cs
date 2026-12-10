// MouseCore — 常驻鼠标输入 helper（Windows / .NET Framework，C# 5 语法）
//
// 协议：stdin/stdout，一行一条，空格分隔的 key=value，value 经 URL 编码。
//   请求： <id> <op> [k=v ...]
//   回执： <id> ok [k=v ...]  |  <id> err code=<code> msg=<msg>
//   事件： !<name> [k=v ...]
//
// 关键点：
//   - 启动第一件事声明 PER_MONITOR_AWARE_V2，之后所有坐标都是物理像素；
//   - SendInput 绝对坐标必须带 ABSOLUTE|VIRTUALDESK，按虚拟桌面归一化；
//   - panic 热键与"人类接管"检测都在本进程，DSH 挂了也能停；
//   - 任何 input 操作先查 aborted，异常路径先释放按键。
//
// 编译（Visual C# Compiler 4.0.30319 / C# 5）：
//   csc /nologo /target:exe /out:MouseCore.exe MouseCore.cs

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    // UNION：鼠标/键盘共用同一块 32 字节区域，整体大小必须是 40。
    [StructLayout(LayoutKind.Explicit)]
    public struct INPUT
    {
        [FieldOffset(0)] public uint type;
        [FieldOffset(8)] public MOUSEINPUT mi;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    public delegate bool EnumMonitorsProc(IntPtr hMonitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(POINT p);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll")]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    public static extern int GetMessage(out MSG msg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    public static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    public static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vk);

    [DllImport("user32.dll")]
    public static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, EnumMonitorsProc proc, IntPtr data);

    [DllImport("user32.dll")]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);

    [DllImport("shcore.dll")]
    public static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential)]
    public struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int len, out int retLen);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool ConvertSidToStringSid(IntPtr sid, out IntPtr str);

    [DllImport("kernel32.dll")]
    public static extern IntPtr LocalFree(IntPtr p);
}

internal sealed class MouseError : Exception
{
    public readonly string Code;

    public MouseError(string code, string message) : base(message)
    {
        Code = code;
    }
}

internal static class Program
{
    private const uint INPUT_MOUSE = 0;

    private const uint MOVE = 0x0001;
    private const uint LEFTDOWN = 0x0002;
    private const uint LEFTUP = 0x0004;
    private const uint RIGHTDOWN = 0x0008;
    private const uint RIGHTUP = 0x0010;
    private const uint MIDDLEDOWN = 0x0020;
    private const uint MIDDLEUP = 0x0040;
    private const uint WHEEL = 0x0800;
    private const uint HWHEEL = 0x1000;
    private const uint ABSOLUTE = 0x8000;
    private const uint VIRTUALDESK = 0x4000;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint VK_F12 = 0x7B;
    private const int WM_HOTKEY = 0x0312;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private static volatile bool aborted;
    private static readonly object WriteLock = new object();
    private static StreamWriter output;
    private static StreamWriter sockWriter;
    private static StreamReader sockReader;
    private static string hotkeySpec = "ctrl+alt+f12";
    private static bool hotkeyRegistered;

    private static int Main(string[] args)
    {
        EnableDpiAwareness();
        Overlay.Start();
        HumanWatch.Start();

        // winexe 变体没有控制台，Console.OpenStandardOutput 可能拿不到流。
        try
        {
            output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            output.AutoFlush = true;
        }
        catch
        {
            output = null;
        }

        int servePort = 0;
        string tokenFile = null;
        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--serve" && i + 1 < args.Length)
                {
                    servePort = int.Parse(args[i + 1], CultureInfo.InvariantCulture);
                    i++;
                }
                else if (args[i] == "--token-file" && i + 1 < args.Length)
                {
                    tokenFile = args[i + 1];
                    i++;
                }
            }
        }

        StartHotkeyThread();

        if (servePort > 0)
        {
            Serve(servePort, tokenFile);
            return 0;
        }

        string line;
        while ((line = Console.ReadLine()) != null)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0) continue;
            if (trimmed == "quit") break;
            Handle(trimmed);
        }
        return 0;
    }

    // 服务模式：DSH 的插件宿主跑在低完整性沙箱里，spawn 出来的子进程也是低完整性，
    // SendInput 会被 UIPI 静默丢掉。所以 helper 必须由中/高完整性的进程拉起，
    // 再通过 127.0.0.1 上的 socket 与插件通信（socket 不受完整性标签限制）。
    private static void Serve(int port, string tokenFile)
    {
        string token = "";
        try
        {
            if (tokenFile != null && File.Exists(tokenFile))
            {
                token = File.ReadAllText(tokenFile).Trim();
            }
        }
        catch { }

        if (token.Length < 8)
        {
            Emit("fatal", "msg=" + Uri.EscapeDataString("token file 缺失或太短"));
            return;
        }

        TcpListener listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Emit("listening", "port=" + port + " il=" + IntegrityLevel());

        // 循环接受连接：探测端口、插件重连、握手指纹错误都不能把常驻进程弄死。
        while (true)
        {
            TcpClient client;
            try
            {
                client = listener.AcceptTcpClient();
            }
            catch
            {
                return;
            }

            try
            {
                NetworkStream stream = client.GetStream();
                sockReader = new StreamReader(stream, new UTF8Encoding(false));
                sockWriter = new StreamWriter(stream, new UTF8Encoding(false));
                sockWriter.AutoFlush = true;

                string hello = sockReader.ReadLine();
                if (hello == null || hello.Trim() != "HELLO " + token)
                {
                    EmitRaw("0 err code=auth msg=" + Uri.EscapeDataString("token mismatch"));
                    client.Close();
                    sockWriter = null;
                    sockReader = null;
                    continue;
                }

                EmitRaw("0 ok hello=1 pid=" + Process.GetCurrentProcess().Id + " il=" + IntegrityLevel());

                string line;
                while ((line = sockReader.ReadLine()) != null)
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0) continue;
                    if (trimmed == "quit") break;
                    Handle(trimmed);
                }
            }
            catch
            {
                // 单个连接出错不能终止服务
            }
            finally
            {
                try { client.Close(); } catch { }
                sockWriter = null;
                sockReader = null;
            }
        }
    }

    // ---------------------------------------------------------------- dpi

    private static void EnableDpiAwareness()
    {
        // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 == -4
        try { Native.SetProcessDpiAwarenessContext(new IntPtr(-4)); }
        catch { }
        try
        {
            // 老系统：至少把进程标成 system aware，避免被 1.5 倍虚拟化。
            Native.SetProcessDPIAware();
        }
        catch { }
    }

    // ------------------------------------------------------------- hotkey

    private static void StartHotkeyThread()
    {
        Thread thread = new Thread(HotkeyLoop);
        thread.IsBackground = true;
        thread.Name = "panic-hotkey";
        thread.Start();
    }

    private static void HotkeyLoop()
    {
        try
        {
            bool ok = Native.RegisterHotKey(IntPtr.Zero, 1, MOD_CONTROL | MOD_ALT, VK_F12);
            hotkeyRegistered = ok;
            Emit("hotkey", "ok=" + (ok ? 1 : 0) + " spec=" + Uri.EscapeDataString(hotkeySpec));
            if (!ok) return;

            Native.MSG msg;
            while (Native.GetMessage(out msg, IntPtr.Zero, 0, 0) > 0)
            {
                if (msg.message == WM_HOTKEY)
                {
                    aborted = true;
                    ReleaseAll();
                    Emit("panic", "source=hotkey");
                }
            }
        }
        catch (Exception ex)
        {
            Emit("hotkey-error", "msg=" + Uri.EscapeDataString(ex.Message));
        }
    }

    // ------------------------------------------------------------ protocol

    private static void Handle(string line)
    {
        string id = "?";
        string op = "";
        Dictionary<string, string> kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        string[] parts = line.Split(new char[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 1) id = parts[0];
        if (parts.Length >= 2) op = parts[1];
        for (int i = 2; i < parts.Length; i++)
        {
            int eq = parts[i].IndexOf('=');
            if (eq <= 0) continue;
            string key = parts[i].Substring(0, eq);
            string raw = parts[i].Substring(eq + 1);
            string value;
            try { value = Uri.UnescapeDataString(raw); }
            catch { value = raw; }
            kv[key] = value;
        }

        try
        {
            switch (op)
            {
                case "ping":
                    Ok(id, "pid=" + Process.GetCurrentProcess().Id + " ver=1 hotkey=" + (hotkeyRegistered ? "on" : "off") + " il=" + IntegrityLevel());
                    break;

                case "arm":
                    aborted = false;
                    HumanWatch.SetArmed(true);
                    Overlay.Set("armed", "注意！DSH 正在操控鼠标", Color.FromArgb(255, 59, 48));
                    Ok(id, "armed=1");
                    break;

                case "disarm":
                    aborted = true;
                    ReleaseAll();
                    HumanWatch.SetArmed(false);
                    Overlay.Set("off", "", Color.Empty);
                    Ok(id, "disarmed=1");
                    break;

                case "pos":
                    {
                        Native.POINT p;
                        if (!Native.GetCursorPos(out p)) throw new MouseError("no-cursor", "GetCursorPos failed");
                        Ok(id, "x=" + p.X + " y=" + p.Y);
                        break;
                    }

                case "metrics":
                    Ok(id, BuildMetrics());
                    break;

                case "monitors":
                    Ok(id, BuildMetrics());
                    break;

                case "win":
                    Ok(id, BuildWindowInfo());
                    break;

                case "wins":
                    Ok(id, ListWindows(IntDefault(kv, "limit", 30)));
                    break;

                case "winclose":
                    Ok(id, CloseWindow(StrDefault(kv, "target", "under"), StrDefault(kv, "clickx", "0") == "1"));
                    break;

                case "winmove":
                    Ok(id, MoveWindowTo(StrDefault(kv, "target", "under"), IntDefault(kv, "x", 0), IntDefault(kv, "y", 0), IntDefault(kv, "w", 0), IntDefault(kv, "h", 0)));
                    break;

                case "uiinspect":
                    Ok(id, UiInspect(IntDefault(kv, "depth", 3), IntDefault(kv, "max", 60), IntDefault(kv, "hwnd", 0)));
                    break;

                case "uiinvoke":
                    Ok(id, UiInvoke(Str(kv, "target"), IntDefault(kv, "hwnd", 0)));
                    break;

                case "keys":
                    Ok(id, Keyboard(Str(kv, "chord"), Str(kv, "text"), Str(kv, "down"), Str(kv, "up")));
                    break;

                case "wake":
                    Ok(id, Wake(IntDefault(kv, "x", int.MinValue), IntDefault(kv, "y", int.MinValue), IntDefault(kv, "shake", 3)));
                    break;

                case "shot":
                    {
                        string shot = Screenshot(
                            StrDefault(kv, "path", Path.Combine(Path.GetTempPath(), "dsh-mouse", "shot.png")),
                            IntDefault(kv, "x", 0), IntDefault(kv, "y", 0),
                            IntDefault(kv, "w", 0), IntDefault(kv, "h", 0),
                            IntDefault(kv, "monitor", 0),
                            StrDefault(kv, "hideoverlay", "0") == "1");
                        Ok(id, shot);
                        break;
                    }

                case "move":
                    MoveTo(Int(kv, "x"), Int(kv, "y"), IntDefault(kv, "ms", 0));
                    Ok(id, CursorPayload());
                    break;

                case "click":
                    ClickAt(IntDefault(kv, "x", int.MinValue), IntDefault(kv, "y", int.MinValue),
                            StrDefault(kv, "button", "left"), IntDefault(kv, "count", 1),
                            IntDefault(kv, "hold", 45), IntDefault(kv, "settle", 60));
                    Ok(id, CursorPayload());
                    break;

                case "down":
                    CheckAborted();
                    Press(StrDefault(kv, "button", "left"), true);
                    Ok(id, "down=1");
                    break;

                case "up":
                    CheckAborted();
                    Press(StrDefault(kv, "button", "left"), false);
                    Ok(id, "up=1");
                    break;

                case "drag":
                    Drag(Str(kv, "pts"), StrDefault(kv, "button", "left"), IntDefault(kv, "ms", 0));
                    Ok(id, CursorPayload());
                    break;

                case "wheel":
                    Wheel(IntDefault(kv, "dx", 0), IntDefault(kv, "dy", 0));
                    Ok(id, CursorPayload());
                    break;

                case "abort":
                    aborted = true;
                    ReleaseAll();
                    HumanWatch.SetArmed(false);
                    Overlay.Set("off", "", Color.Empty);
                    Ok(id, "aborted=1");
                    break;

                case "release":
                    ReleaseAll();
                    Ok(id, "released=1");
                    break;

                default:
                    throw new MouseError("bad-op", "unknown op: " + op);
            }
        }
        catch (MouseError ex)
        {
            Err(id, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            Err(id, "exception", ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static string IntegrityLevel()
    {
        try
        {
            IntPtr token = System.Security.Principal.WindowsIdentity.GetCurrent().Token;
            int len = 0;
            Native.GetTokenInformation(token, 25, IntPtr.Zero, 0, out len);
            IntPtr buf = Marshal.AllocHGlobal(len);
            string result = "unknown";
            if (Native.GetTokenInformation(token, 25, buf, len, out len))
            {
                Native.SID_AND_ATTRIBUTES sa = (Native.SID_AND_ATTRIBUTES)Marshal.PtrToStructure(buf, typeof(Native.SID_AND_ATTRIBUTES));
                IntPtr strPtr;
                if (Native.ConvertSidToStringSid(sa.Sid, out strPtr))
                {
                    string sid = Marshal.PtrToStringUni(strPtr);
                    Native.LocalFree(strPtr);
                    int cut = sid.LastIndexOf('-');
                    int rid = int.Parse(sid.Substring(cut + 1), CultureInfo.InvariantCulture);
                    if (rid >= 0x4000) result = "system";
                    else if (rid >= 0x3000) result = "high";
                    else if (rid >= 0x2000) result = "medium";
                    else result = "low";
                }
            }
            Marshal.FreeHGlobal(buf);
            return result;
        }
        catch
        {
            return "unknown";
        }
    }

    private static string DescribeWindowRecord(IntPtr h)
    {
        StringBuilder title = new StringBuilder(512);
        Native.GetWindowText(h, title, title.Capacity);
        uint pid;
        Native.GetWindowThreadProcessId(h, out pid);
        string process = "";
        try { process = Process.GetProcessById((int)pid).ProcessName; } catch { }
        Native.RECT rect;
        Native.GetWindowRect(h, out rect);
        return Uri.EscapeDataString(title.ToString()) + "|" + pid + "|" + Uri.EscapeDataString(process) + "|"
            + rect.Left + "," + rect.Top + "," + (rect.Right - rect.Left) + "," + (rect.Bottom - rect.Top) + "|"
            + h.ToInt64();
    }

    private static List<IntPtr> TopLevelWindows(int limit)
    {
        List<IntPtr> handles = new List<IntPtr>();
        Native.EnumWindowsProc proc = delegate(IntPtr h, IntPtr p)
        {
            if (!Native.IsWindowVisible(h)) return true;
            if (Native.GetWindowTextLength(h) == 0) return true;
            long ex = Native.GetWindowLongPtr(h, -20).ToInt64();
            if ((ex & 0x80L) != 0) return true; // WS_EX_TOOLWINDOW
            if (Native.GetAncestor(h, 2) != h) return true; // GA_ROOT
            handles.Add(h);
            return handles.Count < limit;
        };
        Native.EnumWindows(proc, IntPtr.Zero);
        return handles;
    }

    private static string ListWindows(int limit)
    {
        List<IntPtr> handles = TopLevelWindows(limit < 1 ? 30 : limit);
        StringBuilder sb = new StringBuilder();
        sb.Append("count=").Append(handles.Count);
        for (int i = 0; i < handles.Count; i++)
        {
            sb.Append(" w").Append(i).Append("=").Append(DescribeWindowRecord(handles[i]));
        }
        return sb.ToString();
    }

    private static IntPtr ResolveWindow(string target)
    {
        if (string.IsNullOrEmpty(target) || target == "under")
        {
            Native.POINT p;
            Native.GetCursorPos(out p);
            return Native.WindowFromPoint(p);
        }
        if (target == "fg" || target == "foreground") return Native.GetForegroundWindow();
        if (target.StartsWith("hwnd:") || target.StartsWith("id:"))
        {
            string raw = target.Substring(target.IndexOf(':') + 1);
            long value = long.Parse(raw, CultureInfo.InvariantCulture);
            return new IntPtr(value);
        }
        if (target.StartsWith("title:"))
        {
            string query = target.Substring(6);
            List<IntPtr> handles = TopLevelWindows(200);
            for (int i = 0; i < handles.Count; i++)
            {
                StringBuilder title = new StringBuilder(512);
                Native.GetWindowText(handles[i], title, title.Capacity);
                if (title.ToString().IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return handles[i];
            }
            return IntPtr.Zero;
        }
        throw new MouseError("bad-args", "target 只支持 under / foreground / hwnd:N / title:文本");
    }

    private static string CloseWindow(string target, bool clickX)
    {
        IntPtr h = ResolveWindow(target);
        if (h == IntPtr.Zero) throw new MouseError("not-found", "找不到窗口：" + target);

        uint pid;
        Native.GetWindowThreadProcessId(h, out pid);
        string process = "";
        try { process = Process.GetProcessById((int)pid).ProcessName; } catch { }
        if (process.IndexOf("DeepSeek", StringComparison.OrdinalIgnoreCase) >= 0)
        {
            throw new MouseError("protected-target", "拒绝关闭 DeepSeek Harness 自己的窗口");
        }

        Native.PostMessage(h, 0x0010, IntPtr.Zero, IntPtr.Zero); // WM_CLOSE
        for (int i = 0; i < 12; i++)
        {
            Thread.Sleep(50);
            if (!Native.IsWindow(h)) break;
        }
        if (!Native.IsWindow(h))
        {
            return "closed=1 method=wm-close pid=" + pid + " process=" + Uri.EscapeDataString(process);
        }

        if (clickX)
        {
            // CEF/Chromium 窗口常常不理会 WM_CLOSE 之外的关闭方式，但它们的 ✕ 就是普通按钮。
            // 先尝试提到前台；不行就点标题栏激活，最后点 ✕。
            Native.SetForegroundWindow(h);
            Thread.Sleep(150);
            if (Native.GetForegroundWindow() != h)
            {
                Native.RECT rect0;
                Native.GetWindowRect(h, out rect0);
                AbsoluteMove(rect0.Left + (rect0.Right - rect0.Left) / 2, rect0.Top + 14);
                Thread.Sleep(80);
                Press("left", true);
                Thread.Sleep(40);
                Press("left", false);
                Thread.Sleep(250);
            }
            if (Native.GetForegroundWindow() == h)
            {
                Native.RECT rect;
                Native.GetWindowRect(h, out rect);
                AbsoluteMove(rect.Right - 14, rect.Top + 16);
                Thread.Sleep(80);
                Press("left", true);
                Thread.Sleep(40);
                Press("left", false);
                for (int i = 0; i < 12; i++)
                {
                    Thread.Sleep(50);
                    if (!Native.IsWindow(h)) break;
                }
                if (!Native.IsWindow(h)) return "closed=1 method=click-x";
            }
        }

        throw new MouseError("window-refused", "窗口没有关闭（可能弹出了保存/确认对话框）：" + target);
    }

    // ------------------------------------------------------------ ui automation

    private static AutomationElement ForegroundElement()
    {
        IntPtr h = Native.GetForegroundWindow();
        if (h == IntPtr.Zero) throw new MouseError("no-window", "没有前台窗口");
        try
        {
            AutomationElement root = AutomationElement.FromHandle(h);
            if (root == null) throw new MouseError("uia-failed", "无法获取窗口元素");
            return root;
        }
        catch (MouseError)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new MouseError("uia-failed", ex.Message);
        }
    }

    private static void CollectElements(AutomationElement parent, int level, int depth, int max, List<AutomationElement> items)
    {
        if (level > depth || items.Count >= max) return;
        AutomationElementCollection children;
        try
        {
            children = parent.FindAll(TreeScope.Children, Condition.TrueCondition);
        }
        catch
        {
            return;
        }
        foreach (AutomationElement child in children)
        {
            if (items.Count >= max) return;
            items.Add(child);
            CollectElements(child, level + 1, depth, max, items);
        }
    }

    private static string Sanitize(string value)
    {
        if (value == null) return "";
        return value.Replace('|', '/').Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static string DescribeElement(AutomationElement element)
    {
        try
        {
            string name = Sanitize(element.Current.Name);
            string type = Sanitize(element.Current.ControlType == null ? "" : element.Current.ControlType.ProgrammaticName);
            string id = Sanitize(element.Current.AutomationId);
            System.Windows.Rect rect = element.Current.BoundingRectangle;
            bool enabled = element.Current.IsEnabled;
            bool offscreen = element.Current.IsOffscreen;

            object pattern;
            bool canInvoke = element.TryGetCurrentPattern(InvokePattern.Pattern, out pattern);
            bool canSelect = element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern);
            bool canToggle = element.TryGetCurrentPattern(TogglePattern.Pattern, out pattern);
            string flags = (canInvoke ? "i" : "") + (canSelect ? "s" : "") + (canToggle ? "t" : "");

            return name + "|" + type + "|" + id + "|"
                + (int)rect.Left + "," + (int)rect.Top + "," + (int)rect.Width + "," + (int)rect.Height + "|"
                + (enabled ? 1 : 0) + "|" + (offscreen ? 1 : 0) + "|" + flags;
        }
        catch
        {
            return null;
        }
    }

    private static AutomationElement ElementFor(int hwnd)
    {
        if (hwnd > 0)
        {
            try
            {
                AutomationElement element = AutomationElement.FromHandle(new IntPtr(hwnd));
                if (element == null) throw new MouseError("uia-failed", "无法获取指定窗口元素");
                return element;
            }
            catch (MouseError)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new MouseError("uia-failed", ex.Message);
            }
        }
        return ForegroundElement();
    }

    private static string UiInspect(int depth, int max, int hwnd)
    {
        AutomationElement root = ElementFor(hwnd);
        List<AutomationElement> items = new List<AutomationElement>();
        CollectElements(root, 1, depth, max, items);

        StringBuilder sb = new StringBuilder();
        sb.Append("count=").Append(items.Count);
        sb.Append(" window=").Append(Uri.EscapeDataString(Sanitize(root.Current.Name)));
        for (int i = 0; i < items.Count; i++)
        {
            string record = DescribeElement(items[i]);
            if (record == null) continue;
            sb.Append(" e").Append(i).Append("=").Append(Uri.EscapeDataString(record));
        }
        return sb.ToString();
    }

    private static string UiInvoke(string indexOrName, int hwnd)
    {
        AutomationElement root = ElementFor(hwnd);
        List<AutomationElement> items = new List<AutomationElement>();
        CollectElements(root, 1, 4, 200, items);

        AutomationElement target = null;
        int index;
        if (int.TryParse(indexOrName, out index) && index >= 0 && index < items.Count)
        {
            target = items[index];
        }
        else
        {
            for (int i = 0; i < items.Count; i++)
            {
                string name = Sanitize(items[i].Current.Name);
                if (name.IndexOf(indexOrName, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    target = items[i];
                    break;
                }
            }
        }
        if (target == null) throw new MouseError("not-found", "找不到控件：" + indexOrName);

        string targetName = Uri.EscapeDataString(Sanitize(target.Current.Name));
        object pattern;
        try
        {
            if (target.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
            {
                ((InvokePattern)pattern).Invoke();
                return "invoked=1 method=invoke name=" + targetName;
            }
            if (target.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern))
            {
                ((SelectionItemPattern)pattern).Select();
                return "invoked=1 method=select name=" + targetName;
            }
            if (target.TryGetCurrentPattern(TogglePattern.Pattern, out pattern))
            {
                ((TogglePattern)pattern).Toggle();
                return "invoked=1 method=toggle name=" + targetName;
            }
        }
        catch (Exception ex)
        {
            throw new MouseError("invoke-failed", ex.Message);
        }

        System.Windows.Rect rect = target.Current.BoundingRectangle;
        if (rect.Width <= 0 || rect.Height <= 0) throw new MouseError("invoke-failed", "控件没有可点击区域");
        int x = (int)(rect.Left + rect.Width / 2);
        int y = (int)(rect.Top + rect.Height / 2);
        AbsoluteMove(x, y);
        VerifyCursorAt(x, y, 3);
        Press("left", true);
        Thread.Sleep(40);
        Press("left", false);
        return "invoked=1 method=click x=" + x + " y=" + y + " name=" + targetName;
    }

    // ------------------------------------------------------------- keyboard

    private static readonly Dictionary<string, ushort> VkMap = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
    {
        { "enter", 13 }, { "return", 13 }, { "tab", 9 }, { "esc", 27 }, { "escape", 27 },
        { "space", 32 }, { "backspace", 8 }, { "delete", 46 }, { "del", 46 }, { "insert", 45 },
        { "left", 37 }, { "up", 38 }, { "right", 39 }, { "down", 40 },
        { "home", 36 }, { "end", 35 }, { "pageup", 33 }, { "pagedown", 34 },
        { "shift", 16 }, { "ctrl", 17 }, { "control", 17 }, { "alt", 18 }, { "win", 91 },
        { "capslock", 20 }, { "numlock", 144 }, { "scrolllock", 145 },
        { "f1", 112 }, { "f2", 113 }, { "f3", 114 }, { "f4", 115 }, { "f5", 116 }, { "f6", 117 },
        { "f7", 118 }, { "f8", 119 }, { "f9", 120 }, { "f10", 121 }, { "f11", 122 }, { "f12", 123 },
        { "plus", 187 }, { "minus", 189 }, { "comma", 188 }, { "period", 190 }, { "slash", 191 },
        { "semicolon", 186 }, { "quote", 222 }, { "backslash", 220 }, { "grave", 192 }
    };

    private static ushort VkFor(string key)
    {
        if (key == null) throw new MouseError("bad-args", "空的键名");
        string k = key.Trim();
        if (k.Length == 0) throw new MouseError("bad-args", "空的键名");
        if (k.Length == 1)
        {
            char c = char.ToUpperInvariant(k[0]);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) return (ushort)c;
            switch (k[0])
            {
                case ' ': return 32;
                case '+': return 187;
                case '-': return 189;
                case ',': return 188;
                case '.': return 190;
                case '/': return 191;
                case ';': return 186;
                case '\'': return 222;
                case '\\': return 220;
                case '`': return 192;
                case '[': return 219;
                case ']': return 221;
            }
        }
        ushort vk;
        if (VkMap.TryGetValue(k, out vk)) return vk;
        throw new MouseError("bad-args", "不认识的键：" + key);
    }

    private static void SendKeyVk(ushort vk, bool down)
    {
        Native.INPUT input = new Native.INPUT();
        input.type = 1; // INPUT_KEYBOARD
        input.ki.wVk = vk;
        input.ki.dwFlags = down ? 0u : 0x0002u; // KEYEVENTF_KEYUP
        SendInputStruct(input);
    }

    private static void SendUnicode(char ch)
    {
        Native.INPUT down = new Native.INPUT();
        down.type = 1;
        down.ki.wScan = ch;
        down.ki.dwFlags = 0x0004; // KEYEVENTF_UNICODE
        SendInputStruct(down);

        Native.INPUT up = new Native.INPUT();
        up.type = 1;
        up.ki.wScan = ch;
        up.ki.dwFlags = 0x0004 | 0x0002;
        SendInputStruct(up);
    }

    private static string Keyboard(string chord, string text, string down, string up)
    {
        CheckAborted();
        if (!string.IsNullOrEmpty(text))
        {
            for (int i = 0; i < text.Length; i++)
            {
                SendUnicode(text[i]);
                Thread.Sleep(8);
            }
            return "typed=" + text.Length;
        }
        if (!string.IsNullOrEmpty(down))
        {
            SendKeyVk(VkFor(down), true);
            return "down=" + Uri.EscapeDataString(down);
        }
        if (!string.IsNullOrEmpty(up))
        {
            SendKeyVk(VkFor(up), false);
            return "up=" + Uri.EscapeDataString(up);
        }
        if (string.IsNullOrEmpty(chord)) throw new MouseError("bad-args", "需要 chord / text / down / up 之一");

        string[] parts = chord.Split('+');
        List<ushort> modifiers = new List<ushort>();
        for (int i = 0; i < parts.Length - 1; i++) modifiers.Add(VkFor(parts[i]));
        ushort key = VkFor(parts[parts.Length - 1]);

        for (int i = 0; i < modifiers.Count; i++)
        {
            SendKeyVk(modifiers[i], true);
            Thread.Sleep(10);
        }
        SendKeyVk(key, true);
        Thread.Sleep(30);
        SendKeyVk(key, false);
        Thread.Sleep(10);
        for (int i = modifiers.Count - 1; i >= 0; i--) SendKeyVk(modifiers[i], false);

        return "chord=" + Uri.EscapeDataString(chord);
    }

    // ---------------------------------------------------------------- wake

    private static string Wake(int x, int y, int shake)
    {
        CheckAborted();
        if (x != int.MinValue && y != int.MinValue) MoveTo(x, y, 240);

        Native.POINT start;
        if (!Native.GetCursorPos(out start)) throw new MouseError("no-cursor", "GetCursorPos failed");
        if (shake < 1) shake = 1;
        if (shake > 6) shake = 6;

        for (int round = 0; round < shake; round++)
        {
            for (int i = 0; i < 8; i++)
            {
                double angle = Math.PI * 2 * i / 8 + round * 0.45;
                int cx = start.X + (int)Math.Round(Math.Cos(angle) * 16);
                int cy = start.Y + (int)Math.Round(Math.Sin(angle) * 16);
                AbsoluteMove(cx, cy);
                Thread.Sleep(14);
            }
        }
        AbsoluteMove(start.X, start.Y);
        return "woke=1 x=" + start.X + " y=" + start.Y;
    }

    private static string MoveWindowTo(string target, int x, int y, int w, int h)
    {
        IntPtr handle = ResolveWindow(target);
        if (handle == IntPtr.Zero) throw new MouseError("not-found", "找不到窗口：" + target);

        Native.ShowWindow(handle, 9); // SW_RESTORE：最小化的先还原
        Thread.Sleep(150);

        Native.RECT rect;
        Native.GetWindowRect(handle, out rect);
        if (w <= 0) w = rect.Right - rect.Left;
        if (h <= 0) h = rect.Bottom - rect.Top;
        if (w <= 0 || h <= 0) throw new MouseError("bad-args", "窗口尺寸无效");

        // SWP_NOZORDER | SWP_NOACTIVATE：只挪位置大小，不抢焦点
        bool ok = Native.SetWindowPos(handle, IntPtr.Zero, x, y, w, h, 0x0004 | 0x0010);
        if (!ok) throw new MouseError("move-failed", "SetWindowPos 失败（Win32 " + Marshal.GetLastWin32Error() + "）");
        Thread.Sleep(150);

        Native.RECT after;
        Native.GetWindowRect(handle, out after);
        return "moved=1 x=" + after.Left + " y=" + after.Top
            + " w=" + (after.Right - after.Left) + " h=" + (after.Bottom - after.Top);
    }

    private static List<Native.RECT> MonitorRects()
    {
        List<Native.RECT> rects = new List<Native.RECT>();
        Native.EnumMonitorsProc proc = delegate(IntPtr hMon, IntPtr hdc, IntPtr rect, IntPtr data)
        {
            Native.MONITORINFO info = new Native.MONITORINFO();
            info.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            if (Native.GetMonitorInfo(hMon, ref info)) rects.Add(info.rcMonitor);
            return true;
        };
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);
        return rects;
    }

    /// <summary>截屏到 PNG。区域参数为物理像素；monitor=1..N 取单个显示器，0 取整块虚拟桌面。</summary>
    private static string Screenshot(string path, int x, int y, int w, int h, int monitor, bool hideOverlay)
    {
        if (monitor > 0)
        {
            List<Native.RECT> rects = MonitorRects();
            if (monitor > rects.Count)
            {
                throw new MouseError("bad-args", "monitor 超出范围（共 " + rects.Count + " 个）");
            }
            Native.RECT r = rects[monitor - 1];
            x = r.Left;
            y = r.Top;
            w = r.Right - r.Left;
            h = r.Bottom - r.Top;
        }
        else if (w <= 0 || h <= 0)
        {
            x = Native.GetSystemMetrics(SM_XVIRTUALSCREEN);
            y = Native.GetSystemMetrics(SM_YVIRTUALSCREEN);
            w = Native.GetSystemMetrics(SM_CXVIRTUALSCREEN);
            h = Native.GetSystemMetrics(SM_CYVIRTUALSCREEN);
        }

        if (w <= 0 || h <= 0) throw new MouseError("bad-args", "截图区域为空");

        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string previous = null;
        if (hideOverlay)
        {
            previous = Overlay.HideForCapture();
            Thread.Sleep(140);
        }

        try
        {
            using (Bitmap bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.CopyFromScreen(x, y, 0, 0, new Size(w, h));
                }
                bmp.Save(path, ImageFormat.Png);
            }
        }
        finally
        {
            if (hideOverlay) Overlay.RestoreAfterCapture(previous);
        }

        return "path=" + Uri.EscapeDataString(path) + " x=" + x + " y=" + y + " w=" + w + " h=" + h;
    }

    private static string BuildMetrics()
    {
        int vx = Native.GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = Native.GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Native.GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = Native.GetSystemMetrics(SM_CYVIRTUALSCREEN);

        StringBuilder sb = new StringBuilder();
        sb.Append("vx=").Append(vx).Append(" vy=").Append(vy);
        sb.Append(" vw=").Append(vw).Append(" vh=").Append(vh);

        List<string> monitors = new List<string>();
        Native.EnumMonitorsProc proc = delegate(IntPtr hMon, IntPtr hdc, IntPtr rect, IntPtr data)
        {
            Native.MONITORINFO info = new Native.MONITORINFO();
            info.cbSize = Marshal.SizeOf(typeof(Native.MONITORINFO));
            if (Native.GetMonitorInfo(hMon, ref info))
            {
                uint dpiX = 0;
                uint dpiY = 0;
                try { Native.GetDpiForMonitor(hMon, 0, out dpiX, out dpiY); }
                catch { }
                int w = info.rcMonitor.Right - info.rcMonitor.Left;
                int h = info.rcMonitor.Bottom - info.rcMonitor.Top;
                bool primary = (info.dwFlags & 1) == 1;
                monitors.Add(string.Format(CultureInfo.InvariantCulture,
                    "{0}x{1}@{2},{3} dpi={4} primary={5}",
                    w, h, info.rcMonitor.Left, info.rcMonitor.Top, dpiX, primary ? 1 : 0));
            }
            return true;
        };
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, proc, IntPtr.Zero);

        sb.Append(" count=").Append(monitors.Count);
        for (int i = 0; i < monitors.Count; i++)
        {
            sb.Append(" m").Append(i + 1).Append("=").Append(Uri.EscapeDataString(monitors[i]));
        }
        return sb.ToString();
    }

    private static string BuildWindowInfo()
    {
        Native.POINT p;
        Native.GetCursorPos(out p);
        IntPtr under = Native.WindowFromPoint(p);
        IntPtr foreground = Native.GetForegroundWindow();
        return "under=" + Uri.EscapeDataString(DescribeWindow(under))
             + " fg=" + Uri.EscapeDataString(DescribeWindow(foreground));
    }

    private static string DescribeWindow(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return "";
        StringBuilder title = new StringBuilder(512);
        Native.GetWindowText(hWnd, title, title.Capacity);
        uint pid;
        Native.GetWindowThreadProcessId(hWnd, out pid);
        string exe = "";
        try
        {
            Process proc = Process.GetProcessById((int)pid);
            exe = proc.ProcessName;
        }
        catch { }
        return title + "|" + pid + "|" + exe;
    }

    // -------------------------------------------------------------- input

    private static void CheckAborted()
    {
        if (aborted) throw new MouseError("aborted", "panic 已触发，需要先 arm 解锁");
        if ((Native.GetAsyncKeyState(0x1B) & 0x8000) != 0) // VK_ESCAPE
        {
            aborted = true;
            ReleaseAll();
            throw new MouseError("aborted", "检测到 Esc，已释放按键");
        }
    }

    private static void MoveTo(int x, int y, int durationMs)
    {
        CheckAborted();
        if (durationMs <= 0)
        {
            AbsoluteMove(x, y);
            return;
        }

        Native.POINT start;
        if (!Native.GetCursorPos(out start)) throw new MouseError("no-cursor", "GetCursorPos failed");

        int steps = durationMs / 12;
        if (steps < 4) steps = 4;
        if (steps > 200) steps = 200;
        int stepDelay = Math.Max(1, durationMs / steps);

        for (int i = 1; i <= steps; i++)
        {
            CheckAborted();
            double t = (double)i / steps;
            double eased = t * t * (3.0 - 2.0 * t);
            int cx = (int)Math.Round(start.X + (x - start.X) * eased);
            int cy = (int)Math.Round(start.Y + (y - start.Y) * eased);
            AbsoluteMove(cx, cy);
            Sleep(stepDelay);

            if (i % 4 == 0)
            {
                Native.POINT now;
                if (Native.GetCursorPos(out now)
                    && Math.Abs(now.X - start.X) <= 2
                    && Math.Abs(now.Y - start.Y) <= 2
                    && (Math.Abs(x - start.X) > 10 || Math.Abs(y - start.Y) > 10))
                {
                    throw new MouseError("input-blocked",
                        "光标完全没有移动：前台窗口可能以管理员权限运行（UIPI 拦截），或输入被系统阻止。");
                }
                CheckTakeover(cx, cy);
            }
        }
        AbsoluteMove(x, y);
    }

    private static void ClickAt(int x, int y, string button, int count, int holdMs, int settleMs)
    {
        CheckAborted();
        if (count < 1) count = 1;
        if (count > 3) count = 3;

        if (x != int.MinValue && y != int.MinValue)
        {
            AbsoluteMove(x, y);
            Sleep(Math.Max(10, settleMs));
            // 按下之前必须确认光标真的到了目标点：UIPI 会让 SendInput 静默失效，
            // 不校验的话就会在“旧位置”上点下去——那比报错危险得多。
            VerifyCursorAt(x, y, 3);
        }

        for (int c = 0; c < count; c++)
        {
            CheckAborted();
            Press(button, true);
            Sleep(Math.Max(10, holdMs));
            Press(button, false);
            if (c + 1 < count) Sleep(90);
        }
    }

    private static void Drag(string pts, string button, int durationMs)
    {
        CheckAborted();
        List<Native.POINT> path = ParsePoints(pts);
        if (path.Count < 2) throw new MouseError("bad-args", "drag 需要至少两个点");

        double total = 0;
        for (int i = 1; i < path.Count; i++) total += Distance(path[i - 1], path[i]);
        if (durationMs <= 0) durationMs = (int)Math.Min(1500, Math.Max(250, total / 1.1));

        int steps = (int)(total / 9.0);
        if (steps < 10) steps = 10;
        if (steps > 220) steps = 220;
        int stepDelay = Math.Max(1, durationMs / steps);

        AbsoluteMove(path[0].X, path[0].Y);
        Sleep(50);
        VerifyCursorAt(path[0].X, path[0].Y, 3);
        Press(button, true);
        Sleep(60);

        try
        {
            for (int i = 1; i <= steps; i++)
            {
                CheckAborted();
                double t = (double)i / steps;
                double eased = t * t * (3.0 - 2.0 * t);
                Native.POINT target = PointAtDistance(path, total * eased);
                AbsoluteMove(target.X, target.Y);
                Sleep(stepDelay);
                if (i % 4 == 0) CheckTakeover(target.X, target.Y);
            }
            Native.POINT last = path[path.Count - 1];
            AbsoluteMove(last.X, last.Y);
            Sleep(25);
        }
        catch
        {
            ReleaseAll();
            throw;
        }

        Press(button, false);
    }

    private static void VerifyCursorAt(int x, int y, int tolerance)
    {
        Native.POINT now;
        if (!Native.GetCursorPos(out now)) return;
        if (Math.Abs(now.X - x) > tolerance || Math.Abs(now.Y - y) > tolerance)
        {
            throw new MouseError("input-blocked", string.Format(CultureInfo.InvariantCulture,
                "光标没有到达目标点（目标 {0},{1}，实际 {2},{3}）：前台窗口可能以管理员权限运行（UIPI），或输入被系统阻止。未执行点击。",
                x, y, now.X, now.Y));
        }
    }

    private static void CheckTakeover(int expectedX, int expectedY)
    {
        Native.POINT now;
        if (!Native.GetCursorPos(out now)) return;
        if (Math.Abs(now.X - expectedX) > 48 || Math.Abs(now.Y - expectedY) > 48)
        {
            aborted = true;
            ReleaseAll();
            throw new MouseError("human-takeover", string.Format(CultureInfo.InvariantCulture,
                "光标偏离预期位置（预期 {0},{1}，实际 {2},{3}），判定为人手接管",
                expectedX, expectedY, now.X, now.Y));
        }
    }

    private static void Press(string button, bool down)
    {
        uint flag;
        string b = (button ?? "left").ToLowerInvariant();
        if (b == "right") flag = down ? RIGHTDOWN : RIGHTUP;
        else if (b == "middle") flag = down ? MIDDLEDOWN : MIDDLEUP;
        else if (b == "left") flag = down ? LEFTDOWN : LEFTUP;
        else throw new MouseError("bad-args", "不支持的鼠标键: " + button);
        SendButton(flag);
    }

    private static void Wheel(int dx, int dy)
    {
        CheckAborted();
        if (dy != 0) SendWheel(dy, WHEEL);
        if (dx != 0) SendWheel(dx, HWHEEL);
    }

    private static void ReleaseAll()
    {
        try { SendButton(LEFTUP); } catch { }
        try { SendButton(RIGHTUP); } catch { }
        try { SendButton(MIDDLEUP); } catch { }
    }

    private static void AbsoluteMove(int x, int y)
    {
        int vw = Native.GetSystemMetrics(SM_CXVIRTUALSCREEN);
        int vh = Native.GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vw <= 1 || vh <= 1)
        {
            Native.SetCursorPos(x, y);
            return;
        }
        int vx = Native.GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = Native.GetSystemMetrics(SM_YVIRTUALSCREEN);

        Native.INPUT input = new Native.INPUT();
        input.type = INPUT_MOUSE;
        input.mi.dx = (int)Math.Round((x - vx) * 65535.0 / (vw - 1));
        input.mi.dy = (int)Math.Round((y - vy) * 65535.0 / (vh - 1));
        input.mi.dwFlags = MOVE | ABSOLUTE | VIRTUALDESK;
        SendInputStruct(input);
        HumanWatch.NotifyInjected(x, y);
    }

    private static void SendButton(uint flag)
    {
        Native.INPUT input = new Native.INPUT();
        input.type = INPUT_MOUSE;
        input.mi.dwFlags = flag;
        SendInputStruct(input);
    }

    private static void SendWheel(int delta, uint flag)
    {
        Native.INPUT input = new Native.INPUT();
        input.type = INPUT_MOUSE;
        input.mi.mouseData = unchecked((uint)delta);
        input.mi.dwFlags = flag;
        SendInputStruct(input);
    }

    private static void SendInputStruct(Native.INPUT input)
    {
        Native.INPUT[] batch = new Native.INPUT[] { input };
        uint sent = Native.SendInput(1, batch, Marshal.SizeOf(typeof(Native.INPUT)));
        if (sent != 1)
        {
            int err = Marshal.GetLastWin32Error();
            throw new MouseError("input-rejected", "SendInput 返回 0（Win32 错误 " + err + "），常见原因：UIPI / 锁屏 / 安全桌面");
        }
    }

    // -------------------------------------------------------------- utils

    private static string CursorPayload()
    {
        Native.POINT p;
        if (!Native.GetCursorPos(out p)) return "x=0 y=0";
        return "x=" + p.X + " y=" + p.Y;
    }

    private static List<Native.POINT> ParsePoints(string raw)
    {
        List<Native.POINT> points = new List<Native.POINT>();
        if (raw == null || raw.Trim().Length == 0) return points;
        string[] chunks = raw.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < chunks.Length; i++)
        {
            string[] xy = chunks[i].Split(new char[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            if (xy.Length != 2) throw new MouseError("bad-args", "点格式应为 x,y");
            Native.POINT p = new Native.POINT();
            p.X = int.Parse(xy[0], CultureInfo.InvariantCulture);
            p.Y = int.Parse(xy[1], CultureInfo.InvariantCulture);
            points.Add(p);
        }
        return points;
    }

    private static Native.POINT PointAtDistance(List<Native.POINT> path, double distance)
    {
        double walked = 0;
        for (int i = 1; i < path.Count; i++)
        {
            double seg = Distance(path[i - 1], path[i]);
            if (seg <= 0.0001) continue;
            if (walked + seg >= distance)
            {
                double k = (distance - walked) / seg;
                Native.POINT p = new Native.POINT();
                p.X = (int)Math.Round(path[i - 1].X + (path[i].X - path[i - 1].X) * k);
                p.Y = (int)Math.Round(path[i - 1].Y + (path[i].Y - path[i - 1].Y) * k);
                return p;
            }
            walked += seg;
        }
        return path[path.Count - 1];
    }

    private static double Distance(Native.POINT a, Native.POINT b)
    {
        double dx = a.X - b.X;
        double dy = a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static void Sleep(int ms)
    {
        if (ms > 0) Thread.Sleep(ms);
    }

    private static string Str(Dictionary<string, string> kv, string key)
    {
        string value;
        return kv.TryGetValue(key, out value) ? value : "";
    }

    private static string StrDefault(Dictionary<string, string> kv, string key, string fallback)
    {
        string value;
        return kv.TryGetValue(key, out value) && value.Length > 0 ? value : fallback;
    }

    private static int Int(Dictionary<string, string> kv, string key)
    {
        string value;
        if (!kv.TryGetValue(key, out value)) throw new MouseError("bad-args", "缺少参数 " + key);
        return int.Parse(value, CultureInfo.InvariantCulture);
    }

    private static int IntDefault(Dictionary<string, string> kv, string key, int fallback)
    {
        string value;
        if (!kv.TryGetValue(key, out value) || value.Length == 0) return fallback;
        return int.Parse(value, CultureInfo.InvariantCulture);
    }

    private static void Ok(string id, string payload)
    {
        EmitRaw(id + " ok" + (payload.Length > 0 ? " " + payload : ""));
    }

    private static void Err(string id, string code, string message)
    {
        EmitRaw(id + " err code=" + code + " msg=" + Uri.EscapeDataString(message ?? ""));
    }

    private static void Emit(string name, string payload)
    {
        EmitRaw("!" + name + (payload.Length > 0 ? " " + payload : ""));
    }

    private static void EmitRaw(string line)
    {
        try
        {
            lock (WriteLock)
            {
                if (sockWriter != null)
                {
                    sockWriter.WriteLine(line);
                    sockWriter.Flush();
                    return;
                }
                if (output == null) return;
                output.WriteLine(line);
                output.Flush();
            }
        }
        catch { }
    }

    internal static void EmitEvent(string name, string payload)
    {
        Emit(name, payload);
    }

    internal static void ReleaseAllButtons()
    {
        ReleaseAll();
    }
}

// ------------------------------------------------------------------ overlay
//
// 置顶、点击穿透、不抢焦点的小窗：
//   - 顶部横幅：告诉我/用户当前是谁在操控
//   - 光标光环：跟随指针画一圈彩色环，让「这只手现在是谁的」一目了然

internal static class Overlay
{
    private static BannerForm banner;
    private static HaloForm halo;
    private static volatile string currentState = "off";
    private static string currentText = "";
    private static Color currentColor = Color.FromArgb(255, 59, 48);

    public static void Start()
    {
        Thread thread = new Thread(RunLoop);
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static void RunLoop()
    {
        try
        {
            banner = new BannerForm();
            halo = new HaloForm();
            Application.Run(new ApplicationContext());
        }
        catch (Exception ex)
        {
            Program.EmitEvent("overlay-error", "msg=" + Uri.EscapeDataString(ex.Message));
        }
    }

    public static void Set(string state, string text, Color accent)
    {
        currentState = state;
        currentText = text ?? "";
        currentColor = accent;

        BannerForm b = banner;
        HaloForm h = halo;
        if (b == null) return;
        try
        {
            b.BeginInvoke((MethodInvoker)delegate
            {
                try
                {
                    b.Apply(state, text, accent);
                    if (h != null)
                    {
                        // 光环只在「我正在操控」时出现；交还/关闭时立刻消失。
                        bool showHalo = state == "armed" || state == "human" || state == "typing";
                        h.Apply(showHalo, accent);
                    }
                }
                catch { }
            });
        }
        catch { }
    }

    /// <summary>截图前把两层都收起来，返回原状态字符串供恢复。</summary>
    public static string HideForCapture()
    {
        string previous = currentState;
        BannerForm b = banner;
        HaloForm h = halo;
        try
        {
            if (b != null)
            {
                b.Invoke((MethodInvoker)delegate
                {
                    try { if (h != null) h.Hide(); } catch { }
                    try { b.Hide(); } catch { }
                });
            }
        }
        catch { }
        Thread.Sleep(140);
        return previous;
    }

    public static void RestoreAfterCapture(string state)
    {
        if (state == null || state == "off") return;
        Set(state, currentText, currentColor);
    }
}

internal sealed class BannerForm : Form
{
    private string caption = "";
    private Color accent = Color.FromArgb(255, 59, 48);

    public BannerForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(18, 18, 22);
        Opacity = 0.92;
        Width = 470;
        Height = 64;
        try
        {
            Rectangle bounds = Screen.PrimaryScreen.Bounds;
            Location = new Point(bounds.X + (bounds.Width - Width) / 2, bounds.Y + 24);
        }
        catch { }
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Visible = false;
        // 强制创建窗口句柄：否则别的线程 BeginInvoke 会抛「句柄未创建」。
        IntPtr forceHandle = Handle;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            cp.ExStyle |= 0x00000020; // WS_EX_TRANSPARENT（点击穿透）
            return cp;
        }
    }

    public void Apply(string state, string text, Color color)
    {
        if (state == "off")
        {
            Visible = false;
            return;
        }
        caption = text;
        accent = color;
        if (!Visible) Visible = true;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);
        using (Pen pen = new Pen(accent, 4)) g.DrawRectangle(pen, 2, 2, Width - 5, Height - 5);
        using (Font font = new Font("Microsoft YaHei UI", 17F, FontStyle.Bold, GraphicsUnit.Pixel))
        using (SolidBrush brush = new SolidBrush(Color.White))
        {
            SizeF size = g.MeasureString(caption, font);
            g.DrawString(caption, font, brush, (Width - size.Width) / 2f, (Height - size.Height) / 2f);
        }
    }
}

internal sealed class HaloForm : Form
{
    private Color accent = Color.FromArgb(255, 59, 48);
    private bool active;
    private readonly System.Windows.Forms.Timer timer;

    public HaloForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Fuchsia;
        TransparencyKey = Color.Fuchsia;
        Width = 76;
        Height = 76;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Visible = false;
        timer = new System.Windows.Forms.Timer();
        timer.Interval = 33;
        timer.Tick += delegate { Follow(); };
        timer.Start();
        IntPtr forceHandle = Handle;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
            cp.ExStyle |= 0x00000020; // WS_EX_TRANSPARENT
            return cp;
        }
    }

    public void Apply(bool on, Color color)
    {
        active = on;
        accent = color;
        if (!on)
        {
            Visible = false;
            return;
        }
        if (!Visible) Visible = true;
        Follow();
        Invalidate();
    }

    private void Follow()
    {
        if (!active) return;
        Native.POINT p;
        if (!Native.GetCursorPos(out p)) return;
        Location = new Point(p.X - Width / 2, p.Y - Height / 2);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.Clear(BackColor);
        using (Pen pen = new Pen(accent, 3)) g.DrawEllipse(pen, 4, 4, Width - 9, Height - 9);
        using (SolidBrush brush = new SolidBrush(accent)) g.FillEllipse(brush, Width / 2 - 3, Height / 2 - 3, 6, 6);
    }
}

// -------------------------------------------------------------- human watch
//
// 用户优先：人手一动 → 绿条 + 停手；连续操控 3 秒 → 整个交还（下膛）。

internal static class HumanWatch
{
    private static volatile bool armed;
    private static int lastX;
    private static int lastY;
    private static bool hasPoint;
    private static long userSince;
    private static long lastSeen;

    public static void Start()
    {
        Thread thread = new Thread(Loop);
        thread.IsBackground = true;
        thread.Name = "human-watch";
        thread.Start();
    }

    public static void SetArmed(bool value)
    {
        armed = value;
        userSince = 0;
        hasPoint = false;
    }

    public static void NotifyInjected(int x, int y)
    {
        lastX = x;
        lastY = y;
        hasPoint = true;
    }

    private static void Loop()
    {
        while (true)
        {
            Thread.Sleep(50);
            if (!armed) continue;

            Native.POINT p;
            if (!Native.GetCursorPos(out p)) continue;
            if (!hasPoint)
            {
                lastX = p.X;
                lastY = p.Y;
                hasPoint = true;
                continue;
            }

            int dx = Math.Abs(p.X - lastX);
            int dy = Math.Abs(p.Y - lastY);
            long now = Environment.TickCount;

            if (dx > 25 || dy > 25)
            {
                if (userSince == 0)
                {
                    userSince = now;
                    Overlay.Set("human", "注意！您正在操控鼠标", Color.FromArgb(34, 197, 94));
                    Program.EmitEvent("human", "x=" + p.X + " y=" + p.Y);
                }
                lastSeen = now;
                lastX = p.X;
                lastY = p.Y;

                if (now - userSince >= 3000)
                {
                    armed = false;
                    Program.ReleaseAllButtons();
                    Overlay.Set("handover", "已交还控制，等你叫我", Color.FromArgb(245, 158, 11));
                    Program.EmitEvent("handover", "ms=" + (now - userSince));
                    // 交还后提示条也别一直挂着：5 秒没人理就收起（期间重新上膛则保留新状态）。
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        Thread.Sleep(5000);
                        if (!armed) Overlay.Set("off", "", Color.Empty);
                    });
                }
            }
            else if (userSince != 0 && now - lastSeen >= 1500)
            {
                userSince = 0;
                Overlay.Set("armed", "注意！DSH 正在操控鼠标", Color.FromArgb(255, 59, 48));
                Program.EmitEvent("resume", "ms=1500");
            }
        }
    }
}
