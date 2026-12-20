namespace Maki.Core.Tests;
public class ReleaseTagsTests {
    [Fact] public void Reads_group_year_and_digital_from_a_scanlation_release() { var parsed = ReleaseNameParser.ParseFileName("[1r0n] I Want to End This Love Game v01 (2023) (Digital) (1r0n).cbz"); True(ReleaseTags.IsDigital(parsed.Tags)); Equal(2023, ReleaseTags.Year(parsed.Tags)); Equal("1r0n", ReleaseTags.Group(parsed.Tags)); }
    [Theory] [InlineData("Digital", true)]
    [InlineData("digital", true)]
    [InlineData("Scan", false)]
    [InlineData("Digital-HD", true)]
    [InlineData("Digital Compilation", true)]
    [InlineData("Digitally", false)]
    public void IsDigital_matches_the_exact_tag_or_a_digital_prefix_case_insensitively(string tag, bool expected) { Equal(expected, ReleaseTags.IsDigital([tag])); }
    [Fact] public void Year_reads_the_start_of_a_range_or_a_bare_year() { Equal(2023, ReleaseTags.Year(["2023-2026", "Digital"])); Equal(2024, ReleaseTags.Year(["Digital", "2024"])); Null(ReleaseTags.Year(["Digital", "Oak"])); }
    [Fact] public void Group_skips_years_resolutions_bare_letters_and_noise_words() { Equal("Danke-Empire", ReleaseTags.Group(["2024", "1920x2880", "f", "Digital", "Danke-Empire"])); }
    [Fact] public void Group_treats_a_publisher_name_as_a_group() { Equal("Kobo", ReleaseTags.Group(["2024", "Digital", "Kobo"])); Equal("Amazon", ReleaseTags.Group(["Amazon"])); Equal("Yen Press", ReleaseTags.Group(["Yen Press"])); }
    [Fact] public void Group_is_null_when_only_noise_remains() { Null(ReleaseTags.Group(["2024", "Digital", "f"])); Null(ReleaseTags.Group([])); }
    [Fact] public void Group_skips_empty_and_whitespace_only_tags() { Equal("1r0n", ReleaseTags.Group(["", "   ", "Digital", "1r0n"])); var parsed = ReleaseNameParser.ParseFileName("Title [] v01 (Digital) (1r0n).cbz"); Equal("1r0n", ReleaseTags.Group(parsed.Tags)); }
    [Theory] [InlineData("v2")]
    [InlineData("c05")]
    [InlineData("Raw")]
    public void Group_is_null_for_a_single_version_or_descriptive_tag(string tag) { Null(ReleaseTags.Group([tag])); }
    [Fact] public void Group_skips_version_markers_and_descriptive_words() { Null(ReleaseTags.Group(["2024", "Digital", "Uncensored"])); Equal("1r0n", ReleaseTags.Group(["2023", "Digital", "1r0n"])); Equal("Danke-Empire", ReleaseTags.Group(["Danke-Empire", "2019", "Digital"])); }
    [Fact] public void Group_returns_a_publisher_name_that_comes_before_a_version_marker() { Equal("Kobo", ReleaseTags.Group(["Kobo", "v2"])); }
    [Theory] [InlineData("End")]
    [InlineData("fin")]
    [InlineData("FIN")]
    [InlineData("Tr")]
    [InlineData("Fr")]
    public void Group_keeps_a_capitalised_name_that_only_looks_like_a_language_code(string tag) { Equal(tag, ReleaseTags.Group([tag])); }
    [Theory] [InlineData("END")]
    [InlineData("Fin")]
    [InlineData("FR")]
    [InlineData("TR")]
    [InlineData("PT-BR")]
    public void Group_is_null_for_the_exact_uppercase_codes(string tag) { Null(ReleaseTags.Group([tag])); }
    [Theory] [InlineData("Digital-HD")]
    [InlineData("c2c")]
    [InlineData("WEB-DL")]
    [InlineData("v01-v05")]
    [InlineData("Chapters 1-50")]
    [InlineData("es")]
    [InlineData("pt-br")]
    [InlineData("pt-BR")]
    [InlineData("zh-Hans")]
    [InlineData("zh-hans")]
    [InlineData("eng")]
    [InlineData("ENG")]
    public void Group_is_null_for_release_and_language_noise(string tag) { Null(ReleaseTags.Group([tag])); }
    [Theory] [InlineData("lfp")]
    public void Group_keeps_a_lowercase_three_letter_group(string tag) { Equal(tag, ReleaseTags.Group([tag])); }
    [Fact] public void Group_skips_a_three_letter_language_tag_ahead_of_the_group() { Equal("1r0n", ReleaseTags.Group(["eng", "Digital", "1r0n"])); }
    [Fact] public void Group_survives_uppercase_or_capitalised_group_names_that_look_like_language_tags() { Equal("TCB", ReleaseTags.Group(["TCB"])); Equal("1r0n", ReleaseTags.Group(["Digital-HD", "1r0n"])); }
}
