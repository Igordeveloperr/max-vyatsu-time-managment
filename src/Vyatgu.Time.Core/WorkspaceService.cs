namespace Vyatgu.Time.Core;

public sealed class WorkspaceService(IWorkspaceStore store, TimeProvider clock)
{
    public Task<Workspace> GetAsync(long userId, CancellationToken ct) => store.GetAsync(userId, ct);

    public async Task<Preview> PreviewAsync(long userId, ChangeRequest request, CancellationToken ct)
    {
        var original = await store.GetAsync(userId, ct);
        if (request.Action == "task.upsert" && request.Task is { EstimateMinutes: 0 } unknown)
        {
            var estimate = Planner.Estimate(original, unknown.Category, unknown.Discipline);
            request = request with { Task = unknown with { EstimateMinutes = estimate.Minutes,
                MinimumBlockMinutes = Math.Min(unknown.MinimumBlockMinutes > 0 ? unknown.MinimumBlockMinutes : 30, estimate.Minutes) } };
        }
        var prepared = WorkspaceEditor.Prepare(request);
        PlanResult? plan = null;
        Workspace result;
        if (prepared.Action == "plan.build")
        {
            if (prepared.From is not { } start || prepared.To is not { } end)
                throw new DomainException("validation", "Нужен период планирования.");
            plan = Planner.Build(original, start, end, prepared.TaskIds);
            result = original with { Events = [.. original.Events, .. plan.Blocks] };
        }
        else result = WorkspaceEditor.Apply(original, prepared);
        var now = clock.GetUtcNow();
        var proposal = new Proposal(Guid.NewGuid(), userId, original.Revision, prepared,
            Describe(prepared), now.AddMinutes(30), result);
        await store.SaveProposalAsync(proposal, ct);
        var from = prepared.From ?? prepared.Event?.Start ?? now;
        var to = prepared.To ?? from.AddDays(7);
        return new(proposal, result, Calendar.Conflicts(result, from, to), plan);
    }

    public Task<Workspace> ConfirmAsync(long userId, Guid id, CancellationToken ct) =>
        store.ConfirmAsync(userId, id, clock.GetUtcNow(), ct);

    public Task RejectAsync(long userId, Guid id, CancellationToken ct) => store.RejectAsync(userId, id, ct);

    private static string Describe(ChangeRequest request) => request.Action switch
    {
        "task.upsert" => $"Сохранить задачу «{request.Task!.Title}»: {request.Task.EstimateMinutes} мин., статус {request.Task.State}.",
        "task.delete" => "Удалить задачу, её блоки работы и связанные заметки.",
        "event.upsert" => $"Сохранить событие «{request.Event!.Title}»: {request.Event.Start:O} — {request.Event.End:O}.",
        "event.delete" => "Удалить событие и связанные заметки.",
        "note.upsert" => "Сохранить заметку.", "note.delete" => "Удалить заметку.",
        "preferences.set" => "Сохранить настройки доступности, ролей и уведомлений.",
        "plan.build" => $"Добавить блоки работы на период {request.From:O} — {request.To:O}; существующие блоки сохранятся.",
        _ => request.Action
    };
}
