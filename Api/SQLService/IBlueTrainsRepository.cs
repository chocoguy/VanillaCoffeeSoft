using System.Collections.ObjectModel;
using System.Data;
using System.Globalization;
using Api.Gtfs;
using Api.Helpers;
using Dapper;
using Model.BlueTrains;
using Model.BlueTrains.ConsumerDataTransfer;

namespace Api.SQLService;

public interface IBlueTrainsRepository
{
    Task<Train?> GetTrainAsync(int runId, DateOnly? serviceDate = null);

    //Trains running that day in departure order
    Task<IReadOnlyList<Train>?> GetTrainsByLineAndDateAsync(int lineId, DateOnly serviceDate);

    Task<TrainStation?> GetStationAsync(int stationId);

    
    // Stations served by the line ordered outbound from the downtown terminal.
    Task<IReadOnlyList<TrainStation>?> GetStationsByLineAsync(int lineId);

    Task<TrainLine?> GetLineAsync(int lineId);

    Task<IReadOnlyList<TrainLine>> GetAllLinesAsync();

    Task<TrainAdvisory?> GetAdvisoryAsync(int advisoryId);
    
    Task<IReadOnlyList<TrainAdvisory>?> GetAdvisoriesByLineAsync(int lineId);
    
    Task<IReadOnlyList<TrainAdvisory>?> GetAdvisoriesByTrainNumberAsync(int trainNumber);

    Task<IReadOnlyList<TrainAdvisory>> GetSystemwideAdvisoriesAsync();

    /// <summary>Every live advisory, line-scoped and systemwide alike.</summary>
    Task<IReadOnlyList<TrainAdvisory>> GetAllActiveAdvisoriesAsync();

    /// <summary>Live predictions for one train. Null only when the train itself is unknown.</summary>
    Task<LiveTrain?> GetLiveTrainAsync(int runId, DateOnly? serviceDate = null);

    /// <summary>Departure board for a station: the schedule always, live values where tracked.</summary>
    Task<IReadOnlyList<LiveDeparture>?> GetLiveDeparturesAsync(int stationId, int limit);

    /// <summary>Every currently tracked train on a line.</summary>
    Task<IReadOnlyList<LiveTrain>?> GetLiveTrainsByLineAsync(int lineId);

    /// <summary>Feed freshness, so a client can tell live data from a dead poller.</summary>
    Task<LiveStatus> GetLiveStatusAsync();

    /// <summary>Whether a line exists, so a caller can tell "unknown line" from "nothing running".</summary>
    Task<bool> LineExistsAsync(int lineId);

    /// <summary>
    /// Identity and calling pattern for the runs a positions poll mentions, keyed by
    /// StaticTripId. Read-only and stores nothing — this is the static half of a live
    /// position, joined in memory against a feed that is never persisted.
    /// </summary>
    Task<IReadOnlyDictionary<string, RunPositionContext>> GetPositionContextAsync(
        IReadOnlyCollection<string> staticTripIds);
}

public class BlueTrainsRepository : IBlueTrainsRepository
{
    private const int OffPeakRollingStockLevel = 1;
    private const int PeakRollingStockLevel = 2;

    //Weekday peak windows as seconds into the Chicago service day.
    private const int MorningPeakStartSeconds = 7 * 3600;   // 07:00
    private const int MorningPeakEndSeconds = 9 * 3600;     // 09:00
    private const int EveningPeakStartSeconds = 16 * 3600;  // 16:00
    private const int EveningPeakEndSeconds = 18 * 3600;    // 18:00

    private const string LineColumns =
        """
        l.LineId, l.StaticRouteId, l.Identifier, l.Name AS LineName, l.NameShort AS LineNameShort,
        l.ColorHex, l.TextColorHex, l.ScheduleUrl, l.Electrified, l.PrimaryMover
        """;

    private const string StationColumns =
        """
        st.StationId, st.Name AS StationName, st.Identifier, st.Lat, st.Lon,
        st.FareZone, st.Accessible, st.IsTerminus
        """;

    private const string RunColumns =
        """
        r.RunId, r.RunNumber, r.Headsign, r.IsOutbound, r.ServiceClass, r.IsSpecial,
        r.HasCenterBoarding, r.HasFlagStops, r.BikesAllowed
        """;

    //Sequence is non-contiguous in the GTFS feed, so hand consumers a dense 1..N position
    //and keep Sequence purely as the sort key.
    private const string StopColumns =
        """
        s.RunKey, s.StopId,
        ROW_NUMBER() OVER (PARTITION BY s.RunKey ORDER BY s.Sequence) AS StopNumber,
        s.DepartureSeconds, s.HasNotice, s.CenterBoarding, s.SouthBoarding,
        s.BikesAllowed, s.FlagStop, s.NoPickup
        """;

    private readonly IBlueTrainsStaticDbConnectionFactory _dbConnection;
    private readonly IBlueTrainsRealtimeDbConnectionFactory _realtimeDbConnection;
    private readonly ILogger<BlueTrainsRepository> _logger;

    public BlueTrainsRepository(IBlueTrainsStaticDbConnectionFactory dbConnection,
        IBlueTrainsRealtimeDbConnectionFactory realtimeDbConnection,
        ILogger<BlueTrainsRepository> logger)
    {
        _dbConnection = dbConnection;
        _realtimeDbConnection = realtimeDbConnection;
        _logger = logger;
    }

    public async Task<Train?> GetTrainAsync(int runId, DateOnly? serviceDate = null)
    {
        using var connection = OpenStatic();

        var run = await connection.QuerySingleOrDefaultAsync<RunRow>(
            $"SELECT {RunColumns}, {LineColumns} FROM Run r JOIN Line l ON l.LineId = r.LineKey WHERE r.RunId = @RunId;",
            new { RunId = runId });

        if (run is null)
            return null;

        var date = serviceDate ?? await ResolveServiceDateAsync(connection, runId);

        var stops = (await connection.QueryAsync<StopRow>(
            $"""
             SELECT {StopColumns}, {StationColumns}
             FROM   Stop s JOIN Station st ON st.StationId = s.StationKey
             WHERE  s.RunKey = @RunId
             ORDER  BY s.Sequence;
             """,
            new { RunId = runId })).ToList();

        return ToTrain(run, stops, date);
    }

    public async Task<IReadOnlyList<Train>?> GetTrainsByLineAndDateAsync(int lineId, DateOnly serviceDate)
    {
        using var connection = OpenStatic();

        if (!await LineExistsAsync(connection, lineId))
            return null;

        var date = GtfsDateTimeHelper.ToIsoDate(serviceDate);
        var parameters = new { LineId = lineId, Date = date };

        var runs = (await connection.QueryAsync<RunRow>(
            $"""
             SELECT {RunColumns}, {LineColumns}
             FROM   RunDate rd
                    JOIN Run  r ON r.RunId  = rd.RunKey
                    JOIN Line l ON l.LineId = r.LineKey
             WHERE  rd.Date = @Date AND r.LineKey = @LineId
             ORDER  BY (SELECT MIN(s.DepartureSeconds) FROM Stop s WHERE s.RunKey = r.RunId), r.RunNumber;
             """,
            parameters)).ToList();

        if (runs.Count == 0)
            return [];

        // One pass for every stop on the day rather than a query per run.
        var stopsByRun = (await connection.QueryAsync<StopRow>(
                $"""
                 SELECT {StopColumns}, {StationColumns}
                 FROM   Stop s JOIN Station st ON st.StationId = s.StationKey
                 WHERE  s.RunKey IN (SELECT rd.RunKey
                                     FROM   RunDate rd JOIN Run r ON r.RunId = rd.RunKey
                                     WHERE  rd.Date = @Date AND r.LineKey = @LineId)
                 ORDER  BY s.RunKey, s.Sequence;
                 """,
                parameters))
            .GroupBy(s => s.RunKey)
            .ToDictionary(g => g.Key, IReadOnlyList<StopRow> (g) => g.ToList());

        return runs
            .Select(r => ToTrain(r, stopsByRun.GetValueOrDefault(r.RunId, []), serviceDate))
            .ToList();
    }

    public async Task<TrainStation?> GetStationAsync(int stationId)
    {
        using var connection = OpenStatic();

        var station = await connection.QuerySingleOrDefaultAsync<StationRow>(
            $"SELECT {StationColumns} FROM Station st WHERE st.StationId = @StationId;",
            new { StationId = stationId });

        return station is null ? null : ToTrainStation(station);
    }

    public async Task<IReadOnlyList<TrainStation>?> GetStationsByLineAsync(int lineId)
    {
        using var connection = OpenStatic();

        if (!await LineExistsAsync(connection, lineId))
            return null;

        // Outbound sequences climb away from downtown; inbound ones climb toward it, so a
        // line with no outbound runs is ordered by its negated inbound average instead.
        var stations = await connection.QueryAsync<StationRow>(
            $"""
             SELECT {StationColumns}
             FROM   Station st
                    JOIN Stop s ON s.StationKey = st.StationId
                    JOIN Run  r ON r.RunId      = s.RunKey
             WHERE  r.LineKey = @LineId
             GROUP  BY st.StationId
             ORDER  BY COALESCE(AVG(CASE WHEN r.IsOutbound = 1 THEN s.Sequence END),
                               -AVG(CASE WHEN r.IsOutbound = 0 THEN s.Sequence END));
             """,
            new { LineId = lineId });

        return stations.Select(ToTrainStation).ToList();
    }

    public async Task<TrainLine?> GetLineAsync(int lineId)
    {
        using var connection = OpenStatic();

        var line = await connection.QuerySingleOrDefaultAsync<LineRow>(
            $"SELECT {LineColumns} FROM Line l WHERE l.LineId = @LineId;", new { LineId = lineId });

        return line is null ? null : ToTrainLine(line);
    }

    public async Task<IReadOnlyList<TrainLine>> GetAllLinesAsync()
    {
        using var connection = OpenStatic();

        var lines = await connection.QueryAsync<LineRow>(
            $"SELECT {LineColumns} FROM Line l ORDER BY l.Identifier;");

        return lines.Select(ToTrainLine).ToList();
    }

    public async Task<TrainAdvisory?> GetAdvisoryAsync(int advisoryId)
    {
        using var realtime = OpenRealtime();

        //Cleared advisories still resolve
        var alert = await realtime.QuerySingleOrDefaultAsync<AlertRow>(
            """
            SELECT AlertId, StaticRouteId, HeaderText, DescriptionText, FirstSeen
            FROM   Alert
            WHERE  AlertId = @AlertId;
            """,
            new { AlertId = advisoryId });

        if (alert is null)
            return null;

        if (alert.StaticRouteId is null)
            return ToTrainAdvisory(alert, ReadOnlyDictionary<string, TrainLine>.Empty);

        using var connection = OpenStatic();

        return ToTrainAdvisory(alert, await GetLinesByRouteAsync(connection));
    }

    public async Task<IReadOnlyList<TrainAdvisory>?> GetAdvisoriesByLineAsync(int lineId)
    {
        using var connection = OpenStatic();

        var route = await connection.QuerySingleOrDefaultAsync<string>(
            "SELECT StaticRouteId FROM Line WHERE LineId = @LineId;", new { LineId = lineId });

        if (route is null)
            return null;

        using var realtime = OpenRealtime();
        
        var alerts = await realtime.QueryAsync<AlertRow>(
            """
            SELECT AlertId, StaticRouteId, HeaderText, DescriptionText, FirstSeen
            FROM   Alert
            WHERE  StaticRouteId = @Route AND ClearedAt IS NULL
            ORDER  BY FirstSeen DESC, AlertId;
            """,
            new { Route = route });

        var linesByRoute = await GetLinesByRouteAsync(connection);

        return alerts.Select(a => ToTrainAdvisory(a, linesByRoute)).ToList();
    }

    public async Task<IReadOnlyList<TrainAdvisory>?> GetAdvisoriesByTrainNumberAsync(int trainNumber)
    {
        using var connection = OpenStatic();
        
        var number = trainNumber.ToString(CultureInfo.InvariantCulture);

        var runExists = await connection.ExecuteScalarAsync<int?>(
            "SELECT 1 FROM Run WHERE RunNumber = @Number LIMIT 1;", new { Number = number }) is not null;

        if (!runExists)
            return null;

        using var realtime = OpenRealtime();
        
        var alerts = await realtime.QueryAsync<AlertRow>(
            """
            SELECT AlertId, StaticRouteId, HeaderText, DescriptionText, FirstSeen
            FROM   Alert
            WHERE  ClearedAt IS NULL
            ORDER  BY FirstSeen DESC, AlertId;
            """);

        var matches = alerts
            .Where(a => AdvisoryTrainNumberParser.Mentions(trainNumber, a.HeaderText, a.DescriptionText))
            .ToList();

        if (matches.Count == 0)
            return [];

        var linesByRoute = await GetLinesByRouteAsync(connection);

        return matches.Select(a => ToTrainAdvisory(a, linesByRoute)).ToList();
    }

    public async Task<IReadOnlyList<TrainAdvisory>> GetSystemwideAdvisoriesAsync()
    {
        using var realtime = OpenRealtime();

        var alerts = await realtime.QueryAsync<AlertRow>(
            """
            SELECT AlertId, StaticRouteId, HeaderText, DescriptionText, FirstSeen
            FROM   Alert
            WHERE  StaticRouteId IS NULL AND ClearedAt IS NULL
            ORDER  BY FirstSeen DESC, AlertId;
            """);

        return alerts.Select(a => ToTrainAdvisory(a, ReadOnlyDictionary<string, TrainLine>.Empty)).ToList();
    }

    public async Task<IReadOnlyList<TrainAdvisory>> GetAllActiveAdvisoriesAsync()
    {
        using var realtime = OpenRealtime();

        var alerts = (await realtime.QueryAsync<AlertRow>(
            """
            SELECT AlertId, StaticRouteId, HeaderText, DescriptionText, FirstSeen
            FROM   Alert
            WHERE  ClearedAt IS NULL
            ORDER  BY FirstSeen DESC, AlertId;
            """)).ToList();

        if (alerts.Count == 0)
            return [];

        // Only the route-scoped ones need a line, but the lookup is one small query either way.
        using var connection = OpenStatic();
        var linesByRoute = await GetLinesByRouteAsync(connection);

        return alerts.Select(a => ToTrainAdvisory(a, linesByRoute)).ToList();
    }

    #region Live predictions

    //Three missed polls, and the agency's own header going cold. Two-sided on purpose: the
    //first says WE stopped polling, the second says METRA's feed froze. Overnight the feed
    //carries zero trips while its header keeps advancing, and that is not stale.
    private const int StalePollSeconds = 180;
    private const int StaleFeedSeconds = 300;

    //A stop departing in the last few minutes still belongs on a board.
    private const int BoardGraceSeconds = 300;

    //Only rows written by the LAST SUCCESSFUL poll are live. A trip that has finished stops
    //appearing in the feed, but its rows survive until the retention sweep — without this
    //filter they would be served as current for up to two days.
    private const string LiveTripUpdateSql =
        """
        SELECT TripUpdateId, StaticTripId, ServiceDate, StaticRouteId, VehicleId,
               TripRelationship, FeedTimestamp, UpdatedAt
        FROM   TripUpdate
        WHERE  StaticTripId IN @TripIds
          AND  ServiceDate  IN @Dates
          AND  UpdatedAt    = @LastSuccess;
        """;

    private const string LivePredictionStopsSql =
        """
        SELECT TripUpdateKey, StopSequence, StationKey, PredictedSeconds, DelaySeconds,
               ScheduleRelationship, Source
        FROM   TripUpdateStop
        WHERE  TripUpdateKey IN @Keys
        ORDER  BY TripUpdateKey, StopSequence;
        """;

    //The next stop a train will make, straight from the agency's own predictions. Metra's
    //POSITIONS feed carries no current_stop_sequence, current_status or stop_id at all
    //(verified: 0 of 153 entities), so geometry or the feed's own fields cannot answer this —
    //but the trip-update feed drops stops a train has already served, which makes the lowest
    //remaining sequence exactly "next". Same last-successful-poll discipline as
    //LiveTripUpdateSql: older rows survive until the retention sweep and are not live.
    private const string NextStopSequenceSql =
        """
        SELECT t.StaticTripId, MIN(s.StopSequence) AS NextStopSequence
        FROM   TripUpdate     t
        JOIN   TripUpdateStop s ON s.TripUpdateKey = t.TripUpdateId
        WHERE  t.StaticTripId IN @TripIds
          AND  t.ServiceDate  IN @Dates
          AND  t.UpdatedAt    = @LastSuccess
          AND  s.ScheduleRelationship <> @Skipped
        GROUP  BY t.StaticTripId;
        """;

    private const string RunScheduleSql =
        """
        SELECT s.RunKey, s.Sequence, s.DepartureSeconds, st.StationId, st.Name AS StationName
        FROM   Stop s JOIN Station st ON st.StationId = s.StationKey
        WHERE  s.RunKey IN @RunIds
        ORDER  BY s.RunKey, s.Sequence;
        """;

    //RunId names one of ~9 calendar variants of the same physical train, and ImportAsync
    //reassigns every RunId on each static refresh. (LineKey, RunNumber) is what actually
    //identifies a train — verified unique per date — so hop through it to reach whichever
    //variant runs on the date in question. A client's cached id keeps working across a
    //calendar boundary this way.
    private const string ResolveVariantSql =
        """
        SELECT v.RunId, v.StaticTripId, v.RunNumber, v.Headsign
        FROM   Run     r
        JOIN   Run     v ON v.LineKey = r.LineKey AND v.RunNumber = r.RunNumber
        JOIN   RunDate d ON d.RunKey  = v.RunId   AND d.Date = @Date
        WHERE  r.RunId = @RunId
        LIMIT  1;
        """;

    public async Task<LiveTrain?> GetLiveTrainAsync(int runId, DateOnly? serviceDate = null)
    {
        using var connection = OpenStatic();

        var run = await connection.QuerySingleOrDefaultAsync<RunRow>(
            $"SELECT {RunColumns}, {LineColumns} FROM Run r JOIN Line l ON l.LineId = r.LineKey WHERE r.RunId = @RunId;",
            new { RunId = runId });

        if (run is null)
            return null;

        var nowUtc = DateTime.UtcNow;
        var dates = serviceDate is not null ? [serviceDate.Value] : CandidateServiceDates(nowUtc);

        var variants = new List<(DateOnly Date, RunVariantRow Variant)>();

        foreach (var date in dates)
        {
            var variant = await connection.QuerySingleOrDefaultAsync<RunVariantRow>(
                ResolveVariantSql, new { RunId = runId, Date = GtfsDateTimeHelper.ToIsoDate(date) });

            if (variant is not null)
                variants.Add((date, variant));
        }

        var line = ToTrainLine(run);

        //Read feed health even when there is nothing to report, so IsStale always describes
        //the feed rather than doubling as "no data". "We are current, and the feed says
        //nothing about this train" and "our data is stale, so absence proves nothing" are
        //very different answers.
        using var realtime = OpenRealtime();
        var feed = await GetFeedStateAsync(realtime, BlueTrainsRealtimeRepository.TripUpdatesFeed);

        if (variants.Count == 0)
            return NotTracked(runId, run.RunNumber, run.Headsign, line, dates[0], feed);

        var updates = await QueryLiveUpdatesAsync(realtime, feed,
            variants.Select(v => v.Variant.StaticTripId).ToList(),
            variants.Select(v => GtfsDateTimeHelper.ToIsoDate(v.Date)).ToList());

        //Most recent first, so a post-midnight run beats yesterday's finished one.
        var match = variants
            .Select(v => (v.Date, v.Variant, Update: updates.FirstOrDefault(u =>
                u.StaticTripId == v.Variant.StaticTripId && u.ServiceDate == GtfsDateTimeHelper.ToIsoDate(v.Date))))
            .Where(x => x.Update is not null)
            .OrderByDescending(x => x.Update!.UpdatedAt)
            .FirstOrDefault();

        if (match.Update is null)
        {
            var (fallbackDate, fallbackVariant) = variants[0];
            return NotTracked(fallbackVariant.RunId, fallbackVariant.RunNumber, fallbackVariant.Headsign,
                line, fallbackDate, feed);
        }

        var stops = await QueryPredictionStopsAsync(realtime, [match.Update.TripUpdateId]);
        var schedule = await QueryRunScheduleAsync(connection, [match.Variant.RunId]);

        return ToLiveTrain(match.Variant, match.Update, match.Date, line,
            schedule.GetValueOrDefault(match.Variant.RunId, []),
            stops.GetValueOrDefault(match.Update.TripUpdateId, []),
            IsStale(feed, DateTime.UtcNow));
    }

    public async Task<IReadOnlyList<LiveTrain>?> GetLiveTrainsByLineAsync(int lineId)
    {
        using var connection = OpenStatic();

        if (!await LineExistsAsync(connection, lineId))
            return null;

        var nowUtc = DateTime.UtcNow;
        var dates = CandidateServiceDates(nowUtc);

        //Static first. Filtering realtime by StaticRouteId cannot work: route 'RI' covers
        //both RI and RI-BEV, and 'ME' covers ME, ME-SC and ME-BI. The run's own LineKey is
        //what separates them, and going through RunDate also drops the ~1,700 expired
        //variants that no longer run on any date.
        var runs = (await connection.QueryAsync<LineRunRow>(
            """
            SELECT v.RunId, v.StaticTripId, v.RunNumber, v.Headsign, d.Date
            FROM   RunDate d
            JOIN   Run     v ON v.RunId = d.RunKey
            WHERE  v.LineKey = @LineId AND d.Date IN @Dates;
            """,
            new { LineId = lineId, Dates = dates.Select(GtfsDateTimeHelper.ToIsoDate).ToList() })).ToList();

        if (runs.Count == 0)
            return [];

        using var realtime = OpenRealtime();
        var feed = await GetFeedStateAsync(realtime, BlueTrainsRealtimeRepository.TripUpdatesFeed);

        var updates = await QueryLiveUpdatesAsync(realtime, feed,
            runs.Select(r => r.StaticTripId).Distinct(StringComparer.Ordinal).ToList(),
            runs.Select(r => r.Date).Distinct(StringComparer.Ordinal).ToList());

        if (updates.Count == 0)
            return [];

        var runsByTrip = runs.ToDictionary(r => (r.StaticTripId, r.Date));
        var matched = updates
            .Select(u => (Update: u, Run: runsByTrip.GetValueOrDefault((u.StaticTripId, u.ServiceDate))))
            .Where(x => x.Run is not null)
            .ToList();

        if (matched.Count == 0)
            return [];

        var stops = await QueryPredictionStopsAsync(realtime, matched.Select(m => m.Update.TripUpdateId).ToList());
        var schedule = await QueryRunScheduleAsync(connection, matched.Select(m => m.Run!.RunId).Distinct().ToList());

        var lineRow = await connection.QuerySingleOrDefaultAsync<LineRow>(
            $"SELECT {LineColumns} FROM Line l WHERE l.LineId = @LineId;", new { LineId = lineId });
        var line = lineRow is null ? null : ToTrainLine(lineRow);

        var stale = IsStale(feed, DateTime.UtcNow);

        return matched
            .Select(m => ToLiveTrain(
                new RunVariantRow
                {
                    RunId = m.Run!.RunId,
                    StaticTripId = m.Run.StaticTripId,
                    RunNumber = m.Run.RunNumber,
                    Headsign = m.Run.Headsign
                },
                m.Update,
                DateOnly.ParseExact(m.Update.ServiceDate, GtfsDateTimeHelper.IsoDateFormat, CultureInfo.InvariantCulture),
                line,
                schedule.GetValueOrDefault(m.Run.RunId, []),
                stops.GetValueOrDefault(m.Update.TripUpdateId, []),
                stale))
            .OrderBy(t => t.Stops.Count == 0 ? DateTime.MaxValue : t.Stops[0].ScheduledTime)
            .ThenBy(t => t.TrainNumber, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<IReadOnlyList<LiveDeparture>?> GetLiveDeparturesAsync(int stationId, int limit)
    {
        using var connection = OpenStatic();

        var stationExists = await connection.ExecuteScalarAsync<int?>(
            "SELECT 1 FROM Station WHERE StationId = @StationId;", new { StationId = stationId }) is not null;

        if (!stationExists)
            return null;

        var nowUtc = DateTime.UtcNow;
        var nowEpoch = new DateTimeOffset(nowUtc).ToUnixTimeSeconds();
        var candidates = new List<BoardRow>();

        //One pass per candidate service day. Measuring "now" against each day's own origin is
        //what makes the after-midnight tail work: for yesterday the cutoff lands past 86400,
        //so only its post-midnight stops survive, with no special-casing.
        foreach (var date in CandidateServiceDates(nowUtc))
        {
            var fromSeconds = GtfsDateTimeHelper.ToServiceDaySeconds(date, nowEpoch) - BoardGraceSeconds;

            var rows = await connection.QueryAsync<BoardRow>(
                $"""
                 SELECT v.RunId, v.StaticTripId, v.RunNumber, v.Headsign, d.Date,
                        s.Sequence, s.DepartureSeconds, {LineColumns}
                 FROM   RunDate d
                 JOIN   Run     v ON v.RunId     = d.RunKey
                 JOIN   Stop    s ON s.RunKey    = v.RunId AND s.StationKey = @StationId
                 JOIN   Line    l ON l.LineId    = v.LineKey
                 WHERE  d.Date = @Date AND s.DepartureSeconds >= @FromSeconds
                 ORDER  BY s.DepartureSeconds
                 LIMIT  @Limit;
                 """,
                new { StationId = stationId, Date = GtfsDateTimeHelper.ToIsoDate(date), FromSeconds = fromSeconds, Limit = limit });

            foreach (var row in rows)
            {
                row.ServiceDate = date;
                candidates.Add(row);
            }
        }

        var board = candidates
            .OrderBy(r => GtfsDateTimeHelper.ComposeUtcInstant(r.ServiceDate, r.DepartureSeconds))
            .Take(limit)
            .ToList();

        if (board.Count == 0)
            return [];

        using var realtime = OpenRealtime();
        var feed = await GetFeedStateAsync(realtime, BlueTrainsRealtimeRepository.TripUpdatesFeed);

        var updates = await QueryLiveUpdatesAsync(realtime, feed,
            board.Select(r => r.StaticTripId).Distinct(StringComparer.Ordinal).ToList(),
            board.Select(r => r.Date).Distinct(StringComparer.Ordinal).ToList());

        var updateByTrip = updates.ToDictionary(u => (u.StaticTripId, u.ServiceDate));
        var stops = updates.Count == 0
            ? new Dictionary<int, List<LiveStopRow>>()
            : await QueryPredictionStopsAsync(realtime, updates.Select(u => u.TripUpdateId).ToList());

        return board.Select(row =>
        {
            var scheduled = GtfsDateTimeHelper.ComposeUtcInstant(row.ServiceDate, row.DepartureSeconds);
            var update = updateByTrip.GetValueOrDefault((row.StaticTripId, row.Date));
            var stop = update is null
                ? null
                : stops.GetValueOrDefault(update.TripUpdateId, []).FirstOrDefault(s => s.StopSequence == row.Sequence);

            return new LiveDeparture
            {
                TrainId = row.RunId,
                TrainNumber = row.RunNumber,
                Line = ToTrainLine(row),
                HeadSign = row.Headsign ?? string.Empty,
                ScheduledTime = scheduled,
                PredictedTime = PredictedInstant(stop, row.ServiceDate, row.DepartureSeconds),
                DelaySeconds = stop?.DelaySeconds,
                IsCancelled = update?.TripRelationship == (int)TripRelationship.Canceled,
                IsSkipped = stop?.ScheduleRelationship == (int)StopScheduleRelationship.Skipped,
                IsEstimated = stop?.Source == (int)PredictionSource.Propagated,
                //A tracked trip with no row for this stop has already served it. Absence is
                //never "on time".
                IsTracked = stop is not null
            };
        }).ToList();
    }

    public async Task<LiveStatus> GetLiveStatusAsync()
    {
        using var realtime = OpenRealtime();

        var rows = (await realtime.QueryAsync<FeedStateRow>(
            """
            SELECT Feed, LastAttemptAt, LastSuccessAt, FeedTimestamp,
                   EntityCount, UnresolvedCount, ConsecutiveFailures
            FROM   FeedState
            ORDER  BY Feed;
            """)).ToList();

        var nowEpoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        return new LiveStatus
        {
            Feeds = rows.Select(r => new LiveFeedStatus
            {
                Feed = r.Feed,
                LastSuccess = r.LastSuccessAt is null ? null : DateTimeOffset.FromUnixTimeSeconds(r.LastSuccessAt.Value).UtcDateTime,
                FeedTimestamp = r.FeedTimestamp is null ? null : DateTimeOffset.FromUnixTimeSeconds(r.FeedTimestamp.Value).UtcDateTime,
                AgeSeconds = r.FeedTimestamp is null ? null : nowEpoch - r.FeedTimestamp.Value,
                EntityCount = r.EntityCount,
                UnresolvedCount = r.UnresolvedCount,
                ConsecutiveFailures = r.ConsecutiveFailures,
                IsStale = IsStale(r, nowEpoch)
            }).ToList()
        };
    }

    public async Task<bool> LineExistsAsync(int lineId)
    {
        using var connection = OpenStatic();
        return await LineExistsAsync(connection, lineId);
    }

    //Scoped by trip id rather than by service date, exactly like
    //BlueTrainsStaticImportRepository.GetRunSchedulesAsync: Run.StaticTripId is UNIQUE, so
    //this resolves without caring which calendar variant is current and stays scoped to the
    //~150 trips actually in flight.
    public async Task<IReadOnlyDictionary<string, RunPositionContext>> GetPositionContextAsync(
        IReadOnlyCollection<string> staticTripIds)
    {
        if (staticTripIds.Count == 0)
            return ReadOnlyDictionary<string, RunPositionContext>.Empty;

        using var connection = OpenStatic();

        var runs = (await connection.QueryAsync<PositionRunRow>(
            $"""
             SELECT r.RunId, r.StaticTripId, r.RunNumber, r.Headsign, r.LineKey, {LineColumns}
             FROM   Run r JOIN Line l ON l.LineId = r.LineKey
             WHERE  r.StaticTripId IN @TripIds;
             """,
            new { TripIds = staticTripIds })).ToList();

        if (runs.Count == 0)
            return ReadOnlyDictionary<string, RunPositionContext>.Empty;

        var schedule = await QueryRunScheduleAsync(connection, runs.Select(r => r.RunId).Distinct().ToList());

        //Read-only, like everything else on this path: the positions route stores nothing, but
        //it is free to consult what the trip-update poller already wrote.
        using var realtime = OpenRealtime();
        var nextStops = await QueryNextStopSequencesAsync(
            realtime, runs.Select(r => r.StaticTripId).Distinct(StringComparer.Ordinal).ToList());

        return runs.ToDictionary(
            r => r.StaticTripId,
            r => new RunPositionContext
            {
                RunId = r.RunId,
                //LineKey, never the feed's route_id: route 'RI' covers RI and RI-BEV, and
                //'ME' covers ME, ME-SC and ME-BI. The run's own line is what separates them.
                LineId = r.LineKey,
                RunNumber = r.RunNumber,
                Headsign = r.Headsign,
                Line = ToTrainLine(r),
                Stops = ToPositionStops(schedule.GetValueOrDefault(r.RunId, [])),
                NextStopSequence = nextStops.GetValueOrDefault(r.StaticTripId)
            },
            StringComparer.Ordinal);
    }

    //Null for a train the trip-update feed is not currently tracking — the positions feed and
    //the trip-update feed do not always carry the same set of trains, and inventing a next
    //stop for one the agency is not predicting would be a guess dressed as a fact.
    private static async Task<Dictionary<string, int?>> QueryNextStopSequencesAsync(
        IDbConnection realtime, IReadOnlyCollection<string> tripIds)
    {
        if (tripIds.Count == 0)
            return [];

        var feed = await GetFeedStateAsync(realtime, BlueTrainsRealtimeRepository.TripUpdatesFeed);

        //No successful poll means nothing is live, which is the honest answer.
        if (feed?.LastSuccessAt is null)
            return [];

        var dates = CandidateServiceDates(DateTime.UtcNow).Select(GtfsDateTimeHelper.ToIsoDate).ToList();

        var rows = await realtime.QueryAsync<NextStopRow>(NextStopSequenceSql, new
        {
            TripIds = tripIds,
            Dates = dates,
            LastSuccess = feed.LastSuccessAt.Value,
            Skipped = (int)StopScheduleRelationship.Skipped
        });

        //A run can appear under both candidate service days around midnight; the lower
        //remaining sequence is the one still ahead of the train.
        return rows
            .GroupBy(r => r.StaticTripId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (int?)g.Min(r => r.NextStopSequence), StringComparer.Ordinal);
    }

    //Sequence is non-contiguous, so the dense 1..N position comes from the ordered list —
    //the same derivation ToLiveTrain uses, so both routes number a run's stops identically.
    private static List<PositionStop> ToPositionStops(IReadOnlyList<ScheduleStopRow> schedule) =>
        schedule.Select((s, i) => new PositionStop
        {
            Sequence = s.Sequence,
            StopNumber = i + 1,
            StationId = s.StationId,
            StationName = s.StationName
        }).ToList();

    //Today and yesterday in Chicago. A trip that departs before midnight and runs past it
    //keeps yesterday's service date, so "what is live right now" always spans two of them.
    private static DateOnly[] CandidateServiceDates(DateTime utcNow)
    {
        var today = GtfsDateTimeHelper.TodayInChicago(utcNow);
        return [today, today.AddDays(-1)];
    }

    private static async Task<FeedStateRow?> GetFeedStateAsync(IDbConnection realtime, string feed) =>
        await realtime.QuerySingleOrDefaultAsync<FeedStateRow>(
            """
            SELECT Feed, LastAttemptAt, LastSuccessAt, FeedTimestamp,
                   EntityCount, UnresolvedCount, ConsecutiveFailures
            FROM   FeedState
            WHERE  Feed = @Feed;
            """,
            new { Feed = feed });

    private static async Task<List<TripUpdateRow>> QueryLiveUpdatesAsync(
        IDbConnection realtime, FeedStateRow? feed, IReadOnlyCollection<string> tripIds, IReadOnlyCollection<string> dates)
    {
        //No successful poll means nothing is live, which is the honest answer.
        if (feed?.LastSuccessAt is null || tripIds.Count == 0 || dates.Count == 0)
            return [];

        var rows = await realtime.QueryAsync<TripUpdateRow>(LiveTripUpdateSql,
            new { TripIds = tripIds, Dates = dates, LastSuccess = feed.LastSuccessAt.Value });

        return rows.ToList();
    }

    private static async Task<Dictionary<int, List<LiveStopRow>>> QueryPredictionStopsAsync(
        IDbConnection realtime, IReadOnlyCollection<int> tripUpdateIds)
    {
        if (tripUpdateIds.Count == 0)
            return [];

        var rows = await realtime.QueryAsync<LiveStopRow>(LivePredictionStopsSql, new { Keys = tripUpdateIds });

        return rows.GroupBy(r => r.TripUpdateKey).ToDictionary(g => g.Key, g => g.ToList());
    }

    private static async Task<Dictionary<int, List<ScheduleStopRow>>> QueryRunScheduleAsync(
        IDbConnection connection, IReadOnlyCollection<int> runIds)
    {
        if (runIds.Count == 0)
            return [];

        var rows = await connection.QueryAsync<ScheduleStopRow>(RunScheduleSql, new { RunIds = runIds });

        return rows.GroupBy(r => r.RunKey).ToDictionary(g => g.Key, g => g.OrderBy(r => r.Sequence).ToList());
    }

    private static LiveTrain ToLiveTrain(
        RunVariantRow variant,
        TripUpdateRow update,
        DateOnly serviceDate,
        TrainLine? line,
        IReadOnlyList<ScheduleStopRow> schedule,
        IReadOnlyList<LiveStopRow> predictions,
        bool isStale)
    {
        //Sequence is non-contiguous, so the dense 1..N position comes from the ordered list,
        //matching TrainStop.StopNumber so a client can line these up with the timetable.
        var positions = schedule
            .Select((s, i) => (s.Sequence, Row: s, Number: i + 1))
            .ToDictionary(x => x.Sequence, x => (x.Row, x.Number));

        var stops = new List<LiveTrainStop>(predictions.Count);

        foreach (var prediction in predictions)
        {
            if (!positions.TryGetValue(prediction.StopSequence, out var position))
                continue;

            stops.Add(new LiveTrainStop
            {
                StationId = position.Row.StationId,
                StationName = position.Row.StationName,
                StopNumber = position.Number,
                ScheduledTime = GtfsDateTimeHelper.ComposeUtcInstant(serviceDate, position.Row.DepartureSeconds),
                PredictedTime = PredictedInstant(prediction, serviceDate, position.Row.DepartureSeconds),
                DelaySeconds = prediction.DelaySeconds,
                IsSkipped = prediction.ScheduleRelationship == (int)StopScheduleRelationship.Skipped,
                IsEstimated = prediction.Source == (int)PredictionSource.Propagated
            });
        }

        return new LiveTrain
        {
            Id = variant.RunId,
            TrainNumber = variant.RunNumber,
            ServiceDate = GtfsDateTimeHelper.ToIsoDate(serviceDate),
            Line = line,
            HeadSign = variant.Headsign ?? string.Empty,
            VehicleId = update.VehicleId ?? string.Empty,
            IsCancelled = update.TripRelationship == (int)TripRelationship.Canceled,
            FeedTimestamp = DateTimeOffset.FromUnixTimeSeconds(update.FeedTimestamp).UtcDateTime,
            IsStale = isStale,
            Stops = stops
        };
    }

    //Clamped so a prediction never lands before the published departure. 14% of raw
    //observations run early, and a board that says "3 min early" leaves riders behind.
    //DelaySeconds still carries the true signed value.
    private static DateTime? PredictedInstant(LiveStopRow? stop, DateOnly serviceDate, int scheduledSeconds)
    {
        if (stop?.PredictedSeconds is null)
            return null;

        return GtfsDateTimeHelper.ComposeUtcInstant(serviceDate, Math.Max(stop.PredictedSeconds.Value, scheduledSeconds));
    }

    private static LiveTrain NotTracked(int runId, string runNumber, string? headsign, TrainLine? line,
        DateOnly serviceDate, FeedStateRow? feed) => new()
    {
        Id = runId,
        TrainNumber = runNumber,
        ServiceDate = GtfsDateTimeHelper.ToIsoDate(serviceDate),
        Line = line,
        HeadSign = headsign ?? string.Empty,
        VehicleId = string.Empty,
        IsCancelled = false,
        FeedTimestamp = feed?.FeedTimestamp is null
            ? default
            : DateTimeOffset.FromUnixTimeSeconds(feed.FeedTimestamp.Value).UtcDateTime,
        IsStale = IsStale(feed, DateTime.UtcNow),
        Stops = []
    };

    private static bool IsStale(FeedStateRow? feed, DateTime utcNow) =>
        IsStale(feed, new DateTimeOffset(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc)).ToUnixTimeSeconds());

    private static bool IsStale(FeedStateRow? feed, long nowEpoch)
    {
        if (feed?.LastSuccessAt is null)
            return true;

        return nowEpoch - feed.LastSuccessAt.Value > StalePollSeconds
               || feed.FeedTimestamp is null
               || nowEpoch - feed.FeedTimestamp.Value > StaleFeedSeconds;
    }

    private sealed class RunVariantRow
    {
        public int RunId { get; set; }
        public string StaticTripId { get; set; } = null!;
        public string RunNumber { get; set; } = null!;
        public string? Headsign { get; set; }
    }

    private sealed class NextStopRow
    {
        public string StaticTripId { get; set; } = null!;
        public int NextStopSequence { get; set; }
    }

    private sealed class PositionRunRow : ILineColumns
    {
        public int RunId { get; set; }
        public string StaticTripId { get; set; } = null!;
        public string RunNumber { get; set; } = null!;
        public string? Headsign { get; set; }
        public int LineKey { get; set; }
        public int LineId { get; set; }
        public string LineName { get; set; } = null!;
        public string LineNameShort { get; set; } = null!;
        public string ColorHex { get; set; } = null!;
        public string TextColorHex { get; set; } = null!;
        public string? ScheduleUrl { get; set; }
        public bool Electrified { get; set; }
        public string? PrimaryMover { get; set; }
    }

    private sealed class LineRunRow
    {
        public int RunId { get; set; }
        public string StaticTripId { get; set; } = null!;
        public string RunNumber { get; set; } = null!;
        public string? Headsign { get; set; }
        public string Date { get; set; } = null!;
    }

    private sealed class BoardRow : ILineColumns
    {
        public int RunId { get; set; }
        public string StaticTripId { get; set; } = null!;
        public string RunNumber { get; set; } = null!;
        public string? Headsign { get; set; }
        public string Date { get; set; } = null!;
        public int Sequence { get; set; }
        public int DepartureSeconds { get; set; }
        public DateOnly ServiceDate { get; set; }
        public int LineId { get; set; }
        public string LineName { get; set; } = null!;
        public string LineNameShort { get; set; } = null!;
        public string ColorHex { get; set; } = null!;
        public string TextColorHex { get; set; } = null!;
        public string? ScheduleUrl { get; set; }
        public bool Electrified { get; set; }
        public string? PrimaryMover { get; set; }
    }

    private sealed class TripUpdateRow
    {
        public int TripUpdateId { get; set; }
        public string StaticTripId { get; set; } = null!;
        public string ServiceDate { get; set; } = null!;
        public string? StaticRouteId { get; set; }
        public string? VehicleId { get; set; }
        public int TripRelationship { get; set; }
        public long FeedTimestamp { get; set; }
        public long UpdatedAt { get; set; }
    }

    private sealed class LiveStopRow
    {
        public int TripUpdateKey { get; set; }
        public int StopSequence { get; set; }
        public int? StationKey { get; set; }
        public int? PredictedSeconds { get; set; }
        public int? DelaySeconds { get; set; }
        public int ScheduleRelationship { get; set; }
        public int Source { get; set; }
    }

    private sealed class ScheduleStopRow
    {
        public int RunKey { get; set; }
        public int Sequence { get; set; }
        public int DepartureSeconds { get; set; }
        public int StationId { get; set; }
        public string StationName { get; set; } = null!;
    }

    private sealed class FeedStateRow
    {
        public string Feed { get; set; } = null!;
        public long LastAttemptAt { get; set; }
        public long? LastSuccessAt { get; set; }
        public long? FeedTimestamp { get; set; }
        public int? EntityCount { get; set; }
        public int? UnresolvedCount { get; set; }
        public int ConsecutiveFailures { get; set; }
    }

    #endregion

    private static async Task<Dictionary<string, TrainLine>> GetLinesByRouteAsync(IDbConnection connection)
    {
        var lines = await connection.QueryAsync<LineRow>($"SELECT {LineColumns} FROM Line l;");

        return lines
            .GroupBy(l => l.StaticRouteId)
            .ToDictionary(
                g => g.Key,
                g => ToTrainLine(g.OrderByDescending(l => l.Identifier == g.Key)
                    .ThenBy(l => l.LineId)
                    .First()));
    }
    
    private static async Task<bool> LineExistsAsync(IDbConnection connection, int lineId) =>
        await connection.ExecuteScalarAsync<int?>(
            "SELECT 1 FROM Line WHERE LineId = @LineId;", new { LineId = lineId }) is not null;

    private static async Task<DateOnly> ResolveServiceDateAsync(IDbConnection connection, int runId)
    {
        var today = GtfsDateTimeHelper.ToIsoDate(GtfsDateTimeHelper.TodayInChicago(DateTime.UtcNow));

        // Dates are stored as 'YYYY-MM-DD', so a string compare orders them correctly.
        var date = await connection.QuerySingleOrDefaultAsync<string>(
            """
            SELECT COALESCE(
                (SELECT MIN(Date) FROM RunDate WHERE RunKey = @RunId AND Date >= @Today),
                (SELECT MAX(Date) FROM RunDate WHERE RunKey = @RunId));
            """,
            new { RunId = runId, Today = today });

        return date is null
            ? GtfsDateTimeHelper.TodayInChicago(DateTime.UtcNow)
            : DateOnly.ParseExact(date, GtfsDateTimeHelper.IsoDateFormat, CultureInfo.InvariantCulture);
    }

    private static Train ToTrain(RunRow run, IReadOnlyList<StopRow> orderedStops, DateOnly serviceDate) => new()
    {
        Id = run.RunId,
        TrainNumber = run.RunNumber,
        ServiceClass = run.ServiceClass,
        IsOutbound = run.IsOutbound,
        HeadSign = run.Headsign ?? string.Empty,
        RollingStockLevel = ResolveRollingStockLevel(run, orderedStops, serviceDate),
        HasCenterBoarding = run.HasCenterBoarding,
        HasFlagStops = run.HasFlagStops,
        BikesAllowed = run.BikesAllowed,
        IsSpecialService = run.IsSpecial,
        Line = ToTrainLine(run),
        Stops = orderedStops.Select(s => ToTrainStop(s, serviceDate)).ToList()
    };


    private static int ResolveRollingStockLevel(RunRow run, IReadOnlyList<StopRow> orderedStops, DateOnly serviceDate)
    {
        if (orderedStops.Count == 0 || serviceDate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return OffPeakRollingStockLevel;
        
        var downtownSeconds = run.IsOutbound
            ? orderedStops[0].DepartureSeconds
            : orderedStops[^1].DepartureSeconds;
        
        var isPeak =
            (downtownSeconds >= MorningPeakStartSeconds && downtownSeconds <= MorningPeakEndSeconds)
            || (downtownSeconds >= EveningPeakStartSeconds && downtownSeconds <= EveningPeakEndSeconds);

        return isPeak ? PeakRollingStockLevel : OffPeakRollingStockLevel;
    }

    private static TrainStop ToTrainStop(StopRow stop, DateOnly serviceDate) => new()
    {
        Id = stop.StopId,
        Station = ToTrainStation(stop),
        StopNumber = stop.StopNumber,
        DepartureTime = GtfsDateTimeHelper.ComposeUtcInstant(serviceDate, stop.DepartureSeconds),
        HasNotice = stop.HasNotice,
        CenterBoarding = stop.CenterBoarding,
        SouthBoarding = stop.SouthBoarding,
        BikesAllowed = stop.BikesAllowed,
        IsFlagStop = stop.FlagStop,
        NoPickup = stop.NoPickup
    };

    private static TrainStation ToTrainStation(IStationColumns station) => new()
    {
        Id = station.StationId,
        Name = station.StationName,
        Identifier = station.Identifier,
        LatLong = string.Create(CultureInfo.InvariantCulture, $"{station.Lat},{station.Lon}"),
        IsAccessible = station.Accessible,
        IsTerminus = station.IsTerminus,
        FareZone = station.FareZone ?? 0
    };

    private static TrainLine ToTrainLine(ILineColumns line) => new()
    {
        Id = line.LineId,
        NameShort = line.LineNameShort,
        NameLong = line.LineName,
        Color = line.ColorHex,
        TextColor = line.TextColorHex,
        TimetablePdf = GetSchedulePDF(line.LineNameShort),
        IsElectrified = line.Electrified,
        PrimaryMover = line.PrimaryMover ?? string.Empty
    };


    private static Uri GetSchedulePDF(string lineName)
    {
        switch (lineName)
        {
            case "BNSF":
                return new Uri("https://schedules.metrarail.com/pdf/BNSF.pdf");
                break;
            case "HC":
                return new Uri("https://schedules.metrarail.com/pdf/HC.pdf");
                break;
            case "MD-N":
                return new Uri("https://schedules.metrarail.com/pdf/MD-N.pdf");
                break;
            case "MD-W":
                return new Uri("https://schedules.metrarail.com/pdf/MD-W.pdf");
                break;
            case "NCS":
                return new Uri("https://schedules.metrarail.com/pdf/NCS.pdf");
                break;
            case "RI":
                return new Uri("https://schedules.metrarail.com/pdf/RI.pdf");
                break;
            case "RI-BEV":
                return new Uri("https://mangogravy.com/RI-Beverly-Branch.pdf");
                break;
            case "SWS":
                return new Uri("https://schedules.metrarail.com/pdf/SWS.pdf");
                break;
            case "UP-N":
                return new Uri("https://schedules.metrarail.com/pdf/UP-N.pdf");
                break;
            case "UP-NW":
                return new Uri("https://schedules.metrarail.com/pdf/UP-NW.pdf");
                break;
            case "UP-NW-MCH":
                return new Uri("https://mangogravy.com/UP-NW-McHenry.pdf");
                break;
            case "UP-W":
                return new Uri("https://schedules.metrarail.com/pdf/UP-W.pdf");
                break;
            default:
                return new Uri("https://schedules.metrarail.com/pdf/ME.pdf");
            
        }
    }

    private static TrainAdvisory ToTrainAdvisory(AlertRow alert, IReadOnlyDictionary<string, TrainLine> linesByRoute) => new()
    {
        Id = alert.AlertId,
        PostedLine = alert.StaticRouteId is null ? null : linesByRoute.GetValueOrDefault(alert.StaticRouteId),
        Header = alert.HeaderText,
        Description = alert.DescriptionText ?? string.Empty,
        Posted = DateTimeOffset.FromUnixTimeSeconds(alert.FirstSeen).UtcDateTime
    };

    private IDbConnection OpenStatic() => Open(_dbConnection);

    private IDbConnection OpenRealtime() => Open(_realtimeDbConnection);

    private static IDbConnection Open(IDbConnectionFactory factory)
    {
        var connection = factory.CreateConnection();
        connection.Open();
        return connection;
    }

    private interface ILineColumns
    {
        int LineId { get; }
        string LineName { get; }
        string LineNameShort { get; }
        string ColorHex { get; }
        string TextColorHex { get; }
        string? ScheduleUrl { get; }
        bool Electrified { get; }
        string? PrimaryMover { get; }
    }

    private interface IStationColumns
    {
        int StationId { get; }
        string StationName { get; }
        string Identifier { get; }
        double Lat { get; }
        double Lon { get; }
        int? FareZone { get; }
        bool Accessible { get; }
        bool IsTerminus { get; }
    }
    
    private sealed class LineRow : ILineColumns
    {
        public int LineId { get; set; }
        public string StaticRouteId { get; set; } = null!;
        public string Identifier { get; set; } = null!;
        public string LineName { get; set; } = null!;
        public string LineNameShort { get; set; } = null!;
        public string ColorHex { get; set; } = null!;
        public string TextColorHex { get; set; } = null!;
        public string? ScheduleUrl { get; set; }
        public bool Electrified { get; set; }
        public string? PrimaryMover { get; set; }
    }

    private sealed class StationRow : IStationColumns
    {
        public int StationId { get; set; }
        public string StationName { get; set; } = null!;
        public string Identifier { get; set; } = null!;
        public double Lat { get; set; }
        public double Lon { get; set; }
        public int? FareZone { get; set; }
        public bool Accessible { get; set; }
        public bool IsTerminus { get; set; }
    }

    private sealed class RunRow : ILineColumns
    {
        public int RunId { get; set; }
        public string RunNumber { get; set; } = null!;
        public string? Headsign { get; set; }
        public bool IsOutbound { get; set; }
        public int ServiceClass { get; set; }
        public bool IsSpecial { get; set; }
        public bool HasCenterBoarding { get; set; }
        public bool HasFlagStops { get; set; }
        public bool BikesAllowed { get; set; }
        public int LineId { get; set; }
        public string StaticRouteId { get; set; } = null!;
        public string Identifier { get; set; } = null!;
        public string LineName { get; set; } = null!;
        public string LineNameShort { get; set; } = null!;
        public string ColorHex { get; set; } = null!;
        public string TextColorHex { get; set; } = null!;
        public string? ScheduleUrl { get; set; }
        public bool Electrified { get; set; }
        public string? PrimaryMover { get; set; }
    }

    private sealed class StopRow : IStationColumns
    {
        public int RunKey { get; set; }
        public int StopId { get; set; }
        public int StopNumber { get; set; }
        public int DepartureSeconds { get; set; }
        public bool HasNotice { get; set; }
        public bool CenterBoarding { get; set; }
        public bool SouthBoarding { get; set; }
        public bool BikesAllowed { get; set; }
        public bool FlagStop { get; set; }
        public bool NoPickup { get; set; }
        public int StationId { get; set; }
        public string StationName { get; set; } = null!;
        public string Identifier { get; set; } = null!;
        public double Lat { get; set; }
        public double Lon { get; set; }
        public int? FareZone { get; set; }
        public bool Accessible { get; set; }
        public bool IsTerminus { get; set; }
    }

    private sealed class AlertRow
    {
        public int AlertId { get; set; }
        public string? StaticRouteId { get; set; }
        public string HeaderText { get; set; } = null!;
        public string? DescriptionText { get; set; }
        public long FirstSeen { get; set; }
    }
}
