using Api.Helpers;
using Api.SQLService;
using Api.WebDataService;
using Model.AniTrak;
using Model.AniTrak.DataTransfer;

namespace Api.Services;

public interface IBatchAnimeSearchService
{
    Task<BatchAnimeSearchResponse> SearchAsync(IReadOnlyList<string> titles, CancellationToken ct);
}

public sealed class BatchAnimeSearchService : IBatchAnimeSearchService
{
    private const TitleMatchConfidence StoreThreshold = TitleMatchConfidence.Strong;

    private readonly IAnimeRespository _repository;
    private readonly IAnimeTitleResolver _resolver;
    private readonly IMalWebData _malWebData;
    private readonly ILogger<BatchAnimeSearchService> _logger;
    private readonly int _malCallBudget;

    public BatchAnimeSearchService(
        IAnimeRespository repository,
        IAnimeTitleResolver resolver,
        IMalWebData malWebData,
        IConfiguration configuration,
        ILogger<BatchAnimeSearchService> logger)
    {
        _repository = repository;
        _resolver = resolver;
        _malWebData = malWebData;
        _logger = logger;
        _malCallBudget = Math.Max(0, configuration.GetValue("Mal:BatchCallBudget", 25));
    }

    public async Task<BatchAnimeSearchResponse> SearchAsync(IReadOnlyList<string> titles, CancellationToken ct)
    {
        var response = new BatchAnimeSearchResponse();
        var normalized = titles.Select(t => t?.Trim() ?? string.Empty).ToList();

        var distinct = normalized
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        
        var localMatches = await _repository.FindLocalMatchesAsync(distinct);

        var resolved = new Dictionary<string, BatchAnimeSearchResult>(StringComparer.OrdinalIgnoreCase);
        var misses = new List<string>();

        foreach (var title in distinct)
        {
            if (localMatches.TryGetValue(title, out var local))
            {
                resolved[title] = new BatchAnimeSearchResult
                {
                    Query = title,
                    Anime = local,
                    Source = AnimeMatchSource.Local,
                    ResolvedVia = AnimeResolvedVia.Local,
                    Confidence = AnimeMatchConfidence.Exact
                };
                continue;
            }

            misses.Add(title);
        }

        if (misses.Count > 0)
        {
            var resolutions = await _resolver.ResolveManyAsync(misses, _malCallBudget, ct);

            response.AniListRequestsMade = resolutions.AniListRequests;
            response.MalCallsMade = resolutions.MalCalls;
            response.MalBudgetExhausted = resolutions.BudgetExhausted;

            foreach (var title in misses)
            {
                resolutions.Results.TryGetValue(title, out var resolution);
                resolved[title] = await MaterializeAsync(title, resolution, response, ct);
            }
        }

        foreach (var (original, trimmed) in titles.Zip(normalized))
        {
            if (trimmed.Length == 0)
            {
                response.Results.Add(new BatchAnimeSearchResult
                {
                    Query = original ?? string.Empty,
                    Source = AnimeMatchSource.NotFound
                });
                continue;
            }
            
            var hit = resolved[trimmed];
            response.Results.Add(new BatchAnimeSearchResult
            {
                Query = original ?? string.Empty,
                Anime = hit.Anime,
                Source = hit.Source,
                ResolvedVia = hit.ResolvedVia,
                Confidence = hit.Confidence,
                Stored = hit.Stored
            });
        }

        response.LocalHits = response.Results.Count(r => r.Source == AnimeMatchSource.Local);
        response.MalHits = response.Results.Count(r => r.Source == AnimeMatchSource.Mal);
        response.Unconfirmed = response.Results.Count(r => r.Source == AnimeMatchSource.Unconfirmed);
        response.NotFound = response.Results.Count(r => r.Source == AnimeMatchSource.NotFound);
        response.Unavailable = response.Results.Count(r => r.Source == AnimeMatchSource.Unavailable);

        _logger.LogInformation(
            "Batch search: {Titles} title(s), {Distinct} distinct, {Local} local, {Mal} stored, {Unconfirmed} unconfirmed, {NotFound} not found, {Unavailable} unavailable ({AniList} AniList request(s), {MalCalls} MAL call(s))",
            response.Results.Count, distinct.Count, response.LocalHits, response.MalHits,
            response.Unconfirmed, response.NotFound, response.Unavailable,
            response.AniListRequestsMade, response.MalCallsMade);

        return response;
    }
    
    private async Task<BatchAnimeSearchResult> MaterializeAsync(
        string title, TitleResolution? resolution, BatchAnimeSearchResponse response, CancellationToken ct)
    {
        var result = new BatchAnimeSearchResult { Query = title };

        if (resolution == null || resolution.Outcome == TitleResolutionOutcome.Unavailable)
        {
            result.Source = AnimeMatchSource.Unavailable;
            result.ResolvedVia = AnimeResolvedVia.None;
            return result;
        }

        if (resolution.Outcome == TitleResolutionOutcome.NotFound || resolution.MalId <= 0)
        {
            result.Source = AnimeMatchSource.NotFound;
            result.ResolvedVia = AnimeResolvedVia.None;
            return result;
        }

        result.ResolvedVia = ViaOf(resolution.Via);
        result.Confidence = ConfidenceOf(resolution.Confidence);

        if (resolution.Confidence < StoreThreshold)
        {
            result.Source = AnimeMatchSource.Unconfirmed;
            result.Anime = resolution.Preview;
            return result;
        }
        
        var malAnime = await _malWebData.GetMALAnimeById(resolution.MalId.ToString());
        response.MalCallsMade++;

        if (malAnime == null)
        {
            _logger.LogWarning("Resolved '{Title}' to MAL id {MalId} but could not fetch it", title, resolution.MalId);
            result.Source = AnimeMatchSource.Unavailable;
            result.Anime = resolution.Preview;
            response.MalBudgetExhausted = true;
            return result;
        }
        
        var animeId = await _repository.AddEditAsync(malAnime);

        result.Source = AnimeMatchSource.Mal;
        result.Anime = animeId == null ? null : await _repository.GetByMalIdAsync(resolution.MalId);
        result.Stored = animeId != null && result.Anime != null;

        if (result.Anime == null)
        {
            _logger.LogWarning("Stored MAL id {MalId} but could not read it back", resolution.MalId);
            result.Anime = resolution.Preview;
        }

        return result;
    }

    private static AnimeResolvedVia ViaOf(ResolvedVia via) => via switch
    {
        ResolvedVia.AniList => AnimeResolvedVia.AniList,
        ResolvedVia.MalSearch => AnimeResolvedVia.MalSearch,
        _ => AnimeResolvedVia.None
    };

    private static AnimeMatchConfidence ConfidenceOf(TitleMatchConfidence confidence) => confidence switch
    {
        TitleMatchConfidence.Exact => AnimeMatchConfidence.Exact,
        TitleMatchConfidence.Strong => AnimeMatchConfidence.Strong,
        TitleMatchConfidence.Weak => AnimeMatchConfidence.Weak,
        _ => AnimeMatchConfidence.None
    };
}
