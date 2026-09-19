using Api.Gtfs;
using Api.SQLService;
using Api.WebDataService;

namespace Api.Services;

public sealed class BlueTrainsRealtimeSyncService : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMinutes(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BlueTrainsRealtimeSyncService> _logger;


    public BlueTrainsRealtimeSyncService(IServiceScopeFactory scopeFactory, ILogger<BlueTrainsRealtimeSyncService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    //runs every minute
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);

        await EnsureSchema(stoppingToken);
        await PollAsync(stoppingToken);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await PollAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // host shutting down
        }
    }

    //The realtime database has no migration runner of its own, so provision it once here
    //before the first poll rather than depending on someone having run BTRealTime.sql.
    private async Task EnsureSchema(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IBlueTrainsRealtimeRepository>();
            await repository.EnsureSchemaAsync();
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // host shutting down mid-run
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Realtime schema check failed; polling anyway");
        }
    }

    //Each feed gets its own try/catch: one of them failing must not cost the other its poll.
    private async Task PollAsync(CancellationToken stoppingToken)
    {
        await SyncAlerts(stoppingToken);
        await SyncTripUpdates(stoppingToken);
    }

    private async Task SyncAlerts(CancellationToken stoppingToken)
    {
        var observedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var metra = scope.ServiceProvider.GetRequiredService<IMetraWebData>();
            var repository = scope.ServiceProvider.GetRequiredService<IBlueTrainsRealtimeRepository>();

            var feed = await metra.GetAlerts(stoppingToken);

            if (feed == null)
            {
                _logger.LogWarning("Alert sync: feed unavailable, keeping current alerts");
                await repository.RecordFeedFailureAsync(BlueTrainsRealtimeRepository.AlertsFeed, observedAt);
                return;
            }

            var alerts = GtfsAlertParser.Parse(feed, observedAt, msg => _logger.LogWarning("Alert sync: {Message}", msg));
            var result = await repository.SyncAlertsAsync(alerts, observedAt, (long)feed.Header.Timestamp);

            _logger.LogInformation(
                "Alert sync applied feed stamped {FeedTimestamp}: {Applied} alerts live, {Cleared} cleared",
                feed.Header.Timestamp, result.Applied, result.Cleared);
        }
        catch (OperationCanceledException)
        {
            // host shutting down mid-run
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Alert sync run failed; keeping current alerts");
        }
    }

    private async Task SyncTripUpdates(CancellationToken stoppingToken)
    {
        var observedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var metra = scope.ServiceProvider.GetRequiredService<IMetraWebData>();
            var repository = scope.ServiceProvider.GetRequiredService<IBlueTrainsRealtimeRepository>();
            var staticRepository = scope.ServiceProvider.GetRequiredService<IBlueTrainsStaticImportRepository>();

            var feed = await metra.GetTripUpdates(stoppingToken);

            if (feed == null)
            {
                //Never write on a failed fetch — the previous poll's predictions, clearly
                //stamped stale, beat an empty board.
                _logger.LogWarning("Trip update sync: feed unavailable, keeping current predictions");
                await repository.RecordFeedFailureAsync(BlueTrainsRealtimeRepository.TripUpdatesFeed, observedAt);
                return;
            }

            void Warn(string message) => _logger.LogWarning("Trip update sync: {Message}", message);

            var imports = GtfsTripUpdateParser.Parse(feed, Warn);

            //A zero-entity poll is a SUCCESS, not a failure — overnight the feed legitimately
            //carries nothing. Recording it is what keeps Live/Status from crying stale all
            //night and "recovering" at 04:30.
            var schedules = await staticRepository.GetRunSchedulesAsync(
                imports.Select(i => i.StaticTripId).Distinct(StringComparer.Ordinal).ToList());

            var resolved = GtfsTripUpdateResolver.Resolve(imports, schedules, Warn);

            var result = await repository.SyncTripUpdatesAsync(
                resolved.Updates, observedAt, (long)feed.Header.Timestamp, resolved.Unresolved);

            _logger.LogInformation(
                "Trip update sync applied feed stamped {FeedTimestamp}: {Trips} trips, {Stops} stops, {Unresolved} unresolved",
                feed.Header.Timestamp, result.Trips, result.Stops, result.Unresolved);
        }
        catch (OperationCanceledException)
        {
            // host shutting down mid-run
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Trip update sync run failed; keeping current predictions");
        }
    }
}
