using Maki.Core.Localization;
namespace Maki.Core.Tests;
public class SupportedLanguagesTests {
    [Fact] public void DefaultIsOnTheList() { Assert.Contains(SupportedLanguages.Default, SupportedLanguages.All); }
    [Fact] public void CodesAreUniqueAndTrimmed() { Assert.Equal(SupportedLanguages.All.Length, SupportedLanguages.All.Distinct(StringComparer.OrdinalIgnoreCase).Count()); Assert.All(SupportedLanguages.All, c => Assert.Equal(c.Trim(), c)); }
    [Theory] [InlineData("de", "de")]
    [InlineData("zh-Hans", "zh-Hans")]
    public void MatchesAShippedCodeExactly(string input, string expected) => Assert.Equal(expected, SupportedLanguages.Match(input));
    [Theory] [InlineData("PT-br", "pt-BR")]
    public void MatchIsCaseInsensitiveButAnswersInCanonicalCasing(string input, string expected) => Assert.Equal(expected, SupportedLanguages.Match(input));
    [Theory] [InlineData("de-AT", "de")]
    public void FallsBackToThePrimarySubtag(string input, string expected) { Assert.Equal(expected, SupportedLanguages.Match(input)); }
    [Fact] public void PlainPortugueseResolvesToBrazilian() { Assert.Equal("pt-BR", SupportedLanguages.Match("pt")); }
    [Theory] [InlineData("klingon")]
    [InlineData("   ")]
    [InlineData(null)]
    public void MatchAnswersNullForAnythingUnshipped(string? input) => Assert.Null(SupportedLanguages.Match(input));
    [Fact] public void ResolveFloorsAtTheDefault() => Assert.Equal(SupportedLanguages.Default, SupportedLanguages.Resolve("klingon"));
}
