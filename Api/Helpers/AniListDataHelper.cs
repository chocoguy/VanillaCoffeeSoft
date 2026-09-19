using System.Text.RegularExpressions;
using Model.AniTrak;
using Model.AniTrak.DataTransfer;

namespace Api.Helpers;

//AniList Data is readonly, we never store of any of it
//Data stored will ALWAYS come from MAL
public static class AniListDataHelper
{
    private static readonly Regex HtmlTag = new("<[^>]+>", RegexOptions.Compiled);

    public static List<Anime> ToAnime(IEnumerable<AniList_Media> media)
    {
        return media
            .Where(m => m?.idMal is > 0)
            .Select(ToAnime)
            .ToList();
    }

    public static Anime ToAnime(AniList_Media media)
    {
        return new Anime
        {
            MalId = media.idMal ?? 0,
            Title = media.title?.romaji ?? media.title?.english ?? media.title?.native ?? string.Empty,
            TitleShort = ResolveTitleShort(media),
            TitleRomanized = media.title?.english,
            TitleKana = media.title?.native,
            EpisodeCount = media.episodes ?? 0,
            Year = media.seasonYear ?? media.startDate?.year ?? 0,
            OnAir = ResolveStartDate(media.startDate) ?? default,
            Season = ResolveSeason(media),
            MediaType = ResolveMediaType(media.format),
            Poster = media.coverImage?.large ?? media.coverImage?.medium,
            MalScore = media.averageScore.HasValue ? Math.Round(media.averageScore.Value / 10.0, 2) : 0,
            Synopsis = StripHtml(media.description),
            LastSynced = DateTime.UtcNow
        };
    }
    
    public static MediaType ResolveMediaType(string? format)
    {
        var name = format?.ToLowerInvariant() switch
        {
            "tv" or "tv_short" => "tv",
            "movie" => "movie",
            "ova" => "ova",
            "ona" => "ona",
            "special" => "special",
            "music" => "music",
            _ => "unknown"
        };

        return new MediaType
        {
            Name = name,
            MediaTypeId = AniTrakDictionary.ResolveMediaTypeId(name)
        };
    }

    private static Season ResolveSeason(AniList_Media media)
    {
        var name = media.season?.ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(name))
        {
            var startDate = ResolveStartDate(media.startDate);
            name = startDate.HasValue ? MalDataHelper.ResolveSeasonName(startDate.Value) : "unknown";
        }

        return new Season
        {
            Name = name,
            SeasonId = AniTrakDictionary.ResolveSeasonId(name)
        };
    }
    
    private static DateTime? ResolveStartDate(AniList_FuzzyDate? date)
    {
        if (date?.year is not > 0)
            return null;

        try
        {
            return new DateTime(date.year.Value, date.month ?? 1, date.day ?? 1, 0, 0, 0, DateTimeKind.Utc);
        }
        catch (ArgumentOutOfRangeException)
        {
            //A malformed fuzzy date is not worth failing a search over.
            return new DateTime(date.year.Value, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        }
    }

    private static string? ResolveTitleShort(AniList_Media media)
    {
        return media.synonyms?
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .MinBy(s => s.Length);
    }

    private static string? StripHtml(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return value;

        return System.Net.WebUtility.HtmlDecode(HtmlTag.Replace(value, string.Empty)).Trim();
    }
}
