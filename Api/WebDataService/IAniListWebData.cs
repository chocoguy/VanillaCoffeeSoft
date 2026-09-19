using System.Text;
using System.Text.Json;
using Api.Services;
using Microsoft.Extensions.DependencyInjection;
using Model.AniTrak.DataTransfer;

namespace Api.WebDataService;

public enum AniListOutcome
{
    Found,
    NoMatch,
    Failed
}

public readonly record struct AniListCandidates(IReadOnlyList<AniList_Media> Media, AniListOutcome Outcome)
{
    public static AniListCandidates Failed() => new(Array.Empty<AniList_Media>(), AniListOutcome.Failed);
    public static AniListCandidates NoMatch() => new(Array.Empty<AniList_Media>(), AniListOutcome.NoMatch);
}

public readonly record struct AniListSearchBatch(
    IReadOnlyDictionary<string, AniListCandidates> Results,
    int RequestsMade);

public interface IAniListWebData
{
    bool Enabled { get; }
    Task<AniListSearchBatch> SearchManyAsync(IReadOnlyList<string> titles, CancellationToken ct);
    Task<AniListCandidates> SearchPageAsync(string query, int page, int pageSize, CancellationToken ct);
}

public class AniListWebData : IAniListWebData
{
    private const int DefaultChunkSize = 25;
    private const int CandidatesPerTitle = 5;
    private const int MaxPageSize = 50;
    private const string CoreFields =
        "idMal title { romaji english native } synonyms format seasonYear season episodes " +
        "averageScore coverImage { large medium } startDate { year month day }";

    private const string BrowseFields = CoreFields + " description(asHtml: false)";

    private readonly ILogger<AniListWebData> _logger;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IUpstreamRequestGate _gate;
    private readonly int _chunkSize;

    public AniListWebData(
        ILogger<AniListWebData> logger,
        IHttpClientFactory httpFactory,
        [FromKeyedServices("anilist")] IUpstreamRequestGate gate,
        IConfiguration configuration)
    {
        _logger = logger;
        _httpFactory = httpFactory;
        _gate = gate;
        Enabled = configuration.GetValue("AniList:Enabled", true);
        _chunkSize = Math.Clamp(configuration.GetValue("AniList:TitlesPerRequest", DefaultChunkSize), 1, 50);
    }

    public bool Enabled { get; }

    public async Task<AniListSearchBatch> SearchManyAsync(IReadOnlyList<string> titles, CancellationToken ct)
    {
        var results = new Dictionary<string, AniListCandidates>(StringComparer.OrdinalIgnoreCase);

        if (!Enabled || titles.Count == 0)
        {
            foreach (var t in titles)
                results[t] = AniListCandidates.Failed();

            return new AniListSearchBatch(results, 0);
        }

        var distinct = titles
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var requests = 0;

        foreach (var chunk in Chunk(distinct, _chunkSize))
        {
            var chunkResults = await SearchChunkAsync(chunk, ct);
            requests++;

            foreach (var (title, candidates) in chunkResults)
                results[title] = candidates;
        }
        
        foreach (var t in titles)
        {
            if (!results.ContainsKey(t))
                results[t] = AniListCandidates.NoMatch();
        }

        _logger.LogInformation("AniList resolved {Titles} title(s) in {Requests} request(s)", distinct.Count, requests);

        return new AniListSearchBatch(results, requests);
    }

    public async Task<AniListCandidates> SearchPageAsync(string query, int page, int pageSize, CancellationToken ct)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(query))
            return AniListCandidates.Failed();

        var perPage = Math.Clamp(pageSize, 1, MaxPageSize);
        var requestedPage = Math.Max(1, page);

        //No aliases here: this is one search returning many results, the mirror image of the
        //batched path. Same variable discipline though — the query is data, not syntax.
        var document =
            "query ($q: String, $page: Int, $perPage: Int) {\n" +
            "  Page(page: $page, perPage: $perPage) {\n" +
            $"    media(search: $q, type: ANIME, sort: SEARCH_MATCH) {{ {BrowseFields} }}\n" +
            "  }\n}";

        var body = JsonSerializer.Serialize(new
        {
            query = document,
            variables = new { q = query, page = requestedPage, perPage }
        });

        try
        {
            var client = _httpFactory.CreateClient("AniListClient");

            using var res = await _gate.SendAsync(
                client,
                () => new HttpRequestMessage(HttpMethod.Post, string.Empty)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                },
                ct);

            if (res == null)
                return AniListCandidates.Failed();

            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("AniList search for '{Query}' returned {StatusCode}", query, res.StatusCode);
                return AniListCandidates.Failed();
            }

            var payload = await res.Content.ReadFromJsonAsync<AniList_Response>(ct);

            if (payload?.errors is { Count: > 0 })
            {
                _logger.LogWarning("AniList reported {Count} error(s) for '{Query}': {Messages}",
                    payload.errors.Count, query,
                    string.Join("; ", payload.errors.Take(3).Select(e => e.message)));
            }

            if (payload?.data == null || !payload.data.TryGetValue("Page", out var pageResult) || pageResult == null)
                return AniListCandidates.Failed();

            //Entries AniList holds but MAL does not cannot be resolved back to a MAL id, so
            //they are dropped however good the title match.
            var media = (pageResult.media ?? new List<AniList_Media>())
                .Where(m => m?.idMal is > 0)
                .ToList();

            return media.Count == 0
                ? AniListCandidates.NoMatch()
                : new AniListCandidates(media, AniListOutcome.Found);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return AniListCandidates.Failed();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AniList search failed for '{Query}'", query);
            return AniListCandidates.Failed();
        }
    }

    private async Task<Dictionary<string, AniListCandidates>> SearchChunkAsync(List<string> titles, CancellationToken ct)
    {
        var results = new Dictionary<string, AniListCandidates>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var body = BuildRequestBody(titles);
            var client = _httpFactory.CreateClient("AniListClient");

            using var res = await _gate.SendAsync(
                client,
                () => new HttpRequestMessage(HttpMethod.Post, string.Empty)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                },
                ct);

            if (res == null)
                return Fail(titles, results);

            if (!res.IsSuccessStatusCode)
            {
                _logger.LogWarning("AniList search for {Count} title(s) returned {StatusCode}", titles.Count, res.StatusCode);
                return Fail(titles, results);
            }

            var payload = await res.Content.ReadFromJsonAsync<AniList_Response>(ct);

            if (payload == null)
                return Fail(titles, results);

            //A 200 can still carry errors, and can still have filled in some aliases. Log them
            //and keep going rather than discarding data AniList did manage to return.
            if (payload.errors is { Count: > 0 })
            {
                _logger.LogWarning("AniList reported {Count} error(s): {Messages}",
                    payload.errors.Count,
                    string.Join("; ", payload.errors.Take(3).Select(e => e.message)));
            }

            for (var i = 0; i < titles.Count; i++)
            {
                var alias = AliasFor(i);

                if (payload.data == null || !payload.data.TryGetValue(alias, out var page) || page == null)
                {
                    //This alias specifically did not resolve. Not the same as "no such anime".
                    results[titles[i]] = AniListCandidates.Failed();
                    continue;
                }

                //Entries AniList holds but MAL does not have no id to resolve to, so they are
                //unusable here however good the title match.
                var media = (page.media ?? new List<AniList_Media>())
                    .Where(m => m?.idMal is > 0)
                    .ToList();

                results[titles[i]] = media.Count == 0
                    ? AniListCandidates.NoMatch()
                    : new AniListCandidates(media, AniListOutcome.Found);
            }

            return results;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Fail(titles, results);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AniList search failed for {Count} title(s)", titles.Count);
            return Fail(titles, results);
        }
    }

    //Builds one GraphQL document carrying every title in the chunk under its own alias.
    //
    //Titles go in as VARIABLES, never interpolated into the document — the same reason queries
    //in this project use Dapper parameters instead of string-built SQL. A title containing
    //quotes or braces is data, not syntax.
    private static string BuildRequestBody(List<string> titles)
    {
        var variableDefinitions = new List<string>(titles.Count);
        var selections = new List<string>(titles.Count);
        var variables = new Dictionary<string, string>(titles.Count);

        for (var i = 0; i < titles.Count; i++)
        {
            var variable = $"s{i}";

            variableDefinitions.Add($"${variable}: String");
            variables[variable] = titles[i];
            selections.Add(
                $"  {AliasFor(i)}: Page(page: 1, perPage: {CandidatesPerTitle}) {{ " +
                $"media(search: ${variable}, type: ANIME, sort: SEARCH_MATCH) {{ {CoreFields} }} }}");
        }

        var document =
            $"query ({string.Join(", ", variableDefinitions)}) {{\n{string.Join("\n", selections)}\n}}";

        return JsonSerializer.Serialize(new { query = document, variables });
    }

    private static string AliasFor(int index) => $"t{index}";

    private static Dictionary<string, AniListCandidates> Fail(List<string> titles, Dictionary<string, AniListCandidates> results)
    {
        foreach (var title in titles)
            results[title] = AniListCandidates.Failed();

        return results;
    }

    private static IEnumerable<List<string>> Chunk(List<string> source, int size)
    {
        for (var i = 0; i < source.Count; i += size)
            yield return source.GetRange(i, Math.Min(size, source.Count - i));
    }
}
