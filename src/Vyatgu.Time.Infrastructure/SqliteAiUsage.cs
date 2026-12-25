using Microsoft.Data.Sqlite;

namespace Vyatgu.Time.Infrastructure;

public sealed record AiReservation(string Status, int ReservedTokens, AiCompletion? Cached = null);
public sealed record AiUsage(int GlobalCalls, int UserCalls, long ChargedTokens, int DailyCallLimit,
    int UserCallLimit, long DailyTokenLimit, string DayUtc);

public sealed partial class SqliteWorkspaceStore
{
    private static async Task InitializeAssistantAsync(SqliteConnection db, CancellationToken ct)
    {
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS ai_calls(
                id TEXT PRIMARY KEY, user_id INTEGER NOT NULL, day TEXT NOT NULL,
                started INTEGER NOT NULL, charged_tokens INTEGER NOT NULL, result TEXT);
            CREATE INDEX IF NOT EXISTS ix_ai_calls_day ON ai_calls(day,user_id);
            """;
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<AiReservation> ReserveAiAsync(string id, long userId, int reserve, AiOptions options,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var tx = db.BeginTransaction();
        using (var existing = db.CreateCommand())
        {
            existing.Transaction = tx;
            existing.CommandText = "SELECT charged_tokens,result FROM ai_calls WHERE id=$id AND user_id=$user";
            existing.Parameters.AddWithValue("$id", id); existing.Parameters.AddWithValue("$user", userId);
            await using var reader = await existing.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
                return reader.IsDBNull(1) ? new("in_progress", reader.GetInt32(0)) :
                    new("cached", reader.GetInt32(0), JsonDefaults.Deserialize<AiCompletion>(reader.GetString(1)));
        }
        var day = now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        using (var count = db.CreateCommand())
        {
            count.Transaction = tx;
            count.CommandText = """
                SELECT COUNT(*),COALESCE(SUM(CASE WHEN user_id=$user THEN 1 ELSE 0 END),0),
                COALESCE(SUM(charged_tokens),0),COALESCE(SUM(CASE WHEN started>$minute THEN 1 ELSE 0 END),0)
                FROM ai_calls WHERE day=$day
                """;
            count.Parameters.AddWithValue("$user", userId); count.Parameters.AddWithValue("$day", day);
            count.Parameters.AddWithValue("$minute", now.AddMinutes(-1).ToUnixTimeSeconds());
            await using var reader = await count.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            if (reader.GetInt32(0) >= options.DailyRequestLimit || reader.GetInt32(1) >= options.PerUserDailyRequestLimit)
                return new("daily_limit", 0);
            if (reader.GetInt64(2) + reserve > options.DailyTokenLimit) return new("token_limit", 0);
            if (reader.GetInt32(3) >= options.RequestsPerMinute) return new("minute_limit", 0);
        }
        using var insert = db.CreateCommand(); insert.Transaction = tx;
        insert.CommandText = "INSERT INTO ai_calls(id,user_id,day,started,charged_tokens) VALUES($id,$user,$day,$now,$tokens)";
        insert.Parameters.AddWithValue("$id", id); insert.Parameters.AddWithValue("$user", userId);
        insert.Parameters.AddWithValue("$day", day); insert.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
        insert.Parameters.AddWithValue("$tokens", reserve);
        await insert.ExecuteNonQueryAsync(ct);
        tx.Commit();
        return new("reserved", reserve);
    }

    public async Task CompleteAiAsync(string id, AiCompletion result, int chargedTokens, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE ai_calls SET charged_tokens=$tokens,result=$result WHERE id=$id AND result IS NULL";
        command.Parameters.AddWithValue("$id", id); command.Parameters.AddWithValue("$tokens", chargedTokens);
        command.Parameters.AddWithValue("$result", JsonDefaults.Serialize(result));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<AiUsage> AiUsageAsync(long userId, AiOptions options, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var command = db.CreateCommand();
        var day = now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        command.CommandText = "SELECT COUNT(*),COALESCE(SUM(CASE WHEN user_id=$user THEN 1 ELSE 0 END),0),COALESCE(SUM(charged_tokens),0) FROM ai_calls WHERE day=$day";
        command.Parameters.AddWithValue("$user", userId); command.Parameters.AddWithValue("$day", day);
        await using var reader = await command.ExecuteReaderAsync(ct); await reader.ReadAsync(ct);
        return new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt64(2), options.DailyRequestLimit,
            options.PerUserDailyRequestLimit, options.DailyTokenLimit, day);
    }
}
