using System.Runtime.InteropServices;
using System.Text;

namespace Wtop;

/// <summary>
/// 把子进程（一般是 ssh）跑在 ConPTY 伪终端里，双向转发 I/O。
///
/// 为什么必须用伪终端：ssh 一旦发现自己的 stdin 不是终端，就会关掉
/// 交互式认证（keyboard-interactive），CERN 的 2FA 提示直接不会出现。
///
/// 转发之后我们能同时做两件事：
///   1. 原样把子进程输出写到自己的 stdout（也就是 Windows Terminal 看到的窗口）；
///   2. 在输出流里认出「Verification code:」并且往子进程 stdin 写 6 位数字。
/// </summary>
internal sealed class PtyRunner : IDisposable
{
    private IntPtr _hPC = IntPtr.Zero;
    private IntPtr _hInWrite = IntPtr.Zero;
    private IntPtr _hOutRead = IntPtr.Zero;
    private IntPtr _hProcess = IntPtr.Zero;
    private IntPtr _hThread = IntPtr.Zero;

    private IntPtr _consoleIn = IntPtr.Zero;
    private IntPtr _consoleOut = IntPtr.Zero;
    private uint _savedInMode;
    private uint _savedOutMode;
    private bool _hasConsoleIn;
    private bool _hasConsoleOut;
    private uint _savedInCP;

    private readonly object _inputLock = new();
    private readonly object _outputLock = new();
    private Native.ConsoleCtrlHandler? _ctrlHandler;

    private short _cols = 120;
    private short _rows = 30;

    private bool _disposed;

    /// <summary>当前活跃的代理（重连时旧场景的输入线程把按键交给它，避免吞键）。</summary>
    private static volatile PtyRunner? _active;

    /// <summary>子进程每产出一段输出就回调一次（在转发到 stdout 之前）。</summary>
    public Action<byte[], int>? OnOutput { get; set; }

    /// <summary>诊断日志，写 stderr，不影响终端画面。</summary>
    public Action<string>? OnLog { get; set; }

    /// <summary>子进程创建成功后回调（在启动输出/输入泵之前）。</summary>
    public Action? OnChildStarted { get; set; }

    /// <summary>R3 检测点回调：等待子进程结束的结果出来之后立即调用（waitOk, exitKnown, exitCode）。</summary>
    public Action<bool, bool, int>? OnChildExitedObserved { get; set; }
    /// <summary>R3 检测点回调：输出通道实际结束（eof | read-failed | closed）——在泵线程返回时调用。</summary>
    public Action<string>? OnOutputEnded { get; set; }
    /// <summary>R3 检测点回调：输入通道实际结束（eof | read-failed）。</summary>
    public Action<string>? OnInputEnded { get; set; }
    /// <summary>R3 检测点回调：两个泵 Join 的结果（joined=时限内确认结束；false=超时/未确认）。</summary>
    public Action<bool, bool>? OnPumpJoined { get; set; }

    /// <summary>本轮结束时的事实（诊断用）：两个泵是否在等待时限内结束、是否取到了退出码。</summary>
    public bool OutputPumpJoined { get; private set; }
    public bool InputPumpJoined { get; private set; }
    public bool ExitCodeKnown { get; private set; }

    /// <summary>本轮用户是否手动输入过（控制台读到字节并转给了子进程）。</summary>
    public bool UserInputSeen { get; private set; }

    /// <summary>等待子进程结束失败（WaitForSingleObject 非 WAIT_OBJECT_0/WAIT_TIMEOUT）→ 本地错误；此时退出码不可信。</summary>
    public bool WaitFailed { get; private set; }
    /// <summary>输出通道读失败（不是正常 EOF）→ 通道错误（本地）；此时不能声称“读到结束”。</summary>
    public bool OutputReadFailed { get; private set; }
    /// <summary>输入通道读失败（不是正常 EOF）。</summary>
    public bool InputReadFailed { get; private set; }
    /// <summary>正在 Dispose（关闭伪控制台）—— 此时输出泵的读失败是正常收尾，不是通道错误。</summary>
    private volatile bool _closing;
    /// <summary>Dispose 抛过异常（由调用方在 catch 里 MarkDisposeFailed 标记；不吞掉当成功）。</summary>
    public bool DisposeFailed { get; private set; }
    public string? DisposeError { get; private set; }

    public void MarkDisposeFailed(Exception ex)
    {
        DisposeFailed = true;
        DisposeError = Diag.ErrorSummary(ex);
    }

    public (int Columns, int Rows)? WorkspaceSize { get; init; }
    public bool Restartable { get; init; }
    public bool InputDrained { get; private set; }
    private volatile int _pendingSize;
    private volatile bool _pipeClosed;
    private AutoResetEvent? _workspaceChanged;

    private sealed class ChildExit : WaitHandle
    {
        public ChildExit(IntPtr process)
            => SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(process, ownsHandle: false);
    }

    public int Run(string commandLine, int pollMs = 200)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            throw new ArgumentException("empty command line");

        if (WorkspaceSize is { } dimensions)
        {
            _consoleIn = Native.GetStdHandle(Native.STD_INPUT_HANDLE);
            _consoleOut = Native.GetStdHandle(Native.STD_OUTPUT_HANDLE);
            _cols = (short)dimensions.Columns;
            _rows = (short)dimensions.Rows;
            _workspaceChanged = new AutoResetEvent(false);
        }
        else EnterRawMode();

        IntPtr hInRead = IntPtr.Zero;
        IntPtr hOutWrite = IntPtr.Zero;
        IntPtr attributeList = IntPtr.Zero;
        IntPtr attributeListSizePtr = IntPtr.Zero;
        IntPtr siPtr = IntPtr.Zero;

        try
        {
            var sa = new Native.SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<Native.SECURITY_ATTRIBUTES>(),
                bInheritHandle = 1,
                lpSecurityDescriptor = IntPtr.Zero,
            };

            if (!Native.CreatePipe(out hInRead, out _hInWrite, ref sa, 0))
                throw new InvalidOperationException(Native.LastError("CreatePipe(input)"));
            if (!Native.CreatePipe(out _hOutRead, out hOutWrite, ref sa, 0))
                throw new InvalidOperationException(Native.LastError("CreatePipe(output)"));

            // 这两个句柄只留给 ConPTY 用，别让子进程继承到我们自己的那头。
            if (!Native.SetHandleInformation(_hInWrite, Native.HANDLE_FLAG_INHERIT, 0))
                throw new InvalidOperationException(Native.LastError("SetHandleInformation(in)"));
            if (!Native.SetHandleInformation(_hOutRead, Native.HANDLE_FLAG_INHERIT, 0))
                throw new InvalidOperationException(Native.LastError("SetHandleInformation(out)"));

            var size = new Native.COORD(_cols, _rows);
            int hr = Conpty.Create(size, hInRead, hOutWrite, out _hPC);
            if (hr < 0)
                throw new InvalidOperationException($"CreatePseudoConsole failed (HRESULT 0x{hr:X8})");
            // ---- STARTUPINFOEX + PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE ----
            IntPtr listSize = IntPtr.Zero;
            Native.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref listSize);
            attributeListSizePtr = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(attributeListSizePtr, listSize);
            attributeList = Marshal.AllocHGlobal(listSize);
            if (!Native.InitializeProcThreadAttributeList(attributeList, 1, 0, ref listSize))
                throw new InvalidOperationException(Native.LastError("InitializeProcThreadAttributeList"));

            // 注意：lpValue 直接传 HPCON 值本身（不是 &hPC）。
            // UpdateProcThreadAttribute 会把 lpValue 指向的 cbSize 字节拷进属性表，
            // 传 &hPC 的话子进程拿到的就是「指针值」而不是句柄，conhost 挂不上，
            // 子进程会在 DLL 初始化阶段以 0xC0000142 退出。
            if (!Native.UpdateProcThreadAttribute(
                    attributeList,
                    0,
                    (IntPtr)Native.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    _hPC,
                    (IntPtr)IntPtr.Size,
                    IntPtr.Zero,
                    IntPtr.Zero))
                throw new InvalidOperationException(Native.LastError("UpdateProcThreadAttribute"));

            // Explicitly request fresh console handles, including when the parent has redirected pipes.
            // See Microsoft Terminal's ConptyConnection::_LaunchAttachedClient.
            var si = new Native.STARTUPINFOEX
            {
                lpAttributeList = attributeList,
            };
            si.StartupInfo.cb = Marshal.SizeOf<Native.STARTUPINFOEX>();
            si.StartupInfo.dwFlags = Native.STARTF_USESTDHANDLES;
            si.StartupInfo.hStdInput = IntPtr.Zero;
            si.StartupInfo.hStdOutput = IntPtr.Zero;
            si.StartupInfo.hStdError = IntPtr.Zero;
            siPtr = Marshal.AllocHGlobal(Marshal.SizeOf<Native.STARTUPINFOEX>());
            Marshal.StructureToPtr(si, siPtr, false);

            var cmd = new StringBuilder(commandLine);
            if (!Native.CreateProcessW(
                    null,
                    cmd,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    Native.EXTENDED_STARTUPINFO_PRESENT,
                    IntPtr.Zero,
                    null,
                    siPtr,
                    out var pi))
                throw new InvalidOperationException(Native.LastError("CreateProcessW"));

            _hProcess = pi.hProcess;
            _hThread = pi.hThread;

            // ConPTY 已经拿到了它那一端，父进程这边可以关掉。
            Native.CloseHandle(hInRead);
            hInRead = IntPtr.Zero;
            Native.CloseHandle(hOutWrite);
            hOutWrite = IntPtr.Zero;

            bool released = WorkspaceSize.HasValue && Conpty.TryRelease(_hPC);
            _active = this;
            OnChildStarted?.Invoke();

            var outThread = new Thread(OutputPump) { IsBackground = true, Name = "wtop-out" };
            var inThread = new Thread(WorkspaceSize.HasValue ? WorkspaceInputPump : InputPump) { IsBackground = true, Name = "wtop-in" };
            outThread.Start();
            inThread.Start();

            uint waitResult = WaitForChild(pollMs);
            // WAIT_OBJECT_0(0) 才是“子进程已退出”；WAIT_FAILED(0xFFFFFFFF) 或其它值 → 等待失败（本地错误，不按退出码处理）。
            WaitFailed = waitResult != 0;
            uint exitCodeOut = 0;
            if (!WaitFailed) ExitCodeKnown = Native.GetExitCodeProcess(_hProcess, out exitCodeOut);
            // R3：在检测点立即回调（由调用方按会话单调时钟记下时间）；退出码只在等待结果和查询都成功后读。
            try { OnChildExitedObserved?.Invoke(!WaitFailed, ExitCodeKnown, ExitCodeKnown ? (int)exitCodeOut : 0); } catch { }

            // 子进程退了，给输出泵一点时间把最后的画面刷出去。
            if (WorkspaceSize.HasValue)
            {
                _closing = true;
                // Drain old keystrokes up to a boundary before reusing the input pipe.
                try { Console.Error.WriteLine(Restartable ? WorkspaceProtocol.Pause : WorkspaceProtocol.InputClosed); }
                catch (IOException) { }
                // The output thread must still be draining during close, including the final frame.
                if (!released && !WaitFailed) CloseConsole();
            }
            OutputPumpJoined = outThread.Join(1500);
            InputPumpJoined = inThread.Join(500);
            try { OnPumpJoined?.Invoke(OutputPumpJoined, InputPumpJoined); } catch { }

            return ExitCodeKnown ? (int)exitCodeOut : 0;   // 退出码未知时调用方必须看 ExitCodeKnown，不能把 0 当正常退出
        }
        finally
        {
            if (hInRead != IntPtr.Zero) Native.CloseHandle(hInRead);
            if (hOutWrite != IntPtr.Zero) Native.CloseHandle(hOutWrite);
            if (siPtr != IntPtr.Zero) Marshal.FreeHGlobal(siPtr);
            if (attributeList != IntPtr.Zero) Native.DeleteProcThreadAttributeList(attributeList);
            if (attributeList != IntPtr.Zero) Marshal.FreeHGlobal(attributeList);
            if (attributeListSizePtr != IntPtr.Zero) Marshal.FreeHGlobal(attributeListSizePtr);

            if (!WorkspaceSize.HasValue) RestoreConsoleMode();
        }
    }

    /// <summary>
    /// 往子进程 stdin 写数据（自动填验证码就走这里）。R3：返回明确结果 —— 只有 WriteFile 成功且
    /// 实际写入字节数完整才是 Complete；短写/失败/未知都如实返回，由调用方记录，不能记成 delivered。
    /// </summary>
    public WriteResult WriteInput(byte[] data)
    {
        lock (_inputLock)
        {
            if (_hInWrite == IntPtr.Zero || data.Length == 0) return WriteResult.NotStarted;
            try
            {
                bool ok = Native.WriteFile(_hInWrite, data, data.Length, out int written, IntPtr.Zero);
                if (ok)
                {
                    if (written == data.Length) return WriteResult.Complete(written);
                    if (written > 0) return WriteResult.Short(written);
                    return WriteResult.UnknownW("win32", 0);   // 成功但 0 字节：无法确认，记未知
                }
                int err = Marshal.GetLastWin32Error();
                if (err == 0) return WriteResult.UnknownW("win32", 0);
                return WriteResult.FailedW("win32", err);
            }
            catch (Exception ex)
            {
                return WriteResult.UnknownW(Diag.ErrorCategoryOf(ex), Diag.ErrorCodeOf(ex));
            }
        }
    }

    private int _outEndSignaled;
    private int _inEndSignaled;

    private void SignalOutputEnded(string status)
    {
        if (Interlocked.Exchange(ref _outEndSignaled, 1) != 0) return;
        try { OnOutputEnded?.Invoke(status); } catch { }
    }

    private void SignalInputEnded(string status)
    {
        if (Interlocked.Exchange(ref _inEndSignaled, 1) != 0) return;
        try { OnInputEnded?.Invoke(status); } catch { }
    }

    private void OutputPump()
    {
        var buffer = new byte[8192];
        while (true)
        {
            bool ok = Native.ReadFile(_hOutRead, buffer, buffer.Length, out int read, IntPtr.Zero);
            if (!ok)
            {
                // 管道写端关闭时 ReadFile 会返回 FALSE + ERROR_BROKEN_PIPE(109)（或 ERROR_HANDLE_EOF=38）—— 这是正常 EOF；
                // 其它错误才是“读失败 → 通道错误”。
                if (_closing) { SignalOutputEnded("closed"); return; }   // 关闭伪控制台导致的读结束：正常收尾，不是通道错误
                int err = Marshal.GetLastWin32Error();
                if (err == 109 || err == 38) { SignalOutputEnded("eof"); return; }
                OutputReadFailed = true;
                SignalOutputEnded("read-failed");
                return;
            }
            if (read <= 0)
            {
                SignalOutputEnded("eof");
                return;
            }


            try
            {
                OnOutput?.Invoke(buffer, read);
            }
            catch (Exception ex)
            {
                OnLog?.Invoke("output handler failed: " + Diag.ErrorSummary(ex));
            }

            WriteToStdout(buffer, read);
        }
    }

    private uint WaitForChild(int pollMs)
    {
        if (_workspaceChanged == null)
        {
            uint result;
            while ((result = Native.WaitForSingleObject(_hProcess, (uint)pollMs)) == Native.WAIT_TIMEOUT)
                SyncResize();
            return result;
        }
        using var child = new ChildExit(_hProcess);
        WaitHandle[] signals = [child, _workspaceChanged];
        int retry = 0;
        while (true)
        {
            int signaled = WaitHandle.WaitAny(signals, retry == 0 ? Timeout.Infinite : 120);
            if (signaled == 0) return 0;
            if (_pipeClosed)
            {
                Native.TerminateProcess(_hProcess, 130);
                return Native.WaitForSingleObject(_hProcess, 1000);
            }
            if (signaled == 1) retry = 0;
            if (SyncResize()) retry = 0;
            else if (++retry > 2)
            {
                Log.Warn("wtop", "console resize failed after two retries");
                retry = 0;
            }
        }
    }

    private void WakeWorkspace()
    {
        try { _workspaceChanged?.Set(); }
        catch (ObjectDisposedException) { }
    }

    private void WorkspaceInputPump()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            while (Restartable || !_closing)
            {
                var frame = WorkspaceProtocol.Read(input, Restartable);
                if (frame is (null, 0, 0))
                {
                    InputDrained = _closing;
                    break;
                }
                if (_closing && Restartable) continue;
                if (_closing) break;
                if (frame.Data is null)
                {
                    _pendingSize = frame.Columns << 16 | frame.Rows;
                    WakeWorkspace();
                    continue;
                }
                UserInputSeen = true;
                if (!WriteInput(frame.Data).IsComplete) { InputReadFailed = true; break; }
            }
        }
        catch (EndOfStreamException) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException)
        {
            InputReadFailed = !_closing;
        }
        finally
        {
            _pipeClosed = true;
            WakeWorkspace();
            SignalInputEnded(InputReadFailed ? "read-failed" : "eof");
        }
    }

    private void InputPump()
    {
        var buffer = new byte[4096];
        while (true)
        {
            bool inOk = Native.ReadFile(_consoleIn, buffer, buffer.Length, out int read, IntPtr.Zero);
            if (!inOk) { InputReadFailed = true; SignalInputEnded("read-failed"); return; }
            if (read <= 0)
            {
                // 输入结束。故意不关闭 _hInWrite：
                //   · 真实使用时 stdin 是控制台，永远不会 EOF，这条分支基本走不到；
                //   · 但 stdin 被重定向（脚本、管道）时会立刻 EOF，如果这里关掉句柄，
                //     验证码注入就会和关闭动作抢跑，导致码写不进去。
                // 子进程该退出时自然退出，由主线程回收。
                SignalInputEnded("eof");
                return;
            }


            lock (_inputLock)
            {
                if (_hInWrite == IntPtr.Zero)
                {
                    // 本场已结束、新一轮代理正在接手：把这次读到的按键交给当前活跃的那场，
                    // 避免自动重连瞬间的按键被旧线程吞掉。
                    var active = _active;
                    if (active is not null && !ReferenceEquals(active, this))
                    {
                        active.WriteInput(buffer.AsSpan(0, read).ToArray());
                    }
                    SignalInputEnded("eof");
                    return;
                }
                _ = Native.WriteFile(_hInWrite, buffer, read, out _, IntPtr.Zero);
                UserInputSeen = true;
            }
        }
    }

    private void WriteToStdout(byte[] buffer, int count)
    {
        lock (_outputLock)
        {
            int offset = 0;
            while (offset < count)
            {
                bool ok;
                int written;
                if (offset == 0)
                {
                    ok = Native.WriteFile(_consoleOut, buffer, count, out written, IntPtr.Zero);
                }
                else
                {
                    var rest = new byte[count - offset];
                    Array.Copy(buffer, offset, rest, 0, rest.Length);
                    ok = Native.WriteFile(_consoleOut, rest, rest.Length, out written, IntPtr.Zero);
                }

                if (!ok || written <= 0)
                {
                    if (WorkspaceSize.HasValue) { _pipeClosed = true; WakeWorkspace(); }
                    return;
                }
                offset += written;
            }
        }
    }

    private (short cols, short rows) QueryConsoleSize()
    {
        int request = _pendingSize;
        if (WorkspaceSize.HasValue && request != 0)
            return ((short)(request >> 16),(short)(request & 0xffff));
        if (_hasConsoleOut && Native.GetConsoleScreenBufferInfo(_consoleOut, out var info))
        {
            short c = (short)(info.srWindow.Right - info.srWindow.Left + 1);
            short r = (short)(info.srWindow.Bottom - info.srWindow.Top + 1);
            if (c > 0 && r > 0) return (c, r);
        }
        return (_cols, _rows);
    }

    private bool SyncResize()
    {
        if (_hPC == IntPtr.Zero) return true;
        var (c, r) = QueryConsoleSize();
        if (c == _cols && r == _rows) return true;
        if (!Conpty.Resize(_hPC, new Native.COORD(c, r))) return false;
        _cols = c;
        _rows = r;
        return true;
    }

    private void EnterRawMode()
    {
        _consoleIn = Native.GetStdHandle(Native.STD_INPUT_HANDLE);
        _consoleOut = Native.GetStdHandle(Native.STD_OUTPUT_HANDLE);

        _hasConsoleIn = Native.GetConsoleMode(_consoleIn, out _savedInMode);
        if (_hasConsoleIn)
        {
            // 关掉行缓冲、回显和 Ctrl+C 的信号语义：
            // 我们要拿到裸字节自己转发，包括 ^C。
            // 注意必须同时关掉 MOUSE/WINDOW 输入：
            // 开着的话 Windows Terminal 会把鼠标移动翻译成 SGR 鼠标序列（11–12 字节），
            // 经 ReadFile 源源不断读到，全部被转发进 ssh，会把输入流淹掉。
            uint mode = (_savedInMode | Native.ENABLE_EXTENDED_FLAGS)
                        & ~(Native.ENABLE_LINE_INPUT
                            | Native.ENABLE_ECHO_INPUT
                            | Native.ENABLE_PROCESSED_INPUT
                            | Native.ENABLE_QUICK_EDIT_MODE
                            | Native.ENABLE_MOUSE_INPUT
                            | Native.ENABLE_WINDOW_INPUT);
            mode |= Native.ENABLE_VIRTUAL_TERMINAL_INPUT;
            Native.SetConsoleMode(_consoleIn, mode);
        }

        _hasConsoleOut = Native.GetConsoleMode(_consoleOut, out _savedOutMode);
        if (_hasConsoleOut)
        {
            Native.SetConsoleMode(_consoleOut, _savedOutMode | Native.ENABLE_VIRTUAL_TERMINAL_PROCESSING);
        }

        Native.SetConsoleOutputCP(65001);
        (_cols, _rows) = QueryConsoleSize();

        // 输入代码页也必须是 UTF-8：ReadFile 读控制台输入时，conhost 会把 UTF-16 字符
        // 按"控制台输入代码页"转成字节（inputBuffer.cpp 的 Consume）。中文 Windows 默认是
        // 936(GBK)，不设成 65001 的话，打进去的中文会变成 GBK 字节，而 ConPTY/ssh/远端都按
        // UTF-8 解释，于是中文乱码（英文 ASCII 两种编码相同，所以英文正常）。
        _savedInCP = Native.GetConsoleCP();
        Native.SetConsoleCP(65001);

        _ctrlHandler = _ => true; // Ctrl+C 交给我们转发，不要让本进程退出
        Native.SetConsoleCtrlHandler(_ctrlHandler, true);
    }

    private void RestoreConsoleMode()
    {
        try
        {
            if (_hasConsoleIn) Native.SetConsoleMode(_consoleIn, _savedInMode);
            if (_hasConsoleOut) Native.SetConsoleMode(_consoleOut, _savedOutMode);
            if (_savedInCP != 0) Native.SetConsoleCP(_savedInCP);
            if (_ctrlHandler is not null) Native.SetConsoleCtrlHandler(_ctrlHandler, false);
        }
        catch
        {
            // 退出路径上不强求成功。
        }
    }

    private void CloseConsole()
    {
        var console = Interlocked.Exchange(ref _hPC, IntPtr.Zero);
        if (console != IntPtr.Zero) Conpty.Close(console);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _closing = true;
        if (ReferenceEquals(_active, this)) _active = null;
        _workspaceChanged?.Dispose();

        CloseConsole();
        if (_hInWrite != IntPtr.Zero) { Native.CloseHandle(_hInWrite); _hInWrite = IntPtr.Zero; }
        if (_hOutRead != IntPtr.Zero) { Native.CloseHandle(_hOutRead); _hOutRead = IntPtr.Zero; }
        if (_hThread != IntPtr.Zero) { Native.CloseHandle(_hThread); _hThread = IntPtr.Zero; }
        if (_hProcess != IntPtr.Zero) { Native.CloseHandle(_hProcess); _hProcess = IntPtr.Zero; }
    }
}
