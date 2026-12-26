using System.Globalization;
using System.Text.RegularExpressions;
using Vyatgu.Time.Core;
using Calendar = Vyatgu.Time.Core.Calendar;

namespace Vyatgu.Time.Infrastructure;

public sealed partial class Assistant
{
    private static readonly Regex AddTask = new(
        @"^(?:(?:добавь|докинь|закинь|запиши|создай|поставь|внеси|заведи|накинь|добавить|создать|добавь-ка)(?:\s+мне)?(?:\s+задач[уак])?|(?:новая\s+)?задача|мне (?:надо|нужно)|надо|нужно)(?:[\s:,—-]+(?<title>.*))?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Duration = new(
        @"\b(?:(?:на|за|примерно|около|время|длительность)\s+)?(?<number>\d{1,5})\s*(?<unit>мин(?:ут[уы]?)?|ч(?:ас(?:а|ов)?)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex Due = new(
        @"\b(?:(?:до|к|на)\s+)?(?<day>сегодня|завтра|послезавтра|понедельник[ау]?|вторник[ау]?|сред[ыеу]|четверг[ау]?|пятниц[ыеу]|суббот[ыеу]|воскресень[яею]|\d{1,2}\.\d{1,2}(?:\.\d{4})?)(?:\s+(?:в|до|к)\s*(?<time>\d{1,2}(?::\d{2})?))?\b",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    // Speech recognition supplies punctuation and filler words. Restrict this shortcut to
    // questions about a single day so commands and questions about specific groups pass through.
    private static readonly HashSet<string> LessonWords = ["пара", "пары", "пар", "занятие", "занятия", "занятий"];
    private static readonly HashSet<string> QuestionWords =
    [
        "я", "у", "меня", "мне", "мы", "нас", "мои", "там", "а", "и", "ну", "на", "ли", "вообще", "хоть",
        "какие", "какая", "какое", "каких", "нибудь", "есть", "нет", "будет", "будут", "были", "бывают",
        "что", "с", "по", "когда", "сколько", "во", "пожалуйста", "подскажи", "братан", "бро", "друг"
    ];

    private static string? LessonRoute(string value)
    {
        var words = value.Split([' ', '-'], StringSplitOptions.RemoveEmptyEntries);
        if (!words.Any(LessonWords.Contains)) return null;
        string? day = null;
        foreach (var word in words)
        {
            if (LessonWords.Contains(word) || QuestionWords.Contains(word)) continue;
            if (day is not null || word is not ("сегодня" or "завтра" or "послезавтра")) return null;
            day = word;
        }
        return day switch { "завтра" => "/lessons 1", "послезавтра" => "/lessons 2", _ => "/lessons 0" };
    }

    private static string? CabinetRoute(string value)
    {
        // Route only requests for access. A task can mention either kind of cabinet.
        if (Regex.IsMatch(value, @"\b(?:задач\w*|заметк\w*|напомни|встреч\w*|запиши|добавь|создай|событи\w*|занят\w*|свобод\w*|аудитор\w*|забронируй|\d{3})\b"))
            return null;
        if (Regex.IsMatch(value, @"\b(?:лк|эл ка|личн\w* кабинет\w*|мой кабинет|веб[- ]?(?:морд\w*|верси\w*|интерфейс\w*)|мини[- ]?(?:апп?\w*|приложени\w*))\b"))
            return "/web";
        if (Regex.IsMatch(value, @"\bкабинет\w*\b") &&
            Regex.IsMatch(value, @"\b(?:зайти|войти|вход\w*|откро\w*|открыть|перейти|попасть|авториз\w*|ссылк\w*|код|покажи|пусти|переведи|хочу в)\b"))
            return "/web";
        return value is "кабинет" or "где кабинет" ? "/cabinet" : null;
    }

    private static string Route(string message)
    {
        var spoken = message.Trim().TrimEnd('.', '!').ToLowerInvariant();
        if (spoken is "да" or "нет" or "подтверждаю" or "да, подтверждаю" or "да примени" or "применить" or
            "отмена" or "подтвердить" or "привет" or "студент" or "преподаватель" or "оба")
            return spoken is "подтверждаю" or "да, подтверждаю" or "да примени" ? "подтвердить" : spoken;
        var value = Regex.Replace(message.Trim().TrimEnd('!', '?', '.').ToLowerInvariant(), @"[,\s]+", " ");
        value = Regex.Replace(value, @"^(?:(?:пожалуйста|слушай|бот|давай|можешь|плиз) )+| пожалуйста$", "");
        if (CabinetRoute(value) is { } cabinet) return cabinet;
        if (Regex.IsMatch(value, @"^(?:ал[её]+|ау+|эй+|ты (?:тут|здесь|на связи|жив)|слышишь меня)$"))
            return "/ping";
        value = Regex.Replace(value, @"^(?:покажи|скажи|выведи|дай|открой)\s+(?:мне\s+)?", "");
        if (LessonRoute(value) is { } lessons) return lessons;
        if (Regex.IsMatch(value, @"^(?:(?:что|какие|какое|как выглядит|хочу (?:узнать|посмотреть)|показать|посмотреть|мне|у меня|мо[иеё]) )*(?:расписание|пар[ыа]?|занятия)\b(?: (?:у меня|будут|будет|на|за|ближайш\w*|следующ\w*|всю|эту|в течение|7|семь|дней|недел\w*))*$") &&
            Regex.IsMatch(value, @"недел|дней"))
            return "/week" + (value.Contains("следующ") && value.Contains("недел") ? " next" : "") +
                (value.Contains("расписание") ? "" : " lessons");
        return value switch
        {
            "мои задачи" or "задачи" or "список задач" or "что у меня по задачам" => "/tasks",
            "пары" or "расписание" or "расписание на сегодня" or "что сегодня" or "что у меня сегодня" or "какие сегодня пары" or "пары сегодня" => "/today",
            "расписание на завтра" or "пары завтра" or "что завтра" or "что у меня завтра" => "/tomorrow",
            "что на неделе" or "что у меня на неделе" or "неделя" => "/week",
            "свободное время" or "когда я свободен" or "окна" or "окна сегодня" => "/free",
            "статистика" or "нагрузка" or "моя нагрузка" => "/statistics",
            "заметки" or "мои заметки" => "/notes",
            "новости" or "новости фавт" or "посты фавт" or "посты с канала фавт" or "что нового на фавт" or "фавт" => "/news",
            "конфликты" or "пересечения" or "проверь конфликты" => "/conflicts",
            "план на сегодня" or "распланируй день" or "составь план на сегодня" or "распланируй сегодня" => "/plan today",
            "план на неделю" or "распланируй неделю" or "составь план на неделю" => "/plan week",
            "войти" or "авторизация" or "вход" => "/login",
            "помощь" or "что ты умеешь" or "что умеешь" or "что ты можешь" or "что можешь" or
            "чем ты можешь помочь" or "какие у тебя функции" => "/help",
            _ => message.Trim()
        };
    }

    private async Task<AssistantReply?> TryLocalAsync(long userId, Workspace state, string message,
        ConversationState conversation, CancellationToken ct)
    {
        var text = Regex.Replace(message, @"^(?:(?:пожалуйста|слушай|бот|давай|можешь|плиз)[,\s]+)+", "", RegexOptions.IgnoreCase);
        if (await TryFeedAsync(state, text, conversation, ct) is { } feed) return feed;
        if (CampusQuery(text, state, conversation) is { } campus) return campus;
        if (Regex.IsMatch(text, @"^(?:что (?:нового |важного )?в почте|почта|письма|мои письма|покажи (?:мою )?почту)[?!]*$", RegexOptions.IgnoreCase))
            return new(string.Join('\n', DemoCampus.Feed(clock.GetUtcNow()).Where(p => p.Source == "Почта ВятГУ")
                .Select(p => $"{p.Title} · {p.Summary}")) + "\nДемо");
        if (conversation.DraftChange?.Task is { } draftTask && Regex.IsMatch(text, @"^(?:а\s+)?(?:её|ее|это|давай|лучше|перенеси|поставь|сделай|нет)[,\s]+(?:на\s+)?(?:завтра|сегодня|послезавтра|\d+\s*мин)", RegexOptions.IgnoreCase))
            text = Regex.Replace(text, @"^(?:(?:а|её|ее|это|давай|лучше|перенеси|поставь|сделай|нет)[,\s]+)+", "", RegexOptions.IgnoreCase);
        if (Regex.IsMatch(text, @"^(?:покажи\s+)?(?:когда|во сколько|какие|сколько|есть ли|у меня|я|что|чем)\b.*(?:пар[ыа]?|окн[ао]|свобод|занят|расписани)", RegexOptions.IgnoreCase))
        {
            var zone = Calendar.Zone(state.Preferences.TimeZoneId);
            var now = clock.GetUtcNow();
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
            var match = Due.Match(text);
            if (match.Success && match.Groups["day"].Value.ToLowerInvariant() != "сегодня" && ParseDeadline(match, state) is { } dueDate)
                day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(dueDate, zone).DateTime);
            var start = Calendar.At(day, TimeOnly.MinValue, zone);
            var end = Calendar.At(day.AddDays(1), TimeOnly.MinValue, zone);
            if (Regex.IsMatch(text, "свобод|окн", RegexOptions.IgnoreCase))
            {
                var windows = Calendar.Free(state, start < now ? now : start, end);
                return new(windows.Length == 0 ? "Свободных рабочих окон нет." :
                    string.Join('\n', windows.Select(w => $"{TimeZoneInfo.ConvertTime(w.Start, zone):dd.MM HH:mm}–{TimeZoneInfo.ConvertTime(w.End, zone):HH:mm}")));
            }
            if (!text.Contains("пар", StringComparison.OrdinalIgnoreCase)) return new(AgendaText.Render(state, start, end));
            return new(AgendaText.Render(state, start, end, lessonsOnly: true));
        }
        text = Regex.Replace(text, @"\b(?:на|за)\s+полчаса\b", "30 минут", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\b(?:на|за)\s+час\b", "60 минут", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\b(?:на|за)\s+полтора часа\b", "90 минут", RegexOptions.IgnoreCase);
        if (await PlanRequestAsync(userId, state, text, ct) is { } plan) return plan;
        var availability = Regex.Match(text, @"^(?:добавь|разреши|планируй|работаю)\s+(?:по\s+)?выходн(?:ые|ым)\s+(\d{1,2}:\d{2})\s*[-–]\s*(\d{1,2}:\d{2})$", RegexOptions.IgnoreCase);
        if (availability.Success)
        {
            if (!TimeOnly.TryParse(availability.Groups[1].Value, CultureInfo.InvariantCulture, out var start) ||
                !TimeOnly.TryParse(availability.Groups[2].Value, CultureInfo.InvariantCulture, out var end) || start >= end)
                return new("Укажи часы в пределах дня, например «добавь выходные 10:00-16:00».");
            var windows = state.Preferences.Availability.Where(w => w.Day is not (DayOfWeek.Saturday or DayOfWeek.Sunday));
            var preferences = state.Preferences with
            {
                Availability = [.. windows, new(DayOfWeek.Saturday, start, end), new(DayOfWeek.Sunday, start, end)]
            };
            return await ProposeAsync(userId, new("preferences.set", Preferences: preferences), ct);
        }
        if (text.ToLowerInvariant() is "включи уведомления" or "отключи уведомления" or "выключи уведомления")
            return await ProposeAsync(userId, new("preferences.set", Preferences: state.Preferences with
            { NotificationsEnabled = text.StartsWith("включи", StringComparison.OrdinalIgnoreCase) }), ct);
        var personal = Regex.Match(text, @"^(?:(?:добавь|запиши|создай|поставь)\s+)?(?:событие|встречу|встреча)\s+(.+)$", RegexOptions.IgnoreCase);
        if (personal.Success)
        {
            var description = personal.Groups[1].Value;
            var when = Due.Match(description);
            if (!when.Success || !when.Groups["time"].Success || ParseDeadline(when, state) is not { } at)
                return new("Когда событие? Напиши, например, «встреча с куратором завтра в 15:00 на 40 минут».");
            var length = Duration.Match(description);
            var eventMinutes = length.Success ? int.Parse(length.Groups["number"].Value, CultureInfo.InvariantCulture) : 60;
            if (length.Success && length.Groups["unit"].Value.StartsWith("ч", StringComparison.OrdinalIgnoreCase)) eventMinutes *= 60;
            if (eventMinutes is < 1 or > 10080) return new("Укажи длительность от 1 минуты до 7 дней.");
            var name = Duration.Replace(description.Remove(when.Index, when.Length), "").Trim(' ', ',', '.');
            if (name.Length == 0) name = "Встреча";
            return await ProposeAsync(userId, new("event.upsert", Event: new(Guid.Empty, name, at, at.AddMinutes(eventMinutes), EventKind.Personal)), ct);
        }
        text = Regex.Replace(text, @"^(?:добавь|запиши|закинь|докинь)\s+(?:мне\s+)?(?:в\s+)?(?:список\s+)?задач(?:и|у)?\s+(?:что\s+)?(?:надо|нужно)\s+", "добавь задачу ", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"^(?:я\s+)?(?:хочу|хотелось бы|мне нужно|мне надо)\s+(?:не забыть\s+)?", "добавь задачу ", RegexOptions.IgnoreCase);
        if (Regex.IsMatch(text, @"^(?:добавь|запиши|докинь|закинь)\b.*\b(?:и ещё|а также|вместе с|две задачи|три задачи|несколько задач)\b", RegexOptions.IgnoreCase))
            return null;
        var add = AddTask.Match(text);
        var title = add.Groups["title"].Value.Trim();
        if (add.Success && title.Length == 0)
            return new("Как назвать задачу? Можешь сразу указать срок и длительность. Например, «сдать лабу завтра на 40 минут».");

        var note = Regex.Match(text, @"^(?:(?:добавь|создай|запиши|сделай)\s+)?заметк[ау]\s*[:—-]?\s*(.+)$", RegexOptions.IgnoreCase);
        if (note.Success)
            return await ProposeAsync(userId, new("note.upsert", Note: new(Guid.Empty, note.Groups[1].Value.Trim())), ct);

        var action = Regex.Match(text, @"^(закрой|выполнил[а]?|заверш[и]|удали|отмени|готово|сделал[а]?)\s+(?:задачу\s+)?(.+)$", RegexOptions.IgnoreCase);
        if (action.Success)
        {
            var name = action.Groups[2].Value.Trim(' ', '"', '«', '»');
            var candidates = state.Tasks.Where(t => t.State is TaskState.Todo or TaskState.InProgress).ToArray();
            var matches = candidates.Where(t => t.Title.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length == 0) matches = candidates.Where(t => t.Title.Contains(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length != 1)
                return new(matches.Length == 0 ? "Такой активной задачи не нашёл. Открой «Задачи»." :
                    "Нашёл несколько задач. Уточни название.\n" + string.Join('\n', matches.Take(10).Select(t => t.Title)));
            var task = matches[0];
            var change = action.Groups[1].Value.ToLowerInvariant() switch
            {
                "удали" => new ChangeRequest("task.delete", TargetId: task.Id),
                "отмени" => new ChangeRequest("task.upsert", Task: task with { State = TaskState.Cancelled }),
                _ => new ChangeRequest("task.upsert", Task: task with { State = TaskState.Done })
            };
            return await ProposeAsync(userId, change, ct);
        }

        var draft = add.Success ? null : conversation.DraftChange?.Task;
        var move = Regex.Match(text, @"^(?:перенеси|сдвинь|передвинь)\s+(?:задачу\s+)?(?<name>.+?)\s+(?:на|к|до)\s+(?<date>.+)$", RegexOptions.IgnoreCase);
        if (move.Success && Due.IsMatch(move.Groups["date"].Value))
        {
            var name = move.Groups["name"].Value.Trim(' ', '«', '»', '"');
            if (name.ToLowerInvariant() is not ("её" or "ее" or "это" or "ту" or "последнюю"))
            {
                var matches = state.Tasks.Where(t => t.State is TaskState.Todo or TaskState.InProgress &&
                    t.Title.Contains(name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length > 1) return new("Какую задачу перенести?\n" + string.Join('\n', matches.Select(t => t.Title)));
                if (matches.Length == 1) draft = matches[0];
            }
            if (draft is not null) text = move.Groups["date"].Value;
        }
        if (draft is not null && Regex.IsMatch(text, @"^(?:сделай\s+)?(?:её|ее|задачу)?\s*(?:срочной|приоритетной|важной)$", RegexOptions.IgnoreCase))
            return await ProposeAsync(userId, new("task.upsert", Task: draft with { Priority = 5 }), ct);
        if (!move.Success && conversation.PendingProposalId is { } pending && !add.Success && (Duration.IsMatch(text) || Due.IsMatch(text)))
        {
            var proposal = await store.GetProposalAsync(userId, pending, ct);
            if (proposal?.Status == "pending" && proposal.ExpectedRevision == state.Revision &&
                proposal.ExpiresAt > clock.GetUtcNow()) draft = proposal.Request.Task;
        }
        var creating = add.Success || conversation.Wizard == "task";
        if (!creating && draft is null) return null;
        if (!add.Success) title = text;
        if (creating && await RepeatAsync(userId, state, title, ct) is { } recurring) return recurring;
        if (Regex.IsMatch(title, @"\b(?:кажд\w+|ежедневно|еженедельно|повтор\w+|зависит|после задачи)\b", RegexOptions.IgnoreCase))
            return null;
        if (creating && Regex.IsMatch(title, @"\b(?:высокий приоритет|срочно|срочная|очень важно)\b", RegexOptions.IgnoreCase))
            title = Regex.Replace(title, @"\b(?:высокий приоритет|срочно|срочная|очень важно)\b", "", RegexOptions.IgnoreCase).Trim();
        var duration = Duration.Match(title);
        var due = Due.Match(title);
        if (!creating && !duration.Success && !due.Success && !title.StartsWith("назови ", StringComparison.OrdinalIgnoreCase))
            return null;
        var minutes = draft?.EstimateMinutes ?? 0;
        if (duration.Success)
        {
            minutes = int.Parse(duration.Groups["number"].Value, CultureInfo.InvariantCulture);
            if (duration.Groups["unit"].Value.StartsWith('ч') || duration.Groups["unit"].Value.StartsWith('Ч')) minutes *= 60;
            if (minutes is < 1 or > 43200) return new("Укажи длительность от 1 до 43 200 минут.");
            title = title.Remove(duration.Index, duration.Length);
            due = Due.Match(title);
        }
        var deadline = draft?.Deadline;
        if (due.Success)
        {
            deadline = ParseDeadline(due, state);
            if (deadline is null) return new("Уточни срок, например «завтра в 18:00».");
            title = title.Remove(due.Index, due.Length);
        }
        title = Regex.Replace(title, @"\s+", " ").Trim();
        title = Regex.Replace(title, @"^(?:назови|задачу)\s+|\s+(?:на|до|к|в)$", "", RegexOptions.IgnoreCase).Trim(' ', ',', '.', '!', ':', '—', '-');
        if (!creating && draft is not null)
        {
            if (title.Length > 0 && !Regex.IsMatch(text, @"^назови\s+", RegexOptions.IgnoreCase) &&
                !Regex.IsMatch(title, @"^(?:нет|лучше|давай|срок|поставь|перенеси|сделай|вместо|пусть будет)[,\s]*$", RegexOptions.IgnoreCase))
                return null;
            if (!text.StartsWith("назови ", StringComparison.OrdinalIgnoreCase)) title = draft.Title;
        }
        if (title.Length == 0) return new("Как назвать задачу? Напиши название вместе со сроком и длительностью.");
        if (title.Length > 300) return new("Сократи название задачи до 300 символов.");
        var category = TaskCategory(title);
        var taskRequest = creating || draft is null
            ? new StudyTask(Guid.Empty, title, category, null, minutes, Regex.IsMatch(text, @"срочн|высокий приоритет|очень важно", RegexOptions.IgnoreCase) ? 5 : 2, deadline, true, Math.Min(30, Math.Max(1, minutes)), [])
            : draft with { Title = title, Deadline = deadline, EstimateMinutes = minutes, MinimumBlockMinutes = Math.Min(draft.MinimumBlockMinutes, minutes) };
        if (taskRequest.EstimateMinutes == 0) taskRequest = taskRequest with { MinimumBlockMinutes = 30 };
        return await ProposeAsync(userId, new("task.upsert", Task: taskRequest), ct);
    }

    private DateTimeOffset? ParseDeadline(Match due, Workspace state)
    {
        var zone = Calendar.Zone(state.Preferences.TimeZoneId);
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var word = due.Groups["day"].Value.ToLowerInvariant();
        var time = due.Groups["time"].Value;
        if (time.Length == 0) time = "23:59";
        if (!time.Contains(':')) time += ":00";
        if (!TimeOnly.TryParseExact(time, "H:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)) return null;
        DateOnly day;
        if (char.IsDigit(word[0]))
        {
            if (word.Count(c => c == '.') == 1) word += "." + today.Year;
            if (!DateOnly.TryParseExact(word, "d.M.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out day)) return null;
        }
        else if (word is "сегодня" or "завтра" or "послезавтра")
            day = today.AddDays(word == "сегодня" ? 0 : word == "завтра" ? 1 : 2);
        else
        {
            var weekdays = new[] { "воскрес", "понед", "втор", "сред", "четвер", "пятн", "суббот" };
            var target = Array.FindIndex(weekdays, prefix => word.StartsWith(prefix, StringComparison.Ordinal));
            day = today.AddDays((target + 7 - (int)today.DayOfWeek) % 7);
            if (Calendar.At(day, at, zone) <= now) day = day.AddDays(7);
        }
        var result = Calendar.At(day, at, zone);
        return result > now ? result : null;
    }
}
