using System.Text.Json.Serialization;

namespace Model.AniTrak.DataTransfer;

// AniList is a GraphQL API: one endpoint, and the request body describes the response shape.
// Only the fields AniTrak actually reads are modelled here — asking for less is the point of
// GraphQL, so there is nothing to gain from mirroring the whole schema.
//
// The envelope is always {"data": ..., "errors": ...} and ALWAYS arrives as HTTP 200, even for
// a failed query, so status code alone says nothing. See AniListWebData.

public class AniList_Response
{
    // Keyed by the per-title alias ("t0", "t1", ...) rather than a fixed shape, because the
    // aliases are generated at request time — that is what lets one HTTP call carry many
    // independent searches. A value can be null when that one alias failed while others
    // succeeded, which GraphQL allows.
    [JsonPropertyName("data")]
    public Dictionary<string, AniList_Page?>? data { get; set; }

    [JsonPropertyName("errors")]
    public List<AniList_Error>? errors { get; set; }
}

public class AniList_Error
{
    [JsonPropertyName("message")]
    public string? message { get; set; }

    [JsonPropertyName("status")]
    public int status { get; set; }
}

public class AniList_Page
{
    [JsonPropertyName("media")]
    public List<AniList_Media>? media { get; set; }
}

public class AniList_Media
{
    // The whole reason AniList can be used without displacing MAL: its records carry MAL's id,
    // so it resolves a title to a MAL id and MAL still supplies the stored record.
    // Null for entries AniList holds that MAL does not — those are unusable here.
    [JsonPropertyName("idMal")]
    public int? idMal { get; set; }

    [JsonPropertyName("title")]
    public AniList_Title? title { get; set; }

    [JsonPropertyName("synonyms")]
    public List<string>? synonyms { get; set; }

    [JsonPropertyName("format")]
    public string? format { get; set; }

    [JsonPropertyName("seasonYear")]
    public int? seasonYear { get; set; }

    [JsonPropertyName("season")]
    public string? season { get; set; }

    [JsonPropertyName("episodes")]
    public int? episodes { get; set; }

    // 0-100 on AniList, where MAL and this project use 0-10. Converted on mapping, not here.
    [JsonPropertyName("averageScore")]
    public int? averageScore { get; set; }

    [JsonPropertyName("coverImage")]
    public AniList_CoverImage? coverImage { get; set; }

    [JsonPropertyName("startDate")]
    public AniList_FuzzyDate? startDate { get; set; }

    // Only requested for the browse/search path — it is by far the largest field, and the
    // batch resolver has no use for it since confident matches are re-fetched from MAL.
    [JsonPropertyName("description")]
    public string? description { get; set; }
}

public class AniList_CoverImage
{
    [JsonPropertyName("large")]
    public string? large { get; set; }

    [JsonPropertyName("medium")]
    public string? medium { get; set; }
}

// AniList dates are "fuzzy": any component may be null for an unannounced or partially
// known air date.
public class AniList_FuzzyDate
{
    [JsonPropertyName("year")]
    public int? year { get; set; }

    [JsonPropertyName("month")]
    public int? month { get; set; }

    [JsonPropertyName("day")]
    public int? day { get; set; }
}

public class AniList_Title
{
    [JsonPropertyName("romaji")]
    public string? romaji { get; set; }

    [JsonPropertyName("english")]
    public string? english { get; set; }

    [JsonPropertyName("native")]
    public string? native { get; set; }
}
