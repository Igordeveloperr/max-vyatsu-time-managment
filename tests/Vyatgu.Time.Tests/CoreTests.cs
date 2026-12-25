using Vyatgu.Time.Core;
using Xunit;

namespace Vyatgu.Time.Tests;

public class CoreTests
{
    internal static readonly DateTimeOffset Start = new(2026, 12, 28, 9, 0, 0, TimeSpan.FromHours(3));
    internal static Workspace Workspace() => Core.Workspace.Empty(42) with
    {
        Preferences = new("Europe/Moscow", [UserRole.Student, UserRole.Teacher],
            Enum.GetValues<DayOfWeek>().Select(d => new WorkWindow(d, new(9, 0), new(18, 0))).ToArray())
    };
    internal static StudyTask TaskItem(int minutes = 120, bool split = true) => new(Guid.NewGuid(),
        "Лабораторная", "lab", "Базы данных", minutes, 3, Start.AddHours(9), split, 30, []);
    internal static CalendarEvent Event(int start, int end, EventKind kind = EventKind.Personal) =>
        new(Guid.NewGuid(), "Занято", Start.AddHours(start), Start.AddHours(end), kind);

    [Fact]
    public void FreeWindowsMergeOverlappingBusyEvents()
    {
        var state = Workspace() with { Events = [Event(1, 3), Event(2, 4)] };
        var free = Calendar.Free(state, Start, Start.AddHours(9));
        Assert.Equal([new TimeRange(Start, Start.AddHours(1)), new(Start.AddHours(4), Start.AddHours(9))], free);
    }

    [Fact]
    public void PlannerSplitsAroundEventsWithoutChangingExistingPlan()
    {
        var task = TaskItem(180);
        var existing = Event(1, 3);
        var state = Workspace() with { Tasks = [task], Events = [existing] };
        var plan = Planner.Build(state, Start, Start.AddHours(5));
        Assert.Empty(plan.Unscheduled);
        Assert.Equal(180, plan.Blocks.Sum(b => (b.End - b.Start).TotalMinutes));
        Assert.DoesNotContain(plan.Blocks, b => new TimeRange(b.Start, b.End).Overlaps(new(existing.Start, existing.End)));
        Assert.Single(state.Events);
    }

    [Fact]
    public void UnsplittableTaskIsNotPartiallyScheduled()
    {
        var task = TaskItem(180, false);
        var plan = Planner.Build(Workspace() with { Tasks = [task], Events = [Event(1, 3)] }, Start, Start.AddHours(5));
        Assert.Empty(plan.Blocks);
        Assert.Equal(180, Assert.Single(plan.Unscheduled).MissingMinutes);
    }

    [Fact]
    public void ExistingAllocationIsNotScheduledTwice()
    {
        var task = TaskItem(120);
        var state = Workspace() with { Tasks = [task], Events = [Event(0, 2, EventKind.Work) with { TaskId = task.Id }] };
        Assert.Empty(Planner.Build(state, Start, Start.AddHours(9)).Blocks);
    }

    [Fact]
    public void DependenciesAreScheduledFirstEvenWhenLowerPriority()
    {
        var prerequisite = TaskItem(60) with { Priority = 0 };
        var dependent = TaskItem(60) with { Priority = 5, DependsOn = [prerequisite.Id] };
        var plan = Planner.Build(Workspace() with { Tasks = [dependent, prerequisite] }, Start, Start.AddHours(9));
        Assert.True(plan.Blocks.Single(b => b.TaskId == prerequisite.Id).End <=
            plan.Blocks.Single(b => b.TaskId == dependent.Id).Start);
    }

    [Fact]
    public void UnscheduledDependencyBlocksDependent()
    {
        var prerequisite = TaskItem(600);
        var dependent = TaskItem(60) with { DependsOn = [prerequisite.Id] };
        var plan = Planner.Build(Workspace() with { Tasks = [dependent, prerequisite] }, Start, Start.AddHours(2));
        Assert.DoesNotContain(plan.Blocks, b => b.TaskId == dependent.Id);
        Assert.Equal(2, plan.Unscheduled.Length);
    }

    [Fact]
    public void MedianUsesCompletedSimilarTasksOncePerTask()
    {
        var state = Workspace() with { Tasks = [TaskItem(30) with { State = TaskState.Done },
            TaskItem(90) with { State = TaskState.Done }, TaskItem(999),
            TaskItem(1000) with { Category = "other", State = TaskState.Done }] };
        Assert.Equal(new DurationEstimate(60, 2, "Медиана подтверждённых оценок завершённых похожих задач; не фактическое время."),
            Planner.Estimate(state, "lab", "Базы данных"));
    }

    [Fact]
    public void StatisticsDoNotDoubleCountConcurrentLessons()
    {
        var state = Workspace() with { Events = [Event(0, 2, EventKind.Lesson), Event(0, 2, EventKind.Lesson)] };
        var statistics = Analytics.Calculate(state, Start, Start.AddHours(9), Start);
        Assert.Equal(120, statistics.LessonMinutes);
        Assert.Equal(120, statistics.BusyMinutes);
        Assert.Equal(420, statistics.FreeMinutes);
    }

    [Fact]
    public void AdjacentEventsAreNotConflicts()
    {
        var state = Workspace() with { Events = [Event(0, 1), Event(1, 2)] };
        Assert.Empty(Calendar.Conflicts(state, Start, Start.AddHours(3)));
    }

    [Fact]
    public void RepeatExceptionSkipsOnlyOneOccurrence()
    {
        var item = Event(0, 1) with { Repeat = new(RepeatFrequency.Daily, 1, new(2027, 1, 1), [], [new(2026, 12, 29)]) };
        var events = Calendar.Expand([item], Start, Start.AddDays(4), "Europe/Moscow");
        Assert.Equal(3, events.Length);
        Assert.DoesNotContain(events, e => e.Start.Day == 29);
    }

    [Fact]
    public void WeeklyRepeatUsesCalendarWeeks()
    {
        var rule = new RepeatRule(RepeatFrequency.Weekly, 2, new(2027, 2, 1), [DayOfWeek.Monday], []);
        Assert.False(Calendar.Occurs(new(2027, 1, 4), new(2026, 12, 30), rule));
        Assert.True(Calendar.Occurs(new(2027, 1, 11), new(2026, 12, 30), rule));
    }

    [Fact]
    public void CyclicDependencyIsRejected()
    {
        var first = TaskItem();
        var second = TaskItem() with { DependsOn = [first.Id] };
        Assert.Throws<DomainException>(() => WorkspaceEditor.Apply(Workspace() with { Tasks = [first, second] },
            new("task.upsert", Task: first with { DependsOn = [second.Id] })));
    }

    [Fact]
    public void OfficialLessonsCannotBeDeletedByUser()
    {
        var lesson = Event(0, 1, EventKind.Lesson);
        Assert.Throws<DomainException>(() => WorkspaceEditor.Apply(Workspace() with { Events = [lesson] },
            new("event.delete", TargetId: lesson.Id)));
    }

    [Fact]
    public void NoAvailabilityDoesNotMeanAllDayAvailable()
    {
        Assert.Empty(Calendar.Free(Core.Workspace.Empty(42), Start, Start.AddHours(9)));
    }

    [Fact]
    public void RecurringTasksHaveSeparateCompletionStates()
    {
        var task = TaskItem() with { Repeat = new(RepeatFrequency.Daily, 1, new(2026, 12, 30), [], []) };
        var state = WorkspaceEditor.Apply(Workspace(), new("task.upsert", Task: task));
        Assert.Equal(3, state.Tasks.Count);
        var updated = WorkspaceEditor.Apply(state, new("task.upsert", Task: task with { State = TaskState.Done }));
        Assert.Equal(2, updated.Tasks.Count(t => t.State == TaskState.Todo));
    }

    [Fact]
    public void FullAllowedHorizonWorksWithBreakBuffer()
    {
        Assert.NotEmpty(Calendar.Free(Workspace(), Start, Start.AddDays(93)));
    }
}
