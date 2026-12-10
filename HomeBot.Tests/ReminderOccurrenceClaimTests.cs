using Microsoft.Data.Sqlite;
using Xunit;

namespace HomeBot.Tests;

/// <summary>
/// Offline SQLite tests for the reminder claim/release CAS helpers. These pin the invariant that a
/// due occurrence is claimed atomically against the full snapshot, so a concurrent reschedule,
/// offset/recurrence edit or status change is never overwritten and never sends a stale reminder.
/// No Discord is involved: the helpers only touch the row.
/// </summary>
public sealed class ReminderOccurrenceClaimTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DatabaseService _db;

    public ReminderOccurrenceClaimTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"homebot_remclaim_{Guid.NewGuid():N}.db");
        if (File.Exists(_dbPath))
            File.Delete(_dbPath);
        _db = new DatabaseService(_dbPath);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(_dbPath))
                File.Delete(_dbPath);
        }
        catch
        {
            // best-effort
        }
    }

    private SqliteConnection Open()
    {
        var conn = _db.GetConnection();
        conn.Open();
        return conn;
    }

    /// <summary>Insert an active calendar row and return its Id.</summary>
    private static int Insert(
        SqliteConnection conn,
        string start = "2026-07-10 09:00",
        string offset = "3600",
        string? recurrence = null,
        string status = "active",
        int reminderSent = 0)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO CalendarItems
                (Title, StartDateTime, ReminderOffset, ReminderSent, AssignedTo, Recurrence, Status)
            VALUES ('Test', $start, $offset, $sent, NULL, $rec, $status);
            SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$start", start);
        cmd.Parameters.AddWithValue("$offset", offset);
        cmd.Parameters.AddWithValue("$sent", reminderSent);
        cmd.Parameters.AddWithValue("$rec", (object?)recurrence ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$status", status);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static ReminderService.DueReminder Snapshot(
        int id,
        string start = "2026-07-10 09:00",
        string offset = "3600",
        string? recurrence = null,
        int reminderSent = 0)
        => new(id, "Test", start, offset, reminderSent, null, recurrence ?? "");

    private static (string Start, string Offset, string Recurrence, int Sent, string Status) Read(
        SqliteConnection conn, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT IFNULL(StartDateTime, ''), IFNULL(ReminderOffset, ''),
                   IFNULL(Recurrence, ''), IFNULL(ReminderSent, 0), IFNULL(Status, '')
            FROM CalendarItems WHERE Id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        return (r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4));
    }

    private static void Exec(SqliteConnection conn, string sql, int id)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void OneOff_claim_succeeds_once_and_second_claim_fails()
    {
        using var conn = Open();
        var id = Insert(conn);
        var snap = Snapshot(id);

        Assert.True(ReminderService.TryClaimOccurrence(conn, snap));
        Assert.Equal(1, Read(conn, id).Sent);

        // ReminderSent is now 1, so the snapshot no longer matches: no duplicate send.
        Assert.False(ReminderService.TryClaimOccurrence(conn, snap));
        Assert.Equal(1, Read(conn, id).Sent);
    }

    [Fact]
    public void Recurring_claim_advances_start_once()
    {
        using var conn = Open();
        var id = Insert(conn, recurrence: "daily");
        var snap = Snapshot(id, recurrence: "daily");

        Assert.True(ReminderService.TryClaimOccurrence(conn, snap));
        var after = Read(conn, id);
        Assert.Equal("2026-07-11 09:00", after.Start);
        Assert.Equal(0, after.Sent);

        // The stale snapshot (old start) can no longer claim the advanced row.
        Assert.False(ReminderService.TryClaimOccurrence(conn, snap));
    }

    [Theory]
    [InlineData("UPDATE CalendarItems SET StartDateTime = '2026-07-10 08:00' WHERE Id = $id")]
    [InlineData("UPDATE CalendarItems SET ReminderOffset = '7200' WHERE Id = $id")]
    [InlineData("UPDATE CalendarItems SET Recurrence = 'daily' WHERE Id = $id")]
    [InlineData("UPDATE CalendarItems SET Status = 'cancelled' WHERE Id = $id")]
    public void Claim_refused_when_snapshot_field_changed_after_read(string mutation)
    {
        using var conn = Open();
        var id = Insert(conn);
        var snap = Snapshot(id);
        Exec(conn, mutation, id);

        Assert.False(ReminderService.TryClaimOccurrence(conn, snap));
        // The concurrent change is preserved; the reminder was never consumed.
        Assert.Equal(0, Read(conn, id).Sent);
    }

    [Fact]
    public void Release_does_not_rearm_a_cancelled_row()
    {
        using var conn = Open();
        var id = Insert(conn);
        var snap = Snapshot(id);
        Assert.True(ReminderService.TryClaimOccurrence(conn, snap));
        Exec(conn, "UPDATE CalendarItems SET Status = 'cancelled' WHERE Id = $id", id);

        Assert.False(ReminderService.TryReleaseOccurrence(conn, snap));
        Assert.Equal(1, Read(conn, id).Sent);
    }

    [Fact]
    public void Claim_still_succeeds_when_only_cosmetic_title_changed()
    {
        // Title/AssignedTo only affect the mention/text, not whether the send is safe.
        using var conn = Open();
        var id = Insert(conn);
        var snap = Snapshot(id);
        Exec(conn, "UPDATE CalendarItems SET Title = 'Renamed' WHERE Id = $id", id);

        Assert.True(ReminderService.TryClaimOccurrence(conn, snap));
        Assert.Equal(1, Read(conn, id).Sent);
    }

    [Fact]
    public void Released_claim_is_claimable_again_after_send_failure()
    {
        using var conn = Open();
        var id = Insert(conn);
        var snap = Snapshot(id);

        Assert.True(ReminderService.TryClaimOccurrence(conn, snap));
        Assert.True(ReminderService.TryReleaseOccurrence(conn, snap));
        Assert.Equal(0, Read(conn, id).Sent);

        // Next poll retries the same occurrence.
        Assert.True(ReminderService.TryClaimOccurrence(conn, snap));
        Assert.Equal(1, Read(conn, id).Sent);
    }

    [Fact]
    public void Release_does_not_touch_a_rescheduled_row()
    {
        using var conn = Open();
        var id = Insert(conn);
        var snap = Snapshot(id);

        Assert.True(ReminderService.TryClaimOccurrence(conn, snap));
        // A concurrent reschedule moved the row; release must not reset it.
        Exec(conn, "UPDATE CalendarItems SET StartDateTime = '2026-08-01 09:00' WHERE Id = $id", id);

        Assert.False(ReminderService.TryReleaseOccurrence(conn, snap));
        var after = Read(conn, id);
        Assert.Equal("2026-08-01 09:00", after.Start);
        Assert.Equal(1, after.Sent);
    }

    [Fact]
    public void Recurring_advance_refused_for_stale_start()
    {
        using var conn = Open();
        var id = Insert(conn, recurrence: "daily");
        var snap = Snapshot(id, recurrence: "daily");
        // Another claim already advanced the series.
        Exec(conn, "UPDATE CalendarItems SET StartDateTime = '2026-07-11 09:00' WHERE Id = $id", id);

        Assert.False(ReminderService.TryAdvanceOccurrence(conn, snap, DateTime.Parse("2026-07-12 09:00")));
        Assert.Equal("2026-07-11 09:00", Read(conn, id).Start);
    }

    [Fact]
    public void Heal_never_overwrites_rescheduled_row()
    {
        using var conn = Open();
        var id = Insert(conn, start: "2026-07-10 00:00", offset: "86400", recurrence: "yearly");
        var snap = Snapshot(id, start: "2026-07-10 00:00", offset: "86400", recurrence: "yearly");
        // User rescheduled the series since the snapshot was taken.
        Exec(conn, "UPDATE CalendarItems SET StartDateTime = '2026-12-25 00:00' WHERE Id = $id", id);

        // Heal write must be a no-op: zero rows affected, reschedule preserved.
        Assert.False(ReminderService.TryAdvanceOccurrence(conn, snap, DateTime.Parse("2027-07-10 00:00")));
        var after = Read(conn, id);
        Assert.Equal("2026-12-25 00:00", after.Start);
        Assert.Equal(0, after.Sent);
    }

    [Fact]
    public void Heal_advances_matching_stale_row()
    {
        using var conn = Open();
        var id = Insert(conn, start: "2026-07-10 00:00", offset: "86400", recurrence: "yearly");
        var snap = Snapshot(id, start: "2026-07-10 00:00", offset: "86400", recurrence: "yearly");

        Assert.True(ReminderService.TryAdvanceOccurrence(conn, snap, DateTime.Parse("2027-07-10 00:00")));
        Assert.Equal("2027-07-10 00:00", Read(conn, id).Start);
    }
}
