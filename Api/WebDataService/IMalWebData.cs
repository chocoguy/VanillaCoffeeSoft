using Api.Helpers;
using Api.Services;
using Microsoft.Extensions.DependencyInjection;
using Model.AniTrak.DataTransfer;

namespace Api.WebDataService;

public interface IMalWebData
{
    Task<MAL_Anime?> GetMALAnimeById(string malId);
    Task<MAL_Anime_Search?> GetMALAnimeSearch(string? query, int limit = 12, int offset = 0, CancellationToken ct = default);
    Task<MAL_Anime_Search?> GetMALSeasonalAnime(int year, string season, int limit = 200, int offset = 0, CancellationToken ct = default);
    Task<List<MAL_Recommendation>?> GetMALAnimeRecommendations(string malId);
    Task<List<MAL_RelatedAnime>?> GetMALAnimeRelatedAnime(string malId); 
    Task<List<MAL_Picture>?> GetMALAnimePictures(string malId);
    Task<MalTopHit> GetMALAnimeTopHit(string title, CancellationToken ct);
}

public enum MalLookupOutcome
{
    Found,
    NoMatch,
    Failed
}

public readonly record struct MalTopHit(MAL_Node? Node, MalLookupOutcome Outcome, bool RequestMade);

public class MalWebData : IMalWebData
{
    private const string TopHitFields =
        "alternative_titles,start_date,end_date,start_season,media_type,num_episodes," +
        "synopsis,mean,rank,nsfw,status,source,broadcast,average_episode_duration,genres,studios";
    private const string SearchFields =
        "alternative_titles,start_date,end_date,start_season,media_type,num_episodes," +
        "synopsis,mean,rank,nsfw,status,source,average_episode_duration";
    private const int MinSearchLength = 3;
    private const int TopHitLimit = 5;

    private readonly ILogger<MalWebData> _logger;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IUpstreamRequestGate _gate;


    public MalWebData(
        ILogger<MalWebData> logger,
        IHttpClientFactory httpFactory,
        [FromKeyedServices("mal")] IUpstreamRequestGate gate)
    {
        _logger = logger;
        _httpFactory = httpFactory;
        _gate = gate;
    }

    public async Task<MAL_Anime?> GetMALAnimeById(string malId)
    {
        return await GetMalAnimeFields(malId,
            "id,title,main_picture,alternative_titles,start_date,end_date,synopsis,mean,rank,popularity,num_list_users,num_scoring_users,nsfw,created_at,updated_at,media_type,status,genres,my_list_status,num_episodes,start_season,broadcast,source,average_episode_duration,rating,pictures,background,related_anime,related_manga,recommendations,studios,statistics");
    }

    public async Task<MAL_Anime_Search?> GetMALAnimeSearch(string? query, int limit = 12, int offset = 0, CancellationToken ct = default)
    {
        var pageSize = Math.Clamp(limit, 1, 100);
        var skip = Math.Max(0, offset);

        return await GetAsync<MAL_Anime_Search>(
            $"anime?q={Uri.EscapeDataString(query ?? string.Empty)}&limit={pageSize}&offset={skip}&fields={SearchFields}",
            $"search for '{query}'",
            ct);
    }

    public async Task<MalTopHit> GetMALAnimeTopHit(string title, CancellationToken ct)
    {
        var trimmed = title?.Trim() ?? string.Empty;

        if (trimmed.Length < MinSearchLength)
        {
            _logger.LogInformation("MAL top-hit skipped for '{Title}': shorter than {Min} characters", trimmed, MinSearchLength);
            return new MalTopHit(null, MalLookupOutcome.NoMatch, RequestMade: false);
        }

        var wasCoolingDown = _gate.IsCoolingDown;

        var (search, succeeded) = await TryGetAsync<MAL_Anime_Search>(
            $"anime?q={Uri.EscapeDataString(trimmed)}&limit={TopHitLimit}&fields={TopHitFields}",
            $"top hit for '{trimmed}'",
            ct);

        //A cooling-down gate refuses without sending anything, so that attempt must not be
        //counted against the upstream call tally.
        var requestMade = !wasCoolingDown;

        if (!succeeded)
            return new MalTopHit(null, MalLookupOutcome.Failed, requestMade);

        var candidates = search?.data?
            .Where(d => d?.node != null)
            .Select(d => d.node)
            .ToList();

        if (candidates == null || candidates.Count == 0)
            return new MalTopHit(null, MalLookupOutcome.NoMatch, requestMade);

        return new MalTopHit(ChooseBestMatch(candidates, trimmed), MalLookupOutcome.Found, requestMade);
    }
    
    private static MAL_Node ChooseBestMatch(List<MAL_Node> candidates, string query)
    {
        var best = candidates[0];
        var bestConfidence = TitleMatching.Score(query, TitleFormsOf(candidates[0]));

        foreach (var node in candidates.Skip(1))
        {
            var confidence = TitleMatching.Score(query, TitleFormsOf(node));

            if (confidence > bestConfidence)
            {
                best = node;
                bestConfidence = confidence;
            }
        }

        return best;
    }

    private static IEnumerable<string?> TitleFormsOf(MAL_Node node)
    {
        yield return node.title;
        yield return node.alternative_titles?.en;
        yield return node.alternative_titles?.ja;

        foreach (var synonym in node.alternative_titles?.synonyms ?? new List<string>())
            yield return synonym;
    }

    public async Task<MAL_Anime_Search?> GetMALSeasonalAnime(int year, string season, int limit = 200, int offset = 0, CancellationToken ct = default)
    {
        var pageSize = Math.Clamp(limit, 1, 500);
        var skip = Math.Max(0, offset);

        return await GetAsync<MAL_Anime_Search>(
            $"anime/season/{year}/{season}?limit={pageSize}&offset={skip}&fields={SearchFields}&sort=anime_num_list_users",
            $"seasonal for {season} {year} (offset {skip})",
            ct);
    }

    public async Task<List<MAL_Recommendation>?> GetMALAnimeRecommendations(string malId)
    {
        var malAnime = await GetMalAnimeFields(malId, "recommendations");
        return malAnime?.recommendations;
    }

    public async Task<List<MAL_RelatedAnime>?> GetMALAnimeRelatedAnime(string malId)
    {
        var malAnime = await GetMalAnimeFields(malId, "related_anime");
        return malAnime?.related_anime;
    }

    public async Task<List<MAL_Picture>?> GetMALAnimePictures(string malId)
    {
        var malAnime = await GetMalAnimeFields(malId, "pictures");
        return malAnime?.pictures;
    }

    private async Task<MAL_Anime?> GetMalAnimeFields(string malId, string fields)
    {
        return await GetAsync<MAL_Anime>(
            $"anime/{Uri.EscapeDataString(malId)}?fields={fields}",
            $"anime id '{malId}'",
            CancellationToken.None);
    }


    private async Task<T?> GetAsync<T>(string relativeUrl, string description, CancellationToken ct) where T : class
    {
        return (await TryGetAsync<T>(relativeUrl, description, ct)).Value;
    }
    
    private async Task<(T? Value, bool Succeeded)> TryGetAsync<T>(string relativeUrl, string description, CancellationToken ct) where T : class
    {
        try
        {
            var client = _httpFactory.CreateClient("MalClient");
            using var res = await _gate.SendAsync(client, relativeUrl, ct);

            if (res == null)
                return (null, false);

            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("MAL {Description} returned {StatusCode}", description, res.StatusCode);
                return (null, false);
            }

            return (await res.Content.ReadFromJsonAsync<T>(ct), true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            //The caller gave up (client disconnected, host shutting down). Not an error.
            return (null, false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return (null, false);
        }
    }
}
