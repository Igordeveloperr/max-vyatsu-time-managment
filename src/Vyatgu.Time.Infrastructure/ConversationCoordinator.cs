using Vyatgu.Time.Core;

namespace Vyatgu.Time.Infrastructure;

public sealed record ChatTurn(string Role, string Content);
public sealed record ConversationState(List<ChatTurn> History, Guid? PendingProposalId = null,
    string? Wizard = null, UserRole[]? DraftRoles = null, DateTimeOffset UpdatedAt = default,
    string? LastInput = null, string? LastReply = null, long LastRevision = -1,
    ChangeRequest? DraftChange = null, WeekView? LastWeek = null, AssistantScreen? LastScreen = null,
    Guid? LastConfirmation = null);

public sealed class ConversationCoordinator(SqliteWorkspaceStore store, TimeProvider clock)
{
    private sealed class Entry { public SemaphoreSlim Gate { get; } = new(1, 1); public int References; }
    private readonly Dictionary<long, Entry> entries = [];

    public async Task<IDisposable> LockAsync(long userId, CancellationToken ct)
    {
        Entry entry;
        lock (entries)
        {
            if (!entries.TryGetValue(userId, out entry!)) entries[userId] = entry = new();
            entry.References++;
        }
        try { await entry.Gate.WaitAsync(ct); }
        catch { ReleaseReference(userId, entry); throw; }
        return new Lease(() => { entry.Gate.Release(); ReleaseReference(userId, entry); });
    }

    private void ReleaseReference(long userId, Entry entry)
    {
        lock (entries)
        {
            if (--entry.References == 0) { entries.Remove(userId); entry.Gate.Dispose(); }
        }
    }
    private sealed class Lease(Action release) : IDisposable
    {
        private Action? callback = release;
        public void Dispose() => Interlocked.Exchange(ref callback, null)?.Invoke();
    }

    public async Task<ConversationState> GetAsync(long userId, CancellationToken ct)
    {
        var json = await store.GetRuntimeAsync("conversation:" + userId, ct);
        if (json is null) return new([]);
        var state = JsonDefaults.Deserialize<ConversationState>(json);
        return state.UpdatedAt.AddMinutes(30) > clock.GetUtcNow() ? state : new([]);
    }

    public Task SaveAsync(long userId, ConversationState state, CancellationToken ct) =>
        store.SetRuntimeAsync("conversation:" + userId, JsonDefaults.Serialize(state with
        { UpdatedAt = clock.GetUtcNow(), History = state.History.TakeLast(6).Select(t =>
            t with { Content = t.Content.Length > 1200 ? t.Content[..1200] : t.Content }).ToList() }), ct);
}
