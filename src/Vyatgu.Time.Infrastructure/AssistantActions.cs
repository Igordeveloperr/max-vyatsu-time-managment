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

    private AssistantReply? CampusQuery(string text, Workspace state)
    {
        var value = text.ToLowerInvariant();
        var room = Regex.Match(value, @"\b(?:ауд\w*|кабинет\w*|в|занята|свободна)\s*№?\s*(\d{3})\b");
        var name = CampusTimetable.Groups.FirstOrDefault(g => value.Contains(g.ToLowerInvariant())) ??
            CampusTimetable.Teachers.FirstOrDefault(t => value.Contains(t.Split(' ')[0].ToLowerInvariant().TrimEnd('а'))) ??
            (room.Success ? room.Groups[1].Value : null);
        if (name is null && !Regex.IsMatch(value, @"\b(?:аудитор\w*|препод\w*|групп\w*)\b")) return null;
        if (AddTask.IsMatch(text) || value.Contains("встреч")) return null;
        if (name is null || room.Success && name == room.Groups[1].Value && !CampusTimetable.Rooms.Contains(name))
            return new("Уточни, чьё расписание показать. Аудитории: " + string.Join(", ", CampusTimetable.Rooms) +
                "\nПреподаватели: " + string.Join(", ", CampusTimetable.Teachers) + "\nГруппы: " + string.Join(", ", CampusTimetable.Groups));
        var zone = CampusTimetable.Zone;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        var due = Due.Match(value);
        var date = today;
        if (due.Success && due.Groups["day"].Value != "сегодня")
        {
            if (ParseDeadline(due, state) is not { } when) return new("Уточни дату занятия.");
            date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(when, zone).DateTime);
        }
        var summary = CampusTimetable.Describe(date, name);
        var time = Regex.Match(value, @"\bв\s+(\d{1,2})(?::(\d{2}))?\b");
        if (!time.Success) return new(summary);
        var hours = int.Parse(time.Groups[1].Value);
        var minutes = time.Groups[2].Success ? int.Parse(time.Groups[2].Value) : 0;
        if (hours > 23 || minutes > 59) return new("Уточни время.");
        var instant = Calendar.At(date, new(hours, minutes), zone);
        var busy = CampusTimetable.Day(date).Any(c => (c.Teacher == name || c.Room == name || c.Group == name) &&
            c.Start <= instant && c.End > instant);
        return new($"{instant:dd.MM HH:mm} · {(busy ? "есть занятие" : "занятий нет")}\n{summary}");
    }
}
