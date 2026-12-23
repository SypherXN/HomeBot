using Microsoft.Data.Sqlite;
using Xunit;

namespace HomeBot.Tests;

/// <summary>
/// ReminderOffset is stored as seconds; shorthand such as 1d must never reach the column.
/// </summary>
public sealed class ReminderOffsetStorageTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_remoffset_{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            File.Delete(_dbPath);
        }
        catch
        {
            // best-effort
        }
    }

    [Theory]
    [InlineData("1d", "86400")]
    [InlineData("1h", "3600")]
    [InlineData("30m", "1800")]
    [InlineData("86400", "86400")]
    [InlineData("", "")]
    [InlineData("soon", "soon")]
    public void Offsets_are_stored_as_seconds(string input, string stored) =>
        Assert.Equal(stored, ReminderParser.ToStorage(input));

    [Fact]
    public void Reminder_time_is_a_Discord_timestamp_of_the_stored_utc_instant() =>
        Assert.Equal("<t:86400:F>", ReminderService.DiscordTime(new DateTime(1970, 1, 2)));

    [Fact]
    public void Migration_converts_shorthand_without_replaying_past_reminders()
    {
        var db = new DatabaseService(_dbPath);
        using var conn = db.GetConnection();
        conn.Open();

        var past = Insert(conn, "2000-01-01 09:00", "1d", "");
        var upcoming = Insert(conn, "2999-01-01 09:00", "1d", "");
        var recurring = Insert(conn, "2000-01-01 09:00", "1h", "yearly");

        DatabaseSchemaMigrations.All
            .Single(m => m.Id == "020_calendar_reminder_offset_seconds")
            .Apply(conn);

        Assert.Equal(("86400", 1L), Read(conn, past));
        Assert.Equal(("86400", 0L), Read(conn, upcoming));
        Assert.Equal(("3600", 0L), Read(conn, recurring));
    }

    private static long Insert(SqliteConnection conn, string start, string offset, string recurrence)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO CalendarItems (Title, StartDateTime, ReminderOffset, ReminderSent, Recurrence, Status)
            VALUES ('Test', $start, $offset, 0, $rec, 'active');
            SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$start", start);
        cmd.Parameters.AddWithValue("$offset", offset);
        cmd.Parameters.AddWithValue("$rec", recurrence);
        return (long)cmd.ExecuteScalar()!;
    }

    private static (string Offset, long Sent) Read(SqliteConnection conn, long id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ReminderOffset, IFNULL(ReminderSent, 0) FROM CalendarItems WHERE Id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        Assert.True(reader.Read());
        return (reader.GetString(0), reader.GetInt64(1));
    }
}
