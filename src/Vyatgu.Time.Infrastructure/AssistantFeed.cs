using System.Text.RegularExpressions;
using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public sealed partial class Assistant
{
    private static readonly (string Id, string Pattern)[] SourceTerms =
    [
        ("outlook", @"\b(?:outlook\w*|аутлук\w*|аутлок\w*|почт\w*|письм\w*)\b"),
        ("favt", @"\b(?:фавт\w*|фават\w*|фавэд\w*)\b"),
        ("career", @"\b(?:карьер\w*|стажиров\w*)\b"),
        ("library", @"\bбиблиотек\w*\b"),
        ("vyatsu", @"\b(?:вятг[уy]|университет\w*)\b")
    ];

    private async Task<AssistantReply> FeedActionAsync(Workspace state, string path, CancellationToken ct)
    {
        var parts = path.Split(':', 2);
        if (parts.Length != 2) return new(FeedCards.Overview(state), Screen: AssistantScreen.Sources);
        if (parts[0] == "task" && Guid.TryParse(parts[1], out var id))
        {
            var entry = (await store.InboxAsync(state.UserId, ct, id)).FirstOrDefault();
            if (entry is null) return new("Сообщение не найдено.");
            var item = entry.Item;
            if (state.Tasks.Any(t => t.Title == item.TaskTitle && t.Deadline == item.Deadline && t.State != TaskState.Cancelled))
                return new("Задача с таким сроком уже есть в плане.");
            if (item.Deadline <= clock.GetUtcNow()) return new("Срок в сообщении уже прошёл. Уточни новый срок для задачи.");
            return await ProposeAsync(state.UserId, new("task.upsert", Task: new(Guid.Empty, item.TaskTitle,
                "Учёба", null, 0, item.Important ? 4 : 2, item.Deadline, true, 30, [])), ct);
        }
        var rule = Subscriptions.Rule(state, parts[1]);
        if (parts[0] is "test" or "receive")
            return await ProposeAsync(state.UserId, new("feed." + parts[0], Feed: rule), ct);
        var next = parts[0] switch
        {
            "instant" => new FeedRule(rule.Source, DeliveryMode.Instant, rule.ImportantOnly),
            "daily" => new FeedRule(rule.Source, DeliveryMode.Daily, rule.ImportantOnly, new(18, 0)),
            "filter" when rule.Mode is DeliveryMode.Instant or DeliveryMode.Daily => rule with { ImportantOnly = !rule.ImportantOnly },
            "silent" => new FeedRule(rule.Source, DeliveryMode.Silent),
            "off" => new FeedRule(rule.Source, DeliveryMode.Off),
            _ => throw new DomainException("feed_action", "Выбери действие в подписках.")
        };
        return await ProposeAsync(state.UserId, new("feed.set", Feed: next), ct);
    }

    private async Task<AssistantReply?> TryFeedAsync(Workspace state, string message, ConversationState conversation, CancellationToken ct)
    {
        var text = message.ToLowerInvariant().Trim().TrimEnd('!', '?', '.');
        bool Has(string pattern) => Regex.IsMatch(text, pattern, RegexOptions.CultureInvariant);
        if (Has(@"\b(?:задач\w*|заметк\w*)\b"))
        {
            if (!Has(@"(?:из|по) (?:последн\w+ |этом\w* |этого )?(?:письм\w*|пост\w*|выжимк\w*|сообщени\w*)") ||
                !Has(@"задач")) return null;
            var inbox = await store.InboxAsync(state.UserId, ct);
            var entry = inbox.FirstOrDefault(e => Has("письм") ? e.Item.Source == "outlook" :
                !Has("пост") || e.Item.Source != "outlook");
            return entry is null ? new("Подходящих входящих пока нет.", Screen: AssistantScreen.Inbox)
                : await FeedActionAsync(state, $"task:{entry.Item.Id}", ct);
        }
        if (Has(@"^(?:(?:открой|покажи|какие|какие у меня) )?(?:мои |есть )?(?:подписки|источники|каналы|настройки подписок)$|^на что я подписан"))
            return new(FeedCards.Overview(state), Screen: AssistantScreen.Sources);
        if (Has(@"^(?:(?:открой|покажи) )?(?:мои )?входящие$"))
        {
            var entries = await store.InboxAsync(state.UserId, ct);
            return new(entries.Length == 0 ? "Пока нет входящих." :
                string.Join("\n\n", entries.Take(6).Select(e => $"{e.Item.Title}\n{e.Item.Summary}")), Screen: AssistantScreen.Inbox);
        }
        var draft = conversation.DraftChange is { Action: "feed.set" } pending ? pending.Feed : null;
        var sources = SourceTerms.Where(pair => Has(pair.Pattern)).Select(pair => pair.Id).ToList();
        if (sources.Count > 1 && !Has(@"\bи\b")) sources.Remove("vyatsu");
        if (sources.Count > 1) return new("Настроим источники по очереди. С какого начать?", Screen: AssistantScreen.Sources);
        var test = Has(@"\b(?:тест|тестов\w*|пробн\w*|проверь доставк\w*)\b");
        var simulate = Has(@"имитир\w*|смоделир\w*|обычное (?:письмо|сообщение)");
        var configure = Has(@"подключ|отключ|подвя[жз]|привя[жз]|добав\w* (?:мне )?(?:канал|почту|outlook|официальный канал)|подпи[шс]|отпи[шс]|убери|удали канал|присыла|отправляй|включ|уведомля|хочу получать|настро|только важн|без звука|все сообщен|выключ|перестань|не присылай|ежедневн|каждый день|возобнов");
        var source = sources.FirstOrDefault();
        if (source is null && draft is not null && Has(@"сразу|важн|все сообщен|каждый день|ежедневн|\d{1,2}:\d{2}"))
        {
            source = draft.Source;
            configure = true;
        }
        if (source is null && (test || simulate) && Has("доставк|уведомлен|выжимк|сводк") && state.Subscriptions.Length == 1)
            source = state.Subscriptions[0].Source;
        if (source is null && draft is null && state.Subscriptions.Length == 1 &&
            Has("^(?:а )?(?:теперь )?(?:только важное|присылай только важное|без звука|присылай сразу|все сообщения)$"))
        {
            source = state.Subscriptions[0].Source;
            configure = true;
        }
        if (source is null)
            return (configure || test) && Has(@"канал|источник|подписк|выжимк|тест\w* уведомлен")
                ? new(FeedCards.Overview(state), Screen: AssistantScreen.Sources) : null;
        if (test || simulate)
            return await FeedActionAsync(state, (test ? "test:" : "receive:") + source, ct);
        if (!configure && !Has(@"(?:дайджест|выжимк\w*|сводк\w*).*\d{1,2}:\d{2}"))
        {
            if (!Has(@"что|покажи|прочти|выжимк|сводк|новост|последн|дайджест")) return null;
            var entries = (await store.InboxAsync(state.UserId, ct))
                .Where(e => e.Item.Source == source && (!Has("важн") || e.Item.Important)).Take(5).ToArray();
            if (entries.Length == 0 && Subscriptions.Rule(state, source).Mode != DeliveryMode.Off)
                return new($"{Subscriptions.Find(source).Name} · новых сообщений по запросу пока нет.", Screen: AssistantScreen.Subscribed);
            if (entries.Length == 0) return null;
            return new($"{Subscriptions.Find(source).Name} · демо\n\n" +
                string.Join("\n\n", entries.Select(e => $"{e.Item.Title}\n{e.Item.Summary}")));
        }

        var current = draft?.Source == source ? draft : Subscriptions.Rule(state, source);
        var time = Regex.Match(text, @"\b(?:в|к|на)\s*(\d{1,2})(?:[:.](\d{1,2}))?\b|\b(\d{1,2}):(\d{1,2})\b");
        var mode = current.Mode == DeliveryMode.Off ? DeliveryMode.Instant : current.Mode;
        if (Has("отпис|отпиш|удали канал|убери канал|отключи (?:канал|почту|outlook|источник)")) mode = DeliveryMode.Off;
        else if (Has("без звука|выключ|отключ|не присылай|перестань")) mode = DeliveryMode.Silent;
        else if (Has("сразу|моментально|по мере поступления")) mode = DeliveryMode.Instant;
        else if (time.Success || Has("ежедневн|каждый день|раз в день|утром|вечером")) mode = DeliveryMode.Daily;
        else if (mode == DeliveryMode.Silent && Has("включ|возобнов|присыла")) mode = DeliveryMode.Instant;
        var important = Has("только важн|только срочн") || current.ImportantOnly && !Has("все сообщен|все письма|всё|все подряд");
        TimeOnly? at = null;
        if (mode == DeliveryMode.Daily)
        {
            if (time.Success)
            {
                var group = time.Groups[1].Success ? 1 : 3;
                var hour = int.Parse(time.Groups[group].Value);
                var minute = time.Groups[group + 1].Success ? int.Parse(time.Groups[group + 1].Value) : 0;
                if (Has("вечера") && hour < 12) hour += 12;
                if (hour > 23 || minute > 59) return new("Укажи время от 00:00 до 23:59.");
                at = new(hour, minute);
            }
            else at = Has("утром") ? new(8, 0) : Has("вечером") ? new(18, 0) : current.DigestAt ?? new TimeOnly(18, 0);
        }
        return await ProposeAsync(state.UserId, new("feed.set", Feed: new(source, mode, important, at)), ct);
    }
}
