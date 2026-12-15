using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace Wtop.Gui;

/// <summary>
/// 连接后把对应的 Windows Terminal 窗口拉回屏幕内并置前。
/// 常见事故：WT 窗口被最小化、或跑到屏幕外（坐标可能是负数，例如 -276,-1159），
/// 此时 wt new-tab 虽然成功加了标签，但用户完全看不到——所以要主动把窗口找回来。
/// </summary>
internal static class WindowFocus
{
    private const string TerminalClass = "CASCADIA_HOSTING_WINDOW_CLASS";
    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    /// <summary>
    /// 启动新标签前调用：把已有的 Windows Terminal 窗口从最小化/屏幕外找回来置前，
    /// 这样 wt new-tab 加进去的标签用户立刻能看到。
    /// </summary>
    public static void RestoreExisting()
    {
        try
        {
            var handles = new List<IntPtr>();
            EnumWindows((h, _) =>
            {
                var cls = new StringBuilder(128);
                GetClassName(h, cls, cls.Capacity);
                if (cls.ToString() == TerminalClass) handles.Add(h);
                return true;
            }, IntPtr.Zero);

            IntPtr target = IntPtr.Zero;
            foreach (var h in handles)
            {
                if (IsIconic(h)) ShowWindow(h, SW_RESTORE);
                if (GetWindowRect(h, out var r) && IsOffscreen(r))
                {
                    MoveOnScreen(h);
                }
                if (target == IntPtr.Zero) target = h;
            }

            if (target != IntPtr.Zero)
            {
                ShowWindow(target, SW_SHOW);
                SetForegroundWindow(target);
            }
        }
        catch
        {
            // 置前失败不影响连接本身。
        }
    }

    /// <summary>在超时内轮询等待标题匹配的终端窗口，出现后恢复、挪回屏幕内并置前。</summary>
    public static void BringToFront(string title, int timeoutMs = 5000)
    {
        try
        {
            IntPtr found = IntPtr.Zero;
            long deadline = Environment.TickCount64 + timeoutMs;
            while (Environment.TickCount64 < deadline)
            {
                Thread.Sleep(150);
                found = Find(title);
                if (found != IntPtr.Zero) break;
            }
            if (found == IntPtr.Zero) return;

            if (IsIconic(found)) ShowWindow(found, SW_RESTORE);

            if (GetWindowRect(found, out var r) && IsOffscreen(r))
            {
                MoveOnScreen(found);
            }

            ShowWindow(found, SW_SHOW);
            SetForegroundWindow(found);
        }
        catch
        {
            // 置前失败不影响连接本身。
        }
    }

    private static bool IsOffscreen(RECT r)
    {
        var vs = SystemInformation.VirtualScreen;
        return r.Right <= vs.Left || r.Left >= vs.Right || r.Bottom <= vs.Top || r.Top >= vs.Bottom;
    }

    private static void MoveOnScreen(IntPtr h)
    {
        var vs = SystemInformation.VirtualScreen;
        var wa = Screen.PrimaryScreen?.WorkingArea ?? vs;
        int w = Math.Min(1100, Math.Max(400, wa.Width - 60));
        int hgt = Math.Min(680, Math.Max(300, wa.Height - 60));
        SetWindowPos(h, IntPtr.Zero, wa.Left + (wa.Width - w) / 2, wa.Top + (wa.Height - hgt) / 2, w, hgt, SWP_NOZORDER | SWP_SHOWWINDOW);
    }

    private static IntPtr Find(string title)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            var cls = new StringBuilder(128);
            GetClassName(h, cls, cls.Capacity);
            if (cls.ToString() != TerminalClass) return true;

            var t = new StringBuilder(256);
            GetWindowText(h, t, t.Capacity);
            if (t.ToString().StartsWith(title, StringComparison.OrdinalIgnoreCase))
            {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
