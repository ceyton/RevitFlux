using System;
using System.Collections.Generic;
using System.Linq;

namespace RevitFlux.Core.Tasks;

/// <summary>The stages one change goes through, in order.</summary>
public enum TaskStage
{
    /// <summary>Which model, view and connection the request is bound to.</summary>
    Resolve,
    Plan,
    Preview,
    Authorize,
    Execute,
    Verify,
    Recover
}

public enum StepState { Done, Failed, Skipped }

public sealed class TaskStep
{
    public TaskStep(TaskStage stage, StepState state, string text, DateTime atUtc)
    {
        Stage = stage; State = state; Text = text; AtUtc = atUtc;
    }

    public TaskStage Stage { get; }
    public StepState State { get; }
    public string Text { get; }
    public DateTime AtUtc { get; }

    /// <summary>The stage as the status panel names it.</summary>
    public string Label => Stage switch
    {
        TaskStage.Resolve => "Scope",
        TaskStage.Authorize => "Approval",
        TaskStage.Execute => "Run",
        TaskStage.Verify => "Check",
        TaskStage.Recover => "Undo",
        _ => Stage.ToString()
    };

    public override string ToString() => $"{Label}: {Text}";
}

/// <summary>
/// What happened to each task, step by step, across calls: a preview and the later apply of the
/// same plan share a key (the plan digest), so the panel shows plan, preview, approval, run and
/// check as one story. Memory only, bounded; never sent to the assistant.
/// </summary>
public sealed class TaskTrail
{
    public const int MaxTasks = 40;
    public const int MaxSteps = 20;

    private readonly object _lock = new object();
    private readonly List<(string Key, List<TaskStep> Steps)> _tasks = new List<(string, List<TaskStep>)>();

    /// <summary>Adds steps to the task under <paramref name="key"/> (new or continued) and
    /// returns its whole trail.</summary>
    public IReadOnlyList<TaskStep> Append(string key, IEnumerable<TaskStep> steps)
    {
        lock (_lock)
        {
            var i = _tasks.FindIndex(t => t.Key == key);
            List<TaskStep> list;
            if (i >= 0)
            {
                list = _tasks[i].Steps;
                _tasks.RemoveAt(i);
            }
            else list = new List<TaskStep>();
            list.AddRange(steps);
            if (list.Count > MaxSteps) list.RemoveRange(0, list.Count - MaxSteps);
            // Most recently touched last; the oldest task goes first.
            _tasks.Add((key, list));
            if (_tasks.Count > MaxTasks) _tasks.RemoveAt(0);
            return list.ToList();
        }
    }

    public IReadOnlyList<TaskStep> Steps(string key)
    {
        lock (_lock)
        {
            var i = _tasks.FindIndex(t => t.Key == key);
            return i >= 0 ? _tasks[i].Steps.ToList() : (IReadOnlyList<TaskStep>)Array.Empty<TaskStep>();
        }
    }

    /// <summary>Approval texts the session writes: a refusal is a failed approval step.</summary>
    public static StepState ApprovalState(string text) =>
        text.StartsWith("You declined", StringComparison.Ordinal) || text.StartsWith("Not confirmed", StringComparison.Ordinal)
            ? StepState.Failed
            : StepState.Done;
}
