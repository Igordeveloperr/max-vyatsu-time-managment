using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public sealed record MenuButton(string Text, string Payload);
public sealed record MenuPage(string Text, MenuButton[][] Rows);
public sealed record MenuState(string View = "home", int Offset = 0, int Page = 0, string? Filter = null);

public sealed class BotMenu(SqliteWorkspaceStore store, TimeProvider clock)
{
    private static MenuButton Button(string title, string action) => new(title, "nav:" + action);
    private static readonly MenuButton[] Home = [Button("Меню", "home")];

    public static MenuPage WebPage(long user, BrowserAccess access) =>
        new($"Личный кабинет · ВятГУ Time\n\nНа компьютере с ботом открой\nhttp://127.0.0.1:5080/\n\nКод входа на 15 минут\n{access.Issue(user)}\n\nНе пересылай этот код.", [Home]);

    public async Task<MenuPage> ReplyPageAsync(long user, MaxReplyEnvelope answer, BrowserAccess access, CancellationToken ct)
    {
        if (answer.Screen == AssistantScreen.Web) return WebPage(user, access);
        if (answer.Screen == AssistantScreen.Sources) return FeedCards.Sources(await store.GetAsync(user, ct));
        if (answer.Screen == AssistantScreen.Inbox) return FeedCards.Inbox(await store.InboxAsync(user, ct));
        if (answer.Screen == AssistantScreen.Subscribed)
            return new(answer.Text, [[Button("Подписки", "feed:sources"), Button("Меню", "home")]]);
        if (answer.Screen == AssistantScreen.CabinetChoice)
            return new(answer.Text, [[Button("Личный кабинет", "web"), Button("Аудитории", "rooms")]]);
        if (answer.Week is { } week)
        {
            var zone = Calendar.Zone((await store.GetAsync(user, ct)).Preferences.TimeZoneId);
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
            return new(answer.Text, week.Rows(date));
        }
        return new(answer.Text, ReplyRows(answer.ProposalId));
    }

    public static MenuButton[][] MainRows =>
    [
        [Button("Сегодня", "day"), Button("Задачи", "tasks")],
        [Button("План", "plan"), Button("Ещё", "more")]
    ];

    public static MenuButton[][] ReplyRows(Guid? proposal) => proposal is { } id
        ? [[new("Применить", $"confirm:{id}"), new("Изменить", $"edit:{id}")],
            [new("Отмена", $"reject:{id}"), Button("Меню", "home")]]
        : [Home];

    public async Task<MenuPage> OpenAsync(long user, string action, Assistant assistant, BrowserAccess access, CancellationToken ct)
    {
        var key = $"menu:{user}";
        var previous = await store.GetRuntimeAsync(key, ct);
        var state = previous is null ? new MenuState() : JsonDefaults.Deserialize<MenuState>(previous);
        var workspace = await store.GetAsync(user, ct);
        var zone = Calendar.Zone(workspace.Preferences.TimeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        if (action.StartsWith("agenda:", StringComparison.Ordinal)) return WeekView.Open(action, workspace, today);
        if (action.StartsWith("feed:", StringComparison.Ordinal))
        {
            var parts = action.Split(':');
            if (action == "feed:sources") return FeedCards.Sources(workspace);
            if (action == "feed:inbox") return FeedCards.Inbox(await store.InboxAsync(user, ct));
            if (parts.Length != 3) return FeedCards.Sources(workspace);
            if (parts[1] == "source") return FeedCards.Source(workspace, parts[2]);
            if (parts[1] == "read" && Guid.TryParse(parts[2], out var id))
            {
                var entry = (await store.InboxAsync(user, ct, id)).FirstOrDefault();
                return entry is null ? new("Сообщение не найдено.", [Home]) : FeedCards.Read(entry.Item);
            }
            var reply = await assistant.ReplyAsync(user, "/feed " + action[5..], ct);
            return await ReplyPageAsync(user, new(reply.Text, reply.Preview?.Proposal.Id, reply.Screen), access, ct);
        }
        var step = action == "next" ? 1 : -1;
        if (action is "next" or "prev")
        {
            state = state.View is "day" or "week" or "campus" or "free"
                ? state with { Offset = Math.Clamp(state.Offset + step * (state.View == "week" ? 7 : 1), 0, state.View == "week" ? 21 : 27) }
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
                var next = workspace.Events.Where(e => e.Start >= clock.GetUtcNow() && e.Start < end)
                    .OrderBy(e => e.Start).FirstOrDefault();
                var upcoming = next is null ? "На сегодня больше нет событий" :
                    $"Дальше · {TimeZoneInfo.ConvertTime(next.Start, zone):HH:mm}  {next.Title.Replace("[ДЕМО] ", "")}";
                var count = workspace.Tasks.Count(t => t.State is TaskState.Todo or TaskState.InProgress);
                return new($"ВятГУ Time · {today:dd.MM} · демо\n{upcoming}\nАктивных задач · {count}\n\nНапиши или скажи, что нужно.", MainRows);
            case "more":
                return new("Что открыть?", [[Button("Расписание", "schedule"), Button("Сводка", "feed")],
                    [Button("Личный кабинет", "web"), Button("Профиль", "profile")], Home]);
            case "schedule":
                return new("Расписание · демо", [[Button("Неделя", "week"), Button("Окна", "free")],
                    [Button("Аудитории", "rooms"), Button("Преподы", "teachers")],
                    [Button("Группы", "groups"), Button("Нагрузка", "statistics")], Home]);
            case "feed":
                return new("Сводка · демо", [[Button("Новости", "news"), Button("Почта", "mail")],
                    [Button("Подписки", "feed:sources"), Button("Входящие", "feed:inbox")],
                    [Button("Заметки", "notes"), Button("Конфликты", "conflicts")], Home]);
            case "profile":
                return new("Профиль", [[Button("Настройка", "setup"), Button("Мои часы", "settings")],
                    [Button("Помощь", "help"), Button("Расход ИИ", "ai")], [Button("Сброс чата", "reset")], Home]);
            case "plan":
                return new("Планирование", [[Button("Сегодня", "plan today"), Button("7 дней", "plan week")],
                    [Button("Расписание", "week"), Button("Нагрузка", "statistics")], Home]);
            case "rooms":
            case "teachers":
            case "groups":
                var names = state.View == "rooms" ? CampusTimetable.Rooms : state.View == "teachers" ? CampusTimetable.Teachers : CampusTimetable.Groups;
                return new("Общее расписание · демо", [.. names.Select(n => new[] { Button(n, "campus:" + n) }), Home]);
            case "campus":
                return new(CampusTimetable.Describe(date, state.Filter!), [arrows, Home]);
            case "week":
                var week = new WeekView(date);
                return new(week.Summary(workspace), week.Rows(today));
            case "day":
                return new(AgendaText.Render(workspace, day, end), [arrows, Home]);
            case "free":
                var free = Calendar.Free(workspace, day, end);
                return new($"{date:dd.MM} · окна\n" + (free.Length == 0 ? "Свободных рабочих часов нет" :
                    string.Join('\n', free.Select(w => $"{TimeZoneInfo.ConvertTime(w.Start, zone):HH:mm}–{TimeZoneInfo.ConvertTime(w.End, zone):HH:mm}"))), [arrows, Home]);
            case "web":
                return WebPage(user, access);
            case "tasks":
            case "notes":
            case "news":
            case "mail":
                if (state.View is "news" or "mail")
                {
                    var inbox = (await store.InboxAsync(user, ct))
                        .Where(e => (e.Item.Source == "outlook") == (state.View == "mail")).ToArray();
                    if (inbox.Length > 0) return FeedCards.Inbox(inbox);
                }
                var items = state.View switch
                {
                    "tasks" => workspace.Tasks.Select(t => $"{t.Title} · {t.EstimateMinutes} мин. · {(t.State == TaskState.Done ? "готово" : "в плане")}").ToArray(),
                    "notes" => workspace.Notes.Select(n => n.Text).ToArray(),
                    _ => DemoCampus.Feed(clock.GetUtcNow()).Where(p => (p.Source == "Почта ВятГУ") == (state.View == "mail"))
                        .Select(p => $"{p.Source} · демо\n{p.Title}\n{p.Summary ?? p.Text}").ToArray()
                };
                if (items.Length == 0) return new(state.View == "tasks" ? "Нет задач\nНапиши или скажи «Добавь задачу подготовить доклад на час»." :
                    "Нет заметок\nНапиши «Заметка: взять ноутбук».", [Home]);
                var index = Math.Min(state.Page, items.Length - 1);
                var list = state.View == "tasks" ? "Задачи" : state.View == "notes" ? "Заметки" : "Сводка";
                var controls = items.Length == 1 ? new[] { Home } : new[] { arrows, Home };
                return new($"{list} · {index + 1} из {items.Length}\n\n{items[index]}", controls);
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
                return await ReplyPageAsync(user, new(result.Text, result.Preview?.Proposal.Id, result.Screen, result.Week), access, ct);
            default:
                return new("Выбери раздел", MainRows);
        }
    }
}
