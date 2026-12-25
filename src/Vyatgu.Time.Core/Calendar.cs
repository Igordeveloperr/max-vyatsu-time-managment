namespace Vyatgu.Time.Core;

public static class Calendar
{
    public static void ValidateRange(DateTimeOffset from, DateTimeOffset to)
    {
        if (to <= from || to - from > TimeSpan.FromDays(93))
            throw new DomainException("invalid_range", "Период должен быть положительным и не превышать 93 дня.");
    }

    public static TimeZoneInfo Zone(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { throw new DomainException("timezone", "Неизвестный часовой пояс."); }
        catch (InvalidTimeZoneException) { throw new DomainException("timezone", "Некорректный часовой пояс."); }
    }

    public static DateTimeOffset At(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
            throw new DomainException("invalid_local_time", "Время не существует из-за перевода часов.");
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    public static void ValidateRepeat(RepeatRule? rule, DateOnly start)
    {
        if (rule is null) return;
        if (!Enum.IsDefined(rule.Frequency) || rule.Interval is < 1 or > 52 || rule.Until < start ||
            rule.Until.DayNumber - start.DayNumber > 730 || rule.Days is null || rule.Exceptions is null ||
            rule.Days.Any(d => !Enum.IsDefined(d)))
            throw new DomainException("repeat", "Некорректное повторение; максимальная серия — два года.");
    }

    public static bool Occurs(DateOnly date, DateOnly anchor, RepeatRule rule)
    {
        var days = date.DayNumber - anchor.DayNumber;
        if (days < 0 || date > rule.Until || rule.Exceptions.Contains(date)) return false;
        if (rule.Frequency == RepeatFrequency.Daily) return days % rule.Interval == 0;
        var anchorMonday = anchor.AddDays(-(((int)anchor.DayOfWeek + 6) % 7));
        var weeks = (date.DayNumber - anchorMonday.DayNumber) / 7;
        return weeks % rule.Interval == 0 &&
            (rule.Days.Length == 0 ? date.DayOfWeek == anchor.DayOfWeek : rule.Days.Contains(date.DayOfWeek));
    }

    public static CalendarEvent[] Expand(IEnumerable<CalendarEvent> events, DateTimeOffset from,
        DateTimeOffset to, string timeZoneId)
    {
        ValidateRange(from, to);
        var zone = Zone(timeZoneId);
        var result = new List<CalendarEvent>();
        foreach (var item in events)
        {
            if (item.Repeat is null)
            {
                if (item.Start < to && item.End > from) result.Add(item);
                continue;
            }
            var localStart = TimeZoneInfo.ConvertTime(item.Start, zone);
            var localEnd = TimeZoneInfo.ConvertTime(item.End, zone);
            var anchor = DateOnly.FromDateTime(localStart.DateTime);
            var spanDays = DateOnly.FromDateTime(localEnd.DateTime).DayNumber - anchor.DayNumber;
            var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, zone).DateTime).AddDays(-spanDays);
            var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, zone).DateTime);
            for (var day = first; day <= last; day = day.AddDays(1))
            {
                if (!Occurs(day, anchor, item.Repeat)) continue;
                var start = At(day, TimeOnly.FromDateTime(localStart.DateTime), zone);
                var end = At(day.AddDays(spanDays), TimeOnly.FromDateTime(localEnd.DateTime), zone);
                if (start < to && end > from) result.Add(item with { Start = start, End = end, Repeat = null });
            }
        }
        return result.OrderBy(e => e.Start).ThenBy(e => e.Id).ToArray();
    }

    public static TimeRange[] Merge(IEnumerable<TimeRange> ranges)
    {
        var result = new List<TimeRange>();
        foreach (var range in ranges.OrderBy(r => r.Start))
        {
            if (result.Count == 0 || result[^1].End < range.Start) result.Add(range);
            else if (range.End > result[^1].End) result[^1] = result[^1] with { End = range.End };
        }
        return result.ToArray();
    }

    public static TimeRange[] Free(Workspace workspace, DateTimeOffset from, DateTimeOffset to,
        IEnumerable<CalendarEvent>? events = null)
    {
        ValidateRange(from, to);
        var zone = Zone(workspace.Preferences.TimeZoneId);
        var source = (events ?? workspace.Events).ToArray();
        var expanded = Expand(source, from, to, workspace.Preferences.TimeZoneId)
            .Concat(Expand(source, from.AddDays(-1), from, workspace.Preferences.TimeZoneId));
        var busy = Merge(expanded.Select(e => new TimeRange(e.Start,
                e.End.AddMinutes(workspace.Preferences.BreakMinutes))));
        var windows = new List<TimeRange>();
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(from, zone).DateTime);
        var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(to, zone).DateTime);
        for (var date = first; date <= last; date = date.AddDays(1))
        foreach (var setting in workspace.Preferences.Availability.Where(w => w.Day == date.DayOfWeek))
        {
            var start = At(date, setting.Start, zone);
            var end = At(date, setting.End, zone);
            start = start < from ? from : start;
            end = end > to ? to : end;
            if (end <= start) continue;
            foreach (var occupied in busy.Where(b => b.End > start && b.Start < end))
            {
                if (occupied.Start > start) windows.Add(new(start, occupied.Start));
                if (occupied.End > start) start = occupied.End;
                if (start >= end) break;
            }
            if (start < end) windows.Add(new(start, end));
        }
        return Merge(windows);
    }

    public static Conflict[] Conflicts(Workspace workspace, DateTimeOffset from, DateTimeOffset to)
    {
        var events = Expand(workspace.Events, from, to, workspace.Preferences.TimeZoneId);
        var conflicts = new List<Conflict>();
        for (var i = 0; i < events.Length; i++)
        for (var j = i + 1; j < events.Length && events[j].Start < events[i].End; j++)
            conflicts.Add(new("overlap", [events[i].Id, events[j].Id], events[j].TaskId,
                $"Пересекаются «{events[i].Title}» и «{events[j].Title}»."));
        foreach (var task in workspace.Tasks.Where(t => t.State is TaskState.Todo or TaskState.InProgress))
        {
            if (task.Deadline < from)
                conflicts.Add(new("overdue", [], task.Id, $"Истёк срок «{task.Title}»."));
            if (task.Deadline is { } deadline && events.Any(e => e.TaskId == task.Id && e.End > deadline))
                conflicts.Add(new("deadline", [], task.Id, $"Блок работы «{task.Title}» заканчивается после срока."));
        }
        var zone = Zone(workspace.Preferences.TimeZoneId);
        foreach (var item in events.Where(e => e.Kind == EventKind.Work))
        {
            var start = TimeZoneInfo.ConvertTime(item.Start, zone);
            var end = TimeZoneInfo.ConvertTime(item.End, zone);
            if (!workspace.Preferences.Availability.Any(w => w.Day == start.DayOfWeek && start.Date == end.Date &&
                TimeOnly.FromDateTime(start.DateTime) >= w.Start && TimeOnly.FromDateTime(end.DateTime) <= w.End))
                conflicts.Add(new("outside_availability", [item.Id], item.TaskId,
                    $"«{item.Title}» вне подтверждённых рабочих интервалов."));
        }
        return conflicts.ToArray();
    }
}
