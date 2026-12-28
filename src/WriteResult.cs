namespace Wtop;

/// <summary>一次本地写入尝试的结果状态（R3）。只有 Complete 表示“系统调用成功且实际字节数完整”。</summary>
public enum WriteStatus
{
    /// <summary>未开始：句柄无效/空数据，或写入闸门在执行前已拒绝（未调用系统写入）。</summary>
    NotStarted,
    /// <summary>本地完整写入：WriteFile 返回成功且写入字节数 == 请求字节数。</summary>
    Complete,
    /// <summary>短写：WriteFile 成功但只写了部分字节（可能为 0？不——0 字节且成功记为 Unknown）。</summary>
    ShortWrite,
    /// <summary>写失败：系统调用明确失败（带 Win32 类别/错误码）。</summary>
    Failed,
    /// <summary>被取消：闸门在执行前已取消/停止自动填充，未调用系统写入。</summary>
    Cancelled,
    /// <summary>结果未知：调用异常、成功但 0 字节、或无法取得准确反馈；不得当作本地写入成功。</summary>
    Unknown,
}

/// <summary>
/// 本地写入结果（R3）。它只说明“本地把字节交给句柄”的情况：Complete 也不代表远端收到、认证通过或进入目标。
/// </summary>
public readonly record struct WriteResult(WriteStatus Status, int BytesWritten, string? ErrorCategory = null, int? ErrorCode = null)
{
    public bool IsComplete => Status == WriteStatus.Complete;
    public static WriteResult NotStarted => new(WriteStatus.NotStarted, 0);
    public static WriteResult Cancelled => new(WriteStatus.Cancelled, 0);
    public static WriteResult Complete(int bytes) => new(WriteStatus.Complete, bytes);
    public static WriteResult Short(int bytes) => new(WriteStatus.ShortWrite, bytes);
    public static WriteResult FailedW(string category, int code) => new(WriteStatus.Failed, 0, category, code);
    public static WriteResult UnknownW(string? category = null, int? code = null) => new(WriteStatus.Unknown, 0, category, code);
}
