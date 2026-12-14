using System.Globalization;
using System.Text.Json;

namespace Mailroom;

// One event, in this PC's time. All-day events run from midnight on their first day to midnight after their last.
// Id is "<calendar id>/<event id>"; each recurring meeting is one event per day it happens.
public record CalEvent(string Id, long AccountId, string Calendar, string Title, DateTime Start, DateTime End, bool AllDay, string Location = "")
{
    public string When => AllDay ? "all day" : $"{Start:HH:mm} to {End:HH:mm}";
}

// A task: a Google task ("<list id>/<task id>", Due the day it is due or none), or a flagged message (Id its message id, Mail true).
public record TaskItem(string Id, long AccountId, string Title, DateTime? Due, string Detail = "", bool Mail = false);

public static class Cal
{
    // The days a view shows: one, the week around day, or the six weeks around day's month, each week starting on firstDay.
    public static (DateTime From, int Days) Range(string view, DateTime day, DayOfWeek firstDay)
    {
        DateTime WeekOf(DateTime d) => d.Date.AddDays(-(((int)d.DayOfWeek - (int)firstDay + 7) % 7));
        return view switch
        {
            "Day" => (day.Date, 1),
            "Month" => (WeekOf(new DateTime(day.Year, day.Month, 1)), 42),
            _ => (WeekOf(day), 7),
        };
    }

    // Events that overlap side by side in a day: each gets the first lane free at its start; lanes is how many the day needs.
    // ponytail: one width for the whole day, so an event that overlaps nothing is narrow on a busy day; per-cluster widths if it bothers anyone
    public static (Dictionary<CalEvent, int> Lane, int Lanes) Lanes(IEnumerable<CalEvent> day)
    {
        var lane = new Dictionary<CalEvent, int>();
        var ends = new List<DateTime>();
        foreach (var e in day.OrderBy(e => e.Start).ThenByDescending(e => e.End))
        {
            var i = ends.FindIndex(end => end <= e.Start);
            if (i < 0) { i = ends.Count; ends.Add(e.End); } else ends[i] = e.End;
            lane[e] = i;
        }
        return (lane, Math.Max(ends.Count, 1));
    }

    // An event from Google Calendar's events list, or null when it was cancelled.
    public static CalEvent? FromGoogle(long accountId, string calendarId, string calendarName, JsonElement e)
    {
        if (Str(e, "status") == "cancelled") return null;
        var allDay = e.GetProperty("start").TryGetProperty("date", out _);
        DateTime At(string name)
        {
            var t = e.GetProperty(name);
            return allDay ? DateTime.ParseExact(t.GetProperty("date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                : DateTimeOffset.Parse(t.GetProperty("dateTime").GetString()!, CultureInfo.InvariantCulture).LocalDateTime;
        }
        return new($"{calendarId}/{Str(e, "id")}", accountId, calendarName, Str(e, "summary") is { Length: > 0 } s ? s : "(no title)", At("start"), At("end"), allDay, Str(e, "location") ?? "");
    }

    // A task from Google Tasks. Its due date has no time: Google keeps only the day.
    public static TaskItem FromGoogleTask(long accountId, string listId, JsonElement t) =>
        new($"{listId}/{Str(t, "id")}", accountId, Str(t, "title") is { Length: > 0 } s ? s : "(no title)",
            Str(t, "due") is { Length: >= 10 } due ? DateTime.ParseExact(due[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture) : null, Str(t, "notes") ?? "");

    static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
