using Api.WebDataService;
using FeedMessage = TransitRealtime.FeedMessage;

namespace Api.Services;

public interface IMetraPositionFeed
{
    Task<FeedMessage?> GetAsync(CancellationToken ct);
}

public sealed class MetraPositionFeedCache : IMetraPositionFeed
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan FailureCacheTtl = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<MetraPositionFeedCache> _logger;

    private FeedMessage? _feed;
    private DateTime _fetchedAtUtc = DateTime.MinValue;

    public MetraPositionFeedCache(IServiceScopeFactory scopeFactory, ILogger<MetraPositionFeedCache> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task<FeedMessage?> GetAsync(CancellationToken ct)
    {
        if (IsFresh(DateTime.UtcNow))
            return _feed;

        await _gate.WaitAsync(ct);

        try
        {
            if (IsFresh(DateTime.UtcNow))
                return _feed;

            var feed = await FetchAsync(ct);

            _feed = feed;
            _fetchedAtUtc = DateTime.UtcNow;

            return _feed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsFresh(DateTime utcNow) =>
        utcNow - _fetchedAtUtc < (_feed is null ? FailureCacheTtl : CacheTtl);

    private async Task<FeedMessage?> FetchAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var metra = scope.ServiceProvider.GetRequiredService<IMetraWebData>();
        var feed = await metra.GetVehiclePositions(ct);

        if (feed is null)
            _logger.LogWarning("Metra positions feed unavailable");

        return feed;
    }
}
