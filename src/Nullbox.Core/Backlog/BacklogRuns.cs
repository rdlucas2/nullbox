using System.Text.Json.Serialization;

namespace Nullbox.Core.Backlog;

/// <summary>Where a run over existing mail stands.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BacklogRunStatus>))]
public enum BacklogRunStatus
{
    /// <summary>Working through its messages.</summary>
    Running,

    /// <summary>Held up by the hourly cap, the Jev budget or a credential; carries on by itself.</summary>
    Waiting,

    /// <summary>The kill switch is on; carries on once it's off.</summary>
    Paused,

    Completed,

    Cancelled,

    Failed,
}

/// <summary>
/// One run of the rule sets over mail that was already there (<see cref="Query"/>, a Gmail search). <see cref="Processed"/>
/// counts every message handled, failures included, so the run is done when it reaches <see cref="Total"/>.
/// </summary>
public sealed record BacklogRun(
    long Id,
    string Query,
    BacklogRunStatus Status,
    int Total,
    int Processed,
    int Failed,
    string? Note,
    DateTimeOffset CreatedUtc,
    DateTimeOffset UpdatedUtc,
    DateTimeOffset? FinishedUtc)
{
    public bool IsActive => Status is BacklogRunStatus.Running or BacklogRunStatus.Waiting or BacklogRunStatus.Paused;
}

/// <summary>A run can't start while another is still active.</summary>
public sealed class BacklogRunAlreadyActiveException(long activeRunId)
    : InvalidOperationException($"Run {activeRunId} is still going; cancel it or let it finish first.")
{
    public long ActiveRunId { get; } = activeRunId;
}

/// <summary>Runs over existing mail, with each run's message ids (oldest first) and how far it has got.</summary>
public interface IBacklogRunStore
{
    /// <summary>Starts a <see cref="BacklogRunStatus.Running"/> run over <paramref name="messageIds"/>, in the order given.</summary>
    /// <exception cref="BacklogRunAlreadyActiveException">Another run is still active.</exception>
    Task<BacklogRun> StartAsync(string query, IReadOnlyList<string> messageIds, CancellationToken cancellationToken = default);

    Task<BacklogRun?> GetAsync(long id, CancellationToken cancellationToken = default);

    /// <summary>The run that is running, waiting or paused, if any.</summary>
    Task<BacklogRun?> GetActiveAsync(CancellationToken cancellationToken = default);

    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<BacklogRun>> ListAsync(int limit = 10, CancellationToken cancellationToken = default);

    /// <summary>Up to <paramref name="count"/> message ids from the run's cursor on.</summary>
    Task<IReadOnlyList<string>> NextAsync(long id, int count, CancellationToken cancellationToken = default);

    /// <summary>Moves the cursor past one message and counts it, as failed when <paramref name="failed"/>.</summary>
    Task AdvanceAsync(long id, bool failed, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sets the status and note of an active run; <see cref="BacklogRun.FinishedUtc"/> is set for a finishing status.
    /// False, changing nothing, when the run is no longer active (cancelled meanwhile, say), so it can't be reopened.
    /// </summary>
    Task<bool> SetStatusAsync(long id, BacklogRunStatus status, string? note, CancellationToken cancellationToken = default);

    /// <summary>Cancels an active run. False when it wasn't active (or doesn't exist).</summary>
    Task<bool> CancelAsync(long id, CancellationToken cancellationToken = default);
}
