using Discord;
using Microsoft.Data.Sqlite;
using Discord.WebSocket;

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

    private static void WriteSeriesStart(SqliteConnection conn, int id, DateTime nextStart)
    {
        var updateCmd = conn.CreateCommand();
        updateCmd.CommandText = @"
            UPDATE CalendarItems
            SET StartDateTime = $next, ReminderSent = 0
            WHERE Id = $id";
        updateCmd.Parameters.AddWithValue("$next", nextStart.ToString("yyyy-MM-dd HH:mm"));
        updateCmd.Parameters.AddWithValue("$id", id);
        updateCmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Moves a recurring series start forward one step after a reminder (or skipped instance).
    /// </summary>
    private static void AdvanceRecurringStart(SqliteConnection conn, int id, DateTime currentStart, string recurrence)
    {
        var next = CalendarRecurrenceAdvance.NextStart(currentStart, recurrence);
        if (next <= currentStart)
        {
            // Unknown recurrence — mark sent so we do not spam every poll.
            var mark = conn.CreateCommand();
            mark.CommandText = "UPDATE CalendarItems SET ReminderSent = 1 WHERE Id = $id";
            mark.Parameters.AddWithValue("$id", id);
            mark.ExecuteNonQuery();
            return;
        }

        WriteSeriesStart(conn, id, next);
    }

    /// <summary>One due-reminder row, copied out of the reader before any async work.</summary>
    private sealed record DueReminder(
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

        var now = DateTime.Now;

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

        if (!DateTime.TryParse(startStr, out var start))
            return;

        if (!double.TryParse(offsetStr, out var seconds))
            return;

        var titleForMessage = title;
        var eventTimeForReminder = start;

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
                WriteSeriesStart(conn, id, healed);
                start = healed;
                eventTimeForReminder = healed;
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
                        AdvanceRecurringStart(conn, id, start, recurrence);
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

        if (channel != null)
        {
            await channel.SendMessageAsync(
                $"⏰ Reminder: {mention}\n" +
                $"🆔 ID: #{id}\n" +
                $"📝 Name: {titleForMessage}\n" +
                $"📅 Event Time: {eventTimeForReminder}",
                allowedMentions: AllowedMentions.All
            );
        }

        // Persist sent state before the best-effort DM/push notifications: a prefs, DM or
        // push failure must not re-send the primary channel reminder every poll.
        if (!string.IsNullOrWhiteSpace(recurrence))
        {
            AdvanceRecurringStart(conn, id, start, recurrence);
        }
        else
        {
            var updateCmd = conn.CreateCommand();
            updateCmd.CommandText = @"
                UPDATE CalendarItems
                SET ReminderSent = 1
                WHERE Id = $id";

            updateCmd.Parameters.AddWithValue("$id", id);
            updateCmd.ExecuteNonQuery();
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
                    $"📅 {eventTimeForReminder:yyyy-MM-dd HH:mm}");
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
                $"{titleForMessage} · {eventTimeForReminder:yyyy-MM-dd HH:mm}",
                $"/calendar?highlight={id}");
        }
    }
}
