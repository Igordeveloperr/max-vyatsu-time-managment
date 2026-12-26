using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public sealed record CampusClass(DateTimeOffset Start, DateTimeOffset End, string Group, string Teacher,
    string Room, string Subject);

public static class CampusTimetable
{
    public static readonly string[] Rooms = ["202", "212", "222", "302"];
    public static readonly string[] Teachers = ["Иванов А. П.", "Смирнова Е. В.", "Соколов Д. И.", "Петрова Н. С."];
    public static readonly string[] Groups = ["ИВТ-21", "ПИ-22", "ИВТ-23"];
    private static readonly string[] Subjects = ["Программирование", "Базы данных", "Алгоритмы", "Сети", "Математика", "Веб-разработка"];
    public static readonly TimeZoneInfo Zone = Calendar.Zone("Europe/Moscow");

    public static CampusClass[] Day(DateOnly day)
    {
        if (day.DayOfWeek == DayOfWeek.Sunday) return [];
        var classes = new List<CampusClass>();
        for (int slot = 0; slot < 4; slot++)
        {
            var start = Calendar.At(day, new(9 + slot * 2, 0), Zone);
            for (int group = 0; group < Groups.Length; group++)
            {
                if (day.DayOfWeek == DayOfWeek.Saturday && slot >= 2) continue;
                if ((group + 2 * slot + (int)day.DayOfWeek) % 5 == 0) continue;
                int index = (group + slot + (int)day.DayOfWeek) % Rooms.Length;
                classes.Add(new(start, start.AddMinutes(90), Groups[group], Teachers[index], Rooms[index],
                    Subjects[(group + slot + (int)day.DayOfWeek) % Subjects.Length]));
            }
        }
        return classes.ToArray();
    }

    public static string Describe(DateOnly date, string filter)
    {
        var matches = Day(date).Where(c => c.Room == filter || c.Group == filter || c.Teacher == filter).ToArray();
        var summary = $"{filter} · {date:dd.MM.yyyy} · демо";
        if (matches.Length == 0) return summary + "\nЗанятий нет. Свободно с 08:00 до 18:00.";
        var lines = new List<string> { summary };
        var free = new List<string>();
        var cursor = new TimeOnly(8, 0);
        foreach (var lesson in matches)
        {
            var start = TimeOnly.FromDateTime(lesson.Start.DateTime);
            var end = TimeOnly.FromDateTime(lesson.End.DateTime);
            if (cursor < start) free.Add($"{cursor:HH:mm}–{start:HH:mm}");
            lines.Add($"{start:HH:mm}–{end:HH:mm}  ауд. {lesson.Room}\n{lesson.Subject}\n{lesson.Group} · {lesson.Teacher}");
            cursor = end;
        }
        if (cursor < new TimeOnly(18, 0)) free.Add($"{cursor:HH:mm}–18:00");
        if (free.Count > 0) lines.Add("Свободно\n" + string.Join('\n', free));
        return string.Join("\n\n", lines);
    }
}
