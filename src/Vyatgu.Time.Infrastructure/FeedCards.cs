using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public static class FeedCards
{
    private static MenuButton Link(string title, string path) => new(title, "nav:feed:" + path);
    private static MenuButton Back => Link("Подписки", "sources");
    private static MenuButton Home => new("Меню", "nav:home");

    public static MenuPage Sources(Workspace state)
    {
        var names = Subscriptions.Catalog.Select(s => Link(
            (Subscriptions.Rule(state, s.Id).Mode == DeliveryMode.Off ? "+ " : "✓ ") + s.Name, "source:" + s.Id));
        return new(Overview(state), [.. names.Chunk(2), [Link("Входящие", "inbox"), Home]]);
    }

    public static string Overview(Workspace state) =>
        "Подписки · демо\n\n" + (state.Subscriptions.Length == 0
            ? "Подключи почту или канал. Пароль не нужен."
            : string.Join("\n\n", state.Subscriptions.Select(r => $"{Subscriptions.Find(r.Source).Name}\n{Subscriptions.Describe(r)}"))) +
        "\n\n«Присылай выжимку из Outlook в 18:00»\n«Добавь канал ФАВТ, только важное»";

    public static MenuPage Source(Workspace state, string id)
    {
        var source = Subscriptions.Find(id);
        var rule = Subscriptions.Rule(state, id);
        var rows = new List<MenuButton[]>();
        rows.Add([Link("Сразу", "instant:" + id), Link("В 18:00", "daily:" + id)]);
        if (rule.Mode is DeliveryMode.Daily or DeliveryMode.Instant)
        {
            rows.Add([Link(rule.ImportantOnly ? "Все сообщения" : "Только важное", "filter:" + id),
                Link("Тест в MAX", "test:" + id)]);
        }
        rows.Add(rule.Mode == DeliveryMode.Off ? [Link("Без звука", "silent:" + id)]
            : [Link("Без звука", "silent:" + id), Link("Отключить", "off:" + id)]);
        if (rule.Mode != DeliveryMode.Off)
            rows.Add([Link(source.IsMail ? "+ Обычное письмо" : "+ Обычный пост", "receive:" + id)]);
        rows.Add([Back, Home]);
        return new($"{source.Name} · демо\n{source.Description}\n\n{Subscriptions.Describe(rule)}" +
            $"\nЧасовой пояс · {state.Preferences.TimeZoneId}\n\nДругое время можно задать голосом или текстом.", [.. rows]);
    }

    public static MenuPage Notification(FeedItem[] items)
    {
        var first = items[0];
        var title = $"{Subscriptions.Find(first.Source).Name} · " + (first.IsTest ? "тестовая выжимка" : "выжимка · демо");
        var body = string.Join("\n\n", items.Select((item, i) =>
            (items.Length > 1 ? $"{i + 1}. " : "") + (item.Important ? "Важно · " : "") + $"{item.Title}\n{item.Summary}"));
        if (items.Length == 1)
            return new($"{title}\n\n{body}", [[Link("В задачу", $"task:{first.Id}"), Link("Подробнее", $"read:{first.Id}")],
                [Link("Настройки", "source:" + first.Source)]]);
        var links = items.Select((item, i) => Link($"№ {i + 1}", $"read:{item.Id}"));
        return new($"{title}\n\n{body}", [.. links.Chunk(4), [Link("Входящие", "inbox"), Back]]);
    }

    public static MenuPage Inbox(InboxEntry[] entries) =>
        new("Входящие · демо\n" + (entries.Length == 0 ? "Новых сообщений пока нет." : "Выбери сообщение."),
            [.. entries.Take(6).Select(e => new[] { Link(e.Item.Title, $"read:{e.Item.Id}") }), [Back, Home]]);

    public static MenuPage Read(FeedItem item) =>
        new($"{Subscriptions.Find(item.Source).Name} · демо\n\n{item.Title}\n{item.Body}",
            [[Link("В задачу", $"task:{item.Id}"), Link("Входящие", "inbox")], [Back, Home]]);
}
