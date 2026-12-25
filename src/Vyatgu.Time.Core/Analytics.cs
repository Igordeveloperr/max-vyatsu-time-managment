namespace Vyatgu.Time.Core;

public sealed record LoadRow(string Discipline, double ClockMinutes, double AcademicHours);
public sealed record Statistics(double LessonMinutes, double PlannedWorkMinutes, double BusyMinutes,
    double FreeMinutes, int CompletedTasksWithDeadline, int TasksWithDeadline, int OverdueTasks,
    LoadRow[] Disciplines);
public sealed record AdaptationSuggestion(string Code, string Message, int Samples);

public static class Analytics
{
    public static Statistics Calculate(Workspace state, DateTimeOffset from, DateTimeOffset to,
        DateTimeOffset now)
    {
        var events = Calendar.Expand(state.Events, from, to, state.Preferences.TimeZoneId);
        double Duration(IEnumerable<CalendarEvent> items) => Calendar.Merge(items.Select(e =>
            new TimeRange(e.Start < from ? from : e.Start, e.End > to ? to : e.End))).Sum(r => r.Minutes);
        var lessons = events.Where(e => e.Kind == EventKind.Lesson).ToArray();
        var deadlineTasks = state.Tasks.Where(t => t.Deadline >= from && t.Deadline < to &&
            t.State != TaskState.Cancelled).ToArray();
        return new(Duration(lessons), Duration(events.Where(e => e.Kind == EventKind.Work)),
            Duration(events), Calendar.Free(state, from, to).Sum(r => r.Minutes),
            deadlineTasks.Count(t => t.State == TaskState.Done), deadlineTasks.Length,
            state.Tasks.Count(t => t.Deadline < now && t.State is TaskState.Todo or TaskState.InProgress),
            lessons.GroupBy(e => e.Discipline ?? "Без дисциплины").Select(g =>
                new LoadRow(g.Key, Duration(g), Duration(g) / 45)).ToArray());
    }

    public static AdaptationSuggestion[] Suggest(Workspace state)
    {
        // Only confirmed user edits are evidence. Never modify preferences implicitly.
        var accepted = state.Decisions.Where(d => d.Action == "event.upsert")
            .Select(d => Guid.TryParse(d.Detail, out var id) ? state.Events.Find(e => e.Id == id) : null)
            .Where(e => e is { Kind: EventKind.Work }).DistinctBy(e => e!.Id).ToArray();
        var zone = Calendar.Zone(state.Preferences.TimeZoneId);
        var evenings = accepted.Count(e => TimeZoneInfo.ConvertTime(e!.Start, zone).Hour >= 17);
        return evenings >= 3 && evenings >= accepted.Length * 0.7
            ? [new("prefer_evening", "Вы часто выбираете работу после 17:00. Можно подтвердить вечерние окна в настройках.", evenings)]
            : [];
    }
}
