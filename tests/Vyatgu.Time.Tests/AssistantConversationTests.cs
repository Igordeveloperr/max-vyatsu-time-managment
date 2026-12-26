using System.Net;
using System.Text.Json;
using Vyatgu.Time.Core;
using Vyatgu.Time.Infrastructure;
using Xunit;

namespace Vyatgu.Time.Tests;

public class AssistantConversationTests : IAsyncLifetime
{
    private readonly string database = Path.Combine(Path.GetTempPath(), $"vyatgu-dialog-{Guid.NewGuid():N}.db");
    private SqliteWorkspaceStore store = null!;
    private WorkspaceService service = null!;
    private AiRequestGate gate = null!;
    private HttpClient http = null!;
    private readonly Handler handler = new();
    private ConversationCoordinator conversations = null!;
    private Assistant assistant = null!;
    private AiOptions options = null!;
    private sealed class Handler : HttpMessageHandler
    {
        public int Calls;
        public List<string> Bodies { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Bodies.Add(await request.Content!.ReadAsStringAsync(ct));
            return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[] { new { message = new { content = "{\"text\":\"До какого срока?\",\"change\":null,\"query\":null}" } } },
                usage = new { total_tokens = 50 }
            })) };
        }
    }

    public async Task InitializeAsync()
    {
        store = new($"Data Source={database};Pooling=False", TimeProvider.System); await store.InitializeAsync();
        service = new(store, TimeProvider.System);
        options = new() { Endpoint = "https://example.test/chat", Model = "synthetic-model", ApiKey = "synthetic-token" };
        gate = new(store, options, TimeProvider.System); http = new(handler);
        conversations = new(store, TimeProvider.System);
        assistant = new(http, options, service, TimeProvider.System, store, gate, conversations);
    }
    public Task DisposeAsync()
    {
        gate.Dispose(); http.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(database + suffix);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task HelpAndPresenceChecksWorkWithoutModelEvenDuringSetup()
    {
        await assistant.ReplyAsync(42, "/setup", default);
        var help = await assistant.ReplyAsync(42, "что ты можешь", default);
        var ping = await assistant.ReplyAsync(42, "алеее", default);
        Assert.Contains("ВятГУ Time", help.Text);
        Assert.Contains("Я на связи", ping.Text);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CampusResourcesUseTheSameClassAndNoModel()
    {
        var day = new DateOnly(2026, 12, 28);
        var lesson = CampusTimetable.Day(day).First();
        foreach (var room in CampusTimetable.Rooms)
            Assert.Contains(Enumerable.Range(0, 7).SelectMany(n => CampusTimetable.Day(day.AddDays(n))), c => c.Room == room);
        Assert.All(CampusTimetable.Day(day).GroupBy(c => (c.Start, c.Room)), group => Assert.Single(group));
        Assert.All(CampusTimetable.Day(day).GroupBy(c => (c.Start, c.Teacher)), group => Assert.Single(group));
        foreach (var name in new[] { lesson.Room, lesson.Teacher, lesson.Group })
        {
            var agenda = CampusTimetable.Describe(day, name);
            Assert.Contains(lesson.Subject, agenda);
            Assert.Contains(lesson.Room, agenda);
        }
        var reply = await assistant.ReplyAsync(42, "занята ли аудитория 202 завтра в 11?", default);
        Assert.Contains("202", reply.Text);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task CorrectingProposalInvalidatesTheEarlierButton()
    {
        var initial = await assistant.ReplyAsync(42, "докинь задачу сдать отчёт завтра на час", default);
        var edited = await assistant.ReplyAsync(42, "лучше на 30 минут", default);
        Assert.Equal(30, edited.Preview!.Proposal.Request.Task!.EstimateMinutes);
        await Assert.ThrowsAsync<DomainException>(() => service.ConfirmAsync(42, initial.Preview!.Proposal.Id, default));
        await assistant.ReplyAsync(42, "да", default);
        Assert.Equal(30, Assert.Single((await service.GetAsync(42, default)).Tasks).EstimateMinutes);
    }

    [Fact]
    public async Task NaturalTaskCanBeRefinedAndConfirmedWithoutProvider()
    {
        var first = await assistant.ReplyAsync(42, "докинь задачу сдать лабу завтра", default);
        Assert.Equal("сдать лабу", first.Preview!.Proposal.Request.Task!.Title);
        var refined = await assistant.ReplyAsync(42, "лучше на 45 минут", default);
        Assert.Equal(45, refined.Preview!.Proposal.Request.Task!.EstimateMinutes);
        await assistant.ReplyAsync(42, "да", default);
        var task = Assert.Single((await service.GetAsync(42, default)).Tasks);
        Assert.NotNull(task.Deadline);
        Assert.Equal(45, task.EstimateMinutes);
        await assistant.ReplyAsync(42, "закрой задачу сдать лабу", default);
        await assistant.ReplyAsync(42, "да", default);
        var next = await assistant.ReplyAsync(42, "добавь задачу сделать лабу", default);
        Assert.Equal(45, next.Preview!.Proposal.Request.Task!.EstimateMinutes);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task AutomaticScheduleRefreshPreservesPendingProposal()
    {
        Assert.NotEmpty((await service.GetAsync(42, default)).Events);
        await assistant.ReplyAsync(42, "докинь задачу", default);
        await assistant.ReplyAsync(42, "купить тетрадь", default);
        await service.GetAsync(42, default);
        await assistant.ReplyAsync(42, "да", default);
        Assert.Single((await service.GetAsync(42, default)).Tasks);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task SetupUsesNoAiAndRequiresConfirmation()
    {
        await assistant.ReplyAsync(42, "/setup", default);
        await assistant.ReplyAsync(42, "оба", default);
        var preview = await assistant.ReplyAsync(42, "16:00-21:00", default);
        Assert.NotNull(preview.Preview);
        Assert.Empty((await service.GetAsync(42, default)).Preferences.Roles);
        await assistant.ReplyAsync(42, "да", default);
        var state = await service.GetAsync(42, default);
        Assert.Equal(2, state.Preferences.Roles.Length);
        Assert.Equal(5, state.Preferences.Availability.Length);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task TaskCanBeRejectedWithoutAi()
    {
        var reply = await assistant.ReplyAsync(42, "/task Лабораторная|90|lab", default);
        Assert.NotNull(reply.Preview);
        await assistant.ReplyAsync(42, "нет", default);
        Assert.Empty((await service.GetAsync(42, default)).Tasks);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ReadingTasksDoesNotLosePendingConfirmation()
    {
        await assistant.ReplyAsync(42, "/task Лабораторная|90|lab", default);
        await assistant.ReplyAsync(42, "/tasks", default);
        await assistant.ReplyAsync(42, "да", default);
        Assert.Single((await service.GetAsync(42, default)).Tasks);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ExplicitConfirmationCannotUseAnotherUsersProposal()
    {
        var reply = await assistant.ReplyAsync(42, "/task Лабораторная|90|lab", default);
        await Assert.ThrowsAsync<DomainException>(() => assistant.ReplyAsync(43, $"/confirm {reply.Preview!.Proposal.Id}", default));
        Assert.Empty((await service.GetAsync(42, default)).Tasks);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ClarificationIncludesEarlierUserRequestAndAssistantQuestion()
    {
        await assistant.ReplyAsync(42, "Подготовка к семинару", default);
        await assistant.ReplyAsync(42, "До пятницы", default);
        using var second = JsonDocument.Parse(handler.Bodies[1]);
        var messages = second.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Contains(messages, m => m.GetProperty("content").GetString() == "Подготовка к семинару");
        Assert.Contains(messages, m => m.GetProperty("content").GetString() == "До какого срока?");
        Assert.Equal(2, handler.Calls);
        Assert.DoesNotContain("synthetic-token", handler.Bodies[1]);
        Assert.Equal(600, second.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public async Task RepeatedTextIsCachedForSameUserAndRevision()
    {
        var first = await assistant.ReplyAsync(42, "Подготовка к семинару", default);
        var second = await assistant.ReplyAsync(42, "Подготовка к семинару", default);
        Assert.Equal(first.Text, second.Text);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ConversationIsRestoredAndDoesNotLeakBetweenUsers()
    {
        await assistant.ReplyAsync(42, "private conversation of user 42", default);
        var restored = new Assistant(http, options, service, TimeProvider.System, store, gate, new(store, TimeProvider.System));
        await restored.ReplyAsync(42, "продолжим", default);
        Assert.Contains("private conversation of user 42", handler.Bodies[1]);
        await restored.ReplyAsync(43, "другая задача", default);
        Assert.DoesNotContain("private conversation of user 42", handler.Bodies[2]);
    }

    [Fact]
    public async Task LocalCommandsAndGreetingsNeverCallProvider()
    {
        foreach (var command in new[] { "/help", "/tasks", "/today", "/week", "/free", "/settings", "/statistics", "/ai", "/unknown", "привет" })
            await assistant.ReplyAsync(42, command, default);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task EditInvalidatesOldProposalButDoesNotCallAiUntilUserSuppliesChanges()
    {
        var task = await assistant.ReplyAsync(42, "/task Лабораторная|90|lab", default);
        var id = task.Preview!.Proposal.Id;
        await assistant.ReplyAsync(42, $"/edit {id}", default);
        Assert.Equal("rejected", (await store.GetProposalAsync(42, id, default))!.Status);
        Assert.NotNull((await conversations.GetAsync(42, default)).DraftChange);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ResetClearsOnlyConversation()
    {
        await assistant.ReplyAsync(42, "/task Лабораторная|90|lab", default);
        await assistant.ReplyAsync(42, "да", default);
        await assistant.ReplyAsync(42, "/reset", default);
        Assert.Single((await service.GetAsync(42, default)).Tasks);
        Assert.Empty((await conversations.GetAsync(42, default)).History);
    }

    [Fact]
    public async Task PlanAndDemoScheduleUseCoreWithoutProvider()
    {
        await assistant.ReplyAsync(42, "/setup", default);
        await assistant.ReplyAsync(42, "студент", default);
        await assistant.ReplyAsync(42, "08:00-23:00", default);
        await assistant.ReplyAsync(42, "да", default);
        await service.GetAsync(42, default);
        await assistant.ReplyAsync(42, "/task Подготовка|90|prep", default);
        await assistant.ReplyAsync(42, "да", default);
        var plan = await assistant.ReplyAsync(42, "/plan week", default);
        Assert.NotNull(plan.Preview?.Plan);
        Assert.NotEmpty(plan.Preview!.Plan!.Blocks);
        await assistant.ReplyAsync(42, "да", default);
        Assert.Contains((await service.GetAsync(42, default)).Events, e => e.Kind == EventKind.Work);
        Assert.Equal(0, handler.Calls);
    }
}
