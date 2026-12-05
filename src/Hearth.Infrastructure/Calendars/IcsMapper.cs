using Ical.Net;
using Ical.Net.DataTypes;
using Ical.Net.Evaluation;
using Hearth.Domain;
using IcalCalendar = Ical.Net.Calendar;
using IcalEvent = Ical.Net.CalendarComponents.CalendarEvent;

namespace Hearth.Infrastructure.Calendars;

/// <summary>
/// Turns an iCalendar file (RFC 5545, the "secret address in iCal format" Google, Outlook and iCloud
/// give) into the events between two instants. Pure: no network, no clock. Repeating events are
/// expanded with their exceptions and moved occurrences; cancelled ones are left out.
/// </summary>
internal static class IcsMapper
{
    /// <summary>A short note fits on a card's second line; a longer location is cut at a word.</summary>
    public const int MaxNoteLength = 80;

    /// <summary>Far more than a week of anyone's calendar; stops a rule that repeats every minute.</summary>
    public const int MaxOccurrences = 500;

    /// <summary>
    /// The events of <paramref name="ics"/> that overlap [<paramref name="from"/>, <paramref name="to"/>),
    /// on the calendar <paramref name="calendarId"/>. Times without a zone, and all-day dates, are
    /// read as the home's (<paramref name="home"/>), as a calendar app at the home would show them.
    /// </summary>
    public static IReadOnlyList<CalendarEvent> Parse(string ics, string calendarId, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo home)
    {
        ArgumentNullException.ThrowIfNull(ics);
        ArgumentNullException.ThrowIfNull(home);
        var calendar = Load(ics);

        // A day either side, so floating times and all-day dates are found whatever zone the library
        // compares them in; each is then placed at the home and checked against the real window.
        var start = new CalDateTime(from.UtcDateTime.AddDays(-1), "UTC");
        var end = new CalDateTime(to.UtcDateTime.AddDays(1), "UTC");
        var options = new EvaluationOptions { MaxUnmatchedIncrementsLimit = 10_000 };

        var events = new List<CalendarEvent>();
        foreach (var occurrence in calendar.GetOccurrences(start, options).TakeWhileBefore(end).Take(MaxOccurrences))
        {
            if (occurrence.Source is not IcalEvent source || IsCancelled(source))
            {
                continue;
            }

            var allDay = !occurrence.Period.StartTime.HasTime;
            var eventStart = Instant(occurrence.Period.StartTime, home);
            var eventEnd = Instant(occurrence.Period.EffectiveEndTime ?? occurrence.Period.StartTime, home);
            if (eventEnd <= eventStart)
            {
                // A moment, or an all-day event with no end: a day long for a date, else a point in time.
                eventEnd = allDay ? Instant(occurrence.Period.StartTime.AddDays(1), home) : eventStart;
            }

            if (eventStart >= to || (eventEnd <= from && eventStart < from))
            {
                continue;
            }

            var uid = string.IsNullOrWhiteSpace(source.Uid) ? Title(source) : source.Uid.Trim();
            events.Add(new CalendarEvent(
                $"{calendarId}:{uid}:{eventStart.UtcDateTime:yyyyMMdd'T'HHmmss'Z'}",
                Title(source),
                eventStart,
                eventEnd,
                allDay,
                Note(source.Location),
                calendarId));
        }

        return events;
    }

    private static IcalCalendar Load(string ics)
    {
        IcalCalendar? calendar;
        try
        {
            calendar = IcalCalendar.Load(ics);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The library throws its own serialization errors; to the caller this is "not a calendar".
            throw new InvalidDataException("Not an iCalendar file.", ex);
        }

        return calendar ?? throw new InvalidDataException("Not an iCalendar file.");
    }

    private static bool IsCancelled(IcalEvent source) =>
        string.Equals(source.Status, "CANCELLED", StringComparison.OrdinalIgnoreCase);

    /// <summary>A private event in a shared calendar has no summary; it still takes the time.</summary>
    private static string Title(IcalEvent source) =>
        string.IsNullOrWhiteSpace(source.Summary) ? "Busy" : OneLine(source.Summary);

    private static string? Note(string? location)
    {
        if (string.IsNullOrWhiteSpace(location))
        {
            return null;
        }

        var text = OneLine(location);
        if (text.Length <= MaxNoteLength)
        {
            return text;
        }

        var cut = text.LastIndexOf(' ', MaxNoteLength - 1);
        return string.Concat(text.AsSpan(0, cut > 0 ? cut : MaxNoteLength - 1).TrimEnd(" ,;:.-".AsSpan()), "…");
    }

    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// The instant a calendar time stands for: a zoned or UTC time as it is, and a date or a floating
    /// time (no zone) at the home.
    /// </summary>
    private static DateTimeOffset Instant(CalDateTime time, TimeZoneInfo home)
    {
        if (time.HasTime && !time.IsFloating)
        {
            return new DateTimeOffset(DateTime.SpecifyKind(time.AsUtc, DateTimeKind.Utc));
        }

        var local = DateTime.SpecifyKind(time.HasTime ? time.Value : time.Date.ToDateTime(TimeOnly.MinValue), DateTimeKind.Unspecified);
        // A wall time skipped by the clocks going forward is read as the hour after.
        while (home.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }

        return new DateTimeOffset(local, home.GetUtcOffset(local)).ToUniversalTime();
    }
}
