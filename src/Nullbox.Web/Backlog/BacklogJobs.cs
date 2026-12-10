using Hangfire;
using Microsoft.Extensions.Options;
using Nullbox.Core.Backlog;
using Nullbox.Core.Inbox;
using Nullbox.Core.Options;
using Nullbox.Core.Pipeline;
using Nullbox.Web.Inbox;

namespace Nullbox.Web.Backlog;

/// <summary>The search matches more messages than one run may take (<see cref="BacklogSettings.MaxMessages"/>).</summary>
public sealed class BacklogTooManyException(int max) : InvalidOperationException($"More than {max} messages match; narrow the search.")
{
    public int Max { get; } = max;
}

/// <summary>Starts a run over existing mail: checks the search again, saves the run, and queues its first step.</summary>
public sealed class BacklogLauncher(BacklogPlanner planner, IBacklogRunStore runs, IBackgroundJobClient jobs)
{
    public const string NoMatchesMessage = "No messages match.";

    /// <exception cref="BacklogTooManyException">The search matches too many messages.</exception>
    /// <exception cref="InvalidOperationException">Nothing matches (<see cref="NoMatchesMessage"/>).</exception>
    /// <exception cref="BacklogRunAlreadyActiveException">Another run is still going.</exception>
    public async Task<BacklogRun> StartAsync(string query, CancellationToken cancellationToken)
    {
        var check = await planner.CheckAsync(query, cancellationToken);
        if (check.TooMany)
        {
            throw new BacklogTooManyException(planner.MaxMessages);
        }

        if (check.Matched == 0)
        {
            throw new InvalidOperationException(NoMatchesMessage);
        }

        var run = await runs.StartAsync(check.Query, check.MessageIds, cancellationToken);
        BacklogStepJob.Enqueue(jobs, run.Id);
        return run;
    }
}

/// <summary>
/// One step of a run over existing mail: up to <see cref="BacklogSettings.BatchSize"/> messages through the normal
/// pipeline (<see cref="IMessageProcessor"/>), then the next step is queued. A step never lets the hourly cap be met, so
/// no message is recorded as held back by it; it waits instead, and pauses while the kill switch is on. A Jev budget or
/// credential problem makes the run wait for it without moving on. Steps never overlap.
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
[AutomaticRetry(Attempts = 0, LogEvents = true, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
public sealed class BacklogStepJob(
    IBacklogRunStore runs,
    IMessageProcessor processor,
    IDecisionLog log,
    IPipelineSettingsStore settings,
    IBackgroundJobClient jobs,
    IOptions<NullboxOptions> options,
    TimeProvider time,
    ILogger<BacklogStepJob> logger)
{
    public const string KillSwitchNote = "The kill switch is on.";

    public static void Enqueue(IBackgroundJobClient jobs, long runId)
        => jobs.Enqueue<BacklogStepJob>(job => job.ExecuteAsync(runId, CancellationToken.None));

    public async Task ExecuteAsync(long runId, CancellationToken cancellationToken)
    {
        var backlog = options.Value.Backlog;
        var pipeline = options.Value.Pipeline;
        var wait = TimeSpan.FromMinutes(Math.Max(1, backlog.WaitMinutes));
        int? allowed = null; // this step's batch: at most BatchSize, and no more than the cap had room for when it began

        // The run, the kill switch and the cap are looked at again before every message: any of them can change while
        // one is processed, and a message that met the kill switch or the cap would be recorded as held back for good.
        for (var handled = 0; allowed is null || handled < allowed; handled++)
        {
            if (await runs.GetAsync(runId, cancellationToken) is not { IsActive: true } run)
            {
                return; // cancelled meanwhile
            }

            if (pipeline.KillSwitch || await settings.GetKillSwitchAsync(cancellationToken))
            {
                await HoldAsync(runId, BacklogRunStatus.Paused, KillSwitchNote, time.GetUtcNow() + wait, cancellationToken);
                return;
            }

            var headroom = await HeadroomAsync(cancellationToken);
            if (headroom <= 0)
            {
                var note = $"Waiting for room under the hourly cap: a run uses at most {RunShare} of the {pipeline.MaxMessagesPerHour} changes an hour, leaving the rest for new mail.";
                await HoldAsync(runId, BacklogRunStatus.Waiting, note, time.GetUtcNow() + wait, cancellationToken);
                return;
            }

            allowed ??= Math.Min(Math.Max(1, backlog.BatchSize), headroom);
            if (run.Processed >= run.Total || await runs.NextAsync(runId, 1, cancellationToken) is not [var messageId])
            {
                break;
            }

            try
            {
                await processor.ProcessAsync(messageId, cancellationToken);
                await runs.AdvanceAsync(runId, failed: false, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ProcessMessageJob.DeferUntil(ex, time.GetUtcNow(), pipeline.AuthRetryDelay) is { } at)
            {
                await HoldAsync(runId, BacklogRunStatus.Waiting, ex.Message, at, cancellationToken);
                return;
            }
            catch (Exception ex) when (ProcessMessageJob.IsPermanent(ex))
            {
                await log.MarkPoisonAsync(messageId, Describe(ex), time.GetUtcNow(), cancellationToken);
                await runs.AdvanceAsync(runId, failed: true, cancellationToken);
                logger.LogWarning("Run {RunId}: message {MessageId} can't be processed and was recorded as poison", runId, messageId);
            }
            catch (Exception ex)
            {
                await log.RecordFailureAsync(messageId, Describe(ex), time.GetUtcNow(), cancellationToken);
                await runs.AdvanceAsync(runId, failed: true, cancellationToken);
                logger.LogWarning(ex, "Run {RunId}: message {MessageId} failed; the run moves on", runId, messageId);
            }
        }

        if (await runs.GetAsync(runId, cancellationToken) is not { IsActive: true } after)
        {
            return; // cancelled meanwhile
        }

        if (after.Processed >= after.Total)
        {
            if (await runs.SetStatusAsync(runId, BacklogRunStatus.Completed, null, cancellationToken))
            {
                logger.LogInformation("Run {RunId} finished: {Processed} message(s), {Failed} failed", runId, after.Processed, after.Failed);
            }

            return;
        }

        if (await runs.SetStatusAsync(runId, BacklogRunStatus.Running, null, cancellationToken))
        {
            Enqueue(jobs, runId);
        }
    }

    /// <summary>How many of <see cref="PipelineSettings.MaxMessagesPerHour"/> a run may use; the rest is kept for new mail.</summary>
    private int RunShare
    {
        get
        {
            var cap = options.Value.Pipeline.MaxMessagesPerHour;
            var reserve = (int)Math.Ceiling(cap * Math.Clamp(options.Value.Backlog.ReservePercent, 0, 100) / 100.0);
            return cap - reserve;
        }
    }

    /// <summary>Changes a run may still make this hour: its share of the cap, less every change made in the last hour.</summary>
    private async Task<int> HeadroomAsync(CancellationToken cancellationToken)
        => RunShare - await log.CountAppliedSinceAsync(time.GetUtcNow().AddHours(-1), cancellationToken);

    /// <summary>Sets a waiting or paused status and looks again at <paramref name="until"/>, unless the run has finished meanwhile.</summary>
    private async Task HoldAsync(long runId, BacklogRunStatus status, string note, DateTimeOffset until, CancellationToken cancellationToken)
    {
        if (!await runs.SetStatusAsync(runId, status, note, cancellationToken))
        {
            return; // cancelled meanwhile: don't bring it back
        }

        jobs.Schedule<BacklogStepJob>(job => job.ExecuteAsync(runId, CancellationToken.None), until);
        logger.LogInformation("Run {RunId} {Status} until {Until:u}", runId, status, until);
    }

    private static string Describe(Exception ex) => $"{ex.GetType().Name}: {ex.Message}";
}

/// <summary>
/// On start, queues a step for a run left active (say, the app restarted, or the job storage was replaced), so it
/// carries on rather than staying "running" for good. Steps never overlap, so a duplicate is harmless.
/// </summary>
public sealed class BacklogResumer(IServiceScopeFactory scopes, ILogger<BacklogResumer> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (await scope.ServiceProvider.GetRequiredService<IBacklogRunStore>().GetActiveAsync(cancellationToken) is { } run)
        {
            BacklogStepJob.Enqueue(scope.ServiceProvider.GetRequiredService<IBackgroundJobClient>(), run.Id);
            logger.LogInformation("Resuming run {RunId} ({Processed} of {Total} done)", run.Id, run.Processed, run.Total);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
