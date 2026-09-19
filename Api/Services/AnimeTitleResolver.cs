using Api.Helpers;
using Api.WebDataService;
using Model.AniTrak;
using Model.AniTrak.DataTransfer;

namespace Api.Services;

public enum ResolvedVia
{
    None,
    AniList,
    MalSearch
}

public enum TitleResolutionOutcome
{
    Resolved,
    NotFound,
    Unavailable
}

public sealed class TitleResolution
{
    public string Query { get; init; } = string.Empty;
    public int MalId { get; init; }
    public TitleMatchConfidence Confidence { get; init; }
    public ResolvedVia Via { get; init; }
    public TitleResolutionOutcome Outcome { get; init; }
    public Anime? Preview { get; init; }
}

public sealed class TitleResolutionBatch
{
    public Dictionary<string, TitleResolution> Results { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int AniListRequests { get; set; }
    public int MalCalls { get; set; }
    public bool BudgetExhausted { get; set; }
}

public interface IAnimeTitleResolver
{
    Task<TitleResolutionBatch> ResolveManyAsync(IReadOnlyList<string> titles, int malFallbackBudget, CancellationToken ct);
}


public sealed class AnimeTitleResolver : IAnimeTitleResolver
{
    private readonly IAniListWebData _aniList;
    private readonly IMalWebData _malWebData;
    private readonly ILogger<AnimeTitleResolver> _logger;

    public AnimeTitleResolver(IAniListWebData aniList, IMalWebData malWebData, ILogger<AnimeTitleResolver> logger)
    {
        _aniList = aniList;
        _malWebData = malWebData;
        _logger = logger;
    }

    public async Task<TitleResolutionBatch> ResolveManyAsync(IReadOnlyList<string> titles, int malFallbackBudget, CancellationToken ct)
    {
        var batch = new TitleResolutionBatch();

        if (titles.Count == 0)
            return batch;

        var needsMalFallback = new List<string>();

        var aniListBatch = await _aniList.SearchManyAsync(titles, ct);
        batch.AniListRequests = aniListBatch.RequestsMade;

        foreach (var title in titles)
        {
            if (!aniListBatch.Results.TryGetValue(title, out var candidates))
            {
                needsMalFallback.Add(title);
                continue;
            }

            switch (candidates.Outcome)
            {
                case AniListOutcome.Found:
                    var resolution = ResolveFromAniList(title, candidates.Media);
                    if (resolution.Confidence >= TitleMatchConfidence.Strong)
                    {
                        batch.Results[title] = resolution;
                    }
                    else
                    {
                        batch.Results[title] = resolution;
                        needsMalFallback.Add(title);
                    }
                    break;

                case AniListOutcome.NoMatch:
                    needsMalFallback.Add(title);
                    break;

                default:
                    needsMalFallback.Add(title);
                    break;
            }
        }

        await ApplyMalFallbackAsync(batch, needsMalFallback, malFallbackBudget, ct);
        
        foreach (var title in titles)
        {
            if (!batch.Results.ContainsKey(title))
            {
                batch.Results[title] = new TitleResolution
                {
                    Query = title,
                    Outcome = TitleResolutionOutcome.Unavailable,
                    Via = ResolvedVia.None
                };
            }
        }

        _logger.LogInformation(
            "Resolver: {Titles} title(s) via {AniListRequests} AniList request(s) and {MalCalls} MAL call(s)",
            titles.Count, batch.AniListRequests, batch.MalCalls);

        return batch;
    }

    private async Task ApplyMalFallbackAsync(TitleResolutionBatch batch, List<string> titles, int budget, CancellationToken ct)
    {
        foreach (var title in titles)
        {
            if (ct.IsCancellationRequested)
                return;

            batch.Results.TryGetValue(title, out var existing);

            if (batch.MalCalls >= budget)
            {
                if (existing == null)
                {
                    batch.Results[title] = new TitleResolution
                    {
                        Query = title,
                        Outcome = TitleResolutionOutcome.Unavailable,
                        Via = ResolvedVia.None
                    };
                }

                batch.BudgetExhausted = true;
                continue;
            }

            var hit = await _malWebData.GetMALAnimeTopHit(title, ct);

            if (hit.RequestMade)
                batch.MalCalls++;

            if (hit.Outcome == MalLookupOutcome.Found && hit.Node != null)
            {
                var malResolution = ResolveFromMal(title, hit.Node);
                
                if (existing == null || malResolution.Confidence > existing.Confidence)
                    batch.Results[title] = malResolution;

                continue;
            }

            if (existing != null)
                continue;

            batch.Results[title] = new TitleResolution
            {
                Query = title,
                Via = ResolvedVia.None,
                Outcome = hit.Outcome == MalLookupOutcome.NoMatch
                    ? TitleResolutionOutcome.NotFound
                    : TitleResolutionOutcome.Unavailable
            };

            if (hit.Outcome == MalLookupOutcome.Failed)
                batch.BudgetExhausted = true;
        }
    }

    private static TitleResolution ResolveFromAniList(string title, IReadOnlyList<AniList_Media> media)
    {
        AniList_Media? best = null;
        var bestConfidence = TitleMatchConfidence.None;

        foreach (var candidate in media)
        {
            var confidence = TitleMatching.Score(title, TitleFormsOf(candidate));

            //Strictly greater, so ties keep AniList's own SEARCH_MATCH ordering.
            if (best == null || confidence > bestConfidence)
            {
                best = candidate;
                bestConfidence = confidence;
            }
        }

        return new TitleResolution
        {
            Query = title,
            MalId = best?.idMal ?? 0,
            Confidence = bestConfidence,
            Via = ResolvedVia.AniList,
            Outcome = TitleResolutionOutcome.Resolved,
            Preview = best == null ? null : PreviewOf(best)
        };
    }

    private static TitleResolution ResolveFromMal(string title, MAL_Node node)
    {
        return new TitleResolution
        {
            Query = title,
            MalId = node.id,
            Confidence = TitleMatching.Score(title, MalTitleFormsOf(node)),
            Via = ResolvedVia.MalSearch,
            Outcome = TitleResolutionOutcome.Resolved,
            Preview = MalDataHelper.MalNodeToAnime(node)
        };
    }

    private static IEnumerable<string?> TitleFormsOf(AniList_Media media)
    {
        yield return media.title?.romaji;
        yield return media.title?.english;
        yield return media.title?.native;

        foreach (var synonym in media.synonyms ?? new List<string>())
            yield return synonym;
    }

    private static IEnumerable<string?> MalTitleFormsOf(MAL_Node node)
    {
        yield return node.title;
        yield return node.alternative_titles?.en;
        yield return node.alternative_titles?.ja;

        foreach (var synonym in node.alternative_titles?.synonyms ?? new List<string>())
            yield return synonym;
    }
    
    private static Anime PreviewOf(AniList_Media media) => AniListDataHelper.ToAnime(media);
}
