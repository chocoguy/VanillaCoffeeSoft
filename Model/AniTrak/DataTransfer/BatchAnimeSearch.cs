using System.Text.Json.Serialization;

namespace Model.AniTrak.DataTransfer;

/// <summary>
/// Where a batch result came from. The caller needs this to tell "MAL says this
/// title does not exist" (<see cref="NotFound"/>) apart from "we never asked"
/// (<see cref="Unavailable"/>) — the second is worth retrying later, the first is not.
/// </summary>
// Serialized by name rather than as an int, and attributed here rather than globally so
// no other endpoint's enums change shape. "Unavailable" has to be readable for a client
// to act on it.
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AnimeMatchSource
{
    /// Already in the local database.
    Local,

    /// Freshly fetched from MAL and stored. The authoritative record.
    Mal,

    /// A match was found but not confidently enough to store, so this is the search engine's
    /// sparse view of it rather than MAL's record. Not persisted; re-request to try again.
    Unconfirmed,

    NotFound,
    Unavailable
}

/// Which search engine produced the MAL id. Separate from AnimeMatchSource, which says where
/// the returned DATA came from — a Mal-sourced record may well have been found via AniList.
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AnimeResolvedVia
{
    None,
    Local,
    AniList,
    MalSearch
}

/// How well the match's title lined up with what was asked for.
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AnimeMatchConfidence
{
    None,
    Weak,
    Strong,
    Exact
}

public class BatchAnimeSearchRequest
{
    public List<string> Titles { get; set; } = new();
}

public class BatchAnimeSearchResult
{
    /// The title exactly as submitted, so the caller can line results up with its own input.
    public string Query { get; set; } = string.Empty;

    /// The top hit, or null when the source is NotFound or Unavailable.
    public Anime? Anime { get; set; }

    public AnimeMatchSource Source { get; set; }

    /// Which engine found it.
    public AnimeResolvedVia ResolvedVia { get; set; }

    /// How well the returned title matched the query. Anything below Strong is returned but
    /// not stored, so the caller can decide whether to trust it.
    public AnimeMatchConfidence Confidence { get; set; }

    /// True when this hit was written to the local database on this request.
    public bool Stored { get; set; }
}

public class BatchAnimeSearchResponse
{
    /// One entry per submitted title, in the submitted order. Duplicate titles each
    /// get an entry, but only cost one lookup.
    public List<BatchAnimeSearchResult> Results { get; set; } = new();

    public int LocalHits { get; set; }
    public int MalHits { get; set; }
    public int Unconfirmed { get; set; }
    public int NotFound { get; set; }
    public int Unavailable { get; set; }

    /// HTTP requests sent to AniList. Far smaller than the title count — GraphQL aliasing
    /// carries many searches per request.
    public int AniListRequestsMade { get; set; }

    /// HTTP requests sent to MAL: search fallbacks plus one detail fetch per stored record.
    public int MalCallsMade { get; set; }

    /// True when an upstream budget ran out or a provider asked us to back off, so some
    /// titles were returned as Unavailable without being fully looked up. Re-sending just
    /// those titles later will resolve them.
    public bool MalBudgetExhausted { get; set; }
}
