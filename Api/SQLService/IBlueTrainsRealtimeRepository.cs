using System.Data;
using Dapper;
using Model.BlueTrains;

namespace Api.SQLService;

public record AlertSyncResult(int Applied, int Cleared);

public record TripUpdateSyncResult(int Trips, int Stops, int Unresolved);

public sealed class FeedState
{
    public string Feed { get; set; } = null!;
    public long LastAttemptAt { get; set; }
    public long? LastSuccessAt { get; set; }
    public long? FeedTimestamp { get; set; }
    public int? EntityCount { get; set; }
    public int? UnresolvedCount { get; set; }
    public int ConsecutiveFailures { get; set; }
}

public interface IBlueTrainsRealtimeRepository
{
    Task EnsureSchemaAsync();

    Task<AlertSyncResult> SyncAlertsAsync(IReadOnlyList<Alert> alerts, long observedAt, long feedTimestamp);

    Task<TripUpdateSyncResult> SyncTripUpdatesAsync(
        IReadOnlyList<TripUpdate> updates, long observedAt, long feedTimestamp, int unresolved);

    Task RecordFeedFailureAsync(string feed, long attemptedAt);

    Task<IReadOnlyList<FeedState>> GetFeedStateAsync();

    Task<int> SweepTripUpdatesAsync(string serviceDateCutoff);
}

public class BlueTrainsRealtimeRepository : IBlueTrainsRealtimeRepository
{
    public const string AlertsFeed = "alerts";
    public const string TripUpdatesFeed = "tripupdates";

    private const string UpsertAlertSql =
        """
        INSERT INTO Alert (FeedEntityId, StaticRouteId, AgencyId, HeaderText, DescriptionText, Url,
                           Cause, Effect, ContentHash, FirstSeen, LastSeen)
        VALUES (@FeedEntityId, @StaticRouteId, @AgencyId, @HeaderText, @DescriptionText, @Url,
                @Cause, @Effect, @ContentHash, @FirstSeen, @LastSeen)
        ON CONFLICT(FeedEntityId) DO UPDATE SET
            StaticRouteId   = excluded.StaticRouteId,
            AgencyId        = excluded.AgencyId,
            HeaderText      = excluded.HeaderText,
            DescriptionText = excluded.DescriptionText,
            Url             = excluded.Url,
            Cause           = excluded.Cause,
            Effect          = excluded.Effect,
            ContentHash     = excluded.ContentHash,
            LastSeen        = excluded.LastSeen,
            EditedAt        = CASE WHEN Alert.ContentHash <> excluded.ContentHash
                                   THEN excluded.LastSeen ELSE Alert.EditedAt END,
            FirstSeen       = CASE WHEN Alert.ClearedAt IS NOT NULL
                                   THEN excluded.FirstSeen ELSE Alert.FirstSeen END,
            ClearedAt       = NULL;
        """;

    private const string ClearMissingAlertsSql =
        """
        UPDATE Alert
           SET ClearedAt = @ObservedAt
         WHERE ClearedAt IS NULL
           AND LastSeen < @ObservedAt;
        """;
    
    private const string UpsertTripUpdateSql =
        """
        INSERT INTO TripUpdate (StaticTripId, ServiceDate, StaticRouteId, VehicleId,
                                TripRelationship, FeedTimestamp, UpdatedAt)
        VALUES (@StaticTripId, @ServiceDate, @StaticRouteId, @VehicleId,
                @TripRelationship, @FeedTimestamp, @UpdatedAt)
        ON CONFLICT(StaticTripId, ServiceDate) DO UPDATE SET
            StaticRouteId    = excluded.StaticRouteId,
            VehicleId        = excluded.VehicleId,
            TripRelationship = excluded.TripRelationship,
            FeedTimestamp    = excluded.FeedTimestamp,
            UpdatedAt        = excluded.UpdatedAt
        RETURNING TripUpdateId;
        """;
    
    private const string DeleteTripStopsSql =
        "DELETE FROM TripUpdateStop WHERE TripUpdateKey = @TripUpdateKey;";

    private const string InsertTripStopSql =
        """
        INSERT INTO TripUpdateStop (TripUpdateKey, StopSequence, StaticStopId, StationKey,
                                    PredictedSeconds, DelaySeconds, ScheduleRelationship, Source)
        VALUES (@TripUpdateKey, @StopSequence, @StaticStopId, @StationKey,
                @PredictedSeconds, @DelaySeconds, @ScheduleRelationship, @Source);
        """;

    private const string RecordFeedSuccessSql =
        """
        INSERT INTO FeedState (Feed, LastAttemptAt, LastSuccessAt, FeedTimestamp,
                               EntityCount, UnresolvedCount, ConsecutiveFailures)
        VALUES (@Feed, @At, @At, @FeedTimestamp, @EntityCount, @UnresolvedCount, 0)
        ON CONFLICT(Feed) DO UPDATE SET
            LastAttemptAt       = excluded.LastAttemptAt,
            LastSuccessAt       = excluded.LastSuccessAt,
            FeedTimestamp       = excluded.FeedTimestamp,
            EntityCount         = excluded.EntityCount,
            UnresolvedCount     = excluded.UnresolvedCount,
            ConsecutiveFailures = 0;
        """;

    //A failure keeps the last good values so Live/Status can still say how stale the data is.
    private const string RecordFeedFailureSql =
        """
        INSERT INTO FeedState (Feed, LastAttemptAt, ConsecutiveFailures)
        VALUES (@Feed, @At, 1)
        ON CONFLICT(Feed) DO UPDATE SET
            LastAttemptAt       = excluded.LastAttemptAt,
            ConsecutiveFailures = FeedState.ConsecutiveFailures + 1;
        """;
    
    private const string SweepTripUpdateStopsSql =
        """
        DELETE FROM TripUpdateStop
         WHERE TripUpdateKey IN (SELECT TripUpdateId FROM TripUpdate WHERE ServiceDate < @Cutoff);
        """;

    private const string SweepTripUpdatesSql =
        "DELETE FROM TripUpdate WHERE ServiceDate < @Cutoff;";

    private readonly IBlueTrainsRealtimeDbConnectionFactory _dbConnection;
    private readonly ILogger<BlueTrainsRealtimeRepository> _logger;

    public BlueTrainsRealtimeRepository(IBlueTrainsRealtimeDbConnectionFactory dbConnection,
        ILogger<BlueTrainsRealtimeRepository> logger)
    {
        _dbConnection = dbConnection;
        _logger = logger;
    }

    public async Task<AlertSyncResult> SyncAlertsAsync(IReadOnlyList<Alert> alerts, long observedAt, long feedTimestamp)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        var applied = alerts.Count == 0
            ? 0
            : await connection.ExecuteAsync(UpsertAlertSql, alerts, transaction);

        var cleared = await connection.ExecuteAsync(ClearMissingAlertsSql,
            new { ObservedAt = observedAt }, transaction);

        await RecordSuccessAsync(connection, transaction, AlertsFeed, observedAt, feedTimestamp, alerts.Count, null);

        transaction.Commit();

        _logger.LogInformation("BlueTrains alert sync committed: {Applied} live, {Cleared} cleared", applied, cleared);

        return new AlertSyncResult(applied, cleared);
    }

    public async Task<TripUpdateSyncResult> SyncTripUpdatesAsync(
        IReadOnlyList<TripUpdate> updates, long observedAt, long feedTimestamp, int unresolved)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        var stops = 0;

        foreach (var update in updates)
        {
            var tripUpdateId = await connection.QuerySingleAsync<int>(UpsertTripUpdateSql, new
            {
                update.StaticTripId,
                update.ServiceDate,
                update.StaticRouteId,
                update.VehicleId,
                TripRelationship = (int)update.TripRelationship,
                FeedTimestamp = feedTimestamp,
                UpdatedAt = observedAt
            }, transaction);

            await connection.ExecuteAsync(DeleteTripStopsSql, new { TripUpdateKey = tripUpdateId }, transaction);

            if (update.Stops.Count == 0)
                continue;

            var rows = update.Stops.Select(s => new
            {
                TripUpdateKey = tripUpdateId,
                s.StopSequence,
                s.StaticStopId,
                s.StationKey,
                s.PredictedSeconds,
                s.DelaySeconds,
                ScheduleRelationship = (int)s.ScheduleRelationship,
                Source = (int)s.Source
            }).ToList();

            stops += await connection.ExecuteAsync(InsertTripStopSql, rows, transaction);
        }

        //Written inside the same transaction as the data it describes, so freshness can never
        //drift from what a reader can actually see.
        await RecordSuccessAsync(connection, transaction, TripUpdatesFeed, observedAt, feedTimestamp,
            updates.Count, unresolved);

        transaction.Commit();

        _logger.LogInformation(
            "BlueTrains trip update sync committed: {Trips} trips, {Stops} stops, {Unresolved} unresolved",
            updates.Count, stops, unresolved);

        return new TripUpdateSyncResult(updates.Count, stops, unresolved);
    }

    public async Task RecordFeedFailureAsync(string feed, long attemptedAt)
    {
        using var connection = OpenConnection();
        await connection.ExecuteAsync(RecordFeedFailureSql, new { Feed = feed, At = attemptedAt });
    }

    public async Task<IReadOnlyList<FeedState>> GetFeedStateAsync()
    {
        using var connection = OpenConnection();

        var rows = await connection.QueryAsync<FeedState>(
            """
            SELECT Feed, LastAttemptAt, LastSuccessAt, FeedTimestamp,
                   EntityCount, UnresolvedCount, ConsecutiveFailures
            FROM   FeedState
            ORDER  BY Feed;
            """);

        return rows.ToList();
    }

    public async Task<int> SweepTripUpdatesAsync(string serviceDateCutoff)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        var stops = await connection.ExecuteAsync(SweepTripUpdateStopsSql,
            new { Cutoff = serviceDateCutoff }, transaction);
        var trips = await connection.ExecuteAsync(SweepTripUpdatesSql,
            new { Cutoff = serviceDateCutoff }, transaction);

        transaction.Commit();

        _logger.LogInformation(
            "BlueTrains retention sweep removed {Trips} trip updates and {Stops} stops before {Cutoff}",
            trips, stops, serviceDateCutoff);

        return trips;
    }

    private static Task RecordSuccessAsync(IDbConnection connection, IDbTransaction transaction,
        string feed, long at, long feedTimestamp, int entityCount, int? unresolved) =>
        connection.ExecuteAsync(RecordFeedSuccessSql, new
        {
            Feed = feed,
            At = at,
            FeedTimestamp = feedTimestamp,
            EntityCount = entityCount,
            UnresolvedCount = unresolved
        }, transaction);

    private IDbConnection OpenConnection()
    {
        var connection = _dbConnection.CreateConnection();
        connection.Open();
        connection.Execute("PRAGMA foreign_keys = ON;");
        return connection;
    }

    #region Schema

    //The realtime database had no provisioning code at all — its tables exist only because
    //someone ran BTRealTime.sql by hand. Mirrors BlueTrainsStaticImportRepository so a fresh
    //deploy comes up on its own instead of throwing every 60 seconds forever.
    private const string CreateAlertSql =
        """
        CREATE TABLE IF NOT EXISTS Alert (
            AlertId         INTEGER PRIMARY KEY,
            FeedEntityId    TEXT    NOT NULL UNIQUE,
            StaticRouteId   TEXT,
            AgencyId        TEXT,
            HeaderText      TEXT    NOT NULL,
            DescriptionText TEXT,
            Url             TEXT,
            Cause           INTEGER NOT NULL DEFAULT 1,
            Effect          INTEGER NOT NULL DEFAULT 8,
            ContentHash     TEXT    NOT NULL,
            FirstSeen       INTEGER NOT NULL,
            LastSeen        INTEGER NOT NULL,
            EditedAt        INTEGER,
            ClearedAt       INTEGER
        );
        CREATE INDEX IF NOT EXISTS ix_alert_live ON Alert (StaticRouteId) WHERE ClearedAt IS NULL;
        CREATE INDEX IF NOT EXISTS ix_alert_seen ON Alert (LastSeen);
        """;

    private const string CreateTripUpdateSql =
        """
        CREATE TABLE IF NOT EXISTS TripUpdate (
            TripUpdateId     INTEGER PRIMARY KEY,
            StaticTripId     TEXT    NOT NULL,
            ServiceDate      TEXT    NOT NULL,
            StaticRouteId    TEXT,
            VehicleId        TEXT,
            TripRelationship INTEGER NOT NULL DEFAULT 0,
            FeedTimestamp    INTEGER NOT NULL,
            UpdatedAt        INTEGER NOT NULL,
            UNIQUE (StaticTripId, ServiceDate)
        );
        CREATE INDEX IF NOT EXISTS ix_tripupdate_date ON TripUpdate (ServiceDate);

        CREATE TABLE IF NOT EXISTS TripUpdateStop (
            TripUpdateKey        INTEGER NOT NULL REFERENCES TripUpdate (TripUpdateId) ON DELETE CASCADE,
            StopSequence         INTEGER NOT NULL,
            StaticStopId         TEXT    NOT NULL,
            StationKey           INTEGER,
            PredictedSeconds     INTEGER,
            DelaySeconds         INTEGER,
            ScheduleRelationship INTEGER NOT NULL DEFAULT 0,
            Source               INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (TripUpdateKey, StopSequence)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_tus_stop ON TripUpdateStop (StaticStopId);
        """;

    private const string CreateFeedStateSql =
        """
        CREATE TABLE IF NOT EXISTS FeedState (
            Feed                TEXT    PRIMARY KEY,
            LastAttemptAt       INTEGER NOT NULL,
            LastSuccessAt       INTEGER,
            FeedTimestamp       INTEGER,
            EntityCount         INTEGER,
            UnresolvedCount     INTEGER,
            ConsecutiveFailures INTEGER NOT NULL DEFAULT 0
        );
        """;

    private const string CreateLivePredictionViewSql =
        """
        CREATE VIEW LivePrediction AS
        SELECT  tu.StaticTripId, tu.ServiceDate, tu.StaticRouteId,
                tu.FeedTimestamp,
                s.StopSequence, s.StaticStopId, s.StationKey,
                s.PredictedSeconds, s.DelaySeconds, s.Source
        FROM    TripUpdate     tu
                    JOIN    TripUpdateStop s ON s.TripUpdateKey = tu.TripUpdateId
        WHERE   tu.TripRelationship <> 3
          AND   s.ScheduleRelationship <> 1;
        """;

    public async Task EnsureSchemaAsync()
    {
        using var connection = OpenConnection();

        await connection.ExecuteAsync(CreateAlertSql);
        await connection.ExecuteAsync(CreateTripUpdateSql);
        await connection.ExecuteAsync(CreateFeedStateSql);

        //RunKey pointed at static.Run.RunId, which ImportAsync reassigns on every static
        //refresh (it deletes and reinserts the whole table). Nothing reads it, and under WAL
        //a poll that opened its static connection before the import committed would write a
        //stale value after it — so the bad window was not even bounded by the poll interval.
        //The view and index must go first; SQLite will not drop a referenced column.
        var columns = (await connection.QueryAsync<string>(
            "SELECT name FROM pragma_table_info('TripUpdate');")).ToHashSet();

        await connection.ExecuteAsync("DROP VIEW IF EXISTS LivePrediction;");

        if (columns.Contains("RunKey"))
        {
            await connection.ExecuteAsync("DROP INDEX IF EXISTS ix_tripupdate_run;");
            await connection.ExecuteAsync("ALTER TABLE TripUpdate DROP COLUMN RunKey;");
            _logger.LogInformation("BlueTrains realtime schema: dropped TripUpdate.RunKey");
        }

        await connection.ExecuteAsync(CreateLivePredictionViewSql);
    }

    #endregion
}
