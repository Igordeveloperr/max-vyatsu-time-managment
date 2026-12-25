using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public interface IScheduleSource
{
    string Name { get; }
    Task<CalendarEvent[]> FetchAsync(Workspace workspace, DateTimeOffset from, DateTimeOffset to, CancellationToken ct);
}

// Explicit demo source. It never claims to authenticate with VyatGU or return official data.
public sealed class DemoScheduleSource : IScheduleSource
{
    public string Name => "demo-not-official";

    public Task<CalendarEvent[]> FetchAsync(Workspace workspace, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        Calendar.ValidateRange(from, to);
        var zone = Calendar.Zone(workspace.Preferences.TimeZoneId);
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, zone).DateTime);
        var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, zone).DateTime);
        var lessons = new List<CalendarEvent>();
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            ct.ThrowIfCancellationRequested();
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            for (var index = 0; index < 2; index++)
            {
                var start = Calendar.At(day, new TimeOnly(9 + index * 2, 0), zone);
                if (start < from || start >= to) continue;
                var discipline = index == 0 ? "Базы данных" : "Программирование";
                lessons.Add(new(Guid.NewGuid(), $"[ДЕМО] {discipline}", start, start.AddMinutes(90),
                    EventKind.Lesson, Discipline: discipline, Location: "Демонстрационный корпус",
                    SourceId: $"demo:{workspace.UserId}:{day:yyyy-MM-dd}:{index}"));
            }
        }
        return Task.FromResult(lessons.ToArray());
    }
}
