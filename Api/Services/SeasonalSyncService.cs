using Api.SQLService;
using Api.WebDataService;
using Model.AniTrak.DataTransfer;

namespace Api.Services;

public sealed class SeasonalSyncResult
{
    public int Listed { get; set; }
    public int AlreadyStored { get; set; }
    public int Added { get; set; }
    public int Updated { get; set; }
    public int Failed { get; set; }
}


public sealed class SeasonalSyncService : BackgroundService
{
    private static readonly TimeOnly RunAt = new(8, 0);
    private static readonly int[] RunMonths = { 1, 4, 7, 10 };
    private static readonly TimeSpan MaxSleepSlice = TimeSpan.FromHours(1);
    private const int PageSize = 200;
    private const int MaxPages = 10;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SeasonalSyncService> _logger;

    public SeasonalSyncService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<SeasonalSyncService> logger)
    {
        _scopeFactory = scopeFactory;
        _configuration = configuration;
        _logger = logger;
    }

    private TimeSpan DelayBetweenCalls =>
        TimeSpan.FromMilliseconds(Math.Max(0, _configuration.GetValue("Mal:SeasonalSyncDelayMs", 2000)));

    private bool Enabled => _configuration.GetValue("Mal:SeasonalSyncEnabled", true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var nextRun = NextRunUtc(DateTime.UtcNow);

            _logger.LogInformation("Next seasonal sync scheduled for {RunTime:u} ({Season} {Year})",
                nextRun, SeasonOf(nextRun), nextRun.Year);

            if (!await SleepUntilAsync(nextRun, stoppingToken))
                return;

            if (!Enabled)
            {
                _logger.LogInformation("Seasonal sync is disabled; skipping {Season} {Year}",
                    SeasonOf(nextRun), nextRun.Year);

                if (!await SleepUntilAsync(nextRun.AddMinutes(1), stoppingToken))
                    return;

                continue;
            }

            await SyncSeasonAsync(nextRun.Year, SeasonOf(nextRun), stoppingToken);
        }
    }
    
    private async Task<bool> SleepUntilAsync(DateTime targetUtc, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var remaining = targetUtc - DateTime.UtcNow;

            if (remaining <= TimeSpan.Zero)
                return true;

            try
            {
                await Task.Delay(remaining < MaxSleepSlice ? remaining : MaxSleepSlice, stoppingToken);
            }
            catch (TaskCanceledException)
            {
                return false;
            }
        }

        return false;
    }

    internal static DateTime NextRunUtc(DateTime nowUtc)
    {
        for (var year = nowUtc.Year; year <= nowUtc.Year + 1; year++)
        {
            foreach (var month in RunMonths)
            {
                var candidate = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc) + RunAt.ToTimeSpan();
                if (candidate > nowUtc)
                    return candidate;
            }
        }
        
        throw new InvalidOperationException("Could not determine the next seasonal sync time");
    }

    internal static string SeasonOf(DateTime runUtc) => Api.Helpers.MalDataHelper.ResolveSeasonName(runUtc);
    
    public async Task<SeasonalSyncResult> SyncSeasonAsync(int year, string season, CancellationToken stoppingToken)
    {
        var result = new SeasonalSyncResult();

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IAnimeRespository>();
            var malWebData = scope.ServiceProvider.GetRequiredService<IMalWebData>();

            _logger.LogInformation("Seasonal sync starting for {Season} {Year}", season, year);

            var fromMal = await CollectSeasonMalIdsAsync(malWebData, year, season, stoppingToken);
            var local = await repository.GetSeasonalAsync(year, season) ?? Enumerable.Empty<Model.AniTrak.Anime>();
            var localIds = local.Select(a => a.MalId).Where(id => id > 0).ToHashSet();

            var targets = new HashSet<int>(fromMal);
            targets.UnionWith(localIds);

            result.Listed = fromMal.Count;
            result.AlreadyStored = localIds.Count;

            if (targets.Count == 0)
            {
                _logger.LogWarning("Seasonal sync for {Season} {Year}: nothing to do (MAL returned nothing and nothing is stored)",
                    season, year);
                return result;
            }

            _logger.LogInformation(
                "Seasonal sync for {Season} {Year}: {Total} anime to sync ({FromMal} listed by MAL, {Local} stored locally, {New} new)",
                season, year, targets.Count, fromMal.Count, localIds.Count, targets.Count - localIds.Count);

            var retry = await SyncEachAsync(repository, malWebData, targets, localIds, result, stoppingToken);
            
            if (retry.Count > 0 && !stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation("Seasonal sync: retrying {Count} failed record(s)", retry.Count);

                result.Failed = 0;
                var stillFailing = await SyncEachAsync(repository, malWebData, retry, localIds, result, stoppingToken);

                foreach (var malId in stillFailing)
                    _logger.LogWarning("Seasonal sync: giving up on MAL id '{MalId}'", malId);
            }

            _logger.LogInformation(
                "Seasonal sync finished for {Season} {Year}: {Added} added, {Updated} updated, {Failed} failed",
                season, year, result.Added, result.Updated, result.Failed);
        }
        catch (TaskCanceledException)
        {
            //host shutting down mid-run
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Seasonal sync run failed for {Season} {Year}", season, year);
        }

        return result;
    }
    
    private async Task<List<int>> SyncEachAsync(
        IAnimeRespository repository,
        IMalWebData malWebData,
        IEnumerable<int> malIds,
        HashSet<int> localIds,
        SeasonalSyncResult result,
        CancellationToken stoppingToken)
    {
        var failures = new List<int>();

        foreach (var malId in malIds)
        {
            if (stoppingToken.IsCancellationRequested)
                break;

            var existed = localIds.Contains(malId);
            var malAnime = await malWebData.GetMALAnimeById(malId.ToString());

            if (malAnime == null || await repository.AddEditAsync(malAnime) == null)
            {
                _logger.LogWarning("Seasonal sync: failed to sync MAL id '{MalId}'", malId);
                result.Failed++;
                failures.Add(malId);
            }
            else if (existed)
            {
                result.Updated++;
            }
            else
            {
                result.Added++;
            }
            
            await Task.Delay(DelayBetweenCalls, stoppingToken);
        }

        return failures;
    }
    
    private async Task<HashSet<int>> CollectSeasonMalIdsAsync(
        IMalWebData malWebData, int year, string season, CancellationToken ct)
    {
        var ids = new HashSet<int>();

        for (var page = 0; page < MaxPages; page++)
        {
            if (ct.IsCancellationRequested)
                break;

            var result = await malWebData.GetMALSeasonalAnime(year, season, PageSize, page * PageSize, ct);
            var data = result?.data;

            if (data == null || data.Count == 0)
                break;

            foreach (var datum in data)
            {
                var node = datum?.node;

                if (node == null || node.id <= 0)
                    continue;

                if (IsInSeason(node, year, season))
                    ids.Add(node.id);
            }

            if (data.Count < PageSize)
                break;
        }

        return ids;
    }

    private static bool IsInSeason(MAL_Node node, int year, string season)
    {
        return node.start_season != null
               && node.start_season.year == year
               && string.Equals(node.start_season.season, season, StringComparison.OrdinalIgnoreCase);
    }
}
