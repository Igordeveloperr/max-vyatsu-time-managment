using Vyatgu.Time.Core;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public sealed class PersistenceTests : IAsyncLifetime
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"vyatgu-tests-{Guid.NewGuid():N}.db");
    private SqliteWorkspaceStore store = null!;
    private WorkspaceService service = null!;
    public async Task InitializeAsync()
    {
        store = new($"Data Source={path};Pooling=False");
        await store.InitializeAsync();
        service = new(store, TimeProvider.System);
    }
    public Task DisposeAsync()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task PreviewDoesNotMutateAndConfirmationIsIdempotent()
    {
        var preview = await service.PreviewAsync(42, new("task.upsert", Task: CoreTests.TaskItem()), default);
        Assert.Empty((await service.GetAsync(42, default)).Tasks);
        var first = await service.ConfirmAsync(42, preview.Proposal.Id, default);
        var second = await service.ConfirmAsync(42, preview.Proposal.Id, default);
        Assert.Single(first.Tasks);
        Assert.Equal(first.Revision, second.Revision);
    }

    [Fact]
    public async Task ConcurrentPreviewBecomesStaleAfterAnotherConfirmation()
    {
        var first = await service.PreviewAsync(42, new("task.upsert", Task: CoreTests.TaskItem()), default);
        var second = await service.PreviewAsync(42, new("task.upsert", Task: CoreTests.TaskItem()), default);
        await service.ConfirmAsync(42, first.Proposal.Id, default);
        var error = await Assert.ThrowsAsync<DomainException>(() => service.ConfirmAsync(42, second.Proposal.Id, default));
        Assert.Equal("stale_proposal", error.Code);
        Assert.Single((await service.GetAsync(42, default)).Tasks);
    }

    [Fact]
    public async Task AnotherUserCannotConfirmProposal()
    {
        var preview = await service.PreviewAsync(42, new("task.upsert", Task: CoreTests.TaskItem()), default);
        var error = await Assert.ThrowsAsync<DomainException>(() => service.ConfirmAsync(43, preview.Proposal.Id, default));
        Assert.Equal("not_found", error.Code);
    }

    [Fact]
    public async Task ExpiredProposalIsRejected()
    {
        var preview = await service.PreviewAsync(42, new("task.upsert", Task: CoreTests.TaskItem()), default);
        await Assert.ThrowsAsync<DomainException>(() => store.ConfirmAsync(42, preview.Proposal.Id,
            preview.Proposal.ExpiresAt.AddSeconds(1), default));
    }

    [Fact]
    public async Task RejectedProposalCannotBeConfirmed()
    {
        var preview = await service.PreviewAsync(42, new("task.upsert", Task: CoreTests.TaskItem()), default);
        await service.RejectAsync(42, preview.Proposal.Id, default);
        await Assert.ThrowsAsync<DomainException>(() => service.ConfirmAsync(42, preview.Proposal.Id, default));
    }

    [Fact]
    public async Task ScheduleRefreshPreservesPersonalEventsAndStableLessonIdentity()
    {
        var personal = CoreTests.Event(0, 1);
        var preview = await service.PreviewAsync(42, new("event.upsert", Event: personal), default);
        await service.ConfirmAsync(42, preview.Proposal.Id, default);
        var lesson = CoreTests.Event(2, 3, EventKind.Lesson) with { SourceId = "lesson-1" };
        await store.SaveScheduleAsync(42, [lesson], "demo", CoreTests.Start, CoreTests.Start.AddDays(1), CoreTests.Start, default);
        await store.SaveScheduleAsync(42, [lesson with { Id = Guid.NewGuid() }], "demo", CoreTests.Start, CoreTests.Start.AddDays(1), CoreTests.Start, default);
        var state = await service.GetAsync(42, default);
        Assert.Equal(2, state.Events.Count);
        Assert.Contains(state.Events, e => e.Id == lesson.Id);
        Assert.Contains(state.Events, e => e.Id == personal.Id);
    }

    [Fact]
    public async Task ConfirmedPlanIsExactlyThePreviewedPlan()
    {
        var settings = await service.PreviewAsync(42, new("preferences.set", Preferences: CoreTests.Workspace().Preferences), default);
        await service.ConfirmAsync(42, settings.Proposal.Id, default);
        var task = await service.PreviewAsync(42, new("task.upsert", Task: CoreTests.TaskItem()), default);
        await service.ConfirmAsync(42, task.Proposal.Id, default);
        var plan = await service.PreviewAsync(42, new("plan.build", From: CoreTests.Start, To: CoreTests.Start.AddHours(9)), default);
        var result = await service.ConfirmAsync(42, plan.Proposal.Id, default);
        Assert.Equal(plan.Result.Events, result.Events);
    }

    [Fact]
    public async Task ScheduleChangeInvalidatesPersonalPlanPreview()
    {
        var preview = await service.PreviewAsync(42, new("task.upsert", Task: CoreTests.TaskItem()), default);
        await store.SaveScheduleAsync(42, [], "demo", CoreTests.Start, CoreTests.Start.AddDays(1), CoreTests.Start, default);
        await Assert.ThrowsAsync<DomainException>(() => service.ConfirmAsync(42, preview.Proposal.Id, default));
    }

    [Fact]
    public async Task InvalidSnapshotDoesNotDestroyPreviousSchedule()
    {
        var lesson = CoreTests.Event(2, 3, EventKind.Lesson) with { SourceId = "lesson-1" };
        await store.SaveScheduleAsync(42, [lesson], "demo", CoreTests.Start, CoreTests.Start.AddDays(1), CoreTests.Start, default);
        await Assert.ThrowsAsync<DomainException>(() => store.SaveScheduleAsync(42,
            [lesson with { End = lesson.Start }], "demo", CoreTests.Start, CoreTests.Start.AddDays(1), CoreTests.Start, default));
        Assert.Single((await store.GetAsync(42, default)).Events);
    }

    [Fact]
    public async Task ChangedScheduleQueuesNoticeAtomicallyButUnchangedDoesNot()
    {
        var preview = await service.PreviewAsync(42, new("preferences.set",
            Preferences: CoreTests.Workspace().Preferences with { NotificationsEnabled = true }), default);
        await service.ConfirmAsync(42, preview.Proposal.Id, default);
        var lesson = CoreTests.Event(2, 3, EventKind.Lesson) with { SourceId = "lesson-1" };
        await store.SaveScheduleAsync(42, [lesson], "demo", CoreTests.Start, CoreTests.Start.AddDays(1), CoreTests.Start, default);
        await store.SaveScheduleAsync(42, [lesson with { Id = Guid.NewGuid() }], "demo", CoreTests.Start, CoreTests.Start.AddDays(1), CoreTests.Start, default);
        Assert.Single(await store.PendingNoticesAsync(default));
    }

    [Fact]
    public async Task UnknownDurationGetsCoreEstimateBeforeConfirmation()
    {
        var preview = await service.PreviewAsync(42, new("task.upsert", Task: CoreTests.TaskItem(0)), default);
        Assert.Equal(60, preview.Proposal.Request.Task!.EstimateMinutes);
        Assert.Empty((await service.GetAsync(42, default)).Tasks);
    }
}
