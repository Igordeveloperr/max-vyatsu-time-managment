using System.Text;
using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

// Navigation is encoded in the button so two open weeks never share a cursor.
public sealed record WeekView(DateOnly First, string? Resource = null, bool LessonsOnly = false)
{
    public static DateOnly NextMonday(DateOnly today) => today.AddDays(7 - ((int)today.DayOfWeek + 6) % 7);

    public string Summary(Workspace state)
    {
        var title = Resource ?? (LessonsOnly ? "Пары" : "Расписание");
        var text = new StringBuilder($"{title} · {First:dd.MM} – {First.AddDays(6):dd.MM}\nДемо · время с учётом перерывов");
        var zone = Resource is null ? Calendar.Zone(state.Preferences.TimeZoneId) : CampusTimetable.Zone;
        for (var n = 0; n < 7; n++)
        {
            var date = First.AddDays(n);
            var left = Calendar.At(date, TimeOnly.MinValue, zone);
            var right = Calendar.At(date.AddDays(1), TimeOnly.MinValue, zone);
            var items = Resource is null
                ? Calendar.Expand(state.Events, left, right, zone.Id)
                    .Where(e => !LessonsOnly || e.Kind == EventKind.Lesson).Select(e => (e.Start, e.End, e.Kind)).ToArray()
                : CampusTimetable.Day(date).Where(c => c.Group == Resource || c.Room == Resource || c.Teacher == Resource)
                    .Select(c => (c.Start, c.End, Kind: EventKind.Lesson)).ToArray();
            text.Append($"\n\n{AgendaText.Day(date)} · {date:dd.MM}");
            if (items.Length == 0)
            {
                text.Append(Resource is null && !LessonsOnly ? "   Нет событий" : "   Нет пар");
                continue;
            }
            var lessons = items.Count(e => e.Kind == EventKind.Lesson);
            var work = items.Count(e => e.Kind == EventKind.Work);
            var other = items.Length - lessons - work;
            text.Append("   ").Append(AgendaText.TimeRange(items.Min(e => e.Start), items.Max(e => e.End), left, right, zone));
            var counts = new List<string>();
            if (lessons > 0) counts.Add(lessons + (lessons switch { 1 => " пара", 2 or 3 or 4 => " пары", _ => " пар" }));
            if (work > 0) counts.Add($"Блоки задач · {work}");
            if (other > 0) counts.Add($"Личное · {other}");
            text.Append('\n').AppendJoin("  •  ", counts);
        }
        return text.ToString();
    }

    private MenuButton Button(string text, string page) =>
        new(text, $"nav:agenda:{First:yyyyMMdd}:{Resource ?? (LessonsOnly ? "lessons" : "all")}:{page}");

    public MenuButton[][] Rows(DateOnly today)
    {
        MenuButton Day(int index) => Button(AgendaText.Day(First.AddDays(index)), index.ToString());
        var controls = new List<MenuButton>();
        if (First > today) controls.Add((this with { First = First.AddDays(-Math.Min(7, First.DayNumber - today.DayNumber)) }).Button("← Неделя", "week"));
        if (Resource is null) controls.Add(Button("Гант", "chart"));
        if (First.AddDays(13) < today.AddDays(28)) controls.Add((this with { First = First.AddDays(7) }).Button("Неделя →", "week"));
        return [[Day(0), Day(1), Day(2), Day(3)], [Day(4), Day(5), Day(6)], [.. controls], [new("Меню", "nav:home")]];
    }

    public static MenuPage Open(string command, Workspace state, DateOnly today)
    {
        var parts = command.Split(':');
        if (parts.Length != 4 || !DateOnly.TryParseExact(parts[1], "yyyyMMdd", out var first) ||
            first < today.AddDays(-28) || first > today.AddDays(21) ||
            parts[2] is not ("all" or "lessons") && !CampusTimetable.Groups.Concat(CampusTimetable.Rooms)
                .Concat(CampusTimetable.Teachers).Contains(parts[2]))
            return new("Открой расписание заново.", BotMenu.MainRows);
        var view = new WeekView(first, parts[2] is "all" or "lessons" ? null : parts[2], parts[2] == "lessons");
        if (parts[3] == "week") return new(view.Summary(state), view.Rows(today));
        var back = view.Button("К неделе", "week");
        var zone = Calendar.Zone(state.Preferences.TimeZoneId);
        DateTimeOffset At(DateOnly day) => Calendar.At(day, TimeOnly.MinValue, zone);
        if (parts[3] == "chart" && view.Resource is null)
            return new(AgendaText.Render(state, At(first), At(first.AddDays(7)), chartOnly: true, lessonsOnly: view.LessonsOnly), [[back]]);
        if (!int.TryParse(parts[3], out var index) || index is < 0 or > 6)
            return new("Выбери день.", view.Rows(today));
        var day = first.AddDays(index);
        var text = view.Resource is null
            ? AgendaText.Render(state, At(day), At(day.AddDays(1)), lessonsOnly: view.LessonsOnly)
            : CampusTimetable.Describe(day, view.Resource);
        var buttons = new List<MenuButton>();
        if (index > 0) buttons.Add(view.Button("← " + AgendaText.Day(day.AddDays(-1)), (index - 1).ToString()));
        buttons.Add(back);
        if (index < 6) buttons.Add(view.Button(AgendaText.Day(day.AddDays(1)) + " →", (index + 1).ToString()));
        return new(text, [[.. buttons]]);
    }
}
