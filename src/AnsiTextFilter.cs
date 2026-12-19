namespace Wtop;

/// <summary>
/// 流式终端控制序列过滤器（复审 P2-3：提示后的终端控制序列不该让“提示候选”失效）。
/// 按字符喂入、跨数据块保持解析状态，只把「可见字符」吐给上层（LoginFlow 的整行缓冲）。
///
/// 支持：
///   · CSI 序列：ESC [ 参数(0x30–0x3F)* 中间字节(0x20–0x2F)* 终止字节(0x40–0x7E)
///     —— 颜色/重置（\x1b[1;31m、\x1b[0m）、光标显示/隐藏（\x1b[?25h / \x1b[?25l）、清行（\x1b[K）等；
///   · OSC 序列：ESC ] … BEL(0x07) 或 ST(ESC \) —— 窗口标题（\x1b]0;title\x07）等；
///   · DCS/PM/APC：ESC P / ESC ^ / ESC _ … ST(ESC \) 结束；
///   · 两字节 ESC 序列：ESC + 0x40–0x7E（ESC =、ESC >、ESC M 等）；
///   · 字符集选择：ESC ( / ) / * / + 后跟 1 个字符（如 \x1b(B）；
///   · 换行 \n 原样吐出；\t 当空白吐出；\r、BEL 及其它 C0 控制字符、DEL 丢弃（不可见）。
///
/// 跨块：序列未结束时状态保留（HasPending=true）；调用方此时不确认“提示候选”（保守：不产生额外写入）。
/// 畸形/未知：序列里出现不该出现的字符 → 放弃该序列（丢掉缓冲），把该字符按普通可见字符重新处理。
/// 超长保护：CSI 参数 >64 字符、OSC 内容 >512 字符 → 放弃序列回到 Ground（不会无限吞输出）。
/// 局限：不模拟终端屏幕（不处理退格重绘、不解析宽字符），只做“哪些字节是可见文字”的过滤。
/// </summary>
internal sealed class AnsiTextFilter
{
    private enum St { Ground, Esc, Csi, Osc, OscEsc, Charset }

    private St _state = St.Ground;
    private int _seqLen;

    /// <summary>还有没吐完的控制序列（跨块保留中）→ 上层不应确认提示候选。</summary>
    public bool HasPending => _state != St.Ground;

    public string Feed(string text)
    {
        if (text.Length == 0) return "";
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text) Append(sb, c);
        return sb.ToString();
    }

    public void Reset() { _state = St.Ground; _seqLen = 0; }

    private void Append(System.Text.StringBuilder sb, char c)
    {
        switch (_state)
        {
            case St.Ground:
                if (c == '\x1b') { _state = St.Esc; _seqLen = 0; return; }
                AppendVisible(sb, c);
                return;

            case St.Esc:
                if (c == '[') { _state = St.Csi; _seqLen = 0; return; }
                if (c == ']') { _state = St.Osc; _seqLen = 0; return; }
                if (c is '(' or ')' or '*' or '+') { _state = St.Charset; _seqLen = 0; return; }
                if (c is 'P' or '^' or '_') { _state = St.Osc; _seqLen = 0; return; } // DCS/PM/APC（ST 结束）
                if (c >= 0x40 && c <= 0x7e) { _state = St.Ground; return; }          // 两字节 ESC 序列
                // 未知：放弃 ESC，把 c 当普通字符重新处理
                _state = St.Ground;
                AppendVisible(sb, c);
                return;

            case St.Charset:
                _state = St.Ground; // 吃掉这个字符（如 \x1b(B 里的 B）
                return;

            case St.Csi:
                if (c >= 0x20 && c <= 0x3f)
                {
                    if (++_seqLen > 64) _state = St.Ground;
                    return;
                }
                if (c >= 0x40 && c <= 0x7e) { _state = St.Ground; return; } // 终止字节
                // 畸形：放弃该序列，c 当普通字符
                _state = St.Ground;
                AppendVisible(sb, c);
                return;

            case St.Osc:
                if (c == '\x07') { _state = St.Ground; return; }   // BEL 结束
                if (c == '\x1b') { _state = St.OscEsc; return; }
                if (++_seqLen > 512) _state = St.Ground;            // 超长：放弃
                return;

            case St.OscEsc:
                if (c == '\\') { _state = St.Ground; return; }      // ST 结束
                _state = St.Osc;                                    // 不是 ST：回 OSC 继续
                if (c == '\x07') _state = St.Ground;
                else if (c == '\x1b') _state = St.OscEsc;
                return;
        }
    }

    private static void AppendVisible(System.Text.StringBuilder sb, char c)
    {
        if (c == '\n' || c == '\t') { sb.Append(c); return; }
        if (c < 0x20 || c == 0x7f) return; // 其它 C0 / DEL 不可见
        sb.Append(c);
    }
}
