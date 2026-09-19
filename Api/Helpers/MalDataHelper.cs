using Model.AniTrak;
using Model.AniTrak.DataTransfer;

namespace Api.Helpers;

public class MalDataHelper
{
    public static List<Anime> MalAnimeSearchToDbAnimeSearch(MAL_Anime_Search malAnimeSearch)
    {
        List<Anime> translatedAnime = new List<Anime>();
        
        if (malAnimeSearch?.data == null)
            return translatedAnime;

        foreach (var m in malAnimeSearch.data)
        {
            if (m?.node == null)
                continue;

            if (m.node.num_episodes != 0)
            {
                translatedAnime.Add(MalNodeToAnime(m.node));   
            }
        }

        return translatedAnime;

    }
    
    
    /// <summary>
    /// Maps a calendar month to its MAL season name.
    /// Winter = Dec-Feb, Spring = Mar-May, Summer = Jun-Aug, Fall = Sep-Nov.
    /// </summary>
    public static string ResolveSeasonName(DateTime date)
    {
        return date.Month switch
        {
            1 or 2 or 3 => "winter",
            4 or 5 or 6 => "spring",
            7 or 8 or 9 => "summer",
            _ => "fall"
        };
    }

    public static List<Anime> MalSeasonalAnimeToDbAnime(MAL_Anime_Search malAnimeSearch, int year, string season)
    {
        List<Anime> translatedAnime = new List<Anime>();

        if (malAnimeSearch?.data == null)
            return translatedAnime;

        foreach (var m in malAnimeSearch.data)
        {
            if (m?.node?.start_season == null)
                continue;

            if (m.node.start_season.year == year &&
                string.Equals(m.node.start_season.season, season, StringComparison.OrdinalIgnoreCase))
            {
                translatedAnime.Add(MalNodeToAnime(m.node));
            }
        }

        return translatedAnime;
    }

    public static List<ParsedReccomendedAnime> MalRecommendationsToParsed(List<MAL_Recommendation> recommendations)
    {
        List<ParsedReccomendedAnime> parsed = new List<ParsedReccomendedAnime>();

        if (recommendations == null)
            return parsed;

        foreach (var r in recommendations)
        {
            if (r?.node == null)
                continue;

            parsed.Add(new ParsedReccomendedAnime
            {
                malId = r.node.id,
                title = r.node.title,
                poster = r.node.main_picture?.large ?? r.node.main_picture?.medium
            });
        }

        return parsed;
    }

    public static List<ParsedRelatedAnime> MalRelatedAnimeToParsed(List<MAL_RelatedAnime> relatedAnime)
    {
        List<ParsedRelatedAnime> parsed = new List<ParsedRelatedAnime>();

        if (relatedAnime == null)
            return parsed;

        foreach (var r in relatedAnime)
        {
            if (r?.node == null)
                continue;

            parsed.Add(new ParsedRelatedAnime
            {
                malId = r.node.id,
                title = r.node.title,
                poster = r.node.main_picture?.large ?? r.node.main_picture?.medium,
                relationType = r.relation_type_formatted ?? r.relation_type
            });
        }

        return parsed;
    }

    public static List<string> MalPicturesToStrings(List<MAL_Picture> pictures)
    {
        List<string> parsed = new List<string>();

        if (pictures == null)
            return parsed;

        foreach (var p in pictures)
        {
            var url = p?.large ?? p?.medium;
            if (!string.IsNullOrWhiteSpace(url))
                parsed.Add(url);
        }

        return parsed;
    }


    /// <summary>
    /// Reshapes a search node into the detail shape the repository writes from. Whatever
    /// MAL chose not to return on a list endpoint simply stays null/0 here, which is why
    /// rows built this way are written as partial and left for the nightly sync to finish.
    /// </summary>
    public static MAL_Anime MalNodeToMalAnime(MAL_Node node)
    {
        return new MAL_Anime
        {
            id = node.id,
            title = node.title,
            main_picture = node.main_picture,
            alternative_titles = node.alternative_titles,
            start_date = node.start_date,
            end_date = node.end_date,
            synopsis = node.synopsis,
            mean = node.mean ?? 0,
            rank = node.rank ?? 0,
            popularity = node.popularity ?? 0,
            num_list_users = node.num_list_users ?? 0,
            nsfw = node.nsfw,
            media_type = node.media_type,
            status = node.status,
            genres = node.genres,
            num_episodes = node.num_episodes,
            start_season = node.start_season,
            broadcast = node.broadcast,
            source = node.source,
            average_episode_duration = node.average_episode_duration ?? 0,
            studios = node.studios
        };
    }

    public static Anime MalNodeToAnime(MAL_Node node)
    {
        if (node == null)
            return null;
 
        var anime = new Anime
        {
            MalId = node.id,
            Title = node.title,
            TitleShort = ResolveTitleShort(node),
            TitleRomanized = node.alternative_titles?.en,
            TitleKana = node.alternative_titles?.ja,
            EpisodeCount = node.num_episodes,
            Year = ResolveYear(node),
            OnAir = DateTimeHelper.ParseFlexible(node.start_date) ?? default,
            Season = ResolveSeason(node),
            Poster = node.main_picture?.large ?? node.main_picture?.medium,
            MediaType = ResolveMediaType(node.media_type),
            Synopsis = node.synopsis,
            MalScore = node.mean ?? 0,
            MalRank = node.rank ?? 0,

            LastSynced = DateTime.UtcNow,
        };
 
        return anime;
    }
 
    private static int ResolveYear(MAL_Node node)
    {
        if (node.start_season?.year > 0)
            return node.start_season.year;
 
        var parsedDate = DateTimeHelper.ParseFlexible(node.start_date);
        return parsedDate?.Year ?? 0;
    }
    
    public static string ResolveTitleShort(MAL_Node node)
    {

        string resolvedTitleShort = "";

        if (node.alternative_titles?.synonyms != null)
        {
            resolvedTitleShort = node.alternative_titles.synonyms.MinBy(s => s?.Length ?? int.MaxValue);
        }
        
        return resolvedTitleShort;
    }


    // MAL omits start_season for movies, OVAs and anything unannounced
    private static Season ResolveSeason(MAL_Node node)
    {
        var seasonName = node.start_season?.season;

        Season newSeason = new();
        newSeason.Name = seasonName ?? "unknown";
        newSeason.SeasonId = AniTrakDictionary.ResolveSeasonId(seasonName);

        return newSeason;

    }

    private static MediaType ResolveMediaType(string? malMediaType)
    {
        MediaType newMediaType = new();
        newMediaType.Name = malMediaType ?? "unknown";
        newMediaType.MediaTypeId = AniTrakDictionary.ResolveMediaTypeId(malMediaType);

        return newMediaType;

    }


}