namespace Vyatgu.Time.Core;

public static class WorkspaceEditor
{
    public static ChangeRequest Prepare(ChangeRequest request) => request.Action switch
    {
        "task.upsert" when request.Task is { } task => request with
        { Task = task with { Id = task.Id == Guid.Empty ? Guid.NewGuid() : task.Id } },
        "event.upsert" when request.Event is { } item => request with
        { Event = item with { Id = item.Id == Guid.Empty ? Guid.NewGuid() : item.Id } },
        "note.upsert" when request.Note is { } note => request with
        { Note = note with { Id = note.Id == Guid.Empty ? Guid.NewGuid() : note.Id } },
        _ => request
    };

    public static Workspace Apply(Workspace original, ChangeRequest request)
    {
        var state = original with
        {
            Tasks = [.. original.Tasks], Events = [.. original.Events], Notes = [.. original.Notes],
            Decisions = [.. original.Decisions]
        };
        switch (request.Action)
        {
            case "feed.set":
            case "feed.test":
            case "feed.receive":
                state = Subscriptions.Apply(state, request);
                break;
            case "task.upsert":
                var task = request.Task ?? throw Invalid();
                ValidateTask(state, task);
                var isNew = state.Tasks.All(t => t.Id != task.Id);
                if (request.WholeSeries && !isNew)
                {
                    var originalTask = state.Tasks.First(t => t.Id == task.Id);
                    var rootId = originalTask.SeriesId ?? originalTask.Id;
                    // Update future siblings without resetting completion state, deadlines or identities.
                    foreach (var sibling in state.Tasks.Where(t => (t.Id == rootId || t.SeriesId == rootId) &&
                        t.Id != task.Id && t.Deadline >= originalTask.Deadline &&
                        t.State is TaskState.Todo or TaskState.InProgress).ToArray())
                        Upsert(state.Tasks, sibling with { Title = task.Title, Category = task.Category,
                            Discipline = task.Discipline, EstimateMinutes = task.EstimateMinutes,
                            Priority = task.Priority, Splittable = task.Splittable,
                            MinimumBlockMinutes = task.MinimumBlockMinutes }, t => t.Id);
                }
                Upsert(state.Tasks, task, t => t.Id);
                if (isNew && task.Repeat is { } repetition && task.Deadline is { } firstDeadline)
                {
                    var zone = Calendar.Zone(state.Preferences.TimeZoneId);
                    var localDeadline = TimeZoneInfo.ConvertTime(firstDeadline, zone);
                    var anchor = DateOnly.FromDateTime(localDeadline.DateTime);
                    for (var day = anchor.AddDays(1); day <= repetition.Until; day = day.AddDays(1))
                        if (Calendar.Occurs(day, anchor, repetition))
                            state.Tasks.Add(task with { Id = Guid.NewGuid(), SeriesId = task.Id,
                                Repeat = null, Deadline = Calendar.At(day, TimeOnly.FromDateTime(localDeadline.DateTime), zone) });
                }
                break;
            case "task.delete":
                var taskId = request.TargetId ?? throw Invalid();
                var deletedTask = state.Tasks.Find(t => t.Id == taskId) ?? throw Missing();
                var seriesRoot = deletedTask.SeriesId ?? deletedTask.Id;
                var deletedIds = state.Tasks.Where(t => t.Id == taskId || request.WholeSeries &&
                    (t.Id == seriesRoot || t.SeriesId == seriesRoot) && t.Deadline >= deletedTask.Deadline &&
                    t.State is TaskState.Todo or TaskState.InProgress).Select(t => t.Id).ToHashSet();
                if (state.Tasks.Any(t => !deletedIds.Contains(t.Id) && t.DependsOn.Any(deletedIds.Contains)))
                    throw new DomainException("dependency", "Сначала удалите зависимость других задач.");
                state.Tasks.RemoveAll(t => deletedIds.Contains(t.Id));
                state.Events.RemoveAll(e => e.TaskId is { } id && deletedIds.Contains(id));
                state.Notes.RemoveAll(n => n.TaskId is { } id && deletedIds.Contains(id));
                break;
            case "event.upsert":
                var item = request.Event ?? throw Invalid();
                if (item.Kind == EventKind.Lesson || item.SourceId is not null ||
                    state.Events.Any(e => e.Id == item.Id && e.Kind == EventKind.Lesson))
                    throw new DomainException("readonly_lesson", "Официальные занятия изменяются только синхронизацией.");
                ValidateEvent(state, item);
                Upsert(state.Events, item, e => e.Id);
                break;
            case "event.delete":
                var eventId = request.TargetId ?? throw Invalid();
                if (state.Events.Any(e => e.Id == eventId && e.Kind == EventKind.Lesson))
                    throw new DomainException("readonly_lesson", "Официальное занятие нельзя удалить из источника.");
                if (state.Events.RemoveAll(e => e.Id == eventId) == 0) throw Missing();
                state.Notes.RemoveAll(n => n.EventId == eventId);
                break;
            case "event.occurrence":
                var series = state.Events.Find(e => e.Id == request.TargetId) ?? throw Missing();
                if (series.Repeat is null || series.Kind == EventKind.Lesson || request.OccurrenceDate is not { } occurrence)
                    throw Invalid();
                var localAnchor = TimeZoneInfo.ConvertTime(series.Start, Calendar.Zone(state.Preferences.TimeZoneId));
                if (!Calendar.Occurs(occurrence, DateOnly.FromDateTime(localAnchor.DateTime), series.Repeat)) throw Invalid();
                Upsert(state.Events, series with { Repeat = series.Repeat with
                { Exceptions = [.. series.Repeat.Exceptions, occurrence] } }, e => e.Id);
                if (request.Event is { } replacement)
                {
                    replacement = replacement with { Id = Guid.NewGuid(), Repeat = null, SourceId = null };
                    if (replacement.Kind == EventKind.Lesson) throw Invalid();
                    ValidateEvent(state, replacement);
                    state.Events.Add(replacement);
                }
                break;
            case "note.upsert":
                var note = request.Note ?? throw Invalid();
                Text(note.Text, 10000);
                if (note.TaskId is { } tid && state.Tasks.All(t => t.Id != tid) ||
                    note.EventId is { } eid && state.Events.All(e => e.Id != eid)) throw Missing();
                Upsert(state.Notes, note, n => n.Id);
                break;
            case "note.delete":
                if (state.Notes.RemoveAll(n => n.Id == request.TargetId) == 0) throw Missing();
                break;
            case "preferences.set":
                var preferences = request.Preferences ?? throw Invalid();
                ValidatePreferences(preferences);
                state = state with { Preferences = preferences };
                break;
            case "plan.build":
                var from = request.From ?? throw Invalid();
                var to = request.To ?? throw Invalid();
                state.Events.AddRange(Planner.Build(state, from, to, request.TaskIds).Blocks);
                break;
            default: throw new DomainException("action", "Неизвестное действие.");
        }
        if (state.Tasks.Count > 2000 || state.Events.Count > 10000 || state.Notes.Count > 2000)
            throw new DomainException("workspace_limit", "Достигнут лимит объектов рабочего пространства.");
        return state;
    }

    public static void ValidateEvent(Workspace state, CalendarEvent item)
    {
        Text(item.Title, 300);
        if (item.Id == Guid.Empty || !Enum.IsDefined(item.Kind) || item.End <= item.Start ||
            item.End - item.Start > TimeSpan.FromDays(7)) throw Invalid();
        if (item.TaskId is { } taskId && state.Tasks.All(t => t.Id != taskId)) throw Missing();
        if (item.Kind == EventKind.Work && item.TaskId is null) throw Invalid();
        var local = TimeZoneInfo.ConvertTime(item.Start, Calendar.Zone(state.Preferences.TimeZoneId));
        Calendar.ValidateRepeat(item.Repeat, DateOnly.FromDateTime(local.DateTime));
    }

    private static void ValidateTask(Workspace state, StudyTask task)
    {
        Text(task.Title, 300); Text(task.Category, 100);
        if (task.Id == Guid.Empty || task.EstimateMinutes is < 1 or > 43200 || task.Priority is < 0 or > 5 ||
            task.MinimumBlockMinutes < 1 || task.MinimumBlockMinutes > task.EstimateMinutes ||
            !Enum.IsDefined(task.State) || task.DependsOn is null || task.DependsOn.Contains(task.Id)) throw Invalid();
        if (task.DependsOn.Any(id => state.Tasks.All(t => t.Id != id))) throw Missing();
        var graph = state.Tasks.Where(t => t.Id != task.Id).Append(task).ToDictionary(t => t.Id);
        var visiting = new HashSet<Guid>();
        var visited = new HashSet<Guid>();
        bool Cyclic(Guid id)
        {
            if (visiting.Contains(id)) return true;
            if (!visited.Add(id)) return false;
            visiting.Add(id);
            if (graph[id].DependsOn.Any(Cyclic)) return true;
            visiting.Remove(id);
            return false;
        }
        if (Cyclic(task.Id)) throw new DomainException("dependency_cycle", "Циклическая зависимость задач.");
        if (task.Repeat is not null)
        {
            if (task.Deadline is null) throw new DomainException("repeat_deadline", "Для повторяющейся задачи нужен первый срок.");
            Calendar.ValidateRepeat(task.Repeat, DateOnly.FromDateTime(
                TimeZoneInfo.ConvertTime(task.Deadline.Value, Calendar.Zone(state.Preferences.TimeZoneId)).DateTime));
        }
    }

    public static void ValidatePreferences(Preferences value)
    {
        Calendar.Zone(value.TimeZoneId);
        if (value.Roles is null || value.Availability is null || value.Roles.Any(r => !Enum.IsDefined(r)) ||
            value.BreakMinutes is < 0 or > 180 || value.ReminderMinutes is < 0 or > 10080 ||
            value.Availability.Length > 28 || value.Availability.Any(w => !Enum.IsDefined(w.Day) || w.End <= w.Start))
            throw Invalid();
    }

    private static void Upsert<T>(List<T> list, T value, Func<T, Guid> id)
    {
        var index = list.FindIndex(item => id(item) == id(value));
        if (index < 0) list.Add(value); else list[index] = value;
    }
    private static void Text(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum) throw Invalid();
    }
    private static DomainException Invalid() => new("validation", "Недопустимые или неполные параметры изменения.");
    private static DomainException Missing() => new("not_found", "Связанный объект не найден.");
}
