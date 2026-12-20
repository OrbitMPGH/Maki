using System.Reflection;
using System.Text.RegularExpressions;
using Maki.Api.Localization;
using Maki.Core.Localization;
using Maki.Core.Naming;
using Maki.Core.Progress;
namespace Maki.Api.Tests;
public class LocalizationCatalogTests {
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string LocalesDir = Combine(RepoRoot, "locales");
    [Fact] public void EveryLanguageHasACatalogue() {
        foreach (var locale in SupportedLanguages.All) {
            True(File.Exists(CatalogPath(locale)), $"{locale} is on SupportedLanguages.All but locales/{locale}/server.po does not exist. " + "The app would fall back to English for it with only a log line to say so.");
        }
    }
    [Fact] public void EveryKeyUsedInCodeExistsInEnglish() {
        var english = Keys("en");
        var used = KeysUsedInCode();
        NotEmpty(used);
        var missing = used.Where(k => !english.Contains(k)).OrderBy(k => k).ToList();
        True(missing.Count == 0, "These keys are named in C# but absent from locales/en/server.po, so they would render " + "as the raw key: " + string.Join(", ", missing));
    }
    [Fact] public void EnglishHasNoOrphans() {
        var used = KeysUsedInCode();
        var orphans = Keys("en").Where(k => !used.Contains(k)).OrderBy(k => k).ToList();
        True(orphans.Count == 0, "These keys are in locales/en/server.po but nothing names them any more. Delete them, or " + "thirteen translators will be asked to translate dead strings: " + string.Join(", ", orphans));
    }
    [Fact] public void EveryLanguageDefinesTheSameKeys() {
        var english = Keys("en");
        foreach (var locale in SupportedLanguages.All.Where(l => l != "en")) {
            var theirs = Keys(locale);
            var extra = theirs.Except(english).OrderBy(k => k).ToList();
            True(extra.Count == 0, $"locales/{locale}/server.po defines keys English does not: {string.Join(", ", extra)}");
            var absent = english.Except(theirs).OrderBy(k => k).ToList();
            True(absent.Count == 0, $"locales/{locale}/server.po is missing keys: {string.Join(", ", absent)}. " + "An entry may be present and empty, which reads as untranslated, but it must be present.");
        }
    }
    [Fact] public void TranslationsKeepTheirPlaceholders() {
        var english = Entries("en");
        foreach (var locale in SupportedLanguages.All.Where(l => l != "en")) {
            foreach (var (key, translation) in Entries(locale)) {
                if (string.IsNullOrWhiteSpace(translation)) continue;
                if (!english.TryGetValue(key, out var source)) continue;
                True(Placeholders(source).SetEquals(Placeholders(translation)), $"locales/{locale}/server.po key '{key}' does not use the same placeholders as " + $"English. English has [{string.Join(", ", Placeholders(source).Order())}], " + $"the translation has [{string.Join(", ", Placeholders(translation).Order())}]. " +
                    "A dropped placeholder loses information; an invented one throws at format time.");
            }
        }
    }
    private static string CatalogPath(string locale) => Combine(LocalesDir, locale, "server.po");
    private static HashSet<string> Keys(string locale) => Entries(locale).Keys.ToHashSet(StringComparer.Ordinal);
    private static Dictionary<string, string> Entries(string locale) {
        var path = CatalogPath(locale);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(path)) return result;
        string? key = null;
        var value = new StringBuilder();
        var inValue = false;
        foreach (var raw in File.ReadLines(path)) {
            var line = raw.Trim();
            if (line.StartsWith("#~", Ordinal)) continue;
            if (line.StartsWith("msgid ", Ordinal)) { Flush(result, key, value, inValue); key = Unquote(line[6..]); value.Clear(); inValue = false; }
            else if (line.StartsWith("msgstr ", Ordinal)) { value.Clear(); value.Append(Unquote(line[7..])); inValue = true; }
            else if (inValue && line.StartsWith("\"", Ordinal)) { value.Append(Unquote(line)); }
            else if (line.Length == 0) { Flush(result, key, value, inValue); key = null; inValue = false; }
        }
        Flush(result, key, value, inValue);
        result.Remove(string.Empty);
        return result;
    }
    private static void Flush(Dictionary<string, string> into, string? key, StringBuilder value, bool inValue) { if (key is not null && inValue) into[key] = value.ToString(); }
    private static string Unquote(string s) { s = s.Trim(); if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') s = s[1..^1]; return s.Replace("\\n", "\n").Replace("\\\"", "\"").Replace("\\\\", "\\"); }
    private static HashSet<string> Placeholders(string message) { var names = new HashSet<string>(StringComparer.Ordinal); ScanMessage(message, 0, names); return names; }
    private static readonly Regex ArgumentStart =
        new(@"\G\s*([A-Za-z_][A-Za-z0-9_]*)\s*([,}])", RegexOptions.Compiled);
    private static int ScanMessage(string s, int i, HashSet<string> names) {
        while (i < s.Length) {
            if (s[i] == '}') return i;
            i = s[i] == '{' ? ScanArgument(s, i, names) : i + 1;
        }
        return i;
    }
    private static int ScanArgument(string s, int i, HashSet<string> names) {
        var m = ArgumentStart.Match(s, i + 1);
        if (!m.Success) return i + 1;
        names.Add(m.Groups[1].Value);
        i = m.Index + m.Length;
        if (m.Groups[2].Value == "}") return i;
        var typeEnd = s.IndexOfAny([',', '}'], i);
        if (typeEnd < 0) return s.Length;
        var type = s[i..typeEnd].Trim();
        i = typeEnd;
        if (type is "plural" or "select" or "selectordinal") {
            while (i < s.Length && s[i] != '}') {
                i = s[i] == '{' ? ScanMessage(s, i + 1, names) + 1 : i + 1;
            }
            return i + 1;
        }
        var depth = 0;
        for (; i < s.Length; i++) {
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && depth-- == 0) return i + 1;
        }
        return i;
    }
    private static IEnumerable<string> SettingNames() => new[] { typeof(SettingKeys), typeof(UserSettingKeys) }
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)).Where(f => f is { IsLiteral: true, IsInitOnly: false } && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue()!);
    private static HashSet<string> KeysUsedInCode() {
        var pattern = new Regex(@"""((?:error|inbox|achievement|notify|opds|scrobble|health|feedback|discover|install|naming|pageConversion|desktop)\.[A-Za-z0-9_.]+)""", RegexOptions.Compiled);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var sep = Path.DirectorySeparatorChar;
        foreach (var file in Directory.EnumerateFiles(Combine(RepoRoot, "src"), "*.cs", SearchOption.AllDirectories)) {
            if (file.Contains($"{sep}obj{sep}") || file.Contains($"{sep}bin{sep}")) continue;
            foreach (Match m in pattern.Matches(WithoutComments(File.ReadAllText(file)))) { keys.Add(m.Groups[1].Value); }
        }
        keys.ExceptWith(SettingNames());
        return Expand(keys);
    }
    private static HashSet<string> Expand(HashSet<string> literal) {
        var all = new HashSet<string>(StringComparer.Ordinal);
        var english = Keys("en");
        foreach (var key in literal) {
            if (key.StartsWith("inbox.", Ordinal) && !english.Contains(key)) {
                all.Add($"{key}.title");
                all.Add($"{key}.body");
                continue;
            }
            all.Add(key);
        }
        var localizer = Loc;
        foreach (var definition in AchievementCatalog.All) {
            all.Add(localizer.AchievementName(definition.Key));
            all.Add(localizer.AchievementDescription(definition.Key));
            for (var tier = 1; tier <= AchievementCatalog.TierNames.Length; tier++) {
                if (localizer.AchievementTier(definition, tier) is { } tierKey) { all.Add(tierKey); }
            }
        }
        foreach (var token in NamingTokens.All) { all.Add(token.DescriptionKey); }
        return all;
    }
    private static string WithoutComments(string source) {
        var sb = new StringBuilder(source.Length);
        var inString = false;
        var inVerbatim = false;
        for (var i = 0; i < source.Length; i++) {
            var c = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';
            if (!inString) {
                if (c == '/' && next == '/') { while (i < source.Length && source[i] != '\n') i++; sb.Append('\n'); continue; }
                if (c == '/' && next == '*') { i += 2; while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/')) i++; i++; continue; }
                if (c == '@' && next == '"') { inString = inVerbatim = true; sb.Append(c); continue; }
                if (c == '"') { inString = true; inVerbatim = false; sb.Append(c); continue; }
            } else {
                if (!inVerbatim && c == '\\') { sb.Append(c); if (i + 1 < source.Length) sb.Append(source[++i]); continue; }
                if (c == '"') {
                    if (inVerbatim && next == '"') { sb.Append(c).Append(next); i++; continue; }
                    inString = false;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }
    private static string FindRepoRoot() { var dir = new DirectoryInfo(AppContext.BaseDirectory); while (dir is not null && !File.Exists(Combine(dir.FullName, "Maki.sln"))) dir = dir.Parent; NotNull(dir); return dir!.FullName; }
}
