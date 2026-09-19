using Api.Helpers;
using Model.BlueTrains;

namespace Api.Gtfs;

public sealed record TripUpdateResolveResult(List<TripUpdate> Updates, int Unresolved);

public static class GtfsTripUpdateResolver
{
    private const int MaxPlausibleDelaySeconds = 4 * 3600;

    public static TripUpdateResolveResult Resolve(
        IReadOnlyList<TripUpdateImport> imports,
        IReadOnlyDictionary<string, RunSchedule> schedulesByTripId,
        Action<string> warn)
    {
        var updates = new List<TripUpdate>(imports.Count);
        var unresolved = 0;

        foreach (var import in imports)
        {
            var update = new TripUpdate
            {
                StaticTripId = import.StaticTripId,
                ServiceDate = GtfsDateTimeHelper.ToIsoDate(import.ServiceDate),
                StaticRouteId = import.StaticRouteId,
                VehicleId = import.VehicleId,
                TripRelationship = import.TripRelationship,
                FeedTimestamp = import.FeedTimestamp
            };

            if (!schedulesByTripId.TryGetValue(import.StaticTripId, out var schedule))
            {
                unresolved++;
                warn($"trip update '{import.StaticTripId}' matches no run in the static schedule, storing without stops");
                updates.Add(update);
                continue;
            }

            update.Stops = ResolveStops(import, schedule, warn);
            updates.Add(update);
        }

        return new TripUpdateResolveResult(updates, unresolved);
    }

    private static List<TripUpdateStop> ResolveStops(TripUpdateImport import, RunSchedule schedule, Action<string> warn)
    {
        var rows = new List<TripUpdateStop>();

        if (import.Stops.Count == 0)
            return rows;

        var feedBySequence = import.Stops.ToDictionary(s => s.StopSequence);
        var scheduled = schedule.Stops;
        
        var start = -1;
        for (var i = 0; i < scheduled.Count; i++)
        {
            if (feedBySequence.ContainsKey(scheduled[i].Sequence))
            {
                start = i;
                break;
            }
        }

        if (start < 0)
        {
            warn($"trip update '{import.StaticTripId}' references no stop_sequence present in the static schedule, storing without stops");
            return rows;
        }

        var anchor = GtfsDateTimeHelper.ServiceDayStartUtc(import.ServiceDate);
        int? carriedDelay = null;
        var noData = false;

        for (var i = start; i < scheduled.Count; i++)
        {
            var stop = scheduled[i];

            if (!feedBySequence.TryGetValue(stop.Sequence, out var feed))
            {
                rows.Add(Row(stop, noData || carriedDelay is null
                        ? null
                        : stop.DepartureSeconds + carriedDelay.Value,
                    noData ? null : carriedDelay,
                    noData ? StopScheduleRelationship.NoData : StopScheduleRelationship.Scheduled,
                    PredictionSource.Propagated));
                continue;
            }
            
            if (feed.StaticStopId is not null
                && !string.Equals(feed.StaticStopId, stop.StationIdentifier, StringComparison.Ordinal))
            {
                warn($"trip update '{import.StaticTripId}' sequence {stop.Sequence} says stop '{feed.StaticStopId}' but the schedule says '{stop.StationIdentifier}', skipping that stop");
                continue;
            }

            if (feed.ScheduleRelationship == StopScheduleRelationship.NoData)
            {
                noData = true;
                rows.Add(Row(stop, null, null, StopScheduleRelationship.NoData, PredictionSource.Feed));
                continue;
            }

            var predicted = feed.EpochSeconds is null
                ? null
                : Predict(anchor, feed.EpochSeconds.Value, stop, import.StaticTripId, warn);

            var delay = predicted is null ? null : (int?)(predicted.Value - stop.DepartureSeconds);
            
            if (delay is not null && feed.ScheduleRelationship == StopScheduleRelationship.Scheduled)
            {
                carriedDelay = delay;
                noData = false;
            }

            rows.Add(Row(stop, predicted, delay, feed.ScheduleRelationship, PredictionSource.Feed));
        }

        return rows;
    }

    private static int? Predict(DateTime anchor, long epochSeconds, ScheduledStop stop, string tripId, Action<string> warn)
    {
        var predicted = GtfsDateTimeHelper.ToServiceDaySeconds(anchor, epochSeconds);
        var delta = predicted - stop.DepartureSeconds;

        if (Math.Abs(delta) > MaxPlausibleDelaySeconds)
        {
            warn($"trip update '{tripId}' sequence {stop.Sequence} predicts {delta}s from schedule, which is a service-date mismatch rather than a delay, storing no prediction");
            return null;
        }

        return (int)predicted;
    }

    private static TripUpdateStop Row(
        ScheduledStop stop,
        int? predictedSeconds,
        int? delaySeconds,
        StopScheduleRelationship relationship,
        PredictionSource source) => new()
    {
        StopSequence = stop.Sequence,
        StaticStopId = stop.StationIdentifier,
        StationKey = stop.StationKey,
        PredictedSeconds = predictedSeconds,
        DelaySeconds = delaySeconds,
        ScheduleRelationship = relationship,
        Source = source
    };
}
