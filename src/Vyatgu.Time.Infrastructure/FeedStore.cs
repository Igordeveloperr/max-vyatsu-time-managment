using Microsoft.Data.Sqlite;
using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public sealed partial class SqliteWorkspaceStore
{
    private static async Task<Workspace> CommitFeedAsync(SqliteConnection db, SqliteTransaction tx, Workspace state,
        Proposal proposal, DateTimeOffset now, CancellationToken ct)
    {
        var source = proposal.Request.Feed!.Source;
        var rule = Subscriptions.Rule(state, source);
        if (proposal.Request.Action == "feed.set")
        {
            state = state with { Subscriptions = state.Subscriptions.Select(r =>
                r.Source == source ? r with { Since = now } : r).ToArray() };
            // Re-evaluate queued notifications, never replay old or intentionally silenced items.
            using var select = db.CreateCommand();
            select.Transaction = tx;
            select.CommandText = "SELECT content FROM feed_items WHERE user_id=$user AND source=$source AND status='pending'";
            select.Parameters.AddWithValue("$user", state.UserId);
            select.Parameters.AddWithValue("$source", source);
            var pending = new List<FeedItem>();
            await using (var reader = await select.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct)) pending.Add(JsonDefaults.Deserialize<FeedItem>(reader.GetString(0)));
            foreach (var item in pending)
            {
                var entry = Subscriptions.Schedule(item, rule, Calendar.Zone(state.Preferences.TimeZoneId), now);
                using var update = db.CreateCommand();
                update.Transaction = tx;
                update.CommandText = "UPDATE feed_items SET status=$status,due=$due WHERE id=$id";
                update.Parameters.AddWithValue("$status", entry.Status);
                update.Parameters.AddWithValue("$due", (object?)entry.Due?.ToUnixTimeMilliseconds() ?? DBNull.Value);
                update.Parameters.AddWithValue("$id", item.Id.ToString());
                await update.ExecuteNonQueryAsync(ct);
            }
        }
        else
        {
            var test = proposal.Request.Action == "feed.test";
            var item = DemoFeed.Create(state, source, now, important: test, test: test);
            await InsertAsync(db, tx, state, rule, item, proposal.Id.ToString(), ct);
        }
        return state;
    }

    private static async Task InsertAsync(SqliteConnection db, SqliteTransaction tx, Workspace state, FeedRule rule,
        FeedItem item, string origin, CancellationToken ct)
    {
        var entry = Subscriptions.Schedule(item, rule, Calendar.Zone(state.Preferences.TimeZoneId), item.Received);
        using var insert = db.CreateCommand();
        insert.Transaction = tx;
        insert.CommandText = """
            INSERT INTO feed_items(id,user_id,source,origin,received,content,status,due)
            VALUES($id,$user,$source,$origin,$received,$content,$status,$due)
            ON CONFLICT(user_id,source,origin) DO NOTHING
            """;
        insert.Parameters.AddWithValue("$id", item.Id.ToString());
        insert.Parameters.AddWithValue("$user", state.UserId);
        insert.Parameters.AddWithValue("$source", rule.Source);
        insert.Parameters.AddWithValue("$origin", origin);
        insert.Parameters.AddWithValue("$received", item.Received.ToUnixTimeMilliseconds());
        insert.Parameters.AddWithValue("$content", JsonDefaults.Serialize(item));
        insert.Parameters.AddWithValue("$status", entry.Status);
        insert.Parameters.AddWithValue("$due", (object?)entry.Due?.ToUnixTimeMilliseconds() ?? DBNull.Value);
        await insert.ExecuteNonQueryAsync(ct);
    }

    public async Task CollectFeedAsync(long userId, DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var tx = db.BeginTransaction();
        var state = await ReadAsync(db, userId, tx, ct);
        var zone = Calendar.Zone(state.Preferences.TimeZoneId);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        foreach (var rule in state.Subscriptions)
        {
            // Each demo source publishes two items per day, without backfilling before connection.
            foreach (var hour in new[] { 9, 14 })
            {
                var at = Calendar.At(day, new(hour, 0), zone);
                if (at <= rule.Since || at > now) continue;
                var item = DemoFeed.Create(state, rule.Source, at, important: hour == 9, alternate: day.Day % 2 != 0);
                await InsertAsync(db, tx, state, rule, item, $"auto:{day:yyyyMMdd}:{hour}", ct);
            }
        }
        tx.Commit();
    }

    public async Task<InboxEntry[]> InboxAsync(long userId, CancellationToken ct, Guid? id = null)
    {
        await using var db = await OpenAsync(ct);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT content,status,due,sent FROM feed_items WHERE user_id=$user AND ($id IS NULL OR id=$id)
            ORDER BY received DESC,rowid DESC LIMIT 40
            """;
        cmd.Parameters.AddWithValue("$user", userId);
        cmd.Parameters.AddWithValue("$id", (object?)id?.ToString() ?? DBNull.Value);
        var entries = new List<InboxEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        DateTimeOffset? Time(int column) => reader.IsDBNull(column) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(column));
        while (await reader.ReadAsync(ct))
            entries.Add(new(JsonDefaults.Deserialize<FeedItem>(reader.GetString(0)), reader.GetString(1), Time(2), Time(3)));
        return entries.ToArray();
    }

    public async Task<(long User, FeedItem Item)[]> DueFeedAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT user_id,content FROM feed_items WHERE status='pending' AND due<=$now ORDER BY due,received LIMIT 80
            """;
        cmd.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
        var items = new List<(long, FeedItem)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) items.Add((reader.GetInt64(0), JsonDefaults.Deserialize<FeedItem>(reader.GetString(1))));
        return items.ToArray();
    }

    public async Task FinishFeedAsync(Guid[] ids, DateTimeOffset now, bool success, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        using var tx = db.BeginTransaction();
        foreach (var id in ids)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = success
                ? "UPDATE feed_items SET status='sent',sent=$now WHERE id=$id AND status='pending'"
                : """
                    UPDATE feed_items SET attempts=attempts+1, status=CASE WHEN attempts>=2 THEN 'failed' ELSE 'pending' END,
                    due=$now+60000*(attempts+1) WHERE id=$id AND status='pending'
                    """;
            cmd.Parameters.AddWithValue("$now", now.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$id", id.ToString());
            await cmd.ExecuteNonQueryAsync(ct);
        }
        tx.Commit();
    }
}
