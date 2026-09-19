using Model.BlueTrains;

namespace Api.Gtfs;

public sealed class TripUpdateImport
{
    public required string StaticTripId { get; init; }
    public required DateOnly ServiceDate { get; init; }
    public string? StaticRouteId { get; init; }
    public string? VehicleId { get; init; }
    public TripRelationship TripRelationship { get; init; }
    public long FeedTimestamp { get; init; }
    public List<StopTimeImport> Stops { get; init; } = [];
}

public sealed class StopTimeImport
{
    public required int StopSequence { get; init; }
    public string? StaticStopId { get; init; }
    
    public long? EpochSeconds { get; init; }

    public StopScheduleRelationship ScheduleRelationship { get; init; }
}

public sealed class RunSchedule
{
    public required int RunId { get; init; }
    public required string StaticTripId { get; init; }
    public required IReadOnlyList<ScheduledStop> Stops { get; init; }
}

public sealed class ScheduledStop
{
    public required int Sequence { get; init; }
    public required int StationKey { get; init; }
    public required string StationIdentifier { get; init; }
    public required int DepartureSeconds { get; init; }
}
