using System.Collections.Concurrent;
using System.Net;
using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nullbox.Core.Backlog;
using Nullbox.Core.Inbox;
using Nullbox.Core.Jev;
using Nullbox.Core.Options;
using Nullbox.Core.Pipeline;
using Nullbox.Core.Rules;
using Nullbox.Tests.Inbox;
using Nullbox.Tests.Pipeline;
using Nullbox.Web.Backlog;

namespace Nullbox.Tests.Backlog;

public sealed class BacklogStepJobTests : IAsyncLifetime
{
    private readonly PipelineDb _db = new();
    private readonly RecordingJobClient _jobs = new();
    private readonly NullboxOptions _options = new();
    private readonly FailingProcessor _processor = new();

    public BacklogStepJobTests()
    {
        _options.Backlog.BatchSize = 2;
        _options.Pipeline.MaxMessagesPerHour = 100;
        _options.Backlog.ReservePercent = 5; // keep 5 of the 100 changes an hour for new mail
    }

    public Task InitializeAsync() => _db.InitializeAsync();

    public Task DisposeAsync() => _db.DisposeAsync();

    /// <summary>Processes messages in order; throws whatever <see cref="Fail"/> gives for a message.</summary>
    private sealed class FailingProcessor : IMessageProcessor
    {
        public ConcurrentQueue<string> Processed { get; } = new();

        public Func<string, Exception?> Fail { get; set; } = _ => null;

        /// <summary>Runs while a message is processed, e.g. to flip the kill switch mid-batch.</summary>
        public Func<string, Task> During { get; set; } = _ => Task.CompletedTask;

        public async Task ProcessAsync(string messageId, CancellationToken cancellationToken)
        {
            Processed.Enqueue(messageId);
            await During(messageId);
            if (Fail(messageId) is { } ex)
            {
                throw ex;
            }
        }
    }

    private BacklogStepJob Step() => new(
        _db.Backlogs(), _processor, _db.Log(), _db.Log(), _jobs, Options.Create(_options), _db.Time, NullLogger<BacklogStepJob>.Instance);

    private async Task<long> StartAsync(params string[] ids) => (await _db.Backlogs().StartAsync("in:inbox", ids)).Id;

    private async Task<BacklogRun> RunAsync(long id) => (await _db.Backlogs().GetAsync(id))!;

    private async Task SeedAppliedAsync(int count)
    {
        for (var i = 0; i < count; i++)
        {
            await _db.Log().RecordAsync(new DecisionRecord(
                $"applied-{i}", "promo-cleanup@v2", RuleSetMode.Live, DecisionOutcome.Applied, [], ["archive"], [], "jev", "{}", _db.Time.GetUtcNow()));
        }
    }

    private static long RunIdOf(Hangfire.Common.Job job) => Assert.IsType<long>(job.Args[0]);

    [Fact]
    public async Task A_step_processes_one_batch_in_order_and_queues_the_next()
    {
        var id = await StartAsync("a", "b", "c");

        await Step().ExecuteAsync(id, default);

        Assert.Equal(["a", "b"], _processor.Processed);
        var run = await RunAsync(id);
        Assert.Equal((2, BacklogRunStatus.Running), (run.Processed, run.Status));
        var next = Assert.Single(_jobs.Enqueued);
        Assert.Equal(typeof(BacklogStepJob), next.Type);
        Assert.Equal(id, RunIdOf(next));
    }

    [Fact]
    public async Task The_last_step_completes_the_run_and_queues_nothing()
    {
        var id = await StartAsync("a", "b");

        await Step().ExecuteAsync(id, default);

        var run = await RunAsync(id);
        Assert.Equal((2, BacklogRunStatus.Completed), (run.Processed, run.Status));
        Assert.NotNull(run.FinishedUtc);
        Assert.Empty(_jobs.Created);
    }

    [Fact]
    public async Task Near_the_hourly_cap_it_waits_without_processing()
    {
        var id = await StartAsync("a", "b", "c");
        await SeedAppliedAsync(95); // 100 - 95 - reserve 5 = no room

        await Step().ExecuteAsync(id, default);

        Assert.Empty(_processor.Processed);
        var run = await RunAsync(id);
        Assert.Equal((BacklogRunStatus.Waiting, 0), (run.Status, run.Processed));
        Assert.Contains("hourly cap", run.Note, StringComparison.Ordinal);
        var (job, at) = Assert.Single(_jobs.Scheduled);
        Assert.Equal(id, RunIdOf(job));
        Assert.Equal(_db.Time.GetUtcNow().UtcDateTime.AddMinutes(5), at);
    }

    [Fact]
    public async Task Headroom_smaller_than_a_batch_shrinks_the_batch()
    {
        _options.Backlog.BatchSize = 25;
        var id = await StartAsync("a", "b", "c");
        await SeedAppliedAsync(94); // room for one

        await Step().ExecuteAsync(id, default);

        Assert.Equal(["a"], _processor.Processed);
        Assert.Equal(BacklogRunStatus.Running, (await RunAsync(id)).Status);
    }

    [Fact]
    public async Task By_default_half_the_hourly_cap_is_left_for_new_mail()
    {
        var defaults = new NullboxOptions();
        _options.Backlog.ReservePercent = defaults.Backlog.ReservePercent;
        _options.Backlog.BatchSize = 25;
        var id = await StartAsync("a", "b", "c");
        await SeedAppliedAsync(49); // 100 - 49 - reserve 50 = room for one

        await Step().ExecuteAsync(id, default);
        Assert.Equal(["a"], _processor.Processed);

        await SeedAppliedAsync(50);
        await Step().ExecuteAsync(id, default);
        Assert.Equal(["a"], _processor.Processed);
        Assert.Equal(BacklogRunStatus.Waiting, (await RunAsync(id)).Status);
    }

    [Fact]
    public async Task The_kill_switch_turned_on_mid_batch_stops_the_rest_of_the_batch()
    {
        _processor.During = async m =>
        {
            if (m == "a")
            {
                await _db.Log().SetKillSwitchAsync(true);
            }
        };
        var id = await StartAsync("a", "b", "c");

        await Step().ExecuteAsync(id, default);

        Assert.Equal(["a"], _processor.Processed);
        var run = await RunAsync(id);
        Assert.Equal((BacklogRunStatus.Paused, 1), (run.Status, run.Processed));
        Assert.Single(_jobs.Scheduled);
        Assert.Equal(["b"], await _db.Backlogs().NextAsync(id, 1));
    }

    [Fact]
    public async Task Changes_made_by_new_mail_mid_batch_stop_the_batch_before_the_cap()
    {
        _processor.During = async m =>
        {
            if (m == "a")
            {
                await SeedAppliedAsync(95); // the inbox queue changed mail meanwhile
            }
        };
        var id = await StartAsync("a", "b", "c");

        await Step().ExecuteAsync(id, default);

        Assert.Equal(["a"], _processor.Processed);
        Assert.Equal((BacklogRunStatus.Waiting, 1), ((await RunAsync(id)).Status, (await RunAsync(id)).Processed));
    }

    [Fact]
    public async Task Cancelling_mid_batch_stops_the_rest_of_the_batch()
    {
        var id = await StartAsync("a", "b", "c");
        _processor.During = async m =>
        {
            if (m == "a")
            {
                await _db.Backlogs().CancelAsync(id);
            }
        };

        await Step().ExecuteAsync(id, default);

        Assert.Equal(["a"], _processor.Processed);
        Assert.Equal(BacklogRunStatus.Cancelled, (await RunAsync(id)).Status);
        Assert.Empty(_jobs.Created);
    }

    [Fact]
    public async Task A_run_cancelled_while_a_message_waits_on_the_jev_budget_stays_cancelled()
    {
        var id = await StartAsync("a", "b");
        _processor.During = _ => _db.Backlogs().CancelAsync(id);
        _processor.Fail = _ => new JevBudgetExceededException("Daily Jev budget used up", _db.Time.GetUtcNow().AddHours(3));

        await Step().ExecuteAsync(id, default);

        Assert.Equal(BacklogRunStatus.Cancelled, (await RunAsync(id)).Status);
        Assert.Null(await _db.Backlogs().GetActiveAsync());
        Assert.Empty(_jobs.Created);
    }

    [Fact]
    public async Task Status_changes_do_not_reopen_a_finished_run()
    {
        var id = await StartAsync("a");
        await _db.Backlogs().CancelAsync(id);

        Assert.False(await _db.Backlogs().SetStatusAsync(id, BacklogRunStatus.Waiting, "hourly cap"));
        Assert.False(await _db.Backlogs().SetStatusAsync(id, BacklogRunStatus.Completed, null));
        Assert.Equal(BacklogRunStatus.Cancelled, (await RunAsync(id)).Status);
    }

    [Fact]
    public async Task With_the_kill_switch_on_it_pauses_and_carries_on_once_it_is_off()
    {
        var id = await StartAsync("a", "b", "c");
        await _db.Log().SetKillSwitchAsync(true);

        await Step().ExecuteAsync(id, default);

        Assert.Empty(_processor.Processed);
        var paused = await RunAsync(id);
        Assert.Equal(BacklogRunStatus.Paused, paused.Status);
        Assert.Contains("kill switch", paused.Note, StringComparison.OrdinalIgnoreCase);
        Assert.Single(_jobs.Scheduled);

        await _db.Log().SetKillSwitchAsync(false);
        await Step().ExecuteAsync(id, default);

        Assert.Equal(["a", "b"], _processor.Processed);
        var resumed = await RunAsync(id);
        Assert.Equal((BacklogRunStatus.Running, null), (resumed.Status, resumed.Note));
    }

    [Fact]
    public async Task A_used_up_jev_budget_waits_until_the_retry_time_without_advancing()
    {
        var retryAt = _db.Time.GetUtcNow().AddHours(3);
        _processor.Fail = _ => new JevBudgetExceededException("Daily Jev budget used up", retryAt);
        var id = await StartAsync("a", "b");

        await Step().ExecuteAsync(id, default);

        var run = await RunAsync(id);
        Assert.Equal((BacklogRunStatus.Waiting, 0, 0), (run.Status, run.Processed, run.Failed));
        Assert.Contains("Daily Jev budget used up", run.Note, StringComparison.Ordinal);
        Assert.Equal(retryAt.UtcDateTime, Assert.Single(_jobs.Scheduled).EnqueueAt);
        Assert.Equal(["a"], await _db.Backlogs().NextAsync(id, 1));
    }

    [Fact]
    public async Task A_message_gone_from_gmail_is_poison_and_the_run_moves_on()
    {
        _processor.Fail = m => m == "a" ? new Google.GoogleApiException("gmail", "Not Found") { HttpStatusCode = HttpStatusCode.NotFound } : null;
        var id = await StartAsync("a", "b");

        await Step().ExecuteAsync(id, default);

        Assert.Contains(await _db.Log().ListPoisonAsync(), p => p.MessageId == "a");
        var run = await RunAsync(id);
        Assert.Equal((2, 1, BacklogRunStatus.Completed), (run.Processed, run.Failed, run.Status));
    }

    [Fact]
    public async Task Other_failures_count_as_failed_and_the_run_moves_on()
    {
        _processor.Fail = m => m == "a" ? new InvalidOperationException("boom") : null;
        var id = await StartAsync("a", "b", "c");

        await Step().ExecuteAsync(id, default);

        Assert.Equal(["a", "b"], _processor.Processed);
        var run = await RunAsync(id);
        Assert.Equal((2, 1, BacklogRunStatus.Running), (run.Processed, run.Failed, run.Status));
        Assert.Empty(await _db.Log().ListPoisonAsync());
    }

    [Fact]
    public async Task A_cancelled_run_does_nothing()
    {
        var id = await StartAsync("a", "b");
        await _db.Backlogs().CancelAsync(id);

        await Step().ExecuteAsync(id, default);

        Assert.Empty(_processor.Processed);
        Assert.Empty(_jobs.Created);
        Assert.Equal(BacklogRunStatus.Cancelled, (await RunAsync(id)).Status);
    }

    private BacklogLauncher Launcher(FakeInboxGmail gmail)
        => new(new BacklogPlanner(gmail, _db.RuleSets(), _db.Log(), Options.Create(_options)), _db.Backlogs(), _jobs);

    [Fact]
    public async Task Start_refuses_too_many_and_empty_searches_and_queues_the_first_step()
    {
        _options.Backlog.MaxMessages = 2;
        var gmail = new FakeInboxGmail { Search = q => q == "big" ? ["x3", "x2", "x1"] : q == "none" ? [] : ["n2", "n1"] };

        await Assert.ThrowsAsync<BacklogTooManyException>(() => Launcher(gmail).StartAsync("big", default));
        var empty = await Assert.ThrowsAsync<InvalidOperationException>(() => Launcher(gmail).StartAsync("none", default));
        Assert.Equal("No messages match.", empty.Message);
        Assert.Empty(_jobs.Created);

        var run = await Launcher(gmail).StartAsync("in:inbox", default);

        Assert.Equal(["n1", "n2"], await _db.Backlogs().NextAsync(run.Id, 5));
        Assert.Equal(run.Id, RunIdOf(Assert.Single(_jobs.Enqueued)));
        await Assert.ThrowsAsync<BacklogRunAlreadyActiveException>(() => Launcher(gmail).StartAsync("in:inbox", default));
    }

    [Fact]
    public async Task The_resumer_queues_a_step_for_the_active_run_only()
    {
        var finished = await StartAsync("a");
        await _db.Backlogs().SetStatusAsync(finished, BacklogRunStatus.Completed, null);
        var services = new ServiceCollection()
            .AddScoped<IBacklogRunStore>(_ => _db.Backlogs())
            .AddSingleton<IBackgroundJobClient>(_jobs)
            .BuildServiceProvider();
        var resumer = new BacklogResumer(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BacklogResumer>.Instance);

        await resumer.StartAsync(default);
        Assert.Empty(_jobs.Created);

        var active = await StartAsync("b");
        await _db.Backlogs().SetStatusAsync(active, BacklogRunStatus.Waiting, "hourly cap");
        await resumer.StartAsync(default);

        Assert.Equal(active, RunIdOf(Assert.Single(_jobs.Enqueued)));
    }
}
