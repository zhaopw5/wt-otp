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

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [JsonIgnore]
    public byte[] Key => Totp.Base32Decode(Secret);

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

    public static string HomeDir
    {
        get
        {
            var custom = Environment.GetEnvironmentVariable("WTOP_HOME");
            if (!string.IsNullOrWhiteSpace(custom)) return custom!;
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "wt-otp");
        }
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

    public static void Save(Profile profile)
    {
        Directory.CreateDirectory(ProfilesDir);
        var json = JsonSerializer.SerializeToUtf8Bytes(profile, JsonOptions);
        var sealedBytes = Dpapi.Protect(json);
        Array.Clear(json);

        var target = PathFor(profile.Name);
        var tmp = target + ".tmp";
        File.WriteAllBytes(tmp, sealedBytes);
        Array.Clear(sealedBytes);
        File.Move(tmp, target, overwrite: true);
    }

    public static Profile Load(string name)
    {
        var path = PathFor(name);
        if (!File.Exists(path))
            throw new FileNotFoundException($"profile '{name}' not found");

        var sealedBytes = File.ReadAllBytes(path);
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
                Console.Error.WriteLine($"[warn] {Path.GetFileName(file)}: {ex.Message}");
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
                if (cfg is not null && !string.IsNullOrWhiteSpace(cfg.Lang)) return cfg;
            }
        }
        catch
        {
            // 配置坏了不该让整个工具起不来，回退默认。
        }
        return new AppConfig();
    }

    public static void Save(AppConfig cfg)
    {
        Directory.CreateDirectory(ProfileStore.HomeDir);
        File.WriteAllText(ProfileStore.ConfigPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
    }
}
