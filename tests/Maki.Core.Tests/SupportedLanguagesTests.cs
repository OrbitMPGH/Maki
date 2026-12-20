using Maki.Core.Localization;
namespace Maki.Core.Tests;
public class SupportedLanguagesTests {
    [Fact] public void DefaultIsOnTheList() { Contains(SupportedLanguages.Default, SupportedLanguages.All); }
    [Fact] public void CodesAreUniqueAndTrimmed() { Equal(SupportedLanguages.All.Length, SupportedLanguages.All.Distinct(StringComparer.OrdinalIgnoreCase).Count()); All(SupportedLanguages.All, c => Equal(c.Trim(), c)); }
    [Theory] [InlineData("de", "de")]
    [InlineData("zh-Hans", "zh-Hans")]
    public void MatchesAShippedCodeExactly(string input, string expected) => Equal(expected, SupportedLanguages.Match(input));
    [Theory] [InlineData("PT-br", "pt-BR")]
    public void MatchIsCaseInsensitiveButAnswersInCanonicalCasing(string input, string expected) => Equal(expected, SupportedLanguages.Match(input));
    [Theory] [InlineData("de-AT", "de")]
    public void FallsBackToThePrimarySubtag(string input, string expected) { Equal(expected, SupportedLanguages.Match(input)); }
    [Fact] public void PlainPortugueseResolvesToBrazilian() { Equal("pt-BR", SupportedLanguages.Match("pt")); }
    [Theory] [InlineData("klingon")]
    [InlineData("   ")]
    [InlineData(null)]
    public void MatchAnswersNullForAnythingUnshipped(string? input) => Null(SupportedLanguages.Match(input));
    [Fact] public void ResolveFloorsAtTheDefault() => Equal(SupportedLanguages.Default, SupportedLanguages.Resolve("klingon"));
}
