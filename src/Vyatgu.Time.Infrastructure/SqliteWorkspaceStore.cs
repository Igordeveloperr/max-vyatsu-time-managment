using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using Microsoft.Data.Sqlite;
using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public static class JsonDefaults
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All), Converters = { new JsonStringEnumConverter() } };
    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
    public static T Deserialize<T>(string value) => JsonSerializer.Deserialize<T>(value, Options)
        ?? throw new InvalidOperationException("Stored JSON is null.");
}

// A user's bounded workspace is one consistency boundary. CAS revision and a transaction protect
// previews, schedule refreshes and writes from the bot and mini-app. No process-local locks.
public sealed partial class SqliteWorkspaceStore(string connectionString, TimeProvider? demoClock = null) : IWorkspaceStore
{
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS workspaces(user_id INTEGER PRIMARY KEY, revision INTEGER NOT NULL, data TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS proposals(id TEXT PRIMARY KEY, user_id INTEGER NOT NULL, status TEXT NOT NULL, data TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS ix_proposals_user ON proposals(user_id);
            CREATE TABLE IF NOT EXISTS runtime_state(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS inbox(id TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS notices(id TEXT PRIMARY KEY, user_id INTEGER NOT NULL,
                text TEXT NOT NULL, delivered INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS feed_items(
                id TEXT PRIMARY KEY, user_id INTEGER NOT NULL, source TEXT NOT NULL,
                origin TEXT NOT NULL, received INTEGER NOT NULL, content TEXT NOT NULL,
                status TEXT NOT NULL, due INTEGER, sent INTEGER, attempts INTEGER NOT NULL DEFAULT 0,
                UNIQUE(user_id,source,origin));
            CREATE INDEX IF NOT EXISTS feed_due ON feed_items(status,due);
            CREATE INDEX IF NOT EXISTS feed_owner ON feed_items(user_id,received DESC);
            PRAGMA user_version=1;
            """;
        await command.ExecuteNonQueryAsync(ct);
        await InitializeAssistantAsync(db, ct);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    private static async Task<Workspace> ReadAsync(SqliteConnection db, long userId, SqliteTransaction? tx, CancellationToken ct)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT data FROM workspaces WHERE user_id=$user";
        command.Parameters.AddWithValue("$user", userId);
        var json = await command.ExecuteScalarAsync(ct) as string;
        return json is null ? Workspace.Empty(userId) : JsonDefaults.Deserialize<Workspace>(json);
    }

    private static async Task WriteAsync(SqliteConnection db, Workspace state, SqliteTransaction tx, CancellationToken ct)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = """
            INSERT INTO workspaces(user_id, revision, data) VALUES($user,$revision,$data)
            ON CONFLICT(user_id) DO UPDATE SET revision=$revision,data=$data WHERE workspaces.revision=$previous;
            """;
        command.Parameters.AddWithValue("$user", state.UserId);
        command.Parameters.AddWithValue("$revision", state.Revision);
        command.Parameters.AddWithValue("$previous", state.Revision - 1);
        command.Parameters.AddWithValue("$data", JsonDefaults.Serialize(state));
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw new DomainException("stale_proposal", "План изменился. Подготовьте новый вариант.");
    }

    public async Task<Workspace> GetAsync(long userId, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var state = await ReadAsync(db, userId, null, ct);
        if (demoClock is null) return state;
        var now = demoClock.GetUtcNow();
        var zone = Calendar.Zone(state.Preferences.TimeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var start = Calendar.At(today, TimeOnly.MinValue, zone);
        var end = Calendar.At(today.AddDays(28), TimeOnly.MinValue, zone);
        var profile = $"{today:yyyyMMdd}:{state.Preferences.TimeZoneId}:{state.Preferences.Group}:{state.Preferences.TeacherId}:{string.Join(',', state.Preferences.Roles)}";
        var key = $"campus.sync:{userId}";
        if (await GetRuntimeAsync(key, ct) == profile) return state;
        var source = new DemoScheduleSource();
        var lessons = await source.FetchAsync(state, start, end, ct);
        await SaveScheduleAsync(userId, lessons, source.Name, start, end, now, ct);
        await SetRuntimeAsync(key, profile, ct);
        return await ReadAsync(db, userId, null, ct);
    }

    public async Task SaveProposalAsync(Proposal proposal, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var command = db.CreateCommand();
        command.CommandText = "INSERT INTO proposals(id,user_id,status,data) VALUES($id,$user,'pending',$data)";
        command.Parameters.AddWithValue("$id", proposal.Id.ToString());
        command.Parameters.AddWithValue("$user", proposal.UserId);
        command.Parameters.AddWithValue("$data", JsonDefaults.Serialize(proposal));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<Proposal?> ReadProposalAsync(SqliteConnection db, long userId, Guid id,
        SqliteTransaction? tx, CancellationToken ct)
    {
        using var command = db.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT data,status FROM proposals WHERE id=$id AND user_id=$user";
        command.Parameters.AddWithValue("$id", id.ToString()); command.Parameters.AddWithValue("$user", userId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? JsonDefaults.Deserialize<Proposal>(reader.GetString(0)) with
        { Status = reader.GetString(1) } : null;
    }

    public async Task<Proposal?> GetProposalAsync(long userId, Guid id, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await ReadProposalAsync(db, userId, id, null, ct);
    }

    public async Task<Workspace> ConfirmAsync(long userId, Guid id, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var tx = db.BeginTransaction();
        var proposal = await ReadProposalAsync(db, userId, id, tx, ct)
            ?? throw new DomainException("not_found", "Предложение не найдено.");
        var current = await ReadAsync(db, userId, tx, ct);
        if (proposal.Status == "confirmed") return current;
        if (proposal.Status != "pending") throw new DomainException("proposal_closed", "Предложение отклонено.");
        if (proposal.ExpiresAt <= now) throw new DomainException("proposal_expired", "Срок подтверждения истёк.");
        if (current.Revision != proposal.ExpectedRevision)
            throw new DomainException("stale_proposal", "Данные изменились. Запросите новый предпросмотр.");
        var result = proposal.Result with { Revision = current.Revision + 1 };
        if (proposal.Request.Action is "feed.set" or "feed.test" or "feed.receive")
            result = await CommitFeedAsync(db, tx, result, proposal, now, ct);
        var detail = proposal.Request.Event?.Id.ToString() ?? proposal.Request.Task?.Id.ToString() ?? "";
        result.Decisions.Add(new(now, proposal.Request.Action, detail));
        if (result.Decisions.Count > 2000) result.Decisions.RemoveRange(0, result.Decisions.Count - 2000);
        await WriteAsync(db, result, tx, ct);
        using var update = db.CreateCommand(); update.Transaction = tx;
        update.CommandText = "UPDATE proposals SET status='confirmed' WHERE id=$id";
        update.Parameters.AddWithValue("$id", id.ToString());
        await update.ExecuteNonQueryAsync(ct);
        tx.Commit();
        return result;
    }

    public async Task RejectAsync(long userId, Guid id, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE proposals SET status='rejected' WHERE id=$id AND user_id=$user AND status='pending'";
        command.Parameters.AddWithValue("$id", id.ToString()); command.Parameters.AddWithValue("$user", userId);
        if (await command.ExecuteNonQueryAsync(ct) == 0)
            throw new DomainException("proposal_closed", "Предложение не найдено или уже закрыто.");
    }

    public async Task SaveScheduleAsync(long userId, CalendarEvent[] lessons, string source,
        DateTimeOffset from, DateTimeOffset to, DateTimeOffset now, CancellationToken ct)
    {
        Calendar.ValidateRange(from, to);
        await using var db = await OpenAsync(ct);
        using var tx = db.BeginTransaction();
        var current = await ReadAsync(db, userId, tx, ct);
        if (lessons.Any(e => e.Kind != EventKind.Lesson || string.IsNullOrWhiteSpace(e.SourceId) ||
            e.Start < from || e.Start >= to || e.Repeat is not null))
            throw new DomainException("schedule_payload", "Некорректный полный снимок расписания.");
        foreach (var lesson in lessons) WorkspaceEditor.ValidateEvent(current, lesson);
        var distinct = lessons.DistinctBy(e => e.SourceId).ToArray();
        if (distinct.Length != lessons.Length) throw new DomainException("schedule_duplicates", "Повторяется идентификатор занятия.");
        var previous = current.Events.Where(e => e.Kind == EventKind.Lesson && e.Start >= from && e.Start < to &&
            (source != "demo-not-official" || e.SourceId?.StartsWith("demo:", StringComparison.Ordinal) == true ||
             e.SourceId?.StartsWith("campus:", StringComparison.Ordinal) == true)).ToArray();
        // Source IDs preserve note links and notification identity across repeated snapshots.
        var updated = distinct.Select(e => e with
        { Id = previous.FirstOrDefault(p => p.SourceId == e.SourceId)?.Id ?? e.Id }).ToArray();
        if (current.Schedule.Source == source && previous.OrderBy(e => e.SourceId).SequenceEqual(updated.OrderBy(e => e.SourceId)))
            return;
        var next = current with { Revision = current.Revision + 1, Events = [.. current.Events.Where(e =>
            !previous.Contains(e)), .. updated],
            Schedule = new(source, now, null) };
        var removedIds = previous.Select(e => e.Id).Except(updated.Select(e => e.Id)).ToHashSet();
        next.Notes.RemoveAll(n => n.EventId is { } eventId && removedIds.Contains(eventId));
        await WriteAsync(db, next, tx, ct);
        var previousSummary = previous.OrderBy(e => e.SourceId).Select(e => new { e.SourceId, e.Title, e.Start, e.End, e.Location });
        var nextSummary = updated.OrderBy(e => e.SourceId).Select(e => new { e.SourceId, e.Title, e.Start, e.End, e.Location });
        if (next.Preferences.NotificationsEnabled && source != "demo-not-official" && !previousSummary.SequenceEqual(nextSummary))
        {
            var conflicts = Calendar.Conflicts(next, from, to);
            using var notice = db.CreateCommand(); notice.Transaction = tx;
            notice.CommandText = "INSERT INTO notices(id,user_id,text) VALUES($id,$user,$text)";
            notice.Parameters.AddWithValue("$id", $"schedule:{userId}:{next.Revision}");
            notice.Parameters.AddWithValue("$user", userId);
            notice.Parameters.AddWithValue("$text", "Расписание обновлено. Личный план не перемещался.\n" +
                (conflicts.Length == 0 ? "Пересечений не найдено." : string.Join('\n', conflicts.Select(c => c.Message))));
            await notice.ExecuteNonQueryAsync(ct);
        }
        tx.Commit();
    }

    public async Task<string?> GetRuntimeAsync(string key, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT value FROM runtime_state WHERE key=$key";
        cmd.Parameters.AddWithValue("$key", key);
        return await cmd.ExecuteScalarAsync(ct) as string;
    }

    public async Task SetRuntimeAsync(string key, string value, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "INSERT INTO runtime_state(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=$value";
        cmd.Parameters.AddWithValue("$key", key); cmd.Parameters.AddWithValue("$value", value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<bool> WasProcessedAsync(string id, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT 1 FROM inbox WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    public async Task MarkProcessedAsync(string id, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var cmd = db.CreateCommand(); cmd.CommandText = "INSERT OR IGNORE INTO inbox(id) VALUES($id)";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task<Workspace[]> AllAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT data FROM workspaces";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<Workspace>();
        while (await reader.ReadAsync(ct)) result.Add(JsonDefaults.Deserialize<Workspace>(reader.GetString(0)));
        return result.ToArray();
    }

    public async Task<(string Id, long UserId, string Text)[]> PendingNoticesAsync(CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT id,user_id,text FROM notices WHERE delivered=0 LIMIT 100";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var result = new List<(string, long, string)>();
        while (await reader.ReadAsync(ct)) result.Add((reader.GetString(0), reader.GetInt64(1), reader.GetString(2)));
        return result.ToArray();
    }

    public async Task MarkNoticeDeliveredAsync(string id, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var cmd = db.CreateCommand(); cmd.CommandText = "UPDATE notices SET delivered=1 WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
