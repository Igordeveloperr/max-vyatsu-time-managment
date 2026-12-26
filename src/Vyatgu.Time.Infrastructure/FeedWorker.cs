using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

// Single consumer, like MAX polling. A failed recipient cannot hold up other deliveries.
public sealed class FeedWorker(SqliteWorkspaceStore store, MaxClient max, MaxOptions options,
    TimeProvider clock, ILogger<FeedWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4), clock);
        var nextCollection = DateTimeOffset.MinValue;
        do
        {
            try
            {
                var now = clock.GetUtcNow();
                if (now >= nextCollection)
                {
                    nextCollection = now.AddMinutes(1);
                    foreach (var state in await store.AllAsync(stoppingToken))
                    {
                        if (state.Subscriptions.Length == 0) continue;
                        try { await store.CollectFeedAsync(state.UserId, now, stoppingToken); }
                        catch (DomainException ex) { logger.LogWarning("Demo feed skipped: {Code}", ex.Code); }
                    }
                }
                if (options.Enabled) await DeliverAsync(now, stoppingToken);
            }
            catch (Exception ex) when (ex is SqliteException or JsonException or DomainException)
            {
                logger.LogWarning("Feed processing failed: {Category}", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task DeliverAsync(DateTimeOffset now, CancellationToken ct)
    {
        var due = await store.DueFeedAsync(now, ct);
        foreach (var group in due.GroupBy(row => (row.User, row.Item.Source, row.Item.IsTest)))
        {
            var user = group.Key.User;
            var state = await store.GetAsync(user, ct);
            var rule = Subscriptions.Rule(state, group.Key.Source);
            if (rule.Mode is DeliveryMode.Off or DeliveryMode.Silent) continue;
            var size = !group.Key.IsTest && rule.Mode == DeliveryMode.Daily ? 8 : 1;
            foreach (var batch in group.Select(row => row.Item).Chunk(size))
            {
                var sent = false;
                try
                {
                    await max.ShowAsync(user, FeedCards.Notification(batch), null, ct);
                    sent = true;
                    logger.LogInformation("MAX feed delivered: items={Count}; test={IsTest}", batch.Length, group.Key.IsTest);
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
                {
                    logger.LogWarning("MAX feed delivery failed: {Category}", ex.GetType().Name);
                }
                await store.FinishFeedAsync(batch.Select(item => item.Id).ToArray(), now, sent, CancellationToken.None);
            }
        }
    }
}
