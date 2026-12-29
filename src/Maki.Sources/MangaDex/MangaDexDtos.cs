using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maki.Sources.MangaDex;

internal class MdCollectionResponse<T>
{
    [JsonPropertyName("data")]
    public List<T> Data { get; set; } = [];

    [JsonPropertyName("total")]
    public int Total { get; set; }

    [JsonPropertyName("offset")]
    public int Offset { get; set; }

    [JsonPropertyName("limit")]
    public int Limit { get; set; }
}

internal class MdEntityResponse<T>
{
    [JsonPropertyName("data")]
    public T? Data { get; set; }
}

internal class MdManga
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("attributes")]
    public MdMangaAttributes Attributes { get; set; } = new();

    [JsonPropertyName("relationships")]
    public List<MdRelationship> Relationships { get; set; } = [];
}

internal class MdMangaAttributes
{
    [JsonPropertyName("title")]
    public Dictionary<string, string> Title { get; set; } = [];

    [JsonPropertyName("altTitles")]
    public List<Dictionary<string, string>> AltTitles { get; set; } = [];

    [JsonPropertyName("description")]
    public Dictionary<string, string> Description { get; set; } = [];

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    /// <summary>
    /// The site's outbound tracker links, keyed by its own short service codes ("mal", "al", "mu",
    /// "kt", plus store/raw links we ignore). Values are bare ids, not URLs. The field is absent on
    /// some entries and has been observed as an empty array rather than an empty object, so it is
    /// held as a raw element and read defensively by <see cref="MangaDexSource"/>.
    /// </summary>
    [JsonPropertyName("links")]
    public JsonElement? Links { get; set; }
}

internal class MdRelationship
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("attributes")]
    public MdRelationshipAttributes? Attributes { get; set; }
}

internal class MdRelationshipAttributes
{
    [JsonPropertyName("fileName")]
    public string? FileName { get; set; }

    /// <summary>Display name of a "scanlation_group", "author" or "artist" relationship.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>The uploader's name, present when the relationship is "user".</summary>
    [JsonPropertyName("username")]
    public string? Username { get; set; }

    /// <summary>The group is the official publisher's account (Manga UP!, Comikey).</summary>
    [JsonPropertyName("official")]
    public bool Official { get; set; }
}

internal class MdCover
{
    [JsonPropertyName("attributes")]
    public MdCoverAttributes Attributes { get; set; } = new();
}

internal class MdCoverAttributes
{
    /// <summary>"5" or "12.5"; null for a cover that belongs to no volume.</summary>
    [JsonPropertyName("volume")]
    public string? Volume { get; set; }

    [JsonPropertyName("fileName")]
    public string? FileName { get; set; }

    /// <summary>The edition's language: "ja", "en", "pt-br".</summary>
    [JsonPropertyName("locale")]
    public string? Locale { get; set; }
}

internal class MdChapter
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("attributes")]
    public MdChapterAttributes Attributes { get; set; } = new();

    [JsonPropertyName("relationships")]
    public List<MdRelationship> Relationships { get; set; } = [];
}

internal class MdChapterAttributes
{
    [JsonPropertyName("chapter")]
    public string? Chapter { get; set; }

    [JsonPropertyName("volume")]
    public string? Volume { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("translatedLanguage")]
    public string? TranslatedLanguage { get; set; }

    [JsonPropertyName("externalUrl")]
    public string? ExternalUrl { get; set; }

    [JsonPropertyName("isUnavailable")]
    public bool IsUnavailable { get; set; }

    [JsonPropertyName("pages")]
    public int Pages { get; set; }

    [JsonPropertyName("publishAt")]
    public DateTime? PublishAt { get; set; }

    [JsonPropertyName("readableAt")]
    public DateTime? ReadableAt { get; set; }

    [JsonPropertyName("updatedAt")]
    public DateTime? UpdatedAt { get; set; }
}

internal class MdAtHomeResponse
{
    [JsonPropertyName("baseUrl")]
    public string BaseUrl { get; set; } = string.Empty;

    [JsonPropertyName("chapter")]
    public MdAtHomeChapter Chapter { get; set; } = new();
}

internal class MdAtHomeChapter
{
    [JsonPropertyName("hash")]
    public string Hash { get; set; } = string.Empty;

    [JsonPropertyName("data")]
    public List<string> Data { get; set; } = [];
}
