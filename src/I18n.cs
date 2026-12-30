using System.Text.Json;

namespace Wtop;

/// <summary>
/// 极简取词层：当前语言 → zh → key 原文。缺 key 不崩、不显示空白。
/// </summary>
public static class I18n
{
    public const string FallbackLang = "zh";
    public static readonly string[] SupportedLangs = { "zh", "en" };

    private static Dictionary<string, string> _current = new();
    private static Dictionary<string, string> _fallback = new();
    private static string _langCandidate = FallbackLang;

    public static string Lang => _langCandidate;

    public static Dictionary<string,string> WorkspaceLabels() => _fallback.Keys.Union(_current.Keys)
        .Where(key => key.StartsWith("ui.", StringComparison.Ordinal))
        .ToDictionary(key => key[3..], key => T(key));

    public static void Load(string? lang)
    {
        _langCandidate = SupportedLangs.Contains(lang) ? lang! : FallbackLang;
        _current = ReadDict(_langCandidate);
        _fallback = ReadDict(FallbackLang);
    }

    private static Dictionary<string, string> ReadDict(string lang)
    {
        foreach (var dir in CandidateDirs())
        {
            try
            {
                var path = Path.Combine(dir, "locale", lang + ".json");
                if (!File.Exists(path)) continue;
                var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                if (dict is { Count: > 0 }) return dict;
            }
            catch
            {
                // 坏文件跳过，继续找下一处。
            }
        }
        return new Dictionary<string, string>();
    }

    private static IEnumerable<string> CandidateDirs()
    {
        yield return AppContext.BaseDirectory;

        var explicitDir = Environment.GetEnvironmentVariable("WTOP_SOURCE_DIR");
        if (!string.IsNullOrWhiteSpace(explicitDir)) yield return explicitDir!;

        // 开发期从 bin/Debug/net10.0/win-x64 往上找源码根目录
        var dirInfo = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 5 && dirInfo?.Parent is not null; i++)
        {
            dirInfo = dirInfo.Parent;
            yield return dirInfo.FullName;
        }
    }

    public static string T(string key, params object[] args)
    {
        string? text = null;
        if (!_current.TryGetValue(key, out text))
        {
            _fallback.TryGetValue(key, out text);
        }
        text ??= key;
        return args.Length > 0 ? string.Format(text, args) : text;
    }
}
