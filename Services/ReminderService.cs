using Discord;
using Microsoft.Data.Sqlite;
using Discord.WebSocket;
using System.Globalization;

/// <summary>
/// Background worker that checks calendar reminders and posts notifications.
/// </summary>
public class ReminderService
{
    private readonly DatabaseService _db;
    private readonly DiscordSocketClient _client;
    private readonly ChannelBindingService _binding;
    private readonly NotificationPreferencesService _prefs;
    private readonly WebPushService _push;
    // ponytail: unbounded in theory, but one entry per misconfigured due reminder per process; a long-idle channel stays quiet.
    private readonly HashSet<long> _unreachableChannelWarned = new();
    private readonly HashSet<int> _unreadableOffsetWarned = new();

    public ReminderService(
        DatabaseService db,
        DiscordSocketClient client,
        ChannelBindingService binding,
        NotificationPreferencesService prefs,
        WebPushService push)
    {
        _db = db;
        _client = client;
        _binding = binding;
        _prefs = prefs;
        _push = push;
    }

    /// <summary>
    /// Starts the reminder polling loop. A failed poll is logged and retried; a transient
    /// Discord or DB error must never kill the loop until the next process restart.
    /// </summary>
    public async Task StartAsync()
    {
        var pollSeconds = ReadReminderPollSeconds();
        while (true)
        {
            try
            {
                await CheckReminders();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HomeBot Reminder] Poll failed: {ex}");
            }

            await Task.Delay(TimeSpan.FromSeconds(pollSeconds));
        }
    }

    /// <summary>Default 30s; override with HOMEBOT_REMINDER_POLL_SECONDS (10–300).</summary>
    private static int ReadReminderPollSeconds()
    {
        var raw = Environment.GetEnvironmentVariable("HOMEBOT_REMINDER_POLL_SECONDS");
        if (!int.TryParse(raw, out var seconds))
            return 30;
        return Math.Clamp(seconds, 10, 300);
    }

    private static bool ShouldSendCalendarReminderDm() =>
        string.Equals(
            Environment.GetEnvironmentVariable("HOMEBOT_CALENDAR_REMINDER_DM")?.Trim(),
            "true",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Atomically claims a due occurrence. A one-off row gets <c>ReminderSent = 1</c>; a recurring
    /// row instead advances <c>StartDateTime</c> to the next occurrence. The compare-and-set matches
    /// every field the notification text and scheduling depend on (<c>Id</c>, active status, unsent,
    /// start, offset, recurrence; NULL-safe), so a concurrent reschedule, offset/recurrence edit or
    /// status change makes this a no-op. <c>Title</c>/<c>AssignedTo</c> are intentionally excluded:
    /// a mismatch there only changes the mention/wording, not whether the send is safe.
    /// Returns false (zero rows) when the row changed since the snapshot — the caller must skip.
    /// </summary>
    internal static bool TryClaimOccurrence(SqliteConnection conn, DueReminder snapshot)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.Recurrence) &&
            TryParseStoredStart(snapshot.Start, out var start))
        {
            var next = CalendarRecurrenceAdvance.NextStart(start, snapshot.Recurrence);
            if (next > start)
                return TryAdvanceOccurrence(conn, snapshot, next);
        }

        // One-off row, or a recurring row with an unknown recurrence token: mark sent so it
        // never re-fires (mirrors the old AdvanceRecurringStart fallback).
        return TryMarkSentOccurrence(conn, snapshot);
    }

    /// <summary>Advances a recurring row's start, CAS'd against the full snapshot.</summary>
    internal static bool TryAdvanceOccurrence(SqliteConnection conn, DueReminder snapshot, DateTime nextStart)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE CalendarItems
            SET StartDateTime = $next, ReminderSent = 0
            WHERE Id = $id
              AND Status = 'active'
              AND IFNULL(ReminderSent, 0) = 0
              AND IFNULL(StartDateTime, '') = $start
              AND IFNULL(ReminderOffset, '') = $offset
              AND IFNULL(Recurrence, '') = $recurrence";
        cmd.Parameters.AddWithValue("$next", nextStart.ToString("yyyy-MM-dd HH:mm"));
        AddSnapshotParams(cmd, snapshot);
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>Marks a one-off row sent, CAS'd against the full snapshot.</summary>
    internal static bool TryMarkSentOccurrence(SqliteConnection conn, DueReminder snapshot)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE CalendarItems
            SET ReminderSent = 1
            WHERE Id = $id
              AND Status = 'active'
              AND IFNULL(ReminderSent, 0) = 0
              AND IFNULL(StartDateTime, '') = $start
              AND IFNULL(ReminderOffset, '') = $offset
              AND IFNULL(Recurrence, '') = $recurrence";
        AddSnapshotParams(cmd, snapshot);
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// Releases a claim after a failed send so the next poll retries. Only resets when the row still
    /// matches the claimed occurrence (start, offset, recurrence); a concurrent reschedule is left
    /// untouched. Recurring rows are never released: their advance is final by design.
    /// </summary>
    internal static bool TryReleaseOccurrence(SqliteConnection conn, DueReminder snapshot)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            UPDATE CalendarItems
            SET ReminderSent = 0
            WHERE Id = $id
              AND Status = 'active'
              AND ReminderSent = 1
              AND IFNULL(StartDateTime, '') = $start
              AND IFNULL(ReminderOffset, '') = $offset
              AND IFNULL(Recurrence, '') = $recurrence";
        AddSnapshotParams(cmd, snapshot);
        return cmd.ExecuteNonQuery() == 1;
    }

    /// <summary>
    /// Parses the stored start without depending on the host culture's calendar: storage is
    /// invariant "yyyy-MM-dd HH:mm" (or seconds from ICS import), so a non-Gregorian default
    /// culture cannot misread it and strand a recurring series.
    /// </summary>
    private static bool TryParseStoredStart(string value, out DateTime start) =>
        DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out start)
        || DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out start)
        || DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out start);

    private static void AddSnapshotParams(SqliteCommand cmd, DueReminder snapshot)    {
        cmd.Parameters.AddWithValue("$id", snapshot.Id);
        cmd.Parameters.AddWithValue("$start", snapshot.Start);
        cmd.Parameters.AddWithValue("$offset", snapshot.Offset);
        cmd.Parameters.AddWithValue("$recurrence", snapshot.Recurrence);
    }

    /// <summary>Discord renders this tag in each reader's own time zone.</summary>
    internal static string DiscordTime(DateTime utc) =>
        $"<t:{new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds()}:F>";

    /// <summary>One due-reminder row, copied out of the reader before any async work.</summary>
    internal sealed record DueReminder(
        int Id,
        string Title,
        string Start,
        string Offset,
        int ReminderSent,
        ulong? Assigned,
        string Recurrence);

    /// <summary>
    /// Checks active reminders and sends due notifications.
    /// </summary>
    private async Task CheckReminders()
    {
        // The worker starts with the process, before the gateway reaches Ready. Without a
        // live socket GetChannel returns null, and a due reminder would then be marked sent
        // (or a recurring series advanced) without ever being posted. Skip the whole tick
        // instead; the next poll retries once the connection is up.
        if (!DiscordGatewayGate.IsConnected(_client.ConnectionState))
            return;

        using var conn = _db.GetConnection();
        conn.Open();

        var due = new List<DueReminder>();

        // Materialize rows and close the reader before any await: the connection also
        // runs UPDATEs below and a live reader must not span Discord/push I/O.
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
            SELECT Id, Title, StartDateTime, ReminderOffset, ReminderSent, AssignedTo, Recurrence
            FROM CalendarItems
            WHERE Status = 'active' 
            AND ReminderOffset IS NOT NULL 
            AND ReminderOffset != ''";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                // A single NULL cannot schedule a reminder; skip it instead of letting
                // GetString abort the whole poll.
                if (reader.IsDBNull(2) || reader.IsDBNull(3))
                    continue;

                due.Add(new DueReminder(
                    reader.GetInt32(0),
                    reader.IsDBNull(1) ? "" : reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : (ulong?)reader.GetInt64(5),
                    reader.IsDBNull(6) ? "" : reader.GetString(6)));
            }
        }

        // Stored starts are UTC, whatever zone the host is in.
        var now = DateTime.UtcNow;

        foreach (var reminder in due)
        {
            try
            {
                await ProcessReminder(conn, reminder, now);
            }
            catch (Exception ex)
            {
                // One bad reminder/channel must not abort the rest of this tick.
                Console.WriteLine($"[HomeBot Reminder] Reminder #{reminder.Id} failed: {ex}");
            }
        }
    }

    private async Task ProcessReminder(SqliteConnection conn, DueReminder reminder, DateTime now)
    {
        int id = reminder.Id;
        string title = reminder.Title;
        string startStr = reminder.Start;
        string offsetStr = reminder.Offset;
        int reminderSent = reminder.ReminderSent;

        ulong? assigned = reminder.Assigned;
        string recurrence = reminder.Recurrence;

        string mention;

        if (!assigned.HasValue)
        {
            mention = "";
        }
        else if (assigned.Value == 0)
        {
            mention = "@everyone";
        }
        else
        {
            mention = $"<@{assigned.Value}>";
        }

        if (!TryParseStoredStart(startStr, out var start))
            return;

        if (!ReminderParser.TryGetSeconds(offsetStr, out var seconds))
        {
            if (_unreadableOffsetWarned.Add(id))
                Console.WriteLine($"[HomeBot Reminder] Reminder #{id} skipped: unreadable offset '{offsetStr}'.");
            return;
        }

        var titleForMessage = title;
        var eventTimeForReminder = start;
        // CAS snapshot: tracks this row's claimed state as we heal/advance it, so every write
        // matches the exact values the notification was built from.
        var snap = reminder;

        // Heal stuck monthly/yearly rows that never advanced (constant re-fire).
        // If the reminder became due more than ~2 minutes ago, advance without notifying again.
        if (!string.IsNullOrWhiteSpace(recurrence) && reminderSent == 0)
        {
            var healed = CalendarRecurrenceAdvance.AdvancePastStaleReminders(
                start,
                recurrence,
                TimeSpan.FromSeconds(seconds),
                now);
            if (healed > start)
            {
                // Same all-fields CAS as a claim: never rewrite a row that changed since
                // the snapshot. Zero rows means a concurrent reschedule/edit won — skip it.
                if (!TryAdvanceOccurrence(conn, snap, healed))
                    return;
                start = healed;
                eventTimeForReminder = healed;
                snap = snap with { Start = healed.ToString("yyyy-MM-dd HH:mm") };
            }
        }

        if (!string.IsNullOrWhiteSpace(recurrence))
        {
            try
            {
                var instanceKey = CalendarService.NormalizeDbStartToInstanceKeyUtc(
                    start.ToString("yyyy-MM-dd HH:mm"));
                if (CalendarService.TryLoadRecurrenceExceptionForReminder(
                        conn,
                        id,
                        instanceKey,
                        out var overrideTitle,
                        out var overrideStartZ,
                        out var suppressSend))
                {
                    if (suppressSend)
                    {
                        // Advance past this suppressed instance with the same CAS; a row that
                        // changed since the snapshot is left alone.
                        TryClaimOccurrence(conn, snap);
                        return;
                    }

                    if (!string.IsNullOrEmpty(overrideTitle))
                        titleForMessage = overrideTitle;
                    if (!string.IsNullOrWhiteSpace(overrideStartZ) &&
                        DateTimeOffset.TryParse(
                            overrideStartZ,
                            System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal |
                            System.Globalization.DateTimeStyles.AdjustToUniversal,
                            out var dto))
                    {
                        eventTimeForReminder = dto.UtcDateTime;
                    }
                }
            }
            catch
            {
                // Bad start string — skip this row.
                return;
            }
        }

        var reminderTime = eventTimeForReminder.AddSeconds(-seconds);

        if (reminderSent != 0 || now < reminderTime)
            return;

        var channelId = _binding.GetChannel("calendar");

        if (!channelId.HasValue)
            return;

        var channel = _client.GetChannel(channelId.Value) as IMessageChannel;

        if (channel is null)
        {
            // A deleted channel or an incomplete cache must not consume the reminder:
            // log once and leave it unmarked. A one-off can still post on a later tick;
            // a recurring series heals past the missed occurrence after ~2 minutes.
            if (_unreachableChannelWarned.Add(id))
            {
                Console.WriteLine(
                    $"[HomeBot Reminder] Reminder #{id} skipped: calendar channel {channelId.Value} is not reachable (not marked sent).");
            }

            return;
        }

        _unreachableChannelWarned.Remove(id);

        // Claim BEFORE sending. If the row changed since the snapshot (reschedule, offset/
        // recurrence edit, cancellation, or an earlier claim), this is a no-op and we skip
        // the send entirely rather than post a stale occurrence or overwrite the change.
        if (!TryClaimOccurrence(conn, snap))
            return;

        try
        {
            await channel.SendMessageAsync(
                $"⏰ Reminder: {mention}\n" +
                $"🆔 ID: #{id}\n" +
                $"📝 Name: {titleForMessage}\n" +
                $"📅 Event Time: {DiscordTime(eventTimeForReminder)}",
                allowedMentions: AllowedMentions.All
            );
        }
        catch
        {
            // Send failed after the claim: release a one-off so the next poll retries, but only
            // if the row still matches what we claimed. A recurring series already advanced in
            // the claim; its occurrence is skipped by design (no duplicate sends).
            if (string.IsNullOrWhiteSpace(snap.Recurrence))
                TryReleaseOccurrence(conn, snap);
            throw;
        }

        if (ShouldSendCalendarReminderDm() &&
            assigned.HasValue &&
            assigned.Value != 0 &&
            _prefs.ShouldReceive(assigned.Value, "calendar_dm") &&
            _client.GetUser(assigned.Value) is IUser dmUser)
        {
            try
            {
                await dmUser.SendMessageAsync(
                    $"⏰ **Calendar reminder**\n" +
                    $"📝 {titleForMessage}\n" +
                    $"📅 {DiscordTime(eventTimeForReminder)}");
            }
            catch
            {
                // DMs may be disabled — channel reminder still sent.
            }
        }

        if (assigned.HasValue &&
            assigned.Value != 0 &&
            _prefs.ShouldReceive(assigned.Value, "calendar_dm"))
        {
            await _push.TryNotifyUserAsync(
                assigned.Value,
                "Calendar reminder",
                $"{titleForMessage} · {eventTimeForReminder:yyyy-MM-dd HH:mm} UTC",
                $"/calendar?highlight={id}");
        }
    }
}
