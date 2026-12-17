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
    // The days of month that have something on: each with its events (all-day first, then by start; one that runs over several
    // days is on each of them) and the tasks due that day. Days with nothing are left out.
    public static List<(DateTime Day, List<CalEvent> Events, List<TaskItem> Due)> Month(DateTime month, IEnumerable<CalEvent> events, IEnumerable<TaskItem> tasks)
    {
        var first = new DateTime(month.Year, month.Month, 1);
        return [.. Enumerable.Range(0, DateTime.DaysInMonth(month.Year, month.Month)).Select(i => first.AddDays(i))
            .Select(d => (d, events.Where(e => e.Start < d.AddDays(1) && e.End > d).OrderBy(e => !e.AllDay).ThenBy(e => e.Start).ToList(), tasks.Where(t => t.Due == d).ToList()))
            .Where(x => x.Item2.Count + x.Item3.Count > 0)];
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
