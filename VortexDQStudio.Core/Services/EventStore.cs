using Microsoft.Data.Sqlite;

namespace VortexDQStudio.Services;

public sealed class EventStore
{
    private readonly string _connectionString;

    public EventStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS events (
                id INTEGER PRIMARY KEY,
                occurred_at TEXT NOT NULL,
                category TEXT NOT NULL,
                message TEXT NOT NULL
            );
            """;
        command.ExecuteNonQuery();
    }

    public void Record(string category, string message)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO events (occurred_at, category, message)
            VALUES ($occurred_at, $category, $message);
            """;
        command.Parameters.AddWithValue("$occurred_at", DateTimeOffset.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$category", category);
        command.Parameters.AddWithValue("$message", message);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<StudioEvent> Recent(int limit = 100)
    {
        if (limit < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "Event limit must be positive.");
        }

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT occurred_at, category, message
            FROM events
            ORDER BY id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var events = new List<StudioEvent>();
        while (reader.Read())
        {
            events.Add(new StudioEvent(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2)));
        }

        return events;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL;";
        command.ExecuteNonQuery();
        return connection;
    }
}

public sealed record StudioEvent(string OccurredAt, string Category, string Message);
