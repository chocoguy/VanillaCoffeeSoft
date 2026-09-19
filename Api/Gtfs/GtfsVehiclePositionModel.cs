using Model.BlueTrains.ConsumerDataTransfer;

namespace Api.Gtfs;

//Intermediate between the positions feed and the consumer DTO
public sealed class VehiclePositionImport
{
    public required string StaticTripId { get; init; }
    public DateOnly? ServiceDate { get; init; }

    public string? StaticRouteId { get; init; }
    public string? VehicleId { get; init; }
    public required double Lat { get; init; }
    public required double Lon { get; init; }
    public double? Bearing { get; init; }
    public double? Speed { get; init; }
    public long Timestamp { get; init; }
}


public sealed class RunPositionContext
{
    public required int RunId { get; init; }
    public required int LineId { get; init; }

    public required string RunNumber { get; init; }
    public string? Headsign { get; init; }
    public TrainLine? Line { get; init; }
    public required IReadOnlyList<PositionStop> Stops { get; init; }
    public int? NextStopSequence { get; init; }
}

public sealed class PositionStop
{
    public required int Sequence { get; init; }
    public required int StopNumber { get; init; }
    public required int StationId { get; init; }
    public required string StationName { get; init; }
}
