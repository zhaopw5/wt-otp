using System.Runtime.InteropServices;

namespace Wtop;

/// <summary>
/// ConPTY 宿主选择。
///
/// 优先用随程序分发的 conpty.dll + OpenConsole.exe（和 Windows Terminal / node-pty 同款），
/// 找不到时才回退到系统 kernel32 的 CreatePseudoConsole。
///
/// 为什么要自带：部分机器的系统 conhost.exe 与 OS 版本不匹配，系统 ConPTY 创建的子进程
/// 会以 0xC0000142 (STATUS_DLL_INIT_FAILED) 退出；WT 与 node-pty 都靠自带 OpenConsole 绕开。
/// </summary>
internal static class Conpty
{
    [DllImport("conpty.dll", SetLastError = true)]
    private static extern int ConptyCreatePseudoConsole(Native.COORD size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("conpty.dll", SetLastError = true)]
    private static extern int ConptyResizePseudoConsole(IntPtr hPC, Native.COORD size);

    [DllImport("conpty.dll")]
    private static extern void ConptyClosePseudoConsole(IntPtr hPC);

    [DllImport("conpty.dll")]
    private static extern int ConptyReleasePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll")]
    private static extern int ReleasePseudoConsole(IntPtr hPC);

    // Drop the host's lifetime reference once the attached process owns its console.
    // Older hosts need an explicit close on child exit to unblock the output reader.
    public static bool TryRelease(IntPtr hPC)
    {
        try { return (UsingBundled ? ConptyReleasePseudoConsole(hPC) : ReleasePseudoConsole(hPC)) >= 0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    private static bool? _bundled;

    public static bool UsingBundled
    {
        get
        {
            _bundled ??= File.Exists(Path.Combine(AppContext.BaseDirectory, "conpty.dll"))
                         && File.Exists(Path.Combine(AppContext.BaseDirectory, "OpenConsole.exe"));
            return _bundled.Value;
        }
    }

    public static int Create(Native.COORD size, IntPtr hInput, IntPtr hOutput, out IntPtr hPC)
    {
        if (UsingBundled)
            return ConptyCreatePseudoConsole(size, hInput, hOutput, 0, out hPC);
        return Native.CreatePseudoConsole(size, hInput, hOutput, 0, out hPC);
    }

    public static void Resize(IntPtr hPC, Native.COORD size)
    {
        if (UsingBundled)
            ConptyResizePseudoConsole(hPC, size);
        else
            Native.ResizePseudoConsole(hPC, size);
    }

    public static void Close(IntPtr hPC)
    {
        if (UsingBundled)
            ConptyClosePseudoConsole(hPC);
        else
            Native.ClosePseudoConsole(hPC);
    }
}
