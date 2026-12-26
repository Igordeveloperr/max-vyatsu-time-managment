using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public sealed record MenuButton(string Text, string Payload);
public sealed record MenuPage(string Text, MenuButton[][] Rows);
public sealed record MenuState(string View = "home", int Offset = 0, int Page = 0, string? Filter = null);

public sealed class BotMenu(SqliteWorkspaceStore store, TimeProvider clock)
{
    private static MenuButton Button(string title, string action) => new(title, "nav:" + action);
    private static readonly MenuButton[] Home = [Button("Меню", "home")];

    public static MenuButton[][] MainRows =>
    [
        [Button("Сегодня", "day"), Button("Неделя", "week")],
        [Button("Задачи", "tasks"), Button("План", "plan")],
        [Button("Окна", "free"), Button("Нагрузка", "statistics")],
        [Button("Аудитории", "rooms"), Button("Преподы", "teachers")],
        [Button("Группы", "groups"), Button("Заметки", "notes")],
        [Button("Новости", "news"), Button("Почта", "mail")],
        [Button("Профиль", "settings"), Button("Кабинет", "web")],
        [Button("Помощь", "help"), Button("Ещё", "more")]
    ];

    public static MenuButton[][] ReplyRows(Guid? proposal) => proposal is { } id
        ? [[new("Применить", $"confirm:{id}"), new("Изменить", $"edit:{id}")],
            [new("Отмена", $"reject:{id}"), Button("Меню", "home")]]
        : [Home, [Button("Задачи", "tasks"), Button("Сегодня", "day")]];

    public async Task<MenuPage> OpenAsync(long user, string action, Assistant assistant, BrowserAccess access, CancellationToken ct)
    {
        var key = $"menu:{user}";
        var previous = await store.GetRuntimeAsync(key, ct);
        var state = previous is null ? new MenuState() : JsonDefaults.Deserialize<MenuState>(previous);
        var workspace = await store.GetAsync(user, ct);
        var zone = Calendar.Zone(workspace.Preferences.TimeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        var step = action == "next" ? 1 : -1;
        if (action is "next" or "prev")
        {
            state = state.View is "day" or "week" or "campus" or "free"
                ? state with { Offset = Math.Clamp(state.Offset + step * (state.View == "week" ? 7 : 1), 0, 27) }
                : state with { Page = Math.Max(0, state.Page + step) };
        }
        else if (action.StartsWith("campus:", StringComparison.Ordinal))
        {
            var name = action[7..];
            if (!CampusTimetable.Teachers.Concat(CampusTimetable.Groups).Concat(CampusTimetable.Rooms).Contains(name))
                return new("Выбери объект расписания.", MainRows);
            state = new("campus", Filter: name);
        }
        else state = new(action);
        await store.SetRuntimeAsync(key, JsonDefaults.Serialize(state), ct);
        var date = today.AddDays(state.Offset);
        var day = Calendar.At(date, TimeOnly.MinValue, zone);
        var end = Calendar.At(date.AddDays(state.View == "week" ? 7 : 1), TimeOnly.MinValue, zone);
        var arrows = new[] { Button("← Назад", "prev"), Button("Вперёд →", "next") };
        switch (state.View)
        {
            case "home":
                return new("ВятГУ Time · демо\nНапиши вопрос или отправь голосовое. Выбери раздел:", MainRows);
            case "more":
                return new("Дополнительно", [[Button("Конфликты", "conflicts"), Button("Расход ИИ", "ai")],
                    [Button("Настройка", "setup"), Button("Сброс чата", "reset")], Home]);
            case "plan":
                return new("На какой период составить план?", [[Button("Сегодня", "plan today"), Button("Неделя", "plan week")], Home]);
            case "rooms":
            case "teachers":
            case "groups":
                var names = state.View == "rooms" ? CampusTimetable.Rooms : state.View == "teachers" ? CampusTimetable.Teachers : CampusTimetable.Groups;
                return new("Общее расписание · демо", [.. names.Select(n => new[] { Button(n, "campus:" + n) }), Home]);
            case "campus":
                return new(CampusTimetable.Describe(date, state.Filter!), [arrows, Home]);
            case "day":
            case "week":
                var lessons = Calendar.Expand(workspace.Events, day, end, workspace.Preferences.TimeZoneId);
                var lines = lessons.Select(e => $"{TimeZoneInfo.ConvertTime(e.Start, zone):dd.MM HH:mm}–{TimeZoneInfo.ConvertTime(e.End, zone):HH:mm} · {e.Title} {e.Location}");
                return new($"{date:dd.MM} · {(state.View == "week" ? "неделя" : "день")}\n" +
                    (lessons.Length == 0 ? "Событий нет" : string.Join('\n', lines)), [arrows, Home]);
            case "free":
                var free = Calendar.Free(workspace, day, end);
                return new($"{date:dd.MM} · окна\n" + (free.Length == 0 ? "Свободных рабочих часов нет" :
                    string.Join('\n', free.Select(w => $"{TimeZoneInfo.ConvertTime(w.Start, zone):HH:mm}–{TimeZoneInfo.ConvertTime(w.End, zone):HH:mm}"))), [arrows, Home]);
            case "web":
                return new($"Открой http://127.0.0.1:5080/ на компьютере. Код на 15 минут:\n{access.Issue(user)}", [Home]);
            case "tasks":
            case "notes":
            case "news":
            case "mail":
                var items = state.View switch
                {
                    "tasks" => workspace.Tasks.Select(t => $"{t.Title} · {t.EstimateMinutes} мин. · {(t.State == TaskState.Done ? "готово" : "в плане")}").ToArray(),
                    "notes" => workspace.Notes.Select(n => n.Text).ToArray(),
                    _ => DemoCampus.Feed(clock.GetUtcNow()).Where(p => (p.Source == "Почта ВятГУ") == (state.View == "mail"))
                        .Select(p => $"{p.Source} · демо\n{p.Title}\n{p.Summary ?? p.Text}").ToArray()
                };
                if (items.Length == 0) return new("Пока пусто. Напиши или скажи, что добавить.", [Home]);
                var index = Math.Min(state.Page, items.Length - 1);
                return new($"{index + 1} / {items.Length}\n{items[index]}", [arrows, Home]);
            case "help":
            case "settings":
            case "setup":
            case "reset":
            case "conflicts":
            case "ai":
            case "statistics":
            case "plan today":
            case "plan week":
                var result = await assistant.ReplyAsync(user, "/" + action, ct);
                return new(result.Text, ReplyRows(result.Preview?.Proposal.Id));
            default:
                return new("Выбери раздел", MainRows);
        }
    }
}
