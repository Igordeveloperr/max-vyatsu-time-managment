namespace Vyatgu.Time.Core;

public static class Planner
{
    public static DurationEstimate Estimate(Workspace workspace, string category, string? discipline)
    {
        var samples = workspace.Tasks.Where(t => t.State == TaskState.Done &&
                string.Equals(t.Category, category, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(t.Discipline, discipline, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.EstimateMinutes).Order().ToArray();
        if (samples.Length == 0) return new(60, 0, "Предварительная оценка; требуется подтверждение.");
        var middle = samples.Length / 2;
        var median = samples.Length % 2 == 0
            ? (int)Math.Ceiling((samples[middle - 1] + samples[middle]) / 2d) : samples[middle];
        return new(median, samples.Length, "Медиана подтверждённых оценок завершённых похожих задач; не фактическое время.");
    }

    public static PlanResult Build(Workspace workspace, DateTimeOffset from, DateTimeOffset to,
        Guid[]? taskIds = null)
    {
        Calendar.ValidateRange(from, to);
        var selected = taskIds?.ToHashSet();
        if (selected is not null && selected.Any(id => workspace.Tasks.All(t => t.Id != id)))
            throw new DomainException("task_not_found", "Одна из выбранных задач не найдена.");
        var pending = workspace.Tasks.Where(t => t.State is TaskState.Todo or TaskState.InProgress &&
                (selected is null || selected.Contains(t.Id)))
            .OrderBy(t => t.Deadline ?? DateTimeOffset.MaxValue).ThenByDescending(t => t.Priority)
            .ThenBy(t => t.Id).ToList();
        var events = workspace.Events.ToList();
        var blocks = new List<CalendarEvent>();
        var unscheduled = new List<Unscheduled>();
        var processed = new HashSet<Guid>();
        while (pending.Count != 0)
        {
            var task = pending.FirstOrDefault(t => t.DependsOn.All(id =>
                workspace.Tasks.Any(d => d.Id == id && d.State == TaskState.Done) || processed.Contains(id)));
            if (task is null)
            {
                unscheduled.AddRange(pending.Select(t => new Unscheduled(t.Id, t.EstimateMinutes,
                    "Сначала нужно завершить или запланировать зависимости.")));
                break;
            }
            pending.Remove(task);
            var deadline = task.Deadline is { } d && d < to ? d : to;
            var earliest = from;
            foreach (var dependency in task.DependsOn)
            {
                var lastBlock = events.Where(e => e.TaskId == dependency).Select(e => (DateTimeOffset?)e.End).Max();
                if (lastBlock > earliest) earliest = lastBlock.Value;
            }
            // Existing blocks, including pinned blocks, are preserved. Only fill the unallocated remainder.
            var allocated = events.Where(e => e.TaskId == task.Id && e.Kind == EventKind.Work && e.Repeat is null)
                .Sum(e => (e.End - e.Start).TotalMinutes);
            var remaining = Math.Max(0, task.EstimateMinutes - (int)allocated);
            if (remaining == 0)
            {
                processed.Add(task.Id);
                continue;
            }
            if (deadline <= earliest)
            {
                unscheduled.Add(new(task.Id, remaining, "Нет доступного времени до срока."));
                continue;
            }
            var candidates = new List<CalendarEvent>();
            var temporaryEvents = events.ToList();
            while (remaining > 0)
            {
                var free = Calendar.Free(workspace, earliest, deadline, temporaryEvents);
                var window = free.FirstOrDefault(w => task.Splittable
                    ? w.Minutes >= Math.Min(remaining, task.MinimumBlockMinutes) : w.Minutes >= remaining);
                if (window is null) break;
                var minutes = task.Splittable ? Math.Min(remaining, (int)window.Minutes) : remaining;
                // Avoid producing an undersized last block when a balanced split is possible.
                if (task.Splittable && remaining > minutes && remaining - minutes < task.MinimumBlockMinutes)
                    minutes -= task.MinimumBlockMinutes - (remaining - minutes);
                if (minutes < Math.Min(remaining, task.MinimumBlockMinutes)) break;
                var block = new CalendarEvent(Guid.NewGuid(), task.Title, window.Start,
                    window.Start.AddMinutes(minutes), EventKind.Work, task.Id, Discipline: task.Discipline);
                candidates.Add(block);
                temporaryEvents.Add(block);
                remaining -= minutes;
            }
            blocks.AddRange(candidates);
            events.AddRange(candidates);
            if (remaining > 0) unscheduled.Add(new(task.Id, remaining, "Недостаточно подходящих свободных интервалов."));
            else processed.Add(task.Id);
        }
        var preview = workspace with { Events = events };
        return new(blocks.ToArray(), unscheduled.ToArray(), Calendar.Conflicts(preview, from, to));
    }
}
