using System.Globalization;
using System.Text.RegularExpressions;
using Vyatgu.Time.Core;
using Calendar = Vyatgu.Time.Core.Calendar;

namespace Vyatgu.Time.Infrastructure;

public sealed partial class Assistant
{
    private const string Help = "ВятГУ Time · демо\nНапиши или отправь голосом, что нужно сделать.\n" +
        "«Добавь задачу сдать лабу завтра» · «Когда свободна аудитория 202?» · «Что важного в почте?»\n" +
        "Выбери раздел ниже. Изменения сохраняются после подтверждения.";

    public async Task<AssistantReply> ReplyAsync(long userId, string message, CancellationToken ct, string? requestId = null)
    {
        if (string.IsNullOrWhiteSpace(message) || message.Length > 8000)
            throw new DomainException("message", "Сообщение должно содержать от 1 до 8000 символов.");
        if (requestId?.Length > 200) throw new DomainException("request_id", "Слишком длинный идентификатор запроса.");
        using var lease = await conversations.LockAsync(userId, ct);
        var conversation = await conversations.GetAsync(userId, ct);
        var state = await service.GetAsync(userId, ct);
        message = Route(message);
        if (message == "/ping") return new("Я на связи. Могу показать расписание, найти свободную аудиторию или помочь с задачами.");
        if (message == "/help") return new(Help);
        if (message == "/start") return new(Help);
        var normalized = message.ToLowerInvariant();
        if (normalized == "/reset")
        {
            await conversations.SaveAsync(userId, new([]), ct);
            return new("Контекст диалога очищен. Задачи, настройки и план сохранены.");
        }
        if (normalized == "/setup")
        {
            await conversations.SaveAsync(userId, conversation with { Wizard = "role", PendingProposalId = null }, ct);
            return new("ВятГУ Time. Начнём с настройки: ты студент, преподаватель или совмещаешь обе роли? " +
                "Ответь «студент», «преподаватель» или «оба». Изменения будут только после подтверждения.");
        }
        AssistantReply result;
        if (normalized.StartsWith("/edit ", StringComparison.Ordinal))
        {
            if (!Guid.TryParse(message.Trim()[6..], out var editId)) return new("Не удалось определить предложение.");
            var proposal = await store.GetProposalAsync(userId, editId, ct);
            if (proposal is null || proposal.Status != "pending" || proposal.ExpiresAt <= clock.GetUtcNow())
                return new("Это предложение уже закрыто или устарело.");
            await service.RejectAsync(userId, editId, ct);
            conversation = conversation with { PendingProposalId = null, DraftChange = proposal.Request };
            result = new("Что изменить в предложении? Опиши правку одним сообщением.");
        }
        else if (normalized is "отмена" or "нет" && conversation.DraftChange is not null && conversation.PendingProposalId is null)
        {
            conversation = conversation with { DraftChange = null, Wizard = null };
            result = new("Подготовка изменения отменена.");
        }
        else if (conversation.PendingProposalId is { } pending && normalized is "да" or "нет" or "применить" or "подтвердить" or "отмена")
        {
            var accept = normalized is "да" or "применить" or "подтвердить";
            result = await ReplyCoreAsync(userId, $"/{(accept ? "confirm" : "reject")} {pending}", conversation, requestId ?? Guid.NewGuid().ToString(), ct);
            conversation = conversation with { PendingProposalId = null, DraftChange = null };
        }
        else if (conversation.Wizard is "role" or "availability" && !message.StartsWith('/') && !AddTask.IsMatch(message))
        {
            (conversation, result) = await SetupAsync(userId, state, conversation, normalized, ct);
        }
        else if (!message.StartsWith('/') && conversation.LastInput == normalized &&
            conversation.LastReply is not null && conversation.LastRevision == state.Revision &&
            clock.GetUtcNow() - conversation.UpdatedAt < TimeSpan.FromSeconds(30))
        {
            return new(conversation.LastReply, ConfirmationId: conversation.PendingProposalId);
        }
        else
        {
            result = await ReplyCoreAsync(userId, message, conversation, requestId ?? Guid.NewGuid().ToString(), ct);
            if (normalized.StartsWith("/confirm ", StringComparison.Ordinal) || normalized.StartsWith("/reject ", StringComparison.Ordinal))
                conversation = conversation with { PendingProposalId = null, DraftChange = null };
            else if (result.Preview is null && !IsReadOnly(message) && !message.StartsWith('/'))
                conversation = conversation with { PendingProposalId = null, DraftChange = null };
        }
        if (result.Text.StartsWith("Как назвать задачу?", StringComparison.Ordinal))
            conversation = conversation with { Wizard = "task" };
        if (result.Preview is { } preview)
        {
            if (conversation.PendingProposalId is { } old && old != preview.Proposal.Id &&
                await store.GetProposalAsync(userId, old, ct) is { Status: "pending" })
                await service.RejectAsync(userId, old, ct);
            conversation = conversation with { PendingProposalId = preview.Proposal.Id, DraftChange = preview.Proposal.Request, Wizard = null };
        }
        conversation.History.Add(new("user", message));
        conversation.History.Add(new("assistant", result.Text));
        var current = await service.GetAsync(userId, ct);
        await conversations.SaveAsync(userId, conversation with
        { LastInput = normalized, LastReply = result.Text, LastRevision = current.Revision }, ct);
        return result;
    }

    private static bool IsReadOnly(string message) => message.Trim().ToLowerInvariant().Split(' ', 2)[0] is
        "/news" or "/login" or "/notes" or "/conflicts" or "/tomorrow" or "/help" or "/today" or "/tasks" or "/week" or "/settings" or "/free" or "/statistics" or "/ai" or "/mail" or
        "привет" or "здравствуй" or "здравствуйте";

    private async Task<(ConversationState, AssistantReply)> SetupAsync(long userId, Workspace state,
        ConversationState session, string text, CancellationToken ct)
    {
        if (text == "отмена") return (session with { Wizard = null }, new("Настройка отменена."));
        if (session.Wizard == "role")
        {
            UserRole[]? roles = text switch
            {
                "студент" => [UserRole.Student], "преподаватель" => [UserRole.Teacher],
                "оба" => [UserRole.Student, UserRole.Teacher], _ => null
            };
            return roles is null ? (session, new("Ответь «студент», «преподаватель» или «оба».")) :
                (session with { Wizard = "availability", DraftRoles = roles }, new(
                    "В какое время по будням можно планировать личные задачи? Например: 16:00-21:00. " +
                    $"Часовой пояс: {state.Preferences.TimeZoneId}. Пары будут учитываться отдельно. Для отмены напиши «отмена»."));
        }
        var match = Regex.Match(text, @"^(\d{1,2}:\d{2})\s*[-–]\s*(\d{1,2}:\d{2})$", RegexOptions.CultureInvariant);
        if (!match.Success || !TimeOnly.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var start) ||
            !TimeOnly.TryParse(match.Groups[2].Value, CultureInfo.InvariantCulture, out var end) || end <= start)
            return (session, new("Нужен интервал в пределах одного дня, например 16:00-21:00."));
        var preferences = state.Preferences with
        {
            Roles = session.DraftRoles ?? state.Preferences.Roles,
            Availability = new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday }
                .Select(d => new WorkWindow(d, start, end)).ToArray()
        };
        var preview = await service.PreviewAsync(userId, new("preferences.set", Preferences: preferences), ct);
        return (session with { Wizard = null, DraftRoles = null },
            new(DescribePreferences(preferences) + "\nСохранить эти настройки?", preview));
    }

    private static string DescribePreferences(Preferences preferences) =>
        "Роли: " + (preferences.Roles.Length == 0 ? "не заданы" : string.Join(", ", preferences.Roles.Select(r => r == UserRole.Student ? "студент" : "преподаватель"))) +
        $"\nЧасовой пояс: {preferences.TimeZoneId}\nРабочие интервалы:\n" +
        (preferences.Availability.Length == 0 ? "не заданы" : string.Join('\n', preferences.Availability.Select(w =>
            $"{CultureInfo.GetCultureInfo("ru-RU").DateTimeFormat.GetDayName(w.Day)} {w.Start:HH:mm}–{w.End:HH:mm}")));

    private async Task<AssistantReply> LocalPlanningAsync(long userId, Workspace state, string message, CancellationToken ct)
    {
        var zone = Calendar.Zone(state.Preferences.TimeZoneId);
        var now = clock.GetUtcNow();
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        if (state.Preferences.Availability.Length == 0 && message.StartsWith("/plan", StringComparison.Ordinal))
            return new("Сначала задай рабочие часы в меню «Ещё» → «Настройка». Потом выбери «План».");
        var week = message.Contains("week", StringComparison.OrdinalIgnoreCase) || message.Contains("неделю", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("/statistics", StringComparison.OrdinalIgnoreCase);
        var from = now;
        var to = Calendar.At(day.AddDays(week ? 7 : 1), TimeOnly.MinValue, zone);
        if (message.StartsWith("/free", StringComparison.OrdinalIgnoreCase))
        {
            var free = Calendar.Free(state, from, to);
            return new(free.Length == 0 ? "Свободных рабочих интервалов сегодня нет. Проверь рабочие часы в профиле." :
                string.Join('\n', free.Select(w => $"{TimeZoneInfo.ConvertTime(w.Start, zone):HH:mm}–{TimeZoneInfo.ConvertTime(w.End, zone):HH:mm}: {w.Minutes:0} мин.")), Data: free);
        }
        if (message.StartsWith("/statistics", StringComparison.OrdinalIgnoreCase))
        {
            var stats = Analytics.Calculate(state, from, to, now);
            return new($"На следующие 7 дней: пары — {stats.LessonMinutes:0} мин.; работа по плану — {stats.PlannedWorkMinutes:0} мин.; " +
                $"свободно — {stats.FreeMinutes:0} мин.; просрочено задач — {stats.OverdueTasks}.", Data: stats);
        }
        if (message.StartsWith("/week", StringComparison.OrdinalIgnoreCase))
        {
            var events = Calendar.Expand(state.Events, from, to, state.Preferences.TimeZoneId);
            return new(events.Length == 0 ? "На следующие 7 дней событий нет." : string.Join('\n', events.Select(e =>
                $"{TimeZoneInfo.ConvertTime(e.Start, zone):dd.MM HH:mm} {e.Title}")), Data: events);
        }
        return await ProposeAsync(userId, new("plan.build", From: from, To: to), ct);
    }

    private object BuildContext(Workspace state, ConversationState conversation, string message)
    {
        var now = clock.GetUtcNow();
        var terms = message.ToLowerInvariant().Split([' ', ',', '.', '?', '!'], StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length >= 4).ToArray();
        int Score(string value) => terms.Count(t => value.Contains(t[..Math.Min(5, t.Length)], StringComparison.OrdinalIgnoreCase));
        var tasks = state.Tasks.OrderByDescending(t => Score(t.Title)).ThenBy(t => t.State)
            .ThenBy(t => t.Deadline).ThenByDescending(t => t.Priority).Take(10).ToArray();
        return new
        {
            now = TimeZoneInfo.ConvertTime(now, Calendar.Zone(state.Preferences.TimeZoneId)),
            preferences = state.Preferences, workspaceRevision = state.Revision,
            notes = state.Notes.OrderByDescending(n => Score(n.Text)).Take(4).Select(n => new { n.Id, text = n.Text[..Math.Min(200, n.Text.Length)] }),
            feed = DemoCampus.Feed(now).Select(p => new { p.Source, p.Title, p.Summary }),
            campus = new { CampusTimetable.Groups, CampusTimetable.Rooms, CampusTimetable.Teachers },
            tasks, totalTasks = state.Tasks.Count,
            events = Calendar.Expand(state.Events, now, now.AddDays(7), state.Preferences.TimeZoneId).OrderByDescending(e => Score(e.Title)).Take(15),
            estimates = tasks.DistinctBy(t => (t.Category, t.Discipline)).Select(t => new
            { t.Category, t.Discipline, estimate = Planner.Estimate(state, t.Category, t.Discipline) }),
            draftChange = conversation.DraftChange, message,
            contextIsPartial = true
        };
    }
}
