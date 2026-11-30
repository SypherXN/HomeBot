using System.Globalization;
using Xunit;

namespace HomeBot.Tests;

/// <summary>
/// Guards the two normalizers the calendar create paths use: <see cref="CalendarService.NormalizeCalendarUserInputToUtcStorage"/>
/// for user input, and <see cref="CalendarService.NormalizeCalendarInstantToUtcStorage"/> for already-stored UTC replay.
/// </summary>
public class CalendarInstantNormalizeTests
{
    /// <summary>Household zone with no DST and a large offset, so expectations are stable.</summary>
    private const string HouseholdTzId = "Asia/Tokyo";

    [Fact]
    public void User_input_space_form_is_wall_time_but_storage_replay_is_utc()
    {
        Assert.True(TimeZoneResolver.TryFind(HouseholdTzId, out var tz));
        const string raw = "2026-11-05 19:00";

        // Create input: 19:00 wall in JST (UTC+9) -> 10:00 UTC.
        Assert.Equal("2026-11-05 10:00", CalendarService.NormalizeCalendarUserInputToUtcStorage(raw, tz));
        // Storage replay (EditItem / PATCH): already UTC, must stay unchanged.
        Assert.Equal(raw, CalendarService.NormalizeCalendarInstantToUtcStorage(raw, tz));
    }

    [Fact]
    public void User_input_iso_wall_time_uses_household_offset()
    {
        Assert.True(TimeZoneResolver.TryFind(HouseholdTzId, out var tz));

        // 2026-11-05 is JST (UTC+9, no DST), so 19:00 wall -> 10:00 UTC.
        Assert.Equal(
            "2026-11-05 10:00",
            CalendarService.NormalizeCalendarUserInputToUtcStorage("2026-11-05T19:00", tz));
    }

    [Theory]
    [InlineData("2026-11-05T19:00")]
    [InlineData("2026-11-05 19:00")]
    [InlineData("tomorrow 6pm")]
    [InlineData("in 2 hours")]
    [InlineData("")]
    public void User_input_normalize_produces_utc_storage_and_never_throws(string raw)
    {
        Assert.True(TimeZoneResolver.TryFind(HouseholdTzId, out var tz));

        // Relative inputs ("tomorrow 6pm", "in 2 hours") resolve against the event zone's wall clock, so the result
        // no longer depends on where the server is located.
        var normalized = CalendarService.NormalizeCalendarUserInputToUtcStorage(raw, tz);

        if (raw.Length == 0)
        {
            Assert.Equal("", normalized);
            return;
        }

        Assert.True(
            DateTime.TryParseExact(
                normalized,
                "yyyy-MM-dd HH:mm",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _),
            $"expected UTC storage 'yyyy-MM-dd HH:mm', got '{normalized}' for '{raw}'");
    }

    [Theory]
    [InlineData("tomorrow 6pm")]
    [InlineData("in 2 hours")]
    public void User_input_relative_input_is_converted_not_passed_through(string raw)
    {
        Assert.True(TimeZoneResolver.TryFind(HouseholdTzId, out var tz));

        var normalized = CalendarService.NormalizeCalendarUserInputToUtcStorage(raw, tz);

        Assert.NotEqual(raw, normalized);
        Assert.True(
            DateTime.TryParseExact(
                normalized,
                "yyyy-MM-dd HH:mm",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _),
            $"expected UTC storage 'yyyy-MM-dd HH:mm', got '{normalized}' for '{raw}'");
    }

    [Fact]
    public void Parser_resolves_relative_phrases_against_the_supplied_wall_clock()
    {
        // Injected "13:00 household wall time" must yield 15:00 household wall time, not server-clock + 2h.
        var householdNow = new DateTime(2026, 7, 1, 13, 0, 0, DateTimeKind.Unspecified);

        var parsedHours = DateParser.Parse("in 2 hours", householdNow);
        Assert.Equal(new DateTime(2026, 7, 1, 15, 0, 0), parsedHours);
        Assert.Equal(DateTimeKind.Unspecified, parsedHours!.Value.Kind);

        var parsedTomorrow = DateParser.Parse("tomorrow 6pm", householdNow);
        Assert.Equal(new DateTime(2026, 7, 2, 18, 0, 0), parsedTomorrow);
        Assert.Equal(DateTimeKind.Unspecified, parsedTomorrow!.Value.Kind);
    }

    [Fact]
    public void Parser_without_a_supplied_now_keeps_the_machine_clock()
    {
        var before = DateTime.Now.AddHours(2).AddMinutes(-1);
        var parsed = DateParser.Parse("in 2 hours");
        var after = DateTime.Now.AddHours(2).AddMinutes(1);

        Assert.NotNull(parsed);
        Assert.InRange(parsed!.Value, before, after);
    }

    [Fact]
    public void Relative_phrase_stores_event_zone_now_plus_two_hours_not_server_now_plus_two()
    {
        Assert.True(TimeZoneResolver.TryFind("America/Los_Angeles", out var tz));

        // Household wall + 2h converted back from LA is UTC now + 2h whatever the offset; using the server clock
        // (UTC here) instead lands ~7-8h later. Only correct when the machine clock already is the household zone.
        var utcBefore = DateTime.UtcNow.AddHours(2).AddMinutes(-2);
        var stored = CalendarService.NormalizeCalendarUserInputToUtcStorage("in 2 hours", tz);
        var utcAfter = DateTime.UtcNow.AddHours(2).AddMinutes(2);

        var storedUtc = DateTime.ParseExact(
            stored,
            "yyyy-MM-dd HH:mm",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        Assert.InRange(storedUtc, utcBefore, utcAfter);
    }

    [Theory]
    [InlineData("2026-03-08 02:30")]
    [InlineData("2026-03-08T02:30")]
    public void Spring_forward_gap_wall_time_uses_pre_transition_offset(string raw)
    {
        Assert.True(TimeZoneResolver.TryFind("America/Los_Angeles", out var tz));

        // 02:30 on 2026-03-08 does not exist in Los Angeles. This used to throw ArgumentException from
        // ConvertTimeToUtc (HTTP 500 / generic Discord error); RFC 5545 keeps the pre-transition -08:00 offset,
        // so 02:30 local becomes 03:30 PDT = 10:30Z.
        var stored = CalendarService.NormalizeCalendarUserInputToUtcStorage(raw, tz);

        Assert.Equal("2026-03-08 10:30", stored);
    }

    [Fact]
    public void Ambiguous_fall_back_wall_time_keeps_its_resolution()
    {
        Assert.True(TimeZoneResolver.TryFind("America/Los_Angeles", out var tz));

        // 2026-11-01 01:30 occurs twice in Los Angeles; ConvertTimeToUtc resolves it to PST (-08:00) = 09:30Z.
        // Pinned so the gap fallback cannot drift this case.
        Assert.Equal(
            "2026-11-01 09:30",
            CalendarService.NormalizeCalendarUserInputToUtcStorage("2026-11-01 01:30", tz));
        Assert.Equal(
            "2026-11-01 09:30",
            CalendarService.NormalizeCalendarUserInputToUtcStorage("2026-11-01T01:30", tz));
    }

    [Fact]
    public void Stored_create_output_is_stable_under_edit_replay()
    {
        Assert.True(TimeZoneResolver.TryFind(HouseholdTzId, out var tz));

        // Create stores UTC; EditItem re-normalizes the stored value, which must not shift it again.
        var stored = CalendarService.NormalizeCalendarUserInputToUtcStorage("2026-11-05 19:00", tz);

        Assert.Equal("2026-11-05 10:00", stored);
        Assert.Equal(stored, CalendarService.NormalizeCalendarInstantToUtcStorage(stored, tz));
    }

    [Fact]
    public void Ics_second_precision_storage_replay_is_utc_but_user_input_is_wall_time()
    {
        Assert.True(TimeZoneResolver.TryFind(HouseholdTzId, out var tz));

        // ICS import writes 'yyyy-MM-dd HH:mm:ss' already in UTC; replaying it via EditItem must not shift it.
        Assert.Equal(
            "2026-11-05 19:00",
            CalendarService.NormalizeCalendarInstantToUtcStorage("2026-11-05 19:00:00", tz));

        // The same shape typed by a user is still household wall time (see NormalizeCalendarUserInputToUtcStorage).
        Assert.Equal(
            "2026-11-05 10:00",
            CalendarService.NormalizeCalendarUserInputToUtcStorage("2026-11-05 19:00:30", tz));
    }

    [Theory]
    [InlineData("2026-11-05T19:00:00Z", "2026-11-05 19:00")]
    [InlineData("2026-11-05T19:00:00+09:00", "2026-11-05 10:00")]
    public void Offset_bearing_input_is_an_absolute_instant_not_event_zone_wall_time(string raw, string expected)
    {
        Assert.True(TimeZoneResolver.TryFind(HouseholdTzId, out var tz));

        Assert.Equal(expected, CalendarService.NormalizeCalendarInstantToUtcStorage(raw, tz));
        Assert.Equal(expected, CalendarService.NormalizeCalendarUserInputToUtcStorage(raw, tz));
    }
}
