using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wtop;

/// <summary>一个已建档的 TOTP 条目。</summary>
public sealed class Profile
{
    public string Name { get; set; } = "";
    public string Uri { get; set; } = "";
    public string Issuer { get; set; } = "";
    public string Account { get; set; } = "";
    public string Secret { get; set; } = "";
    public string Algorithm { get; set; } = Totp.DefaultAlgorithm;
    public int Digits { get; set; } = Totp.DefaultDigits;
    public int Period { get; set; } = Totp.DefaultPeriod;

    /// <summary>完整命令行，例如 "ssh lxplus"。为空则用 Host/User 拼。</summary>
    public string? Command { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DesktopKeepAlive { get; set; }

    // Older profiles often have AutoReconnect=true despite manual-only behavior.
    // Desktop recovery needs separate, explicit consent.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DesktopReconnect { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DesktopTmuxSession { get; set; }

    /// <summary>
    /// 登录密码。为空表示不禁用自动填密码，仍由用户自己敲。
    /// 和种子一起存在 DPAPI 加密的档案文件里。
    /// </summary>
    public string? Password { get; set; }

    public string? Host { get; set; }
    public string? User { get; set; }

    /// <summary>覆盖默认的验证码提示匹配词（纯字符串匹配，大小写不敏感）。</summary>
    public List<string> Patterns { get; set; } = new();

    /// <summary>覆盖默认的密码提示匹配词。为空则用内置默认。</summary>
    public List<string> PasswordPatterns { get; set; } = new();

    /// <summary>SSH 因连接丢失退出时是否自动重连（需要这场连接已经登录过）。</summary>
    public bool AutoReconnect { get; set; } = true;

    /// <summary>实验：lxplus 多节点择优 / 重连换节点（见 NodePicker；仅 ssh 命令生效）。</summary>
    public bool NodeOptimize { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public bool HasAuthenticator => !string.IsNullOrWhiteSpace(Secret);

    [JsonIgnore]
    public byte[] Key => HasAuthenticator ? Totp.Base32Decode(Secret)
        : throw new InvalidOperationException(I18n.T("error.noAuthenticator"));

    public string BuildDefaultCommand()
    {
        if (!string.IsNullOrWhiteSpace(Command)) return Command!.Trim();
        if (string.IsNullOrWhiteSpace(Host)) return "";
        var target = string.IsNullOrWhiteSpace(User) ? Host! : $"{User}@{Host}";
        return $"ssh {target}";
    }
}

public static class ProfileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly Lazy<string> _defaultHome = new(ResolveDefaultHome);

    public static string HomeDir
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("WTOP_HOME");
            if (!string.IsNullOrWhiteSpace(custom)) return custom!;
            return _defaultHome.Value;
        }
    }

    /// <summary>
    /// 默认数据目录：程序自己的 data\（与 exe 同级）。
    /// 这样 CLI / 管理器 / 插件宿主读写的都是同一处，而且不依赖 AppData 的写入权限
    ///（实测本机 管理器 写 %LOCALAPPDATA%\wt-otp 会被拒绝，写程序目录没问题）。
    /// 第一次运行时如果新目录还没有档案，会把旧数据目录 %LOCALAPPDATA%\wt-otp 里的档案复制过来（不删旧数据）。
    /// </summary>
    private static string ResolveDefaultHome()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "data");
        try
        {
            var legacy = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "wt-otp",
                "profiles");
            MigrateLegacyOnce(dir, legacy);
        }
        catch
        {
            // 迁移失败不影响：继续用新目录（空档案列表）。
        }
        return dir;
    }

    private const string MigrationMarkerName = ".migration-v1";

    /// <summary>
    /// 旧数据目录（%LOCALAPPDATA%\wt-otp）→ app\data 的一次性迁移。
    /// 用独立标记文件 data\.migration-v1 判断“是否已经处理过”，而不是看 data 目录在不在 ——
    /// 部署脚本 / 启动器会提前创建 data（logs、backups），按目录存在与否判断会跳过正常升级路径的迁移。
    /// 还没标记时，把旧目录里**新目录还没有的** *.bin 逐个复制过来（已存在的跳过、不覆盖）；全部成功后写标记，
    /// 之后不再回头读旧目录（防止旧种子复活）。中途失败会抛异常且**不写标记** → 下次启动按缺失项**续传**剩下的。
    /// 返回是否真的复制了档案。
    /// </summary>
    internal static bool MigrateLegacyOnce(string dir, string legacyProfilesDir)
    {
        Directory.CreateDirectory(dir);
        var marker = Path.Combine(dir, MigrationMarkerName);
        if (File.Exists(marker)) return false;

        int copied = 0;
        var newProfiles = Path.Combine(dir, "profiles");
        if (Directory.Exists(legacyProfilesDir))
        {
            var legacyFiles = Directory.EnumerateFiles(legacyProfilesDir, "*.bin").ToList();
            foreach (var f in legacyFiles)
            {
                var dst = Path.Combine(newProfiles, Path.GetFileName(f));
                // 已存在就跳过（不覆盖已有档案）——这样“第一个复制成功、第二个失败”后下次启动会**续传剩下的**；
                // 复制失败会抛异常 → 不写完成标记 → 下次启动继续重试（不会被“目录里已有档案”卡住）。
                if (File.Exists(dst)) continue;
                Directory.CreateDirectory(newProfiles);
                File.Copy(f, dst, overwrite: false);
                copied++;
            }
        }
        // 只有全部复制成功才会走到这里：写独立标记，之后不再回头读旧目录（防旧种子复活）。
        try { File.WriteAllText(marker, "wtop data dir migration v1 handled at " + DateTime.Now.ToString("o") + Environment.NewLine); }
        catch { /* 标记写不了不影响本次使用 */ }
        return copied > 0;
    }

    public static string ProfilesDir => Path.Combine(HomeDir, "profiles");

    public static string ConfigPath => Path.Combine(HomeDir, "config.json");

    public static bool IsValidName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64) return false;
        foreach (var c in name)
        {
            if (!char.IsLetterOrDigit(c) && c != '-' && c != '_') return false;
        }
        return true;
    }

    private static string PathFor(string name) => Path.Combine(ProfilesDir, name + ".bin");

    public static bool Exists(string name) => File.Exists(PathFor(name));

    /// <summary>
    /// 档案快照：同一份密文字节算出的版本（SHA-256，内存里的临时 conservative revision；08 再换正式 revision）+ 解码后的档案。
    /// 版本与档案必须来自同一次读取 —— 不允许“先读版本、再读档案”两次分开读（会混用旧命令与新凭据）。
    /// </summary>
    public sealed class ProfileSnapshot
    {
        public required Profile Profile { get; init; }
        public required string Version { get; init; }
    }

    public enum SnapshotError { None, NotFound, Unreadable, DecryptFailed, NameMismatch, Invalid, EmptyCopy }

    /// <summary>单次读取快照：读取一次文件字节 → 对同一份字节算版本 → 解密 → 校验载荷标识 → 返回。失败明确返回错误，不产生空版本。</summary>
    public static bool TryReadSnapshot(string name, out ProfileSnapshot? snapshot, out SnapshotError error)
    {
        snapshot = null;
        try
        {
            var path = PathFor(name);
            byte[] sealedBytes;
            try { sealedBytes = File.ReadAllBytes(path); }
            catch (FileNotFoundException) { error = SnapshotError.NotFound; return false; }
            catch (DirectoryNotFoundException) { error = SnapshotError.NotFound; return false; }
            catch { error = SnapshotError.Unreadable; return false; }

            if (!sealedBytes.AsSpan().ContainsAnyExcept((byte)0)) { error = SnapshotError.EmptyCopy; return false; }
            string version = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sealedBytes));
            byte[] json;
            try { json = Dpapi.Unprotect(sealedBytes); }
            catch { error = SnapshotError.DecryptFailed; return false; }

            Profile? profile;
            try
            {
                profile = JsonSerializer.Deserialize<Profile>(json, JsonOptions);
            }
            catch { error = SnapshotError.Invalid; return false; }
            finally { Array.Clear(json); }

            if (profile is null) { error = SnapshotError.Invalid; return false; }
            if (!string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase)) { error = SnapshotError.NameMismatch; return false; }
            snapshot = new ProfileSnapshot { Profile = profile, Version = version };
            error = SnapshotError.None;
            return true;
        }
        catch
        {
            error = SnapshotError.Invalid;
            return false;
        }
    }

    public static void Save(Profile profile)
    {
        Directory.CreateDirectory(ProfilesDir);
        var json = JsonSerializer.SerializeToUtf8Bytes(profile, JsonOptions);
        var sealedBytes = Dpapi.Protect(json);
        Array.Clear(json);
        try
        {
            ReplaceFile(PathFor(profile.Name), sealedBytes);
        }
        finally
        {
            Array.Clear(sealedBytes);
        }
    }

    /// <summary>
    /// 原子替换：写唯一临时文件（写完 flush 到盘）→ 改名覆盖目标。
    /// 任何一步失败都保留原档案 —— 绝不“退回直接覆盖写目标文件”：磁盘满 / IO 故障时直接写会先把
    /// 原文件截断，随后失败就把原来完好的档案弄丢了（审查 P1-4）。权限问题会原样抛出，由界面弹窗报错。
    /// </summary>
    internal static void ReplaceFile(string target, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(target) ?? ".";
        var tmp = Path.Combine(dir,
            Path.GetFileName(target) + "." + Environment.ProcessId + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, target, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清理失败不掩盖原异常 */ }
            throw;
        }
    }

    public static Profile Load(string name)
    {
        var path = PathFor(name);
        if (!File.Exists(path))
            throw new FileNotFoundException($"profile '{name}' not found");

        return Decrypt(File.ReadAllBytes(path));
    }

    public enum ImportStatus
    {
        Imported, Recovered, AlreadyHere, Conflict, InvalidFile, EmptyCopy,
        CannotRead, CannotDecrypt, NameMismatch, CannotWrite, VerificationFailed, Unexpected
    }

    public static string Import(string path)
    {
        var status = TryImport(path);
        if (status is ImportStatus.Imported or ImportStatus.Recovered)
            return Path.GetFileNameWithoutExtension(path);
        if (status is ImportStatus.InvalidFile or ImportStatus.EmptyCopy or ImportStatus.NameMismatch)
            throw new InvalidDataException($"Invalid profile file ({status})");
        throw new IOException($"Profile not imported ({status})");
    }

    private static byte[] ReadImportFile(string path)
    {
        using var stream = File.OpenRead(path);
        long length = stream.Length;
        if (length > 1_048_576) throw new InvalidDataException("Profile file too large");
        var bytes = new byte[length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public static ImportStatus TryImport(string path, int? operation = null, int? item = null)
    {
        void Trace(string stage, string? reason = null, long? bytes = null, Exception? error = null)
        {
            if (operation.HasValue) SupportReport.Note("import", stage, reason, operation, item,
                bytes: bytes, error: error);
        }

        string name = Path.GetFileNameWithoutExtension(path);
        if (!IsValidName(name) || !Path.GetExtension(path).Equals(".bin", StringComparison.OrdinalIgnoreCase))
        {
            Trace("validate", "filename");
            return ImportStatus.InvalidFile;
        }

        byte[] bytes;
        try { bytes = ReadImportFile(path); }
        catch (InvalidDataException ex) { Trace("read", "oversize", error: ex); return ImportStatus.InvalidFile; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Trace("read", "failed", error: ex); return ImportStatus.CannotRead; }
        Trace("read", bytes: bytes.Length);
        if (!bytes.AsSpan().ContainsAnyExcept((byte)0)) return ImportStatus.EmptyCopy;

        // Unprotect clears its input. Validate a copy and publish only the original ciphertext.
        Profile profile;
        try { profile = Decrypt(bytes.ToArray()); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { Trace("decrypt", "failed", error: ex); return ImportStatus.CannotDecrypt; }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        { Trace("validate", "invalid", error: ex); return ImportStatus.InvalidFile; }
        if (!string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase))
            return ImportStatus.NameMismatch;
        Trace("validate", "match");

        try
        {
            var status = PublishImport(name, bytes);
            Trace("write", status.ToString());
            if (status == ImportStatus.Conflict) return status;
            var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            bool verified = TryReadSnapshot(name, out var snapshot, out var failure) && snapshot!.Version == expected;
            Trace("verify", verified ? "passed" : failure == SnapshotError.None ? "changed" : failure.ToString());
            return verified ? status : ImportStatus.VerificationFailed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Trace("write", "failed", error: ex); return ImportStatus.CannotWrite; }
    }

    internal static ImportStatus PublishImport(string name, byte[] bytes)
    {
        if (!IsValidName(name) || !bytes.AsSpan().ContainsAnyExcept((byte)0))
            throw new InvalidDataException("Invalid import data");
        Directory.CreateDirectory(ProfilesDir);
        var target = PathFor(name);
        var temp = Path.Combine(ProfilesDir, Guid.NewGuid().ToString("N") + ".tmp");
        bool repair = File.Exists(target);
        if (repair)
        {
            byte[] existing;
            try { existing = ReadImportFile(target); }
            catch (InvalidDataException) { return ImportStatus.Conflict; }
            if (bytes.AsSpan().SequenceEqual(existing)) return ImportStatus.AlreadyHere;
            // Older imports left a nonempty file filled entirely with zeros.
            if (!IsDamagedCopy(existing)) return ImportStatus.Conflict;
        }

        string? restoreOnFailure = null;
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            if (repair)
            {
                var saved = target + "." + Guid.NewGuid().ToString("N") + ".bak";
                File.Move(target, saved, overwrite: false);
                restoreOnFailure = saved;
                // Recheck the file actually moved in case another writer changed it.
                if (!IsDamagedCopy(ReadImportFile(saved))) return ImportStatus.Conflict;
            }
            File.Move(temp, target, overwrite: false);
            restoreOnFailure = null;
            return repair ? ImportStatus.Recovered : ImportStatus.Imported;
        }
        finally
        {
            try
            {
                if (restoreOnFailure != null && !File.Exists(target))
                    File.Move(restoreOnFailure, target, overwrite: false);
            }
            finally { File.Delete(temp); }
        }

        static bool IsDamagedCopy(byte[] content) =>
            content.Length > 0 && !content.AsSpan().ContainsAnyExcept((byte)0);
    }

    private static Profile Decrypt(byte[] sealedBytes)
    {
        var json = Dpapi.Unprotect(sealedBytes);
        try
        {
            var profile = JsonSerializer.Deserialize<Profile>(json, JsonOptions)
                          ?? throw new InvalidDataException("profile payload is empty");
            return profile;
        }
        finally
        {
            Array.Clear(json);
        }
    }

    public static IReadOnlyList<Profile> LoadAll()
    {
        if (!Directory.Exists(ProfilesDir)) return Array.Empty<Profile>();
        var list = new List<Profile>();
        foreach (var file in Directory.EnumerateFiles(ProfilesDir, "*.bin").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var name = Path.GetFileNameWithoutExtension(file);
                list.Add(Load(name));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[warn] profile read failed: {Diag.ErrorSummary(ex)}");
            }
        }
        return list;
    }

    public static bool Delete(string name)
    {
        var path = PathFor(name);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }
}

public sealed class AppConfig
{
    public string Lang { get; set; } = I18n.FallbackLang;
    public string Theme { get; set; } = "default";
    public int FontSize { get; set; } = 15;
    public string CursorStyle { get; set; } = "bar";
    public bool CursorBlink { get; set; } = true;

    internal bool KnownTheme => Theme is "default" or "dark-plus" or "light-plus" or "one-dark" or "dracula" or "solarized-dark";
    internal bool KnownCursor => CursorStyle is "bar" or "block" or "underline";
    internal bool ValidSize => FontSize is >= 10 and <= 32;
}

public static class ConfigStore
{
    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ProfileStore.ConfigPath))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ProfileStore.ConfigPath, Encoding.UTF8));
                if (cfg is not null)
                {
                    var defaults = new AppConfig();
                    if (!I18n.SupportedLangs.Contains(cfg.Lang)) cfg.Lang = defaults.Lang;
                    if (!cfg.KnownTheme) cfg.Theme = defaults.Theme;
                    if (!cfg.ValidSize) cfg.FontSize = defaults.FontSize;
                    if (!cfg.KnownCursor) cfg.CursorStyle = defaults.CursorStyle;
                    return cfg;
                }
            }
        }
        catch
        {
            // Missing or damaged preferences must never prevent startup.
        }
        return new AppConfig();
    }

    public static void Save(AppConfig cfg)
    {
        if (!I18n.SupportedLangs.Contains(cfg.Lang) || !cfg.KnownTheme || !cfg.ValidSize || !cfg.KnownCursor)
            throw new ArgumentException("Unsupported workspace preference.");
        Directory.CreateDirectory(ProfileStore.HomeDir);
        ProfileStore.ReplaceFile(ProfileStore.ConfigPath,
            JsonSerializer.SerializeToUtf8Bytes(cfg, new JsonSerializerOptions { WriteIndented = true }));
    }
}
