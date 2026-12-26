using System.Text;
using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public static class AgendaText
{
    private static readonly string[] Days = ["Вс", "Пн", "Вт", "Ср", "Чт", "Пт", "Сб"];

    public static string Duration(double minutes)
    {
        var total = (int)Math.Round(minutes);
        if (total < 60) return $"{total} мин";
        return total % 60 == 0 ? $"{total / 60} ч" : $"{total / 60} ч {total % 60} мин";
    }

    public static string Day(DateOnly day) => Days[(int)day.DayOfWeek];

    public static string TimeRange(DateTimeOffset start, DateTimeOffset end, DateTimeOffset left, DateTimeOffset right, TimeZoneInfo zone)
    {
        var a = start < left ? "00:00" : TimeZoneInfo.ConvertTime(start, zone).ToString("HH:mm");
        var b = end >= right ? "24:00" : TimeZoneInfo.ConvertTime(end, zone).ToString("HH:mm");
        return $"{a}–{b}";
    }

    public static string Render(Workspace state, DateTimeOffset from, DateTimeOffset to, PlanResult? plan = null,
        bool chartOnly = false, bool lessonsOnly = false, bool exactRange = false)
    {
        var zone = Calendar.Zone(state.Preferences.TimeZoneId);
        var start = TimeZoneInfo.ConvertTime(from, zone);
        var end = TimeZoneInfo.ConvertTime(to, zone);
        var first = DateOnly.FromDateTime(start.DateTime);
        var last = DateOnly.FromDateTime(end.AddTicks(-1).DateTime);
        var events = Calendar.Expand(state.Events, exactRange ? from : Calendar.At(first, TimeOnly.MinValue, zone), to, state.Preferences.TimeZoneId)
            .Where(e => !lessonsOnly || e.Kind == EventKind.Lesson).ToArray();
        var added = plan?.Blocks.Select(b => b.Id).ToHashSet() ?? [];
        var multiDay = last > first;
        var title = multiDay ? $"{first:dd.MM} – {last:dd.MM}" : $"{Days[(int)first.DayOfWeek]}, {first:dd.MM}";
        var heading = chartOnly ? "Гант" : plan is not null ? "Предложение" : lessonsOnly ? "Пары" : "Расписание";
        var output = new StringBuilder($"{heading} · {title}");
        if (plan is not null)
            output.Append($"\n+ {Duration(plan.Blocks.Sum(b => (b.End - b.Start).TotalMinutes))} · {plan.Blocks.Length} блоков");
        if (plan?.Unscheduled is { Length: > 0 } missing)
        {
            output.Append("\n\nНе поместилось");
            foreach (var item in missing.Take(5))
                output.Append($"\n• {state.Tasks.First(t => t.Id == item.TaskId).Title} · {Duration(item.MissingMinutes)}");
            if (missing.Length > 5) output.Append($"\nЕщё {missing.Length - 5} задач");
        }
        if (events.Length == 0) return output.Append(lessonsOnly ? "\nЗанятий нет." : "\nНет событий").ToString();
        if (lessonsOnly && !multiDay) output.Append($"\nЗанятий по расписанию · {events.Length}");
        var firstHour = events.Any(e => TimeZoneInfo.ConvertTime(e.Start, zone).Hour < 6) ? 0 : 6;
        if (chartOnly || multiDay && plan is not null)
        {
            output.Append(chartOnly ? "\n1 ячейка = час" : "\n\nГант · 1 ячейка = час");
            output.Append("\n■ пары   ▣ задачи   ● личное\n◩ несколько типов событий\n");
            output.Append(firstHour == 0 ? "\n   00    06    12    18" : "\n   06    12    18");
            for (var date = first; date <= last && output.Length < 3000; date = date.AddDays(1))
            {
                var midnight = Calendar.At(date, TimeOnly.MinValue, zone);
                output.Append($"\n{Day(date)} ").Append(Bar(events, midnight, firstHour));
            }
            if (chartOnly) return output.ToString();
        }
        for (var day = first; day <= last; day = day.AddDays(1))
        {
            var left = Calendar.At(day, TimeOnly.MinValue, zone);
            var right = Calendar.At(day.AddDays(1), TimeOnly.MinValue, zone);
            var items = events.Where(e => e.Start < right && e.End > left && (plan is null || added.Contains(e.Id))).ToArray();
            if (multiDay)
            {
                if (items.Length == 0) continue;
                output.Append($"\n\n{Day(day)} · {day:dd.MM}");
            }
            foreach (var item in items)
            {
                var range = TimeRange(item.Start, item.End, left, right, zone);
                var name = item.Title.Replace("[ДЕМО] ", "").Replace('\n', ' ');
                var location = item.Location?.Replace('\n', ' ');
                var kind = item.Kind switch { EventKind.Lesson => "Пара", EventKind.Work => "Задача", _ => "Личное" };
                if (output.Length + name.Length > 3500)
                    return output.Append("\n… Полное расписание в кабинете.").ToString();
                if (multiDay)
                    output.Append($"\n{range}  {name.Split(" · ")[0]}");
                else
                    output.Append($"\n\n{range}  {kind}\n{name}");
                if (!string.IsNullOrWhiteSpace(location)) output.Append('\n').Append(location);
            }
        }
        return output.ToString();
    }

    private static string Bar(CalendarEvent[] items, DateTimeOffset start, int firstHour)
    {
        var cells = new char[24 - firstHour];
        for (var n = 0; n < cells.Length; n++)
        {
            var left = start.AddHours(n + firstHour);
            var right = left.AddHours(1);
            var occupied = items.Where(e => e.Start < right && e.End > left).Select(e => e.Kind).Distinct().ToArray();
            cells[n] = occupied.Length > 1 ? '◩' : occupied.FirstOrDefault() switch
            {
                _ when occupied.Length == 0 => '·',
                EventKind.Lesson => '■', EventKind.Work => '▣', _ => '●'
            };
        }
        return new string(cells);
    }
}
