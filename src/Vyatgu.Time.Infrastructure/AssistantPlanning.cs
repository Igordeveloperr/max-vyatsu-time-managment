using System.Text.RegularExpressions;
using Vyatgu.Time.Core;
using Calendar = Vyatgu.Time.Core.Calendar;

namespace Vyatgu.Time.Infrastructure;

public sealed partial class Assistant
{
    private async Task<AssistantReply?> PlanRequestAsync(long userId, Workspace state, string text, CancellationToken ct)
    {
        var request = Regex.Match(text, @"^(?:пожалуйста,?\s+)?(?:распланируй|спланируй|раскидай|распредели|составь|сделай|построй|запланируй|разложи)\b(?<body>.*)$", RegexOptions.IgnoreCase);
        if (!request.Success) return null;
        var body = request.Groups["body"].Value.Trim();
        var period = Regex.Match(body, @"\b(?:(?:на|за)\s+)?(?<day>(?:следующую\s+)?неделю|(?:ближайшие\s+)?7\s+дней|сегодня|завтра|день)\b", RegexOptions.IgnoreCase);
        if (!period.Success && !Regex.IsMatch(body, @"\b(?:нагрузку|план|задачи)\b", RegexOptions.IgnoreCase)) return null;
        if (body.Contains("встреч", StringComparison.OrdinalIgnoreCase)) return null;
        var zone = Calendar.Zone(state.Preferences.TimeZoneId);
        var now = clock.GetUtcNow();
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var when = period.Groups["day"].Value.ToLowerInvariant();
        var isWeek = when.Contains("недел") || when.Contains("дней") || !period.Success;
        if (when.Contains("следующую")) day = day.AddDays(7 - ((int)day.DayOfWeek + 6) % 7);
        if (when == "завтра") day = day.AddDays(1);
        var start = Calendar.At(day, TimeOnly.MinValue, zone);
        var end = Calendar.At(day.AddDays(isWeek ? 7 : 1), TimeOnly.MinValue, zone);
        if (start < now) start = now;
        var list = period.Success ? body.Remove(period.Index, period.Length) : body;
        list = Regex.Replace(list, @"^(?:(?:мне|мою|мои|всю|план|работу|учебную|нагрузку|задачи|дела|по)\s*)+", "", RegexOptions.IgnoreCase).Trim(' ', ':', ',', '—', '-');
        if (list.Length == 0) return await CreatePlanAsync(userId, state, start, end, null, ct);
        var pieces = Regex.Split(list, @"\s*(?:[,;]|\s+и\s+)\s*", RegexOptions.IgnoreCase);
        if (pieces.Length > 10) return new("Давай начнём с десяти задач. Остальные добавим следующим планом.");
        var tasks = new List<StudyTask>();
        foreach (var piece in pieces)
        {
            var duration = Duration.Match(piece);
            var title = duration.Success ? piece.Remove(duration.Index, duration.Length) : piece;
            var due = Due.Match(title);
            var deadline = due.Success ? ParseDeadline(due, state) : null;
            if (due.Success && deadline is null) return new("Уточни срок для «" + piece + "».");
            if (due.Success) title = title.Remove(due.Index, due.Length);
            title = title.Trim(' ', '.', ':', '—', '-');
            if (title.Length == 0 || title.Length > 300) return new("Уточни названия задач.");
            if (state.Tasks.Any(t => t.State is TaskState.Todo or TaskState.InProgress && t.Title.Equals(title, StringComparison.OrdinalIgnoreCase)))
                continue;
            if (!duration.Success && !due.Success && pieces.Length == 1) return null;
            var category = TaskCategory(title);
            var minutes = duration.Success ? int.Parse(duration.Groups["number"].Value) : Planner.Estimate(state, category, null).Minutes;
            if (duration.Success && duration.Groups["unit"].Value.StartsWith("ч", StringComparison.OrdinalIgnoreCase)) minutes *= 60;
            if (minutes is < 1 or > 43200) return new("Уточни длительность «" + title + "».");
            tasks.Add(new(Guid.Empty, title, category, null, minutes, 2, deadline, true, Math.Min(30, minutes), []));
        }
        return await CreatePlanAsync(userId, state, start, end, tasks.Count == 0 ? null : tasks.ToArray(), ct);
    }

    private static string TaskCategory(string title) =>
        Regex.IsMatch(title, @"лаб[ауые]|лаборатор", RegexOptions.IgnoreCase) ? "лабораторная" :
        Regex.IsMatch(title, @"экзамен|зач[её]т|курсов|семинар|реферат|дз|домаш|лекци|проверить работ", RegexOptions.IgnoreCase) ? "учёба" : "личное";

    private async Task<AssistantReply?> RepeatAsync(long userId, Workspace state, string title, CancellationToken ct)
    {
        var recurrence = Regex.Match(title, @"\b(?<period>каждый день|ежедневно|каждую неделю|еженедельно|по (?:понедельникам|вторникам|средам|четвергам|пятницам|субботам|воскресеньям))\b", RegexOptions.IgnoreCase);
        if (!recurrence.Success) return null;
        var zone = Calendar.Zone(state.Preferences.TimeZoneId);
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var period = recurrence.Groups["period"].Value.ToLowerInvariant();
        var daily = period is "каждый день" or "ежедневно";
        var weekdays = new[] { "воскрес", "понед", "втор", "сред", "четвер", "пятн", "суббот" };
        var weekday = Array.FindIndex(weekdays, prefix => period.Contains(prefix));
        var start = weekday < 0 ? today : today.AddDays((weekday + 7 - (int)today.DayOfWeek) % 7);
        var text = title.Remove(recurrence.Index, recurrence.Length);
        var length = Duration.Match(text);
        var minutes = length.Success ? int.Parse(length.Groups["number"].Value) : 60;
        if (length.Success && length.Groups["unit"].Value.StartsWith("ч", StringComparison.OrdinalIgnoreCase)) minutes *= 60;
        if (minutes is < 1 or > 43200) return new("Уточни длительность.");
        if (length.Success) text = text.Remove(length.Index, length.Length);
        var due = Due.Match(text);
        if (due.Success && ParseDeadline(due, state) is { } date)
        {
            start = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(date, zone).DateTime);
            text = text.Remove(due.Index, due.Length);
        }
        var time = Regex.Match(text, @"\b(?:в|до)\s+(\d{1,2}:\d{2})");
        var at = new TimeOnly(23, 59);
        if (time.Success)
        {
            if (!TimeOnly.TryParse(time.Groups[1].Value, out at)) return new("Уточни время.");
            text = text.Remove(time.Index, time.Length);
        }
        if (Calendar.At(start, at, zone) <= now) start = start.AddDays(daily ? 1 : 7);
        var range = Regex.Match(text, @"\b(?:на|в течение)\s+(\d{1,2})\s+(дней|недел\w*)\b", RegexOptions.IgnoreCase);
        var days = range.Success ? int.Parse(range.Groups[1].Value) * (range.Groups[2].Value.StartsWith("д", StringComparison.OrdinalIgnoreCase) ? 1 : 7) : 28;
        if (days is < 1 or > 730) return new("Уточни длительность серии.");
        if (range.Success) text = text.Remove(range.Index, range.Length);
        var name = Regex.Replace(text, @"\s+", " ").Trim(' ', ',', '.');
        if (name.Length == 0) return new("Как назвать повторяющуюся задачу?");
        var repeat = new RepeatRule(daily ? RepeatFrequency.Daily : RepeatFrequency.Weekly, 1, start.AddDays(days - 1), [], []);
        var task = new StudyTask(Guid.Empty, name, TaskCategory(name), null, minutes, 2, Calendar.At(start, at, zone), true, Math.Min(minutes, 30), [], Repeat: repeat);
        return await ProposeAsync(userId, new("task.upsert", Task: task), ct);
    }
}
