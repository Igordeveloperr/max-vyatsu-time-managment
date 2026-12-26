using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Vyatgu.Time.Core;
using Vyatgu.Time.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
var max = builder.Configuration.GetSection("Max").Get<MaxOptions>() ?? new();
var ai = builder.Configuration.GetSection("Ai").Get<AiOptions>() ?? new();
if (!Enum.IsDefined(ai.Provider)) throw new InvalidOperationException("Ai:Provider is invalid.");
if (ai.RequestsPerMinute < 1 || ai.MaxOutputTokens is < 64 or > 4096 || ai.MaxInputCharacters is < 4000 or > 64000 ||
    ai.QueueTimeoutSeconds is < 1 or > 30)
    throw new InvalidOperationException("Invalid AI budget or queue limits.");
if (max.Enabled && string.IsNullOrWhiteSpace(max.Token)) throw new InvalidOperationException("Max:Token is required when polling is enabled.");
if (!Uri.TryCreate(max.BaseUrl, UriKind.Absolute, out var maxUri) || maxUri.Scheme != "https")
    throw new InvalidOperationException("Max:BaseUrl must be HTTPS.");
if (!string.IsNullOrWhiteSpace(ai.Endpoint) &&
    (!Uri.TryCreate(ai.Endpoint, UriKind.Absolute, out var aiUri) || aiUri.Scheme != "https"))
    throw new InvalidOperationException("Ai:Endpoint must be HTTPS.");
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(max); builder.Services.AddSingleton(ai);
var databasePath = Path.GetFullPath(builder.Configuration["Storage:Path"] ?? "data/vyatgu-time.db", builder.Environment.ContentRootPath);
Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
builder.Services.AddSingleton(new SqliteWorkspaceStore(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
{ DataSource = databasePath, DefaultTimeout = 10 }.ToString(), TimeProvider.System));
builder.Services.AddSingleton<IWorkspaceStore>(sp => sp.GetRequiredService<SqliteWorkspaceStore>());
builder.Services.AddSingleton<WorkspaceService>();
builder.Services.AddSingleton<AiRequestGate>();
builder.Services.AddSingleton<ConversationCoordinator>();
builder.Services.AddSingleton<DemoCampus>();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<BrowserAccess>();
builder.Services.AddHttpClient("voice-media", c =>
{
    c.MaxResponseContentBufferSize = 8 * 1024 * 1024;
    c.Timeout = TimeSpan.FromSeconds(15);
}).ConfigurePrimaryHttpMessageHandler(VoiceInput.MediaHandler);
builder.Services.AddHttpClient("voice-local", c => c.Timeout = TimeSpan.FromSeconds(65));
builder.Services.AddSingleton(sp => new VoiceInput(sp.GetRequiredService<IHttpClientFactory>(),
    builder.Configuration["Voice:Endpoint"] ?? "http://voice:8090/recognize",
    sp.GetRequiredService<ILogger<VoiceInput>>()));
builder.Logging.AddFilter("System.Net.Http.HttpClient.voice-media", LogLevel.None);
builder.Services.AddSingleton<BotMenu>();
builder.Services.AddSingleton<IScheduleSource, DemoScheduleSource>();
builder.Services.AddHttpClient<MaxClient>(client => { client.BaseAddress = maxUri; client.Timeout = TimeSpan.FromSeconds(45); });
builder.Services.AddHttpClient<Assistant>(client => client.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddHostedService<MaxPollingWorker>();
builder.Services.AddHostedService<NotificationWorker>();
builder.Services.AddHostedService<FeedWorker>();
builder.Services.AddHostedService<ScheduleSyncWorker>();
builder.Services.AddProblemDetails();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.AddPolicy("api", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Items["UserId"]?.ToString() ?? "anonymous", _ => new FixedWindowRateLimiterOptions
        { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 512 * 1024);

var app = builder.Build();
await app.Services.GetRequiredService<SqliteWorkspaceStore>().InitializeAsync();
app.UseExceptionHandler();
app.UseDefaultFiles();
app.UseStaticFiles();
app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (DomainException ex)
    {
        var status = ex.Code switch
        {
            "unauthorized" => 401, "not_found" => 404,
            "stale_proposal" or "proposal_closed" or "proposal_expired" => 409, _ => 400
        };
        await Results.Problem(statusCode: status, title: ex.Message,
            extensions: new Dictionary<string, object?> { ["code"] = ex.Code }).ExecuteAsync(context);
    }
    catch (BadHttpRequestException ex) { await Results.Problem(statusCode: 400, title: ex.Message).ExecuteAsync(context); }
    catch (JsonException) { await Results.Problem(statusCode: 400, title: "Некорректный JSON.").ExecuteAsync(context); }
});
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api")) { await next(context); return; }
    long userId;
    var developmentIdentity = context.Request.Headers["X-Development-User"].ToString();
    if (max.Enabled && context.Request.Headers.Authorization.ToString() is { } bearer &&
        bearer.StartsWith("Bearer ", StringComparison.Ordinal) &&
        app.Services.GetRequiredService<BrowserAccess>().TryValidate(bearer[7..], out userId))
        context.Items["UserId"] = userId;
    else if (!max.Enabled && app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("DevelopmentAuth:Enabled") &&
        long.TryParse(developmentIdentity, out userId) && userId > 0)
        context.Items["UserId"] = userId;
    else
    {
        var data = context.Request.Headers["X-Max-Init-Data"].ToString();
        context.Items["UserId"] = MaxAuthentication.Validate(data, max.Token, TimeProvider.System.GetUtcNow(), TimeSpan.FromMinutes(15));
    }
    context.Response.Headers.CacheControl = "no-store";
    await next(context);
});
app.UseRateLimiter();

app.MapGet("/health", () => Results.Ok(new { status = "ok", scheduleSource = "demo-not-official" }));
var api = app.MapGroup("/api").RequireRateLimiting("api");
static long User(HttpContext context) => (long)context.Items["UserId"]!;

api.MapGet("/campus", (DateOnly date) => Results.Ok(CampusTimetable.Day(date)));
api.MapPost("/voice", async (HttpContext context, VoiceInput voice, CancellationToken ct) =>
{
    if (context.Request.ContentLength is not (> 0 and <= 8388608)) return Results.BadRequest();
    context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = 8388608;
    using var buffer = new MemoryStream();
    await context.Request.Body.CopyToAsync(buffer, ct);
    var text = await voice.TranscribeAsync(buffer.ToArray(), ct);
    return text is null ? Results.UnprocessableEntity(new { title = "Не удалось распознать речь. Попробуй ещё раз." }) :
        Results.Ok(new { text });
});
api.MapGet("/news", (TimeProvider clock) => Results.Ok(DemoCampus.Feed(clock.GetUtcNow())));
api.MapGet("/dashboard", async (HttpContext context, WorkspaceService service, SqliteWorkspaceStore store, TimeProvider clock, CancellationToken ct) =>
{
    var state = await service.GetAsync(User(context), ct);
    var zone = Calendar.Zone(state.Preferences.TimeZoneId);
    var now = clock.GetUtcNow();
    var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
    var start = Calendar.At(day, TimeOnly.MinValue, zone);
    var end = Calendar.At(day.AddDays(7), TimeOnly.MinValue, zone);
    return Results.Ok(new
    {
        state.Preferences, state.Tasks, state.Notes, start, end,
        Campus = new { CampusTimetable.Rooms, CampusTimetable.Teachers, CampusTimetable.Groups,
            Classes = Enumerable.Range(0, 28).SelectMany(d => CampusTimetable.Day(day.AddDays(d))) },
        Free = Calendar.Free(state, start, end),
        Daily = Enumerable.Range(0, 7).Select(d => new {
            Date = day.AddDays(d),
            Load = Analytics.Calculate(state, Calendar.At(day.AddDays(d), TimeOnly.MinValue, zone),
                Calendar.At(day.AddDays(d + 1), TimeOnly.MinValue, zone), now)
        }),
        Events = Calendar.Expand(state.Events, start, end, state.Preferences.TimeZoneId),
        Statistics = Analytics.Calculate(state, start, end, now),
        Conflicts = Calendar.Conflicts(state, start, end),
        Posts = DemoCampus.Feed(now),
        Sources = Subscriptions.Catalog, state.Subscriptions, Inbox = await store.InboxAsync(state.UserId, ct),
        MaxDelivery = max.Enabled
    });
});
api.MapPost("/login", async (DemoLogin request, HttpContext context, DemoCampus campus, CancellationToken ct) =>
    Results.Ok(await campus.LoginAsync(User(context), request, ct)));
api.MapGet("/workspace", async (HttpContext context, WorkspaceService service, CancellationToken ct) =>
    Results.Ok(await service.GetAsync(User(context), ct)));
api.MapPost("/changes/preview", async (ChangeRequest request, HttpContext context, WorkspaceService service, CancellationToken ct) =>
    Results.Ok(await service.PreviewAsync(User(context), request, ct)));
api.MapGet("/changes/{id:guid}", async (Guid id, HttpContext context, IWorkspaceStore store, CancellationToken ct) =>
    await store.GetProposalAsync(User(context), id, ct) is { } proposal ? Results.Ok(proposal) : Results.NotFound());
api.MapPost("/changes/{id:guid}/confirm", async (Guid id, HttpContext context, WorkspaceService service, CancellationToken ct) =>
    Results.Ok(await service.ConfirmAsync(User(context), id, ct)));
api.MapPost("/changes/{id:guid}/reject", async (Guid id, HttpContext context, WorkspaceService service, CancellationToken ct) =>
{ await service.RejectAsync(User(context), id, ct); return Results.NoContent(); });

api.MapGet("/calendar", async (DateTimeOffset from, DateTimeOffset to, HttpContext context, WorkspaceService service, CancellationToken ct) =>
{
    var state = await service.GetAsync(User(context), ct);
    return Results.Ok(Calendar.Expand(state.Events, from, to, state.Preferences.TimeZoneId));
});
api.MapGet("/planner/free", async (DateTimeOffset from, DateTimeOffset to, HttpContext context, WorkspaceService service, CancellationToken ct) =>
    Results.Ok(Calendar.Free(await service.GetAsync(User(context), ct), from, to)));
api.MapPost("/planner/calculate", async (PlanningRequest request, HttpContext context, WorkspaceService service, CancellationToken ct) =>
    Results.Ok(Planner.Build(await service.GetAsync(User(context), ct), request.From, request.To, request.TaskIds)));
api.MapGet("/conflicts", async (DateTimeOffset from, DateTimeOffset to, HttpContext context, WorkspaceService service, CancellationToken ct) =>
    Results.Ok(Calendar.Conflicts(await service.GetAsync(User(context), ct), from, to)));
api.MapGet("/statistics", async (DateTimeOffset from, DateTimeOffset to, HttpContext context, WorkspaceService service, TimeProvider clock, CancellationToken ct) =>
    Results.Ok(Analytics.Calculate(await service.GetAsync(User(context), ct), from, to, clock.GetUtcNow())));
api.MapGet("/estimates", async (string category, string? discipline, HttpContext context, WorkspaceService service, CancellationToken ct) =>
    Results.Ok(Planner.Estimate(await service.GetAsync(User(context), ct), category, discipline)));
api.MapGet("/adaptation", async (HttpContext context, WorkspaceService service, CancellationToken ct) =>
    Results.Ok(Analytics.Suggest(await service.GetAsync(User(context), ct))));
api.MapGet("/notes", async (string? query, HttpContext context, WorkspaceService service, CancellationToken ct) =>
    Results.Ok((await service.GetAsync(User(context), ct)).Notes.Where(n => string.IsNullOrWhiteSpace(query) ||
        n.Text.Contains(query, StringComparison.OrdinalIgnoreCase))));
api.MapPost("/assistant", async (AssistantRequest request, HttpContext context, Assistant assistant, CancellationToken ct) =>
    Results.Ok(await assistant.ReplyAsync(User(context), request.Message, ct, request.RequestId)));
api.MapGet("/assistant/usage", async (HttpContext context, SqliteWorkspaceStore store, TimeProvider clock, CancellationToken ct) =>
    Results.Ok(await store.AiUsageAsync(User(context), clock.GetUtcNow(), ct)));

// Source refresh is an observation, not a mutation of the personal plan. It cannot move work blocks.
api.MapPost("/schedule/refresh", async (ScheduleRequest request, HttpContext context,
    IScheduleSource source, IWorkspaceStore store, TimeProvider clock, CancellationToken ct) =>
{
    var user = User(context);
    var state = await store.GetAsync(user, ct);
    var lessons = await source.FetchAsync(state, request.From, request.To, ct);
    await store.SaveScheduleAsync(user, lessons, source.Name, request.From, request.To, clock.GetUtcNow(), ct);
    var updated = await store.GetAsync(user, ct);
    return Results.Ok(new { updated.Schedule, conflicts = Calendar.Conflicts(updated, request.From, request.To) });
});

app.Run();

public sealed record PlanningRequest(DateTimeOffset From, DateTimeOffset To, Guid[]? TaskIds = null);
public sealed record ScheduleRequest(DateTimeOffset From, DateTimeOffset To);
public sealed record AssistantRequest(string Message, string? RequestId = null);
public partial class Program;
