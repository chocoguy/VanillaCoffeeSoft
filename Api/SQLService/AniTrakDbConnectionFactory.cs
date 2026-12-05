using Dapper;

namespace Api.SQLService;

public interface IAniTrakDbConnectionFactory : IDbConnectionFactory
{
    string EnsureRollbackJournal();
}

public class AniTrakDbConnectionFactory(IConfiguration configuration)
    : SqliteConnectionFactory(configuration, "DefaultConnection"), IAniTrakDbConnectionFactory
{
    //The journal mode is stored in the database file, so a database that was ever put in
    //WAL mode stays in WAL mode. In WAL mode committed writes sit in the -wal file until a
    //checkpoint, so a copy of the .sqlite3 file alone misses them. DELETE (the default
    //rollback journal) writes every commit straight into the main file.
    //Leaving WAL needs the only open connection, so call this before anything else opens one.
    public string EnsureRollbackJournal()
    {
        using var connection = CreateConnection();
        connection.Open();
        return connection.ExecuteScalar<string>("PRAGMA journal_mode = DELETE;") ?? "unknown";
    }
}
