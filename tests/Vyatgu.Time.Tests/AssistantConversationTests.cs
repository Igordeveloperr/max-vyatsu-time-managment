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
    public async Task MaxFeedButtonsDeliverOwnerScopedPreviewAndNeverCreateTasksOnClick()
    {
        var menu = new BotMenu(store, TimeProvider.System);
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var access = new BrowserAccess(cache);
        async Task<MenuPage> Click(MenuPage page, string label, long owner = 42)
        {
            var button = page.Rows.SelectMany(row => row).Single(b => b.Text == label);
            Assert.StartsWith("nav:", button.Payload);
            return await menu.OpenAsync(owner, button.Payload[4..], assistant, access, default);
        }
        var feed = await menu.OpenAsync(42, "feed", assistant, access, default);
        var sources = await Click(feed, "Подписки");
        var connect = await Click(await Click(sources, "+ Outlook"), "Сразу");
        Assert.Contains("Outlook", connect.Text);
        await assistant.ReplyAsync(42, "да", default);
        var active = await Click(await Click(feed, "Подписки"), "✓ Outlook");
        await Click(active, "Тест в MAX");
        await assistant.ReplyAsync(42, "да", default);
        var entry = Assert.Single(await store.InboxAsync(42, default));
        var notification = FeedCards.Notification([entry.Item]);
        Assert.Contains("не найдено", (await Click(notification, "Подробнее", 43)).Text);
        Assert.Contains("не найдено", (await Click(notification, "В задачу", 43)).Text);
        var detail = await Click(notification, "Подробнее");
        Assert.Contains(entry.Item.Body, detail.Text);
        var task = await Click(detail, "В задачу");
        Assert.Contains(entry.Item.TaskTitle, task.Text);
        Assert.Empty((await service.GetAsync(42, default)).Tasks);
        await assistant.ReplyAsync(42, "да", default);
        Assert.Single((await service.GetAsync(42, default)).Tasks);
        Assert.Contains("уже есть", (await Click(notification, "В задачу")).Text);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task AssistantCanManageSourcesAndMakeTaskFromLatestLetter()
    {
        var rule = await assistant.ReplyAsync(42, "Присылай выжимку из Outlook каждый день в 18:30, только важное", default);
        Assert.Equal("feed.set", rule.Preview!.Proposal.Request.Action);
        Assert.True(rule.Preview.Proposal.Request.Feed!.ImportantOnly);
        Assert.Equal(new TimeOnly(18, 30), rule.Preview.Proposal.Request.Feed.DigestAt);
        await assistant.ReplyAsync(42, "Да", default);
        var test = await assistant.ReplyAsync(42, "Отправь тестовую выжимку из почты", default);
        Assert.Equal("feed.test", test.Preview!.Proposal.Request.Action);
        Assert.Empty(await store.InboxAsync(42, default));
        await assistant.ReplyAsync(42, "да", default);
        var item = Assert.Single(await store.InboxAsync(42, default)).Item;
        var task = await assistant.ReplyAsync(42, "Сделай задачу из последнего письма", default);
        Assert.Equal(item.Deadline, task.Preview!.Proposal.Request.Task!.Deadline);
        Assert.Equal(item.TaskTitle, task.Preview.Proposal.Request.Task.Title);
        Assert.Empty((await service.GetAsync(42, default)).Tasks);
        await assistant.ReplyAsync(42, "да", default);
        Assert.Single((await service.GetAsync(42, default)).Tasks);
        var channel = await assistant.ReplyAsync(42, "Добавь канал ФАВТ, только важное", default);
        Assert.Equal("favt", channel.Preview!.Proposal.Request.Feed!.Source);
        await assistant.ReplyAsync(42, "да", default);
        Assert.Equal(2, (await service.GetAsync(42, default)).Subscriptions.Length);
        var unsubscribe = await assistant.ReplyAsync(42, "Отпишись от канала ФАВТ", default);
        Assert.Equal(DeliveryMode.Off, unsubscribe.Preview!.Proposal.Request.Feed!.Mode);
        await assistant.ReplyAsync(42, "нет", default);
        Assert.Equal(2, (await service.GetAsync(42, default)).Subscriptions.Length);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task ShortRequestFitsGigaChatEvenAfterResetWithPopulatedCalendar()
    {
        options.Provider = AiProvider.GigaChat;
        for (int i = 0; i < 8; i++)
        {
            var task = await assistant.ReplyAsync(42, $"/task Семинар {i} {new string('я', 160)}|30|учёба", default);
            await service.ConfirmAsync(42, task.Preview!.Proposal.Id, default);
        }
        await assistant.ReplyAsync(42, "/reset", default);
        await assistant.ReplyAsync(42, "/start", default);
        const string question = "Как мне лучше готовиться к семинару?";
        var answer = await assistant.ReplyAsync(42, question, default);
        Assert.Equal("До какого срока?", answer.Text);
        var body = Assert.Single(handler.Bodies);
        Assert.True(body.Length <= options.MaxInputCharacters);
        using var request = JsonDocument.Parse(body);
        var messages = request.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        using var context = JsonDocument.Parse(messages[^1].GetProperty("content").GetString()!);
        Assert.Equal(question, context.RootElement.GetProperty("message").GetString());
        Assert.True(context.RootElement.GetProperty("tasks").GetArrayLength() > 0);
    }

    [Fact]
    public async Task SmallestSupportedBudgetKeepsCurrentMessageAndDoesNotSplitHistory()
    {
        options.Provider = AiProvider.GigaChat;
        options.MaxInputCharacters = 4000;
        var turns = Enumerable.Range(0, 3).SelectMany(i => new[]
        {
            new ChatTurn("user", new string('ю', 1100)),
            new ChatTurn("assistant", new string('а', 1100))
        }).ToList();
        await conversations.SaveAsync(42, new(turns), default);
        const string question = "Что посоветуешь для подготовки к экзамену?";
        var result = await assistant.ReplyAsync(42, question, default);
        Assert.Equal("До какого срока?", result.Text);
        string body = Assert.Single(handler.Bodies);
        Assert.True(body.Length <= options.MaxInputCharacters);
        using var json = JsonDocument.Parse(body);
        var messages = json.RootElement.GetProperty("messages").EnumerateArray().ToArray();
        Assert.True(messages.Length is 2 or 4);
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        if (messages.Length == 4)
        {
            Assert.Equal("user", messages[1].GetProperty("role").GetString());
            Assert.Equal("assistant", messages[2].GetProperty("role").GetString());
        }
        Assert.Equal("user", messages[^1].GetProperty("role").GetString());
        using var context = JsonDocument.Parse(messages[^1].GetProperty("content").GetString()!);
        Assert.Equal(question, context.RootElement.GetProperty("message").GetString());
        var oversize = await assistant.ReplyAsync(42, new string('я', 4500), default);
        Assert.DoesNotContain("/reset", oversize.Text);
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task SpokenLessonQuestionUsesLocalLessonsEvenWithPendingTask()
    {
        options.Provider = AiProvider.GigaChat;
        await assistant.ReplyAsync(42, "/reset", default);
        await assistant.ReplyAsync(42, "/start", default);
        var pending = await assistant.ReplyAsync(42, "Добавь задачу купить тетрадь", default);
        var answer = await assistant.ReplyAsync(42, "Сегодня у меня есть вообще занятия, братан?", default);
        Assert.StartsWith("Пары", answer.Text);
        Assert.Null(answer.Preview);
        Assert.Equal(pending.Preview!.Proposal.Id, (await conversations.GetAsync(42, default)).PendingProposalId);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task SpeechPunctuationAndMisheardTimeAreHandledLocally()
    {
        var first = await assistant.ReplyAsync(42, "Когда свободна аудитория 202 завтра в 110?", default);
        Assert.Contains("Не понял время", first.Text);
        var second = await assistant.ReplyAsync(42, "Завтра в 11:00", default);
        Assert.Contains("202", second.Text);
        Assert.Contains("11:00", second.Text);
        var draft = await assistant.ReplyAsync(42, "Добавь задачу сдать лабораторную работу в пятницу на 45 минут.", default);
        Assert.Equal(45, draft.Preview!.Proposal.Request.Task!.EstimateMinutes);
        await assistant.ReplyAsync(42, "Да.", default);
        Assert.Single((await service.GetAsync(42, default)).Tasks);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task PersonalCabinetNeverUsesCampusSearchOrPersistsLoginCodes()
    {
        var menu = new BotMenu(store, TimeProvider.System);
        using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
        var access = new BrowserAccess(cache);
        foreach (var request in new[] { "Я хочу зайти в кабинет.", "открой лк", "Покажи мне личный кабинет",
            "Где мой кабинет?", "Как попасть в кабинет?", "ссылка на веб морду", "зайти в мини-апп", "мне нужно войти в кабинет" })
        {
            var reply = await assistant.ReplyAsync(42, request, default);
            Assert.Equal(AssistantScreen.Web, reply.Screen);
            Assert.Null(reply.Preview);
            var envelope = new MaxReplyEnvelope(reply.Text, Screen: reply.Screen);
            var page = await menu.ReplyPageAsync(42, envelope, access, default);
            var token = page.Text.Split('\n').Single(line => line.Length == 32 && line.All(Uri.IsHexDigit));
            Assert.True(access.TryValidate(token, out var owner));
            Assert.Equal(42, owner);
            Assert.DoesNotContain(token, JsonDefaults.Serialize(envelope));
            Assert.DoesNotContain(token, JsonDefaults.Serialize(await conversations.GetAsync(42, default)));
        }
        Assert.Equal(AssistantScreen.CabinetChoice, (await assistant.ReplyAsync(42, "кабинет", default)).Screen);
        var room = await assistant.ReplyAsync(42, "Хочу зайти в кабинет 202 завтра в 11", default);
        Assert.Null(room.Screen);
        Assert.Contains("202", room.Text);
        var todo = await assistant.ReplyAsync(42, "Добавь задачу зайти в личный кабинет", default);
        Assert.Equal("зайти в личный кабинет", todo.Preview!.Proposal.Request.Task!.Title);
        await assistant.ReplyAsync(42, "открой кабинет", default);
        await assistant.ReplyAsync(42, "да", default);
        Assert.Single((await service.GetAsync(42, default)).Tasks);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("Покажи мне расписание на неделю.", null)]
    [InlineData("Какие у меня пары на следующей неделе?", null)]
    [InlineData("Покажи расписание ИВТ-21 на неделю", "ИВТ-21")]
    [InlineData("Пары Иванова на неделю", "Иванов А. П.")]
    [InlineData("Расписание кабинета 202 на неделю", "202")]
    public async Task WeeklyCardsHaveIndependentDaysAndReturnToCorrectWeek(string input, string? resource)
    {
        var result = await assistant.ReplyAsync(42, input, default);
        var week = Assert.IsType<WeekView>(result.Week);
        Assert.Equal(resource, week.Resource);
        Assert.Equal(week, (await assistant.ReplyAsync(42, input, default)).Week);
        Assert.DoesNotContain("Гант", result.Text);
        Assert.True(result.Text.Length < 550);
        var rows = week.Rows(week.First);
        var days = rows.Take(2).SelectMany(row => row).ToArray();
        Assert.Equal(7, days.Length);
        var workspace = await service.GetAsync(42, default);
        MenuPage Open(MenuButton b) => WeekView.Open(b.Payload["nav:".Length..], workspace, week.First);
        foreach (var (i, button) in days.Index())
        {
            var page = Open(button);
            Assert.Contains(week.First.AddDays(i).ToString("dd.MM"), page.Text);
            Assert.Equal(result.Text, Open(page.Rows[0].Single(b => b.Text == "К неделе")).Text);
        }
        if (resource is null)
        {
            var chart = Open(rows.SelectMany(row => row).Single(b => b.Text == "Гант"));
            Assert.Contains("Гант", chart.Text);
            Assert.Equal(result.Text, Open(chart.Rows[0][0]).Text);
        }
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task WeeklyPlanAddsTasksAndWorkingHoursOnlyAfterConfirmation()
    {
        const string message = "Спланируй нагрузку на неделю: проверить работы на 2 часа и подготовить лекцию на час";
        var draft = await assistant.ReplyAsync(42, message, default);
        Assert.Contains("Гант", draft.Text);
        Assert.Contains("проверить работы", draft.Text);
        Assert.Contains("подготовить лекцию", draft.Text);
        Assert.Empty((await service.GetAsync(42, default)).Tasks);
        await assistant.ReplyAsync(42, "нет", default);
        Assert.Empty((await service.GetAsync(42, default)).Preferences.Availability);
        var plan = await assistant.ReplyAsync(42, message, default);
        await assistant.ReplyAsync(42, "да", default);
        var saved = await service.GetAsync(42, default);
        Assert.Equal(2, saved.Tasks.Count);
        Assert.Equal(5, saved.Preferences.Availability.Length);
        var blocks = saved.Events.Where(e => e.Kind == EventKind.Work).ToArray();
        Assert.Equal(180, blocks.Sum(b => (b.End - b.Start).TotalMinutes));
        Assert.All(blocks, b => Assert.DoesNotContain(saved.Events, e => e.Kind == EventKind.Lesson && b.Start < e.End && b.End > e.Start));
        Assert.Null((await assistant.ReplyAsync(42, "распланируй неделю", default)).Preview);
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("студент", UserRole.Student)]
    [InlineData("преподаватель", UserRole.Teacher)]
    public async Task RoleChangesPersonalTimetableAndSupportsCampusSearch(string role, UserRole expected)
    {
        await assistant.ReplyAsync(42, "/setup", default);
        await assistant.ReplyAsync(42, role, default);
        await assistant.ReplyAsync(42, "16:00-21:00", default);
        await assistant.ReplyAsync(42, "да", default);
        var state = await service.GetAsync(42, default);
        Assert.Equal(expected, Assert.Single(state.Preferences.Roles));
        var lessons = state.Events.Where(e => e.Kind == EventKind.Lesson).ToArray();
        Assert.NotEmpty(lessons);
        Assert.All(lessons, e => Assert.Contains(expected == UserRole.Student ? "ИВТ-21" : "Иванов",
            expected == UserRole.Student ? e.Title : e.Location));
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(TimeProvider.System.GetUtcNow(), CampusTimetable.Zone).DateTime).AddDays(1);
        var response = await assistant.ReplyAsync(42, "Какие аудитории свободны завтра в 11:00?", default);
        foreach (var room in CampusTimetable.Rooms)
        {
            var busy = CampusTimetable.Day(day).Any(c => c.Room == room && c.Start.Hour == 11);
            Assert.Equal(!busy, response.Text.Contains(room));
        }
        Assert.Contains("Иванов", (await assistant.ReplyAsync(42, "Когда свободен Иванов завтра?", default)).Text);
        Assert.Contains("ИВТ-21", (await assistant.ReplyAsync(42, "Расписание ИВТ-21 на неделю", default)).Text);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task RepetitionCreatesSeparateTasksAfterConfirmation()
    {
        var first = await assistant.ReplyAsync(42, "Добавь задачу читать каждый день на 20 минут на 7 дней", default);
        Assert.NotNull(first.Preview);
        Assert.Empty((await service.GetAsync(42, default)).Tasks);
        await assistant.ReplyAsync(42, "да", default);
        var tasks = (await service.GetAsync(42, default)).Tasks;
        Assert.Equal(7, tasks.Count);
        Assert.All(tasks, t => Assert.Equal(20, t.EstimateMinutes));
        Assert.Equal(0, handler.Calls);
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
