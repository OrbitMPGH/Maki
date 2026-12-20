using System.Globalization;
using System.Text.RegularExpressions;
using Maki.Core.Parsing;
namespace Maki.Api.Tests;
public class AmbientCultureTests {
    public static TheoryData<string> HostileCultures() => new() { "de-DE", "tr-TR", "sv-SE", "ru-RU" };
    [Theory] [MemberData(nameof(HostileCultures))]
    public void ChapterNumbersParseTheSameUnderAnyCulture(string culture) {
        var original = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try {
            var hostile = new CultureInfo(culture);
            CultureInfo.CurrentCulture = hostile;
            CultureInfo.CurrentUICulture = hostile;
            Equal(12.5m, ChapterNumberParser.Parse("Chapter 12.5").Number);
            Equal(12.5m, ChapterNumberParser.Parse("12.5").Number);
            Equal(1234.5m, ChapterNumberParser.Parse("Ch. 1234.5").Number);
            Equal(1191m, ChapterNumberParser.Parse("Chapter 1191").Number);
            Equal(3, ChapterNumberParser.Parse("Vol. 3 Ch. 7", "3").Volume);
            True(ChapterNumberParser.Parse("One-Shot").IsOneShot);
            True(ChapterNumberParser.Parse("ONE-SHOT").IsOneShot);
            var parsed = ChapterNumberParser.Parse("Chapter 12.5").Number!.Value;
            Equal("12.5", parsed.ToString("0.###", CultureInfo.InvariantCulture));
        } finally { (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = original; }
    }
    [Fact] public void NothingSetsAmbientCultureOrUsesRequestLocalization() {
        var banned = new Regex(@"UseRequestLocalization|AddRequestLocalization|RequestLocalizationOptions" + @"|(?:CultureInfo\.)?(?:DefaultThread)?Current(?:UI)?Culture\s*=", RegexOptions.Compiled); var offenders = new List<string>();
        foreach (var file in SourceFiles()) {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++) {
                var code = lines[i].TrimStart();
                if (code.StartsWith("//") || code.StartsWith("*") || code.StartsWith("/*")) continue;
                if (banned.IsMatch(lines[i])) {
                    offenders.Add($"{Path.GetRelativePath(RepoRoot, file)}:{i + 1}  {lines[i].Trim()}");
                }
            }
        }
        True(offenders.Count == 0, "Ambient culture must never be set, and UseRequestLocalization must never be called. " + "Both change decimal parsing for the whole process, and ~30 sites parse chapter " + "numbers and file sizes with InvariantCulture on the assumption that nothing does " + "this. Localize through IRequestLocale and pass an explicit CultureInfo when "
            + "formatting.\n  " + string.Join("\n  ", offenders));
    }
    private static readonly string RepoRoot = FindRepoRoot();
    private static IEnumerable<string> SourceFiles() => Directory.EnumerateFiles(Combine(RepoRoot, "src"), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
    private static string FindRepoRoot() { var dir = new DirectoryInfo(AppContext.BaseDirectory); while (dir is not null && !File.Exists(Combine(dir.FullName, "Maki.sln"))) dir = dir.Parent; NotNull(dir); return dir!.FullName; }
}
