namespace Vyatgu.Time.Core;

public sealed class DomainException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public enum UserRole { Student, Teacher }
public enum TaskState { Todo, InProgress, Done, Cancelled }
public enum EventKind { Personal, Lesson, Work }
public enum RepeatFrequency { Daily, Weekly }

public sealed record RepeatRule(RepeatFrequency Frequency, int Interval, DateOnly Until,
    DayOfWeek[] Days, DateOnly[] Exceptions);

public sealed record WorkWindow(DayOfWeek Day, TimeOnly Start, TimeOnly End);
public sealed record Preferences(string TimeZoneId, UserRole[] Roles, WorkWindow[] Availability,
    int BreakMinutes = 0, int ReminderMinutes = 15, bool NotificationsEnabled = false,
    string? Group = null, string? Subgroup = null, string? TeacherId = null,
    TimeOnly? DailyDigestAt = null);

public sealed record StudyTask(Guid Id, string Title, string Category, string? Discipline,
    int EstimateMinutes, int Priority, DateTimeOffset? Deadline, bool Splittable,
    int MinimumBlockMinutes, Guid[] DependsOn, TaskState State = TaskState.Todo,
    RepeatRule? Repeat = null, Guid? SeriesId = null);

public sealed record CalendarEvent(Guid Id, string Title, DateTimeOffset Start, DateTimeOffset End,
    EventKind Kind, Guid? TaskId = null, bool Pinned = false, string? Discipline = null,
    string? Location = null, string? SourceId = null, RepeatRule? Repeat = null);

public sealed record Note(Guid Id, string Text, Guid? TaskId = null, Guid? EventId = null,
    string? Discipline = null);
public sealed record Decision(DateTimeOffset At, string Action, string Detail);
public sealed record ScheduleStatus(string Source, DateTimeOffset? LastSuccess, string? Error);

public sealed record Workspace(long UserId, long Revision, Preferences Preferences,
    List<StudyTask> Tasks, List<CalendarEvent> Events, List<Note> Notes,
    List<Decision> Decisions, ScheduleStatus Schedule)
{
    public FeedRule[] Subscriptions { get; init; } = [];

    public static Workspace Empty(long userId) => new(userId, 0,
        new Preferences("Europe/Moscow", [], []), [], [], [], [], new("manual-import", null, null));
}

public sealed record TimeRange(DateTimeOffset Start, DateTimeOffset End)
{
    public double Minutes => (End - Start).TotalMinutes;
    public bool Overlaps(TimeRange other) => Start < other.End && other.Start < End;
}
public sealed record Conflict(string Code, Guid[] EventIds, Guid? TaskId, string Message);
public sealed record Unscheduled(Guid TaskId, int MissingMinutes, string Reason);
public sealed record PlanResult(CalendarEvent[] Blocks, Unscheduled[] Unscheduled, Conflict[] Conflicts);
public sealed record DurationEstimate(int Minutes, int SampleCount, string Basis);

// Public mutation vocabulary. Source lessons can only enter through the synchronization boundary.
public sealed record ChangeRequest(string Action, StudyTask? Task = null, CalendarEvent? Event = null,
    Note? Note = null, Preferences? Preferences = null, Guid? TargetId = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null, Guid[]? TaskIds = null,
    DateOnly? OccurrenceDate = null, bool WholeSeries = false, StudyTask[]? NewTasks = null,
    WorkWindow[]? InitialHours = null, FeedRule? Feed = null);
public sealed record Proposal(Guid Id, long UserId, long ExpectedRevision, ChangeRequest Request,
    string Summary, DateTimeOffset ExpiresAt, Workspace Result, string Status = "pending");
public sealed record Preview(Proposal Proposal, Workspace Result, Conflict[] Conflicts, PlanResult? Plan = null);

public interface IWorkspaceStore
{
    Task<Workspace> GetAsync(long userId, CancellationToken cancellationToken);
    Task SaveProposalAsync(Proposal proposal, CancellationToken cancellationToken);
    Task<Proposal?> GetProposalAsync(long userId, Guid id, CancellationToken cancellationToken);
    Task<Workspace> ConfirmAsync(long userId, Guid id, DateTimeOffset now, CancellationToken cancellationToken);
    Task RejectAsync(long userId, Guid id, CancellationToken cancellationToken);
    Task SaveScheduleAsync(long userId, CalendarEvent[] lessons, string source,
        DateTimeOffset from, DateTimeOffset to, DateTimeOffset now, CancellationToken cancellationToken);
}
