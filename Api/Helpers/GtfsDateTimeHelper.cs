using System.Globalization;

namespace Api.Helpers;

//Time here is weird, it is tracked until 26:00 (2 hours after midnight on the service day) this makes time values in some places useless
//So time is transfered as seconds since service date start and then translated accordingly wherever we need dates and times
public static class GtfsDateTimeHelper
{
    public static readonly TimeZoneInfo MetraTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Chicago");
    public const string IsoDateFormat = "yyyy-MM-dd";
    private const string GtfsDateFormat = "yyyyMMdd";
    private const string PublishedFormat = "MM/dd/yy hh:mm:ss tt";
    private const string PublishedZoneSuffix = "America/Chicago";
    private const int MaxServiceSeconds = 108000;
    
    //GTFS "20260816" → DateOnly
    public static DateOnly ParseServiceDate(string yyyymmdd) => DateOnly.ParseExact(yyyymmdd, GtfsDateFormat, CultureInfo.InvariantCulture);

    //DateOnly → "2026-08-16"
    public static string ToIsoDate(DateOnly date) => date.ToString(IsoDateFormat, CultureInfo.InvariantCulture);
    
    //GTFS "4:00:01" / "26:08:00" → seconds since the start of the service day.
    public static int ParseServiceTimeToSeconds(string gtfsTime)
    {
        var parts = gtfsTime.Split(':');

        if (parts.Length != 3
            || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || minutes > 59 || seconds > 59)
        {
            throw new FormatException($"Invalid GTFS time '{gtfsTime}'");
        }

        var total = hours * 3600 + minutes * 60 + seconds;

        if (total > MaxServiceSeconds)
        {
            throw new FormatException($"GTFS time '{gtfsTime}' exceeds {MaxServiceSeconds} seconds");   
        }

        return total;
    }

    //Parse published.txt into a usable DateTime value
    public static DateTime? ParsePublishedTimestamp(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        var text = body.Trim();

        if (text.EndsWith(PublishedZoneSuffix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[..^PublishedZoneSuffix.Length].TrimEnd();
        }
        
        if (!DateTime.TryParseExact(text, PublishedFormat, CultureInfo.InvariantCulture,DateTimeStyles.None, out var local))
        {
            return null;
        }

        return TimeZoneInfo.ConvertTimeToUtc(local, MetraTimeZone);
    }

    
    //Start of a GTFS service day, as a UTC instant.
    //
    //Anchored at LOCAL NOON minus 12 hours, not at local midnight — that is what GTFS
    //specifies, and the two only coincide on days without a DST transition. Chicago's
    //fall-back day is 25 hours long, so noon minus 12 *elapsed* hours is 01:00 local;
    //spring-forward lands on 23:00 the previous day. Do not "correct" this to midnight:
    //Stop.DepartureSeconds and TripUpdateStop.PredictedSeconds are both measured from
    //this origin, so re-anchoring either side injects an hour of phantom delay twice a year.
    //
    //Both directions go through here so the two can never drift apart.
    public static DateTime ServiceDayStartUtc(DateOnly serviceDate)
    {
        var localNoon = serviceDate.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Unspecified);
        return TimeZoneInfo.ConvertTimeToUtc(localNoon, MetraTimeZone).AddHours(-12);
    }

    //Service date + service seconds → UTC instant
    public static DateTime ComposeUtcInstant(DateOnly serviceDate, int departureSeconds) =>
        ServiceDayStartUtc(serviceDate).AddSeconds(departureSeconds);

    //UTC instant → seconds since the start of that service day. Inverse of ComposeUtcInstant.
    //
    //Returns long, not int: the realtime feed carries absolute epochs, and a trip whose
    //start_date is wrong would silently WRAP through an unchecked int cast rather than
    //producing an obviously bogus number the caller can reject. Values legitimately go
    //negative (a prediction before the service-day origin) and legitimately exceed
    //MaxServiceSeconds (a badly delayed late-night train), so this does not clamp.
    public static long ToServiceDaySeconds(DateOnly serviceDate, long epochSeconds) =>
        epochSeconds - ToEpochSeconds(ServiceDayStartUtc(serviceDate));

    //Same, but reusing an anchor the caller already computed — the poller resolves a few
    //thousand stops per cycle against a handful of service dates.
    public static long ToServiceDaySeconds(DateTime serviceDayStartUtc, long epochSeconds) =>
        epochSeconds - ToEpochSeconds(serviceDayStartUtc);

    private static long ToEpochSeconds(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();


    public static DateOnly TodayInChicago(DateTime utcNow)
    {
      return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTimeHelper.NormalizeToUtc(utcNow), MetraTimeZone));  
    } 
    
    public static TimeSpan DelayUntilNextChicagoTime(TimeOnly localTime, DateTime utcNow)
    {
        utcNow = DateTimeHelper.NormalizeToUtc(utcNow);
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(utcNow, MetraTimeZone);
        var candidate = localNow.Date + localTime.ToTimeSpan();

        if (candidate <= localNow)
        {
            candidate = candidate.AddDays(1);
        }
        
        return TimeZoneInfo.ConvertTimeToUtc(candidate, MetraTimeZone) - utcNow;
    }
}
