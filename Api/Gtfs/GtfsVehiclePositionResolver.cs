using Api.Helpers;
using Model.BlueTrains.ConsumerDataTransfer;

namespace Api.Gtfs;

public sealed record VehiclePositionResolveResult(List<LiveTrainPosition> Positions, int Unresolved);
public static class GtfsVehiclePositionResolver
{
    private const int StalePositionSeconds = 120;

    public static VehiclePositionResolveResult Resolve(
        IReadOnlyList<VehiclePositionImport> imports,
        IReadOnlyDictionary<string, RunPositionContext> contextByTripId,
        DateTime utcNow,
        int? lineId,
        Action<string> warn)
    {
        var nowEpoch = new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var positions = new List<LiveTrainPosition>(imports.Count);
        var unresolved = 0;

        foreach (var import in imports)
        {
            if (!contextByTripId.TryGetValue(import.StaticTripId, out var context))
            {
                unresolved++;
                warn($"vehicle position '{import.StaticTripId}' matches no run in the static schedule, dropping");
                continue;
            }

            if (lineId is not null && context.LineId != lineId.Value)
                continue;

            var next = ResolveNextStop(context);

            positions.Add(new LiveTrainPosition
            {
                TrainId = context.RunId,
                TrainNumber = context.RunNumber,
                ServiceDate = import.ServiceDate is { } date ? GtfsDateTimeHelper.ToIsoDate(date) : string.Empty,
                Line = context.Line,
                HeadSign = context.Headsign ?? string.Empty,
                VehicleId = import.VehicleId ?? string.Empty,
                Lat = import.Lat,
                Lon = import.Lon,
                Bearing = import.Bearing,
                SpeedMetersPerSecond = import.Speed,
                NextStationId = next?.StationId,
                NextStationName = next?.StationName,
                NextStopNumber = next?.StopNumber,
                MeasuredAt = DateTimeOffset.FromUnixTimeSeconds(import.Timestamp).UtcDateTime,
                IsStale = nowEpoch - import.Timestamp > StalePositionSeconds
            });
        }
        
        positions.Sort((a, b) => string.CompareOrdinal(a.TrainNumber, b.TrainNumber));

        return new VehiclePositionResolveResult(positions, unresolved);
    }
    
    private static PositionStop? ResolveNextStop(RunPositionContext context)
    {
        if (context.NextStopSequence is not { } sequence)
            return null;
        
        foreach (var stop in context.Stops)
        {
            if (stop.Sequence == sequence)
                return stop;
        }

        return null;
    }
}
