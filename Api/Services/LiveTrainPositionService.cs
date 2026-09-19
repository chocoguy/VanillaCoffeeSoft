using Api.Gtfs;
using Api.SQLService;
using Model.BlueTrains.ConsumerDataTransfer;

namespace Api.Services;

//Thrown when Metra itself could not be reached. Distinct from an empty result on purpose:
//a phone must be able to tell "no trains running" from "we cannot see Metra", and there is
//no FeedState row behind this route to tell it after the fact.
public sealed class MetraFeedUnavailableException : Exception
{
    public MetraFeedUnavailableException(string message) : base(message) { }
}

public interface ILiveTrainPositionService
{
    Task<IReadOnlyList<LiveTrainPosition>?> GetPositionsAsync(int? lineId, CancellationToken ct);
}

public sealed class LiveTrainPositionService : ILiveTrainPositionService
{
    private readonly IMetraPositionFeed _feed;
    private readonly IBlueTrainsRepository _repository;
    private readonly ILogger<LiveTrainPositionService> _logger;

    public LiveTrainPositionService(
        IMetraPositionFeed feed,
        IBlueTrainsRepository repository,
        ILogger<LiveTrainPositionService> logger)
    {
        _feed = feed;
        _repository = repository;
        _logger = logger;
    }

    public async Task<IReadOnlyList<LiveTrainPosition>?> GetPositionsAsync(int? lineId, CancellationToken ct)
    {
        //Answer "unknown line" before spending a Metra call on it.
        if (lineId is not null && !await _repository.LineExistsAsync(lineId.Value))
            return null;

        var feed = await _feed.GetAsync(ct);

        if (feed is null)
            throw new MetraFeedUnavailableException("Metra positions feed is unavailable");

        var imports = GtfsVehiclePositionParser.Parse(feed, Warn);

        if (imports.Count == 0)
            return [];

        var context = await _repository.GetPositionContextAsync(
            imports.Select(i => i.StaticTripId).ToList());

        var result = GtfsVehiclePositionResolver.Resolve(
            imports, context, DateTime.UtcNow, lineId, Warn);

        LogUnresolved(result, imports.Count);

        return result.Positions;
    }
    
    private void LogUnresolved(VehiclePositionResolveResult result, int total)
    {
        if (result.Unresolved == 0)
            return;

        if (result.Unresolved == total)
        {
            _logger.LogError(
                "All {Total} vehicle positions failed to match the static schedule — the static import is probably behind Metra's current feed",
                total);
            return;
        }

        _logger.LogWarning(
            "{Unresolved} of {Total} vehicle positions matched no run in the static schedule",
            result.Unresolved, total);
    }

    private void Warn(string message) => _logger.LogWarning("{Message}", message);
}
