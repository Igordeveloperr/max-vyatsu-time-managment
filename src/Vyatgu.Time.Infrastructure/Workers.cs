using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public sealed record MaxReplyEnvelope(string Text, Guid? ProposalId = null, AssistantScreen? Screen = null, WeekView? Week = null);

public sealed class MaxPollingWorker(MaxClient max, MaxOptions options, SqliteWorkspaceStore store,
    Assistant assistant, ILogger<MaxPollingWorker> logger, BrowserAccess? browser = null,
    BotMenu? menu = null, VoiceInput? voice = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            logger.LogInformation("MAX polling is disabled. Set Max:Enabled to true to enable it.");
            return;
        }
        logger.LogInformation("MAX long polling started; credentials and message contents are not logged.");
        var failureCount = 0;
        var connected = false;
        var identityChecked = false;
        var emptyBatches = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var stage = "get_updates";
            try
            {
                if (!identityChecked)
                {
                    var identity = await max.DescribeAsync(stoppingToken);
                    logger.LogInformation("MAX bot identity verified: bot_id={BotId}; webhook_subscriptions={WebhookCount}.",
                        identity.BotId, identity.WebhookCount);
                    if (identity.WebhookCount > 0)
                    {
                        using var subscriptions = await max.GetSubscriptionsAsync(stoppingToken);
                        var list = subscriptions.RootElement.GetProperty("subscriptions");
                        // Polling is the explicitly selected transport. Back up the previous external
                        // configuration privately before switching, without logging webhook URLs.
                        var backupKey = $"max.webhook_backup:{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
                        await store.SetRuntimeAsync(backupKey, list.GetRawText(), stoppingToken);
                        foreach (var subscription in list.EnumerateArray())
                            await max.DeleteSubscriptionAsync(subscription.GetProperty("url").GetString()
                                ?? throw new DomainException("webhook_url", "MAX returned an empty subscription URL."), stoppingToken);
                        using var check = await max.GetSubscriptionsAsync(stoppingToken);
                        if (check.RootElement.TryGetProperty("subscriptions", out var remaining) &&
                            remaining.ValueKind == JsonValueKind.Array && remaining.GetArrayLength() > 0)
                            throw new DomainException("webhook_active", "Webhook subscriptions remain active; polling cannot start.");
                        logger.LogInformation("MAX transport switched to polling: removed_webhooks={Count}; previous configuration backed up privately.", list.GetArrayLength());
                    }
                    identityChecked = true;
                }
                var marker = await store.GetRuntimeAsync("max.marker", stoppingToken);
                using var batch = await max.PollAsync(marker, stoppingToken);
                if (!connected || failureCount > 0)
                    logger.LogInformation("MAX polling connected; preceding_failures={FailureCount}.", failureCount);
                connected = true;
                stage = "process_update";
                var updates = batch.RootElement.GetProperty("updates");
                var count = updates.GetArrayLength();
                if (count > 0)
                {
                    logger.LogInformation("MAX received batch: events={EventCount}; saved_cursor={HasCursor}.", count, marker is not null);
                    emptyBatches = 0;
                }
                else if (++emptyBatches % 4 == 0)
                    logger.LogInformation("MAX polling heartbeat: no new events in the last four polls; saved_cursor={HasCursor}.", marker is not null);
                foreach (var update in updates.EnumerateArray())
                {
                    var incoming = MaxUpdateParser.Parse(update, out var reason);
                    if (incoming is null)
                    {
                        logger.LogInformation("MAX skipped event: reason={Reason}.", reason);
                        continue;
                    }
                    var userId = incoming.UserId;
                    var text = incoming.Text;
                    var eventId = incoming.EventId;
                    if (await store.WasProcessedAsync(eventId, stoppingToken))
                    { logger.LogInformation("MAX skipped event: reason=already_processed."); continue; }
                    logger.LogInformation("MAX handling event: kind={Kind}.", reason);
                    if (menu is not null && browser is not null && (incoming.Navigation is not null ||
                        text.Trim().ToLowerInvariant() is "/web" or "/start" or "/menu" or "/help"))
                    {
                        var action = incoming.Navigation ?? (text.Trim().ToLowerInvariant() == "/web" ? "web" : "home");
                        MenuPage page;
                        try { page = await menu.OpenAsync(userId, action, assistant, browser, stoppingToken); }
                        catch (DomainException ex) { page = new(ex.Message, BotMenu.ReplyRows(null)); }
                        await max.ShowAsync(userId, page, incoming.CallbackId, stoppingToken);
                        await store.MarkProcessedAsync(eventId, stoppingToken);
                        logger.LogInformation("MAX reply sent: kind={Kind}; callback={Callback}.", reason, incoming.CallbackId is not null);
                        continue;
                    }
                    var replyKey = "max.reply.v3:" + eventId;
                    var cached = await store.GetRuntimeAsync(replyKey, stoppingToken);
                    MaxReplyEnvelope answer;
                    if (cached is null)
                    {
                        try
                        {
                            VoiceResult? recognition = null;
                            if (incoming.AudioUrl is { } url && voice is not null)
                            {
                                recognition = await RecognizeVoiceAsync(incoming, url, stoppingToken);
                                text = recognition.Text ?? "";
                            }
                            if (string.IsNullOrWhiteSpace(text)) answer = new(recognition?.Error ?? "Не удалось получить голосовое.");
                            else
                            {
                                var reply = await assistant.ReplyAsync(userId, text, stoppingToken, eventId);
                                var transcript = incoming.AudioUrl is not null && text.Length <= 180 ? $"\n\n🎙 {text}" : "";
                                answer = new(reply.Text + transcript, reply.Preview?.Proposal.Id ?? reply.ConfirmationId,
                                    reply.Screen, reply.Week);
                            }
                        }
                        catch (DomainException ex) { answer = new(ex.Message); }
                        catch (JsonException) { answer = new("Не удалось разобрать ответ ИИ. Уточни запрос."); }
                        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
                        { answer = new("ИИ вернул неполные параметры. Уточни запрос; изменения не применены."); }
                        await store.SetRuntimeAsync(replyKey, JsonDefaults.Serialize(answer), stoppingToken);
                    }
                    else answer = JsonDefaults.Deserialize<MaxReplyEnvelope>(cached);
                    stage = "send_message";
                    if (menu is not null)
                    {
                        var page = browser is null ? new MenuPage(answer.Text, BotMenu.ReplyRows(answer.ProposalId))
                            : await menu.ReplyPageAsync(userId, answer, browser, stoppingToken);
                        await max.ShowAsync(userId, page, incoming.CallbackId, stoppingToken);
                        await store.MarkProcessedAsync(eventId, stoppingToken);
                        logger.LogInformation("MAX reply sent: kind={Kind}; callback={Callback}.", reason, incoming.CallbackId is not null);
                        continue;
                    }
                    if (incoming.CallbackId is { } callbackId)
                    {
                        try { await max.AnswerCallbackAsync(callbackId, stoppingToken); }
                        catch (MaxRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.NotFound)
                        {
                            // An expired callback must not block delivery of the saved result or the polling cursor.
                            logger.LogWarning("MAX callback acknowledgement unavailable; continuing with the saved reply; http_status={Status}.", (int)ex.StatusCode);
                        }
                    }
                    await max.SendAsync(userId, answer.Text, stoppingToken, answer.ProposalId);
                    await store.MarkProcessedAsync(eventId, stoppingToken);
                    logger.LogInformation("MAX reply sent and event acknowledged.");
                    stage = "process_update";
                }
                if (batch.RootElement.TryGetProperty("marker", out var next) && next.ValueKind != JsonValueKind.Null)
                    await store.SetRuntimeAsync("max.marker", next.GetRawText(), stoppingToken);
                failureCount = 0;
                await Task.Delay(250, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or DomainException or InvalidOperationException or KeyNotFoundException)
            {
                failureCount = Math.Min(failureCount + 1, 1000000);
                var seconds = Math.Max(Math.Min(60, Math.Pow(2, Math.Min(failureCount, 6))),
                    (ex as MaxRequestException)?.RetryAfterSeconds ?? 0);
                MaxDiagnostics.LogFailure(logger, ex, stage, failureCount, seconds);
                await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken);
            }
        }
    }
    private async Task<VoiceResult> RecognizeVoiceAsync(IncomingMaxMessage incoming, string url, CancellationToken ct)
    {
        var result = await voice!.RecognizeAsync(url, ct);
        if (!result.RefreshUrl && url.Length != 0) return result;
        try
        {
            var fresh = await max.RefreshAudioAsync(incoming.EventId["message:".Length..], incoming.UserId, ct);
            if (!string.IsNullOrEmpty(fresh) && fresh != url) return await voice.RecognizeAsync(fresh, ct);
        }
        catch (MaxRequestException ex)
        {
            logger.LogWarning("MAX voice refresh failed: http_status={Status}.", (int?)ex.StatusCode);
        }
        return result;
    }
}

public sealed class NotificationWorker(SqliteWorkspaceStore store, MaxClient max, MaxOptions options,
    TimeProvider clock, ILogger<NotificationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                var now = clock.GetUtcNow();
                foreach (var notice in await store.PendingNoticesAsync(stoppingToken))
                {
                    var owner = await store.GetAsync(notice.UserId, stoppingToken);
                    if (owner.Preferences.NotificationsEnabled)
                        await max.SendAsync(notice.UserId, notice.Text, stoppingToken);
                    await store.MarkNoticeDeliveredAsync(notice.Id, stoppingToken);
                }
                foreach (var state in await store.AllAsync(stoppingToken))
                {
                    if (!state.Preferences.NotificationsEnabled) continue;
                    var zone = Calendar.Zone(state.Preferences.TimeZoneId);
                    var localNow = TimeZoneInfo.ConvertTime(now, zone);
                    var localDay = DateOnly.FromDateTime(localNow.DateTime);
                    if (state.Preferences.DailyDigestAt is { } digestAt && TimeOnly.FromDateTime(localNow.DateTime) >= digestAt)
                    {
                        var digestKey = $"digest:{state.UserId}:{localDay:yyyy-MM-dd}";
                        if (!await store.WasProcessedAsync(digestKey, stoppingToken))
                        {
                            var dayStart = Calendar.At(localDay, TimeOnly.MinValue, zone);
                            var dayEnd = Calendar.At(localDay.AddDays(1), TimeOnly.MinValue, zone);
                            var today = Calendar.Expand(state.Events, dayStart, dayEnd, state.Preferences.TimeZoneId);
                            var digest = today.Length == 0 ? "На сегодня событий нет." : string.Join('\n', today.Select(e =>
                                $"{TimeZoneInfo.ConvertTime(e.Start, zone):HH:mm} {e.Title}"));
                            await max.SendAsync(state.UserId, "План дня:\n" + digest, stoppingToken);
                            await store.MarkProcessedAsync(digestKey, stoppingToken);
                        }
                    }
                    var events = Calendar.Expand(state.Events, now, now.AddDays(2), state.Preferences.TimeZoneId);
                    foreach (var item in events)
                    {
                        var due = item.Start.AddMinutes(-state.Preferences.ReminderMinutes);
                        if (due > now || item.Start <= now) continue;
                        var key = $"reminder:{state.UserId}:{item.Id}:{item.Start.ToUnixTimeSeconds()}";
                        if (await store.WasProcessedAsync(key, stoppingToken)) continue;
                        // Re-read before delivery: an edited event must not receive an obsolete reminder.
                        var current = await store.GetAsync(state.UserId, stoppingToken);
                        if (current.Revision != state.Revision) break;
                        var local = TimeZoneInfo.ConvertTime(item.Start, Calendar.Zone(state.Preferences.TimeZoneId));
                        await max.SendAsync(state.UserId, $"Напоминание: {item.Title}, {local:dd.MM HH:mm}.", stoppingToken);
                        await store.MarkProcessedAsync(key, stoppingToken);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is HttpRequestException or DomainException)
            { MaxDiagnostics.LogFailure(logger, ex, "deliver_reminder", 1, 30); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

public sealed class ScheduleSyncWorker(SqliteWorkspaceStore store, ILogger<ScheduleSyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            foreach (var state in await store.AllAsync(stoppingToken))
            {
                try { await store.GetAsync(state.UserId, stoppingToken); }
                catch (DomainException ex) { logger.LogWarning("Campus sync failed: {Code}", ex.Code); }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
