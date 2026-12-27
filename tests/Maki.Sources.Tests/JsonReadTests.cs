using Maki.Core.Sources;
using System.Text.Json;
using Maki.Sources.Common;

namespace Maki.Sources.Tests;

public class JsonReadTests
{
    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData("\"12\"", "12")]
    [InlineData("12", "12")]
    [InlineData("12.5", "12.5")]
    [InlineData("true", null)]
    public void Text_reads_strings_and_numbers(string json, string? expected)
    {
        Assert.Equal(expected, JsonRead.Text(Parse(json)));
    }

    [Theory]
    [InlineData("3", 3)]
    [InlineData("3.0", 3)]
    [InlineData("3.5", null)]
    [InlineData("\"4\"", 4)]
    [InlineData("\"x\"", null)]
    [InlineData("null", null)]
    [InlineData("1e20", null)]
    public void Int_tolerates_floats_and_numeric_strings(string json, int? expected)
    {
        Assert.Equal(expected, JsonRead.Int(Parse(json)));
    }

    [Fact]
    public async Task A_search_hit_with_a_string_id_and_a_missing_id_does_not_fail_the_search()
    {
        var source = new Maki.Sources.CuuTruyen.CuuTruyenSource(
            new FakeHtmlFetcher(new()
            {
                ["search"] = """{"data":[{"id":"7","name":"A"},{"name":"no id"},{"id":8,"name":"B"}]}"""
            }),
            new FakeHttpClientFactory([]));

        var results = await source.SearchAsync("a");

        Assert.Equal(["7", "8"], results.Select(r => r.SourceSeriesId));
    }

    [Theory]
    [InlineData("{\"id\":\"a\"}", "id", "a")]
    [InlineData("{\"id\":7}", "id", "7")]
    [InlineData("{\"id\":null}", "id", null)]
    [InlineData("{}", "id", null)]
    [InlineData("[1]", "id", null)]
    public void Property_reads_a_field_of_an_object_and_tolerates_anything_else(string json, string name, string? expected)
    {
        Assert.Equal(expected, JsonRead.Property(Parse(json), name));
    }

    [Theory]
    [InlineData("<p>Hello <b>there</b></p>", "Hello there")]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void Plain_strips_markup_and_drops_blank_input(string? html, string? expected)
    {
        Assert.Equal(expected, BodyText.Plain(html));
    }

    private static readonly JsonElement Row = Parse(
        """{"text":"a","blank":" ","none":null,"int":7,"big":5000000000,"half":1.5,"yes":true,"no":false,"list":[1],"date":"2026-03-04T05:06:07"}""");

    [Fact]
    public void GetString_keeps_the_strictness_of_an_inline_read()
    {
        Assert.Equal("a", Row.GetString("text"));
        Assert.Null(Row.GetString("none"));
        Assert.Null(Row.GetString("missing"));
        Assert.Throws<InvalidOperationException>(() => Row.GetString("int"));
    }

    [Fact]
    public void OrNull_readers_answer_null_for_another_type()
    {
        Assert.Equal(" ", Row.StringOrNull("blank"));
        Assert.Null(Row.StringOrNull("int"));
        Assert.Null(Row.NonBlankOrNull("blank"));
        Assert.Equal("a", Row.NonBlankOrNull("text"));
        Assert.Equal(7, Row.Int32OrNull("int"));
        Assert.Null(Row.Int32OrNull("text"));
        Assert.Null(Row.Int32OrNull("missing"));
        Assert.Equal(5000000000, Row.Int64OrNull("big"));
        Assert.Null(Row.Int64OrNull("text"));
        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc), Row.UtcDateOrNull("date"));
        Assert.Null(Row.UtcDateOrNull("text"));
        Assert.Null(Row.UtcDateOrNull("int"));
    }

    [Fact]
    public void Int32OrNull_still_rejects_a_number_that_is_not_an_int()
    {
        Assert.Throws<FormatException>(() => Row.Int32OrNull("half"));
        Assert.Throws<FormatException>(() => Row.Int32OrNull("big"));
    }

    [Fact]
    public void IsTrue_and_TryGetArray_accept_only_their_own_type()
    {
        Assert.True(Row.IsTrue("yes"));
        Assert.False(Row.IsTrue("no"));
        Assert.False(Row.IsTrue("text"));
        Assert.False(Row.IsTrue("missing"));
        Assert.True(Row.TryGetArray("list", out var list));
        Assert.Equal(1, list.GetArrayLength());
        Assert.False(Row.TryGetArray("text", out _));
        Assert.False(Row.TryGetArray("missing", out _));
    }

    /// <summary>A source must fail on a payload that is not an object, not read it as an empty result.</summary>
    [Fact]
    public void Extension_readers_throw_on_an_element_that_is_not_an_object()
    {
        var array = Parse("[1]");

        Assert.Throws<InvalidOperationException>(() => array.GetString("x"));
        Assert.Throws<InvalidOperationException>(() => array.StringOrNull("x"));
        Assert.Throws<InvalidOperationException>(() => array.IsTrue("x"));
        Assert.Throws<InvalidOperationException>(() => array.TryGetArray("x", out _));
    }

    [Fact]
    public void ParseOrThrow_quotes_the_start_of_the_received_body()
    {
        Assert.Equal(1, JsonRead.ParseOrThrow("[1]", "api/x").GetArrayLength());

        var plain = Assert.Throws<SourceErrorException>(() => JsonRead.ParseOrThrow(new string('x', 101), "api/x"));
        Assert.Equal($"Unexpected response from api/x: {new string('x', 100)}", plain.Message);

        var unwrapped = Assert.Throws<SourceErrorException>(
            () => JsonRead.ParseOrThrow("oops", "api/x", received: "<pre>oops</pre>"));
        Assert.Equal("Unexpected response from api/x: <pre>oops</pre>", unwrapped.Message);
    }
}
