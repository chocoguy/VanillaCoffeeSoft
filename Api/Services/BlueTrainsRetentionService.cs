using Api.Helpers;
using Api.SQLService;

namespace Api.Services;

/// <summary>
/// Runs daily at 03:00 Chicago and drops trip updates older than two service days.
///
/// Alerts self-limit at a handful of live rows, but predictions do not: ~11.5k stop rows a
/// service day would reach ~4.2M a year. A two-day window holds the realtime database at
/// roughly 25k rows.
/// </summary>
public sealed class BlueTrainsRetentionService : BackgroundService
{
    //Late enough that the overnight trains have finished, early enough to be done before
    //BlueTrainsStaticSyncService starts rewriting the static database at 04:00.
    private static readonly TimeOnly RunAtChicago = new(3, 0);
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    private const int RetentionDays = 2;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<BlueTrainsRetentionService> _logger;

    public BlueTrainsRetentionService(IServiceScopeFactory scopeFactory,
        ILogger<BlueTrainsRetentionService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            //Let the poller provision the realtime schema and get a cycle in first.
            await Task.Delay(InitialDelay, stoppingToken);
            await SweepAsync(stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = GtfsDateTimeHelper.DelayUntilNextChicagoTime(RunAtChicago, DateTime.UtcNow);
                _logger.LogInformation("Next BlueTrains retention sweep in {Delay}", delay);

                await Task.Delay(delay, stoppingToken);
                await SweepAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // host shutting down
        }
    }

    private async Task SweepAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<IBlueTrainsRealtimeRepository>();
            
            var cutoff = GtfsDateTimeHelper.ToIsoDate(
                GtfsDateTimeHelper.TodayInChicago(DateTime.UtcNow).AddDays(-RetentionDays));

            var removed = await repository.SweepTripUpdatesAsync(cutoff);
            if (removed == 0)
                _logger.LogInformation("Retention sweep: nothing older than {Cutoff}", cutoff);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // host shutting down mid-run
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Retention sweep failed; will retry on the next run");
        }
    }
}
