using System.Runtime.InteropServices;

namespace Wtop.Gui;

internal sealed partial class MainForm
{
    private const int WmNcCalcSize = 0x0083, WmNcHitTest = 0x0084;
    private const int HitTop = 12, HitTopLeft = 13, HitTopRight = 14;
    private const uint FrameChanged = 0x0020, NoMove = 0x0002, NoSize = 0x0001,
        NoZOrder = 0x0004, NoActivate = 0x0010;
    private bool _merged, _maximized;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [DllImport("user32.dll")]
    private static extern bool IsZoomed(nint window);

    private void EnableTabFrame()
    {
        // Leave native window controls available until the offline page can replace them.
        _merged = _view.SupportsTitleDrag;
        if (_merged && !SetWindowPos(Handle, 0, 0, 0, 0, 0, FrameChanged | NoMove | NoSize | NoZOrder | NoActivate))
            _merged = false;
        _maximized = WindowState == FormWindowState.Maximized;
        SupportReport.Note("frame", "ready", _merged ? "merged" : "native");
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!_merged || !_ready || WindowState == FormWindowState.Minimized) return;
        bool maximized = WindowState == FormWindowState.Maximized;
        if (_maximized == maximized) return;
        _maximized = maximized;
        Send(new { type = "windowState", maximized });
    }

    protected override void WndProc(ref Message m)
    {
        if (_merged && FormBorderStyle == FormBorderStyle.Sizable)
        {
            if (m.Msg == WmNcCalcSize && m.LParam != 0)
            {
                // Both forms of WM_NCCALCSIZE start with a RECT. Keep native side and
                // bottom sizing borders, and reserve only the resize strip above the tabs.
                int left = Marshal.ReadInt32(m.LParam);
                int top = Marshal.ReadInt32(m.LParam, 4);
                base.WndProc(ref m);
                int border = Math.Max(0, Marshal.ReadInt32(m.LParam) - left);
                int inset = IsZoomed(m.HWnd) ? border : Math.Min(border, LogicalToDeviceUnits(4));
                Marshal.WriteInt32(m.LParam, 4, top + inset);
                m.Result = 0;
                return;
            }
            if (m.Msg == WmNcHitTest && !IsZoomed(m.HWnd))
            {
                var point = PointToClient(new Point(unchecked((short)(long)m.LParam),
                    unchecked((short)((long)m.LParam >> 16))));
                if (point.Y < 0)
                {
                    int corner = LogicalToDeviceUnits(8);
                    m.Result = point.X < corner ? HitTopLeft :
                        point.X >= ClientSize.Width - corner ? HitTopRight : HitTop;
                    return;
                }
            }
        }
        base.WndProc(ref m);
    }
}
