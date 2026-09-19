using Api.Helpers;
using Model.BlueTrains;
using TransitRealtime;
using FeedTripUpdate = TransitRealtime.TripUpdate;

namespace Api.Gtfs;

public static class GtfsTripUpdateParser
{
    public static List<TripUpdateImport> Parse(FeedMessage feed, Action<string> warn)
    {
        var feedTimestamp = (long)feed.Header.Timestamp;
        
        var byKey = new Dictionary<(string TripId, DateOnly ServiceDate), TripUpdateImport>();

        foreach (var entity in feed.Entity)
        {
            var update = entity.TripUpdate;

            if (update == null)
                continue;

            var trip = update.Trip;

            if (trip == null || string.IsNullOrWhiteSpace(trip.TripId))
            {
                warn($"trip update entity '{entity.Id}' has no trip_id, skipping");
                continue;
            }

            if (!trip.HasStartDate || string.IsNullOrWhiteSpace(trip.StartDate))
            {
                //Never assume today-in-Chicago: for a post-midnight trip that mis-anchors
                //the whole service day and every delay computed from it.
                warn($"trip update '{trip.TripId}' has no start_date, skipping");
                continue;
            }

            DateOnly serviceDate;
            try
            {
                serviceDate = GtfsDateTimeHelper.ParseServiceDate(trip.StartDate);
            }
            catch (FormatException)
            {
                warn($"trip update '{trip.TripId}' has an unparseable start_date '{trip.StartDate}', skipping");
                continue;
            }

            var import = new TripUpdateImport
            {
                StaticTripId = trip.TripId,
                ServiceDate = serviceDate,
                StaticRouteId = NullIfBlank(trip.RouteId),
                VehicleId = NullIfBlank(update.Vehicle?.Id),
                TripRelationship = (TripRelationship)trip.ScheduleRelationship,
                FeedTimestamp = feedTimestamp,
                Stops = ParseStops(update, trip.TripId, warn)
            };

            var key = (import.StaticTripId, import.ServiceDate);

            if (byKey.ContainsKey(key))
                warn($"trip update '{trip.TripId}' on {GtfsDateTimeHelper.ToIsoDate(serviceDate)} appears more than once in this feed, keeping the last");

            byKey[key] = import;
        }

        return [.. byKey.Values];
    }

    private static List<StopTimeImport> ParseStops(FeedTripUpdate update, string tripId, Action<string> warn)
    {
        var stops = new List<StopTimeImport>(update.StopTimeUpdate.Count);
        var seenSequences = new HashSet<int>();

        foreach (var stop in update.StopTimeUpdate)
        {
            if (!stop.HasStopSequence)
            {
                warn($"trip update '{tripId}' has a stop_time_update with no stop_sequence, skipping that stop");
                continue;
            }

            var sequence = (int)stop.StopSequence;

            if (!seenSequences.Add(sequence))
            {
                warn($"trip update '{tripId}' repeats stop_sequence {sequence}, keeping the first");
                continue;
            }

            stops.Add(new StopTimeImport
            {
                StopSequence = sequence,
                StaticStopId = NullIfBlank(stop.StopId),
                EpochSeconds = SelectTime(stop),
                ScheduleRelationship = (StopScheduleRelationship)stop.ScheduleRelationship
            });
        }
        
        stops.Sort((a, b) => a.StopSequence.CompareTo(b.StopSequence));
        return stops;
    }
    
    private static long? SelectTime(FeedTripUpdate.Types.StopTimeUpdate stop)
    {
        if (stop.Departure is { HasTime: true } departure)
            return departure.Time;

        if (stop.Arrival is { HasTime: true } arrival)
            return arrival.Time;

        return null;
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
