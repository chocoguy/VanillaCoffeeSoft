namespace Model.AniTrak;

public static class AniTrakDictionary
{
    public static readonly IReadOnlyDictionary<string, int> D_Nsfw =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["white"] = 1,
            ["gray"] = 2,
            ["black"] = 3
        };

    public static readonly IReadOnlyDictionary<string, int> D_AirDay =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["monday"]  = 1,
            ["tuesday"] = 2,
            ["wednesday"] = 3,
            ["thursday"] = 4,
            ["friday"] = 5,
            ["saturday"] = 6,
            ["sunday"] = 7
        };

    public static readonly IReadOnlyDictionary<string, int> D_MediaType =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["unknown"] = 1,
            ["tv"] = 2,
            ["ova"] = 3,
            ["movie"] = 4,
            ["special"] = 5,
            ["ona"] = 6,
            ["music"] = 7
        };


    public static readonly IReadOnlyDictionary<string, int> D_OriginalSource =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["other"] = 1,
            ["original"] = 2,
            ["manga"] = 3,
            ["4_koma_manga"] = 4,
            ["web_manga"] = 5,
            ["digital_manga"] = 6,
            ["novel"] = 7,
            ["light_novel"] = 8,
            ["visual_novel"] = 9,
            ["game"] = 10,
            ["card_game"] = 11,
            ["book"] = 12,
            ["picture_book"] = 13,
            ["radio"] = 14,
            ["music"] = 15
        };

    public static readonly IReadOnlyDictionary<string, int> D_Season =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["winter"] = 1,
            ["spring"] = 2,
            ["summer"] = 3,
            ["fall"] = 4
        };

    // Reference ids standing in for "MAL did not tell us". Anime's five reference
    // columns are NOT NULL foreign keys and the SQLite connections run with
    // PRAGMA foreign_keys=1, so a dictionary miss (0) fails the whole INSERT.
    // MAL routinely omits a season or broadcast day for movies, OVAs and
    // unannounced shows, so a miss has to be storable rather than fatal.
    // Season 5 and AirDay 8 come from Migration_002_UnknownReferenceRows.sql.
    public const int UnknownSeasonId = 5;
    public const int UnknownAirDayId = 8;
    public const int UnknownMediaTypeId = 1;   // "unknown"
    public const int UnknownOriginalSourceId = 1; // "other"

    // MAL's own default when the rating is unspecified.
    public const int DefaultNsfwId = 1;        // "white"

    public static int ResolveSeasonId(string? season) =>
        D_Season.TryGetValue(season ?? "", out var id) && id != 0 ? id : UnknownSeasonId;

    public static int ResolveAirDayId(string? day) =>
        D_AirDay.TryGetValue(day ?? "", out var id) && id != 0 ? id : UnknownAirDayId;

    public static int ResolveMediaTypeId(string? mediaType) =>
        D_MediaType.TryGetValue(mediaType ?? "", out var id) && id != 0 ? id : UnknownMediaTypeId;

    public static int ResolveOriginalSourceId(string? source) =>
        D_OriginalSource.TryGetValue(source ?? "", out var id) && id != 0 ? id : UnknownOriginalSourceId;

    public static int ResolveNsfwId(string? nsfw) =>
        D_Nsfw.TryGetValue(nsfw ?? "", out var id) && id != 0 ? id : DefaultNsfwId;
}