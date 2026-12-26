using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public sealed partial class Assistant
{
    private static ChangeRequest NormalizeChange(Workspace state, JsonElement change)
    {
        var node = JsonNode.Parse(change.GetRawText())!.AsObject();
        var action = node["action"]?.GetValue<string>();
        if (action == "task.upsert" && node["task"] is JsonObject task)
        {
            var id = task["id"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id) || id == Guid.Empty.ToString())
            {
                task["id"] = Guid.Empty.ToString();
                task["category"] ??= "личное";
                task["priority"] ??= 2;
                task["splittable"] ??= true;
                task["dependsOn"] ??= new JsonArray();
                task["estimateMinutes"] ??= 0;
                task["minimumBlockMinutes"] ??= Math.Clamp(task["estimateMinutes"]!.GetValue<int>(), 1, 30);
                if (task["estimateMinutes"]!.GetValue<int>() == 0) task["minimumBlockMinutes"] = 30;
            }
            else
            {
                var current = state.Tasks.FirstOrDefault(t => t.Id.ToString().Equals(id, StringComparison.OrdinalIgnoreCase))
                    ?? throw new DomainException("task_not_found", "Уточни название задачи.");
                Merge(task, current);
                var minutes = task["estimateMinutes"]!.GetValue<int>();
                if (minutes > 0) task["minimumBlockMinutes"] = Math.Min(minutes, task["minimumBlockMinutes"]!.GetValue<int>());
            }
        }
        if (action == "preferences.set" && node["preferences"] is JsonObject preferences)
            Merge(preferences, state.Preferences);
        if (action == "event.upsert" && node["event"] is JsonObject item)
        {
            var id = item["id"]?.GetValue<string>();
            if (string.IsNullOrEmpty(id) || id == Guid.Empty.ToString())
            {
                item["id"] = Guid.Empty.ToString();
                item["kind"] ??= "Personal";
            }
            else Merge(item, state.Events.FirstOrDefault(e => e.Id.ToString().Equals(id, StringComparison.OrdinalIgnoreCase))
                ?? throw new DomainException("event_not_found", "Уточни название события."));
        }
        if (action == "note.upsert" && node["note"] is JsonObject note)
            note["id"] ??= Guid.Empty.ToString();
        return node.Deserialize<ChangeRequest>(JsonDefaults.Options)
            ?? throw new DomainException("ai_response", "Уточни, что именно изменить.");
    }

    private static void Merge<T>(JsonObject patch, T current)
    {
        var original = JsonSerializer.SerializeToNode(current, JsonDefaults.Options)!.AsObject();
        foreach (var field in original)
            if (!patch.ContainsKey(field.Key)) patch[field.Key] = field.Value?.DeepClone();
    }

    private AssistantReply? CampusQuery(string text, Workspace state, ConversationState conversation)
    {
        var value = text.ToLowerInvariant();
        var room = Regex.Match(value, @"\b(?:ауд\w*|кабинет\w*|в|занята|свободна)\s*№?\s*(\d{3})\b");
        var search = Regex.IsMatch(value, @"\b(?:свобод\w*|найди|подбери|какие|где|есть ли)\b.*\b(?:ауд\w*|кабинет\w*)\b");
        if (value.Contains("встреч") || Regex.IsMatch(value, @"\b(?:задач\w*|заметк\w*|напомни|событи\w*)\b") ||
            AddTask.IsMatch(text) && !room.Success && !search) return null;
        if (Regex.IsMatch(value, @"^(?:а\s+)?(?:(?:завтра|сегодня|послезавтра)(?:\s+в\s+\d{1,2}(?::\d{2})?)?|в\s+\d{1,2}(?::\d{2})?)[?!.]*$") &&
            conversation.LastInput is { } previous && Regex.IsMatch(previous, @"ауд|кабинет|препод|групп|ивт-|пи-|иванов|смирнов|петров|соколов"))
        {
            var prior = CampusTimetable.Teachers.Concat(CampusTimetable.Groups).FirstOrDefault(x =>
                previous.Contains(x.Split(' ')[0].TrimEnd('а'), StringComparison.OrdinalIgnoreCase));
            var priorRoom = Regex.Match(previous, @"\b\d{3}\b");
            if (!Due.IsMatch(value) && Due.Match(previous) is { Success: true } priorDay)
                value = priorDay.Groups["day"].Value + " " + value;
            if (prior is not null) value += " " + prior.ToLowerInvariant();
            else if (priorRoom.Success)
            {
                value = "аудитория " + priorRoom.Value + " " + value;
                room = Regex.Match(value, @"аудитория (\d{3})");
            }
        }
        var name = CampusTimetable.Groups.FirstOrDefault(g => value.Contains(g.ToLowerInvariant())) ??
            CampusTimetable.Teachers.FirstOrDefault(t => value.Contains(t.Split(' ')[0].ToLowerInvariant().TrimEnd('а'))) ??
            (room.Success ? room.Groups[1].Value : null);
        if (name is null && !Regex.IsMatch(value, @"\b(?:аудитор\w*|кабинет\w*|препод\w*|групп\w*)\b")) return null;
        if (name is null && !search || room.Success && !CampusTimetable.Rooms.Contains(room.Groups[1].Value))
            return new("Уточни, чьё расписание показать. Аудитории: " + string.Join(", ", CampusTimetable.Rooms) +
                "\nПреподаватели: " + string.Join(", ", CampusTimetable.Teachers) + "\nГруппы: " + string.Join(", ", CampusTimetable.Groups));
        var zone = CampusTimetable.Zone;
        if (room.Success && Regex.IsMatch(value[(room.Index + room.Length)..], @"\b(?:в|с)\s+\d{3,}\b"))
            return new($"Не понял время для аудитории {name}. Повтори, например «Завтра в 11:00».");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        var due = Due.Match(value);
        var date = today;
        if (due.Success && due.Groups["day"].Value != "сегодня")
        {
            var dateOnly = Due.Match(due.Groups["day"].Value);
            if (ParseDeadline(dateOnly, state) is not { } when) return new("Уточни дату занятия.");
            date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(when, zone).DateTime);
        }
        var time = Regex.Match(value, @"\b(?:в|с|на)\s+(\d{1,2})(?::(\d{2}))?\b(?!\.\d)");
        if (!time.Success)
        {
            if (name is null) return new("На какое время нужна аудитория? Например, «Какие аудитории свободны завтра в 14:00?»");
            if (value.Contains("недел"))
            {
                var week = new WeekView(value.Contains("следующ") ? WeekView.NextMonday(date) : date, name);
                return new(week.Summary(state), Week: week);
            }
            return new(CampusTimetable.Describe(date, name));
        }
        var hours = int.Parse(time.Groups[1].Value);
        var minutes = time.Groups[2].Success ? int.Parse(time.Groups[2].Value) : 0;
        if (hours > 23 || minutes > 59) return new("Уточни время.");
        var instant = Calendar.At(date, new(hours, minutes), zone);
        var length = Duration.Match(value);
        int duration = length.Success ? int.Parse(length.Groups["number"].Value) : 1;
        if (length.Success && length.Groups["unit"].Value.StartsWith("ч")) duration *= 60;
        if (value.Contains("на час")) duration = 60;
        var until = instant.AddMinutes(duration);
        if (duration == 0 || instant.Hour < 8 || until > Calendar.At(date, new(18, 0), zone))
            return new("Для поиска аудитории укажи интервал с 08:00 до 18:00.");
        var classes = CampusTimetable.Day(date);
        var occupied = classes.Where(c => c.Start < until && instant < c.End).ToArray();
        var label = duration == 1 ? $"{instant:dd.MM HH:mm}" : $"{instant:dd.MM HH:mm}–{until:HH:mm}";
        if (name is null)
        {
            var available = CampusTimetable.Rooms.Except(occupied.Select(c => c.Room)).ToArray();
            return new($"{label} · демо\n" + (available.Length == 0 ? "Свободных аудиторий нет." :
                "Свободны аудитории · " + string.Join(", ", available)));
        }
        var busy = occupied.FirstOrDefault(c => c.Teacher == name || c.Room == name || c.Group == name);
        var heading = $"{name} · {label} · демо";
        if (busy is null) return new(heading + "\nСвободно по расписанию.");
        return new($"{heading}\nЗанято · {busy.Start:HH:mm}–{busy.End:HH:mm}\n{busy.Subject} · {busy.Group}\n{busy.Teacher} · ауд. {busy.Room}");
    }
}
