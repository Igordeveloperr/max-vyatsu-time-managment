namespace Vyatgu.Time.Core;

public enum DeliveryMode { Off, Instant, Daily, Silent }

public sealed record FeedSource(string Id, string Name, string Description, bool IsMail = false);
public sealed record FeedRule(string Source, DeliveryMode Mode, bool ImportantOnly = false,
    TimeOnly? DigestAt = null, DateTimeOffset Since = default);
public sealed record FeedItem(Guid Id, string Source, string Title, string Body, string Summary, bool Important,
    DateTimeOffset Received, string TaskTitle, DateTimeOffset Deadline, bool IsTest = false);
public sealed record InboxEntry(FeedItem Item, string Status, DateTimeOffset? Due, DateTimeOffset? Sent);

public static class Subscriptions
{
    public static readonly FeedSource[] Catalog =
    [
        new("outlook", "Outlook", "Учебная почта ВятГУ", true),
        new("favt", "ФАВТ", "Практикумы, зачёты и хакатоны"),
        new("vyatsu", "ВятГУ", "Стипендии и объявления университета"),
        new("career", "Центр карьеры", "Стажировки и встречи с компаниями"),
        new("library", "Библиотека", "Учебники и доступ к базам данных")
    ];

    public static FeedSource Find(string id) => Catalog.FirstOrDefault(s => s.Id == id)
        ?? throw new DomainException("feed_source", "Выбери источник из каталога демоверсии.");

    public static FeedRule Rule(Workspace state, string id) =>
        state.Subscriptions.FirstOrDefault(r => r.Source == id) ?? new(Find(id).Id, DeliveryMode.Off);

    public static Workspace Apply(Workspace state, ChangeRequest request)
    {
        var rule = request.Feed ?? throw new DomainException("feed_rule", "Выбери источник.");
        Find(rule.Source);
        if (request.Action is "feed.test" or "feed.receive")
        {
            var active = Rule(state, rule.Source);
            if (active.Mode == DeliveryMode.Off)
                throw new DomainException("feed_off", "Сначала подключи источник в разделе «Подписки».");
            if (active.Mode == DeliveryMode.Silent && request.Action == "feed.test")
                throw new DomainException("feed_silent", "Источник работает без звука. Для проверки MAX выбери доставку сразу или по времени.");
            return state;
        }
        if (!Enum.IsDefined(rule.Mode) || (rule.Mode == DeliveryMode.Daily) != rule.DigestAt.HasValue ||
            rule.DigestAt is { } time && time.Ticks % TimeSpan.TicksPerMinute != 0)
            throw new DomainException("feed_mode", "Выбери режим. Для ежедневной выжимки укажи время в формате 18:00.");
        var other = state.Subscriptions.Where(r => r.Source != rule.Source);
        return state with { Subscriptions = rule.Mode == DeliveryMode.Off ? [.. other] : [.. other, rule with { Since = default }] };
    }

    public static string Describe(FeedRule rule) => rule.Mode switch
    {
        DeliveryMode.Off => "Не подключено",
        DeliveryMode.Silent => "Только в ленте",
        _ => (rule.Mode == DeliveryMode.Instant ? "Сразу в MAX" : $"Ежедневно в {rule.DigestAt:HH:mm}") +
             (rule.ImportantOnly ? " · только важное" : " · все сообщения")
    };

    public static string Preview(ChangeRequest request, string zone)
    {
        var rule = request.Feed!;
        var name = Find(rule.Source).Name;
        return request.Action switch
        {
            "feed.test" => $"{name} · проверка доставки\nОтправить одну тестовую выжимку в твой чат MAX сейчас, вне расписания?",
            "feed.receive" => $"{name} · демо\nДобавить обычное входящее сообщение и применить текущие правила доставки?",
            _ when rule.Mode == DeliveryMode.Off => $"Отключить {name} и отменить ожидающие уведомления? История останется.",
            _ => $"{name} · демо\n{Describe(rule)}" + (rule.Mode == DeliveryMode.Daily ? $" · {zone}" : "") +
                 "\nНовые сообщения появятся в «Сводке». Доступ к реальному аккаунту не нужен."
        };
    }

    public static InboxEntry Schedule(FeedItem item, FeedRule rule, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (rule.Mode is DeliveryMode.Off or DeliveryMode.Silent || !item.IsTest && rule.ImportantOnly && !item.Important)
            return new(item, "silent", null, null);
        var due = now;
        if (rule.Mode == DeliveryMode.Daily && !item.IsTest)
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            due = Calendar.At(day, rule.DigestAt!.Value, zone);
            if (due < now) due = Calendar.At(day.AddDays(1), rule.DigestAt.Value, zone);
        }
        return new(item, "pending", due, null);
    }
}
