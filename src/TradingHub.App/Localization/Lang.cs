using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;

namespace TradingHub.App.Localization;

public static class Lang
{
    public const string Spanish = "es", English = "en", Chinese = "zh-CN";

    public static IReadOnlyList<(string Code, string Name)> Available { get; } = new[]
    {
        (Spanish, "Español"),
        (English, "English"),
        (Chinese, "中文（简体）"),
    };

    public static string Current { get; private set; } = Spanish;

    private static readonly Dictionary<string, string> Exact = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> Upper = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, List<Template>> ByStart = new(StringComparer.Ordinal);
    private static readonly List<Template> Loose = new();
    private static Dictionary<string, string?> CacheHot = new(StringComparer.Ordinal);
    private static Dictionary<string, string?> CacheCold = new(StringComparer.Ordinal);
    private const int MaxCacheGenerationSize = 8_192;
    private static readonly object Gate = new();
    private const int Key = 3;

    private sealed class Template
    {
        public required string RawKey { get; init; }
        public required string Output { get; init; }
        public required int Literal { get; init; }
        private Regex? _pattern;
        private HashSet<string>? _suffixes;
        private bool _compiled;

        public bool TryMatch(string text, out System.Text.RegularExpressions.Match match, out HashSet<string> suffixes)
        {
            if (!_compiled)
            {
                CompileRegex();
                _compiled = true;
            }

            if (_pattern == null)
            {
                match = System.Text.RegularExpressions.Match.Empty;
                suffixes = _suffixes ?? EmptySuffixes;
                return false;
            }

            match = _pattern.Match(text);
            suffixes = _suffixes ?? EmptySuffixes;
            return match.Success;
        }

        private void CompileRegex()
        {
            try
            {
                int letterCount = 0;
                for (int i = 0; i < RawKey.Length; i++)
                {
                    if (RawKey[i] == '{' && TrySkipHole(RawKey, i, out int next)) { i = next - 1; continue; }
                    if (char.IsLetter(RawKey[i])) letterCount++;
                }

                string hole = letterCount < 3 ? @"[-+−]?\d[\d.,]*" : ".*?";
                var sb = new StringBuilder("^");
                var seen = new HashSet<string>();
                HashSet<string>? suffixes = null;
                foreach (Match tok in TokenRegex.Matches(RawKey))
                {
                    if (tok.Groups[1].Success)
                    {
                        var name = "p" + tok.Groups[1].Value;
                        sb.Append(seen.Add(name) ? $"(?<{name}>{hole})" : $@"\k<{name}>");
                        if (tok.Index > 0 && char.IsLetter(RawKey[tok.Index - 1]))
                        {
                            suffixes ??= new HashSet<string>();
                            suffixes.Add(name);
                        }
                    }
                    else
                    {
                        var lit = tok.Value == "{{" ? "{" : tok.Value == "}}" ? "}" : tok.Value;
                        sb.Append(Regex.Escape(lit));
                    }
                }

                sb.Append('$');
                _pattern = new Regex(sb.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
                _suffixes = suffixes;
            }
            catch (ArgumentException)
            {
                _pattern = null;
            }
        }
    }

    private static readonly HashSet<string> EmptySuffixes = new();
    private static readonly Regex TokenRegex = new(@"\{\{|\}\}|\{(\d+)\}|[^{}]+|[{}]", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex OutputHoleRegex = new(@"(?<!\{)\{(\d+)\}(?!\})", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Default(bool existingUser)
    {
        if (existingUser) return Spanish;
        var ui = CultureInfo.CurrentUICulture;
        return ui.TwoLetterISOLanguageName switch
        {
            "es" => Spanish,
            "zh" => Chinese,
            _ => English,
        };
    }

    public static void Load(string? code)
    {
        Dictionary<string, string>? map = null;
        if (Available.Any(a => a.Code == code) && code != Spanish)
        {
            using var stream = typeof(Lang).Assembly.GetManifestResourceStream($"TradingHub.App.Localization.{code}.json");
            if (stream != null) map = JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
        }

        Use(code, map ?? new Dictionary<string, string>());
        if (Current != Spanish)
        {
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = TradingHub.Common.UiCulture.Current;
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = TradingHub.Common.UiCulture.Current;
        }
    }

    internal static void Use(string? code, IReadOnlyDictionary<string, string> map)
    {
        lock (Gate)
        {
            Current = Available.Any(a => a.Code == code) ? code! : Spanish;
            Exact.Clear();
            Upper.Clear();
            ByStart.Clear();
            Loose.Clear();
            CacheHot.Clear();
            CacheCold.Clear();
            if (Current == Spanish) map = new Dictionary<string, string>();
            foreach (var (key, value) in map)
            {
                if (string.IsNullOrEmpty(value)) continue;
                if (value == key && !HasLetterBeforeHole(key)) continue;
                if (!HasHoles(key))
                {
                    string uKey = Unescape(key), uVal = Unescape(value);
                    Exact[uKey] = uVal;
                    Upper.TryAdd(uKey.ToUpperInvariant(), uVal);
                    continue;
                }

                var t = CreateTemplate(key, value);
                if (t == null) continue;
                string start = LiteralStart(key);
                if (start.Length >= Key)
                {
                    var k = start[..Key];
                    if (!ByStart.TryGetValue(k, out var list)) ByStart[k] = list = new List<Template>();
                    list.Add(t);
                }
                else Loose.Add(t);
            }

            foreach (var list in ByStart.Values) list.Sort((a, b) => b.Literal.CompareTo(a.Literal));
            Loose.Sort((a, b) => b.Literal.CompareTo(a.Literal));
        }

        TradingHub.Rendering.UiText.Translate = Current == Spanish && !Branding ? null : Translate;
        TradingHub.Common.UiCulture.Current = TradingHub.Common.UiCulture.For(Current);
    }

    public static string ForClaude => Current switch
    {
        English => "\n\nIMPORTANT: the user has Trading Hub in English. Always answer in English, even though these instructions are in Spanish.",
        Chinese => "\n\n重要：用户使用的是中文版 Trading Hub。请始终用简体中文回答（即使上面的说明是西班牙语）。",
        _ => "",
    };

    public static void Restart()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            if (OperatingSystem.IsMacOS() && exe.Contains(".app/Contents/MacOS/", StringComparison.Ordinal))
            {
                var bundle = exe[..(exe.IndexOf(".app/", StringComparison.Ordinal) + 4)];
                System.Diagnostics.Process.Start("/bin/sh", new[] { "-c", $"sleep 1.5; open \"{bundle}\"" });
            }
            else if (OperatingSystem.IsWindows())
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c timeout /t 2 /nobreak >nul & start \"\" \"{exe}\"") { CreateNoWindow = true, UseShellExecute = false });
            }
            else System.Diagnostics.Process.Start("/bin/sh", new[] { "-c", $"sleep 1.5; \"{exe}\" &" });

            if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime d) d.Shutdown();
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
        }
    }

    public static string T(string text) => Translate(text) ?? text;

    private static bool Branding => TradingHub.Common.Product.Name != TradingHub.Common.Product.UpstreamName;

    public static string? Translate(string? text)
    {
        if (string.IsNullOrEmpty(text) || !HasLetter(text)) return null;
        for (int i = 0; i < Available.Count; i++)
            if (Available[i].Name == text) return null;

        if (Current == Spanish)
        {
            if (!Branding) return null;
            var branded = TradingHub.Common.Product.Brand(text);
            return ReferenceEquals(branded, text) ? null : branded;
        }

        lock (Gate)
        {
            if (CacheHot.TryGetValue(text, out var cached)) return cached;
            if (CacheCold.TryGetValue(text, out cached))
            {
                PromoteToHot(text, cached);
                return cached;
            }

            var result = Find(text);
            if (Branding)
            {
                var branded = TradingHub.Common.Product.Brand(result ?? text);
                if (result != null || !ReferenceEquals(branded, text)) result = branded;
            }

            PromoteToHot(text, result);
            return result;
        }
    }

    private static void PromoteToHot(string key, string? value)
    {
        if (CacheHot.Count >= MaxCacheGenerationSize)
        {
            CacheCold.Clear();
            (CacheHot, CacheCold) = (CacheCold, CacheHot);
        }

        CacheHot[key] = value;
    }

    private static string? Find(string text)
    {
        if (Exact.TryGetValue(text, out var hit)) return hit;
        if (!HasLetter(text)) return null;
        if (text == text.ToUpperInvariant() && Upper.TryGetValue(text, out var upper)) return Current == English ? upper.ToUpperInvariant() : upper;
        if (char.IsLower(text[0]) && Part(text) is var part && !ReferenceEquals(part, text)) return part;

        var trimmed = text.Trim();
        if (trimmed.Length != text.Length && trimmed.Length > 0)
        {
            var inner = Find(trimmed);
            if (inner != null)
            {
                int lead = text.IndexOf(trimmed, StringComparison.Ordinal);
                return text[..lead] + inner + text[(lead + trimmed.Length)..];
            }
        }

        if (Match(text) is { } templated) return templated;
        return Pieces(text, "\n") ?? Pieces(text, " · ");
    }

    private static string? Pieces(string text, string separator)
    {
        if (!text.Contains(separator, StringComparison.Ordinal)) return null;
        var parts = text.Split(separator);
        bool any = false;
        for (int i = 0; i < parts.Length; i++)
        {
            if (Find(parts[i]) is { } part)
            {
                parts[i] = part;
                any = true;
            }
        }

        return any ? string.Join(separator, parts) : null;
    }

    private static string? Match(string text)
    {
        if (text.Length >= Key && ByStart.TryGetValue(text[..Key], out var list))
        {
            for (int i = 0; i < list.Count; i++)
                if (TryApplyTemplate(list[i], text) is { } hit) return hit;
        }

        for (int i = 0; i < Loose.Count; i++)
            if (TryApplyTemplate(Loose[i], text) is { } hit) return hit;

        return null;
    }

    private static string? TryApplyTemplate(Template t, string text)
    {
        if (!t.TryMatch(text, out var m, out var suffixes)) return null;
        return OutputHoleRegex.Replace(t.Output, h =>
        {
            var name = "p" + h.Groups[1].Value;
            var g = m.Groups[name];
            if (!g.Success) return h.Value;
            if (suffixes.Contains(name) && g.Value is "" or "s" or "es" or "n")
                return Current == English && g.Value is "s" or "es" && h.Index > 0 && char.IsLetter(t.Output[h.Index - 1]) ? "s" : "";

            return Part(g.Value);
        }).Replace("{{", "{").Replace("}}", "}");
    }

    private static string Part(string value)
    {
        if (value.Length == 0) return value;
        if (Exact.TryGetValue(value, out var hit)) return hit;
        if (value == value.ToUpperInvariant() && HasLetter(value) && Upper.TryGetValue(value, out var caps)) return Current == English ? caps.ToUpperInvariant() : caps;
        if (char.IsLower(value[0]) && Exact.TryGetValue(char.ToUpperInvariant(value[0]) + value[1..], out var upper))
            return upper.Length > 0 && char.IsUpper(upper[0]) && Current == English ? char.ToLowerInvariant(upper[0]) + upper[1..] : upper;
        return value;
    }

    private static Template? CreateTemplate(string key, string output)
    {
        int literal = 0;
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (c == '{')
            {
                if (i + 1 < key.Length && key[i + 1] == '{') { literal++; i++; continue; }
                if (TrySkipHole(key, i, out int next)) { i = next - 1; continue; }
                literal++;
            }
            else if (c == '}' && i + 1 < key.Length && key[i + 1] == '}')
            {
                literal++;
                i++;
            }
            else literal++;
        }

        return literal < 2 ? null : new Template { RawKey = key, Output = output, Literal = literal };
    }

    private static bool TrySkipHole(string s, int index, out int nextIndex)
    {
        nextIndex = index;
        if (index >= s.Length || s[index] != '{') return false;
        if (index > 0 && s[index - 1] == '{') return false;
        int j = index + 1;
        while (j < s.Length && char.IsAsciiDigit(s[j])) j++;
        if (j == index + 1 || j >= s.Length || s[j] != '}') return false;
        if (j + 1 < s.Length && s[j + 1] == '}') return false;
        nextIndex = j + 1;
        return true;
    }

    private static bool HasLetterBeforeHole(string key)
    {
        for (int i = 1; i < key.Length; i++)
            if (key[i] == '{' && char.IsLetter(key[i - 1]) && TrySkipHole(key, i, out _))
                return true;
        return false;
    }

    private static bool HasHoles(string key)
    {
        for (int i = 0; i < key.Length; i++)
            if (key[i] == '{' && TrySkipHole(key, i, out _))
                return true;
        return false;
    }

    private static string Unescape(string s) => s.Contains("{{", StringComparison.Ordinal) || s.Contains("}}", StringComparison.Ordinal) ? s.Replace("{{", "{").Replace("}}", "}") : s;

    private static string LiteralStart(string key)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            if (c == '{')
            {
                if (i + 1 < key.Length && key[i + 1] == '{') { sb.Append('{'); i++; continue; }
                break;
            }
            if (c == '}')
            {
                if (i + 1 < key.Length && key[i + 1] == '}') { sb.Append('}'); i++; continue; }
                break;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static bool HasLetter(string s)
    {
        foreach (char c in s)
            if (char.IsLetter(c)) return true;
        return false;
    }

    [ThreadStatic] private static bool _applying;

    public static void Install()
    {
        if (Current == Spanish && !Branding) return;
        Hook<TextBlock>(TextBlock.TextProperty);
        Hook<Run>(Run.TextProperty);
        Hook<ContentControl>(ContentControl.ContentProperty);
        Hook<HeaderedContentControl>(HeaderedContentControl.HeaderProperty);
        Hook<HeaderedItemsControl>(HeaderedItemsControl.HeaderProperty);
        Hook<HeaderedSelectingItemsControl>(HeaderedSelectingItemsControl.HeaderProperty);
        Hook<TextBox>(TextBox.WatermarkProperty);
        Hook<ComboBox>(ComboBox.PlaceholderTextProperty);
        Hook<Window>(Window.TitleProperty);
        Hook<NativeMenuItem>(NativeMenuItem.HeaderProperty);
        Hook<TrayIcon>(TrayIcon.ToolTipTextProperty);
        Hook<Control>(ToolTip.TipProperty);
        Hook<ToggleSwitch>(ToggleSwitch.OnContentProperty);
        Hook<ToggleSwitch>(ToggleSwitch.OffContentProperty);
    }

    private static void Hook<T>(AvaloniaProperty property) where T : AvaloniaObject
    {
        property.Changed.AddClassHandler<T>((o, e) =>
        {
            if (_applying || e.NewValue is not string s || Translate(s) is not { } t || t == s) return;
            _applying = true;
            try
            {
                o.SetCurrentValue(property, t);
            }
            finally
            {
                _applying = false;
            }
        });
    }
}
