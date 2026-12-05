using Api.Helpers;
using Api.Services;
using Api.SQLService;
using Api.WebDataService;
using Microsoft.AspNetCore.Mvc;
using Model.AniTrak;
using Model.AniTrak.DataTransfer;


namespace Api.Controllers;


[ApiController]
[Route("api/[controller]")]
public class AniTrakController : ControllerBase
{
    private const int MaxBatchTitles = 100;
    private readonly IAnimeRespository _animeRepository;
    private readonly IMalWebData _malWebData;
    private readonly IAniListWebData _aniList;
    private readonly IBatchAnimeSearchService _batchSearch;
    private readonly ILogger<AniTrakController> _logger;
    private readonly IConfiguration _configuration;

    public AniTrakController(IAnimeRespository animeRepository, ILogger<AniTrakController> logger,  IMalWebData malWebData, IConfiguration configuration, IBatchAnimeSearchService batchSearch, IAniListWebData aniList)
    {
        _animeRepository = animeRepository;
        _logger = logger;
        _malWebData = malWebData;
        _configuration = configuration;
        _batchSearch = batchSearch;
        _aniList = aniList;
    }

    [HttpGet("Anime/{aniId}")]
    public async Task<ActionResult<Anime>> GetById(int aniId)
    {
        try
        {
            var anime = await _animeRepository.GetByIdAsync(aniId);

            if (anime == null)
                return NotFound();

            return Ok(anime);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return Problem();
        }
    }


    //Local first, then AniList, then MAL search
    //AniList gives us good search results, This route writes no data
    [HttpGet("Anime/search")]
    public async Task<ActionResult<IEnumerable<Anime>>> SearchAnime([FromHeader(Name = "X-Sync-Password")] string? password, string? q = null, int page = 1, int pageSize = 20, CancellationToken ct = default)
    {
        try
        {
            
            var syncPassword = _configuration.GetSection("SyncPassword").Value;

            if (string.IsNullOrEmpty(syncPassword) || password != syncPassword)
            {
                _logger.LogWarning($"Unauthorized Search");
                return Unauthorized();
            }
            
            var anime = await _animeRepository.SearchAsync(q, page, pageSize);

            if (anime != null && anime.Any())
            {
                _logger.LogInformation($"Found {anime.Count()} anime locally");
                return Ok(anime);
            }
            
            if (string.IsNullOrWhiteSpace(q))
                return Ok(Array.Empty<Anime>());

            _logger.LogInformation($"Could not find anime locally, using AniList...");
            var aniListResults = await _aniList.SearchPageAsync(q, page, pageSize, ct);

            if (aniListResults.Outcome == AniListOutcome.Found)
            {
                var resolved = AniListDataHelper.ToAnime(aniListResults.Media);
                _logger.LogInformation($"Found {resolved.Count} anime via AniList");
                return Ok(resolved);
            }

            _logger.LogInformation($"AniList returned {aniListResults.Outcome}, falling back to MAL...");
            var malAnime = await _malWebData.GetMALAnimeSearch(q, pageSize, (Math.Max(1, page) - 1) * pageSize, ct);

            if (malAnime == null)
            {
                if (aniListResults.Outcome == AniListOutcome.NoMatch)
                {
                    _logger.LogInformation("No anime found");
                    return Ok(Array.Empty<Anime>());
                }

                _logger.LogWarning($"Both AniList and MAL failed");
                return Problem();
            }

            var translatedAnime = MalDataHelper.MalAnimeSearchToDbAnimeSearch(malAnime);
            _logger.LogInformation($"Found {translatedAnime.Count()} anime via MAL");
            return Ok(translatedAnime);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return Problem();
        }
    }
    
    [HttpPost("Anime/search/batch")]
    public async Task<ActionResult<BatchAnimeSearchResponse>> SearchAnimeBatch(
        [FromBody] BatchAnimeSearchRequest request,
        [FromHeader(Name = "X-Sync-Password")] string? password,
        CancellationToken ct)
    {
        try
        {
            var syncPassword = _configuration.GetSection("SyncPassword").Value;

            if (string.IsNullOrEmpty(syncPassword) || password != syncPassword)
            {
                _logger.LogWarning($"Unauthorized batch search");
                return Unauthorized();
            }

            if (request?.Titles == null || request.Titles.Count == 0)
                return BadRequest("Titles is required and must contain at least one title.");
            
            if (request.Titles.Count > MaxBatchTitles)
                return BadRequest($"Too many titles: {request.Titles.Count}. The maximum is {MaxBatchTitles} per request.");

            var response = await _batchSearch.SearchAsync(request.Titles, ct);

            return Ok(response);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return Problem();
        }
    }

    
    //Like the regular search route, but the local DB is never used
    [HttpGet("Anime/search/forceweb")]
    public async Task<ActionResult<IEnumerable<Anime>>> SearchAnimeForceWeb([FromHeader(Name = "X-Sync-Password")] string? password, string? q = null, int page = 1, int pageSize = 20, CancellationToken ct = default)
    {
        try
        {
            
            var syncPassword = _configuration.GetSection("SyncPassword").Value;

            if (string.IsNullOrEmpty(syncPassword) || password != syncPassword)
            {
                _logger.LogWarning($"Unauthorized web search");
                return Unauthorized();
            }

            if (string.IsNullOrWhiteSpace(q))
                return BadRequest("q is required.");

            var aniListResults = await _aniList.SearchPageAsync(q, page, pageSize, ct);

            if (aniListResults.Outcome == AniListOutcome.Found)
            {
                var resolved = AniListDataHelper.ToAnime(aniListResults.Media);
                _logger.LogInformation($"Found {resolved.Count} anime via AniList");
                Response.Headers["X-Resolved-Via"] = "AniList";
                return Ok(resolved);
            }

            _logger.LogInformation($"AniList returned {aniListResults.Outcome}, falling back to MAL...");
            
            var malAnime = await _malWebData.GetMALAnimeSearch(q, pageSize, (Math.Max(1, page) - 1) * pageSize, ct);

            if (malAnime == null)
            {
                if (aniListResults.Outcome == AniListOutcome.NoMatch)
                {
                    _logger.LogInformation("No anime found");
                    Response.Headers["X-Resolved-Via"] = "AniList";
                    return Ok(Array.Empty<Anime>());
                }

                _logger.LogWarning($"Both AniList and MAL failed");
                return Problem();
            }

            var translatedAnime = MalDataHelper.MalAnimeSearchToDbAnimeSearch(malAnime);
            _logger.LogInformation($"Found {translatedAnime.Count()} anime via MAL");
            Response.Headers["X-Resolved-Via"] = "MalSearch";
            return Ok(translatedAnime);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return StatusCode(499);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return Problem();
        }
    }

    [HttpGet("Anime/seasonal")]
    public async Task<ActionResult<IEnumerable<Anime>>> GetSeasonalAnime()
    {
        try
        {
            var now = DateTime.UtcNow;
            var year = now.Year;
            var season = MalDataHelper.ResolveSeasonName(now);

            var seasonalAnime = await _animeRepository.GetSeasonalAsync(year, season);

            if (seasonalAnime == null || !seasonalAnime.Any())
            {
                _logger.LogInformation($"No local anime for {season} {year}, using MAL...");
                var malSeasonal = await _malWebData.GetMALSeasonalAnime(year, season);

                if (malSeasonal == null)
                    return Problem();

                var translatedAnime = MalDataHelper.MalSeasonalAnimeToDbAnime(malSeasonal, year, season);
                _logger.LogInformation($"Found {translatedAnime.Count} MAL anime for {season} {year}");
                return Ok(translatedAnime);
            }

            _logger.LogInformation($"Found {seasonalAnime.Count()} anime for {season} {year}");
            return Ok(seasonalAnime);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return Problem();
        }
    }

    [HttpGet("Anime/{malId}/sync")]
    public async Task<ActionResult<int>> SyncToDB(int malId, [FromHeader(Name = "X-Sync-Password")] string? password)
    {
        try
        {
            var syncPassword = _configuration.GetSection("SyncPassword").Value;

            if (string.IsNullOrEmpty(syncPassword) || password != syncPassword)
            {
                _logger.LogWarning($"Unauthorized sync attempt for MAL id '{malId}'");
                return Unauthorized();
            }

            var malAnime = await _malWebData.GetMALAnimeById(malId.ToString());

            if (malAnime == null)
            {
                _logger.LogWarning($"Could not retrieve MAL id '{malId}' for sync");
                return NotFound();
            }

            var animeId = await _animeRepository.AddEditAsync(malAnime);

            if (animeId == null)
            {
                _logger.LogError($"Failed to sync MAL id '{malId}' to the database");
                return Problem();
            }

            _logger.LogInformation($"Synced MAL id '{malId}' ('{malAnime.title}') to the database as AnimeId '{animeId}'");
            return Ok(animeId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return Problem();
        }
    }

    [HttpGet("Anime/{malId}/recommendations")]
    public async Task<ActionResult<IEnumerable<ParsedReccomendedAnime>>> GetRecommendations(int malId, [FromHeader(Name = "X-Sync-Password")] string? password)
    {
        try
        {
            
            var syncPassword = _configuration.GetSection("SyncPassword").Value;

            if (string.IsNullOrEmpty(syncPassword) || password != syncPassword)
            {
                _logger.LogWarning($"Unauthorized recommendations for MAL id '{malId}'");
                return Unauthorized();
            }
            
            var recommendations = await _malWebData.GetMALAnimeRecommendations(malId.ToString());

            if (recommendations == null)
                return NotFound();

            var parsed = MalDataHelper.MalRecommendationsToParsed(recommendations);
            _logger.LogInformation($"Found {parsed.Count} recommendations for MAL id '{malId}'");
            return Ok(parsed);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return Problem();
        }
    }

    [HttpGet("Anime/{malId}/related")]
    public async Task<ActionResult<IEnumerable<ParsedRelatedAnime>>> GetRelatedAnime(int malId, [FromHeader(Name = "X-Sync-Password")] string? password)
    {
        try
        {
            var syncPassword = _configuration.GetSection("SyncPassword").Value;

            if (string.IsNullOrEmpty(syncPassword) || password != syncPassword)
            {
                _logger.LogWarning($"Unauthorized related anime for MAL id '{malId}'");
                return Unauthorized();
            }
            
            
            var relatedAnime = await _malWebData.GetMALAnimeRelatedAnime(malId.ToString());

            if (relatedAnime == null)
                return NotFound();

            var parsed = MalDataHelper.MalRelatedAnimeToParsed(relatedAnime);
            _logger.LogInformation($"Found {parsed.Count} related anime for MAL id '{malId}'");
            return Ok(parsed);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return Problem();
        }
    }

    [HttpGet("Anime/{malId}/pictures")]
    public async Task<ActionResult<IEnumerable<string>>> GetPictures(int malId, [FromHeader(Name = "X-Sync-Password")] string? password)
    {
        try
        {
            
            var syncPassword = _configuration.GetSection("SyncPassword").Value;

            if (string.IsNullOrEmpty(syncPassword) || password != syncPassword)
            {
                _logger.LogWarning($"Unauthorized pictures for MAL id '{malId}'");
                return Unauthorized();
            }
            
            var pictures = await _malWebData.GetMALAnimePictures(malId.ToString());

            if (pictures == null)
                return NotFound();

            var parsed = MalDataHelper.MalPicturesToStrings(pictures);
            _logger.LogInformation($"Found {parsed.Count} pictures for MAL id '{malId}'");
            return Ok(parsed);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, ex.Message);
            return Problem();
        }
    }
}