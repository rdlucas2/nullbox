using System.Collections.Concurrent;
using System.Globalization;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;

namespace Nullbox.Tests.Backlog;

/// <summary>An <see cref="IBackgroundJobClient"/> that records each job it is asked to create, with its state.</summary>
public sealed class RecordingJobClient : IBackgroundJobClient
{
    public ConcurrentQueue<(Job Job, IState State)> Created { get; } = new();

    /// <summary>Jobs created to run now (enqueued).</summary>
    public IReadOnlyList<Job> Enqueued => [.. Created.Where(c => c.State is EnqueuedState).Select(c => c.Job)];

    /// <summary>Jobs created to run later, with when.</summary>
    public IReadOnlyList<(Job Job, DateTime EnqueueAt)> Scheduled
        => [.. Created.Where(c => c.State is ScheduledState).Select(c => (c.Job, ((ScheduledState)c.State).EnqueueAt))];

    public string Create(Job job, IState state)
    {
        Created.Enqueue((job, state));
        return Created.Count.ToString(CultureInfo.InvariantCulture);
    }

    public bool ChangeState(string jobId, IState state, string expectedState) => true;
}
