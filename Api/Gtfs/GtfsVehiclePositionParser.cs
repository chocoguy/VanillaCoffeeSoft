using Api.Helpers;
using TransitRealtime;

namespace Api.Gtfs;

public static class GtfsVehiclePositionParser
{
    public static List<VehiclePositionImport> Parse(FeedMessage feed, Action<string> warn)
    {
        var headerTimestamp = (long)feed.Header.Timestamp;
        var byTripId = new Dictionary<string, VehiclePositionImport>(StringComparer.Ordinal);

        foreach (var entity in feed.Entity)
        {
            var vehicle = entity.Vehicle;

            if (vehicle == null)
                continue;

            var trip = vehicle.Trip;

            if (trip == null || string.IsNullOrWhiteSpace(trip.TripId))
            {
                warn($"vehicle position entity '{entity.Id}' has no trip_id, skipping");
                continue;
            }

            if (vehicle.Position == null)
            {
                warn($"vehicle position '{trip.TripId}' carries no position, skipping");
                continue;
            }
            
            DateOnly? serviceDate = null;

            if (trip.HasStartDate && !string.IsNullOrWhiteSpace(trip.StartDate))
            {
                try
                {
                    serviceDate = GtfsDateTimeHelper.ParseServiceDate(trip.StartDate);
                }
                catch (FormatException)
                {
                    warn($"vehicle position '{trip.TripId}' has an unparseable start_date '{trip.StartDate}', ignoring it");
                }
            }

            var import = new VehiclePositionImport
            {
                StaticTripId = trip.TripId,
                ServiceDate = serviceDate,
                StaticRouteId = NullIfBlank(trip.RouteId),
                VehicleId = NullIfBlank(vehicle.Vehicle?.Id),
                Lat = vehicle.Position.Latitude,
                Lon = vehicle.Position.Longitude,
                Bearing = vehicle.Position.HasBearing ? vehicle.Position.Bearing : null,
                Speed = vehicle.Position.HasSpeed ? vehicle.Position.Speed : null,
                Timestamp = vehicle.HasTimestamp && vehicle.Timestamp > 0
                    ? (long)vehicle.Timestamp
                    : headerTimestamp
            };

            if (byTripId.ContainsKey(import.StaticTripId))
                warn($"vehicle position '{trip.TripId}' appears more than once in this feed, keeping the last");

            byTripId[import.StaticTripId] = import;
        }

        return [.. byTripId.Values];
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
