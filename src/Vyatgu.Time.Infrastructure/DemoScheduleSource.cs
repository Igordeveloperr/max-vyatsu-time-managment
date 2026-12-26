using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public interface IScheduleSource
{
    string Name { get; }
    Task<CalendarEvent[]> FetchAsync(Workspace workspace, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

public sealed class DemoScheduleSource : IScheduleSource
{
    public string Name => "demo-not-official";

    public Task<CalendarEvent[]> FetchAsync(Workspace workspace, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        Calendar.ValidateRange(from, to);
        var zone = CampusTimetable.Zone;
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, zone).DateTime);
        var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, zone).DateTime);
        var lessons = new List<CalendarEvent>();
        var preferences = workspace.Preferences;
        var group = preferences.Group?.Split(' ')[0] ?? CampusTimetable.Groups[0];
        var teacher = CampusTimetable.Teachers.FirstOrDefault(t => t == preferences.TeacherId) ?? CampusTimetable.Teachers[0];
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var lesson in CampusTimetable.Day(day))
            {
                if (lesson.Start < from || lesson.Start >= to) continue;
                if (!(preferences.Roles.Contains(UserRole.Teacher) && lesson.Teacher == teacher ||
                      (preferences.Roles.Length == 0 || preferences.Roles.Contains(UserRole.Student)) && lesson.Group == group)) continue;
                lessons.Add(new(Guid.NewGuid(), $"[ДЕМО] {lesson.Subject} · {lesson.Group}", lesson.Start, lesson.End,
                    EventKind.Lesson, Discipline: lesson.Subject, Location: $"Ауд. {lesson.Room} · {lesson.Teacher}",
                    SourceId: $"campus:{day:yyyy-MM-dd}:{lesson.Room}:{lesson.Start:HHmm}"));
            }
        }
        return Task.FromResult(lessons.ToArray());
    }
}
