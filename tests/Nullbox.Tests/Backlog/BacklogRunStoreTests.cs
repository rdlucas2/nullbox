using Nullbox.Core.Backlog;
using Nullbox.Tests.Pipeline;

namespace Nullbox.Tests.Backlog;

public sealed class BacklogRunStoreTests : IAsyncLifetime
{
    private readonly PipelineDb _db = new();

    public Task InitializeAsync() => _db.InitializeAsync();

    public Task DisposeAsync() => _db.DisposeAsync();

    [Fact]
    public async Task Start_keeps_the_ids_in_order_and_Next_reads_from_the_cursor()
    {
        var run = await _db.Backlogs().StartAsync("in:inbox", ["a", "b", "c"]);

        Assert.Equal(["a", "b"], await _db.Backlogs().NextAsync(run.Id, 2));
        await _db.Backlogs().AdvanceAsync(run.Id, failed: false);

        Assert.Equal(["b", "c"], await _db.Backlogs().NextAsync(run.Id, 5));
        var after = await _db.Backlogs().GetAsync(run.Id);
        Assert.Equal((1, 3, BacklogRunStatus.Running, "in:inbox"), (after!.Processed, after.Total, after.Status, after.Query));
    }

    [Fact]
    public async Task Advance_counts_failures()
    {
        var run = await _db.Backlogs().StartAsync("in:inbox", ["a", "b", "c"]);

        await _db.Backlogs().AdvanceAsync(run.Id, failed: true);
        await _db.Backlogs().AdvanceAsync(run.Id, failed: false);

        var after = await _db.Backlogs().GetAsync(run.Id);
        Assert.Equal((2, 1), (after!.Processed, after.Failed));
        Assert.Equal(["c"], await _db.Backlogs().NextAsync(run.Id, 5));
    }

    [Fact]
    public async Task Only_one_run_is_active_at_a_time()
    {
        var first = await _db.Backlogs().StartAsync("in:inbox", ["a"]);

        var refused = await Assert.ThrowsAsync<BacklogRunAlreadyActiveException>(() => _db.Backlogs().StartAsync("in:inbox", ["b"]));
        Assert.Equal(first.Id, refused.ActiveRunId);

        await _db.Backlogs().SetStatusAsync(first.Id, BacklogRunStatus.Completed, null);
        var second = await _db.Backlogs().StartAsync("in:inbox", ["b"]);
        Assert.NotEqual(first.Id, second.Id);
    }

    [Theory]
    [InlineData(BacklogRunStatus.Waiting)]
    [InlineData(BacklogRunStatus.Paused)]
    public async Task A_waiting_or_paused_run_is_still_active(BacklogRunStatus status)
    {
        var run = await _db.Backlogs().StartAsync("in:inbox", ["a"]);

        await _db.Backlogs().SetStatusAsync(run.Id, status, "hourly cap");

        var active = await _db.Backlogs().GetActiveAsync();
        Assert.Equal((run.Id, status, "hourly cap"), (active!.Id, active.Status, active.Note));
        Assert.Null(active.FinishedUtc);
    }

    [Fact]
    public async Task Cancel_finishes_an_active_run_and_is_refused_after()
    {
        var run = await _db.Backlogs().StartAsync("in:inbox", ["a"]);
        _db.Time.Advance(TimeSpan.FromMinutes(3));

        Assert.True(await _db.Backlogs().CancelAsync(run.Id));

        var after = await _db.Backlogs().GetAsync(run.Id);
        Assert.Equal(BacklogRunStatus.Cancelled, after!.Status);
        Assert.Equal(_db.Time.GetUtcNow(), after.FinishedUtc);
        Assert.Null(await _db.Backlogs().GetActiveAsync());
        Assert.False(await _db.Backlogs().CancelAsync(run.Id));
    }

    [Fact]
    public async Task List_is_newest_first()
    {
        var first = await _db.Backlogs().StartAsync("older", ["a"]);
        await _db.Backlogs().SetStatusAsync(first.Id, BacklogRunStatus.Completed, null);
        var second = await _db.Backlogs().StartAsync("newer", ["b"]);

        Assert.Equal([second.Id, first.Id], (await _db.Backlogs().ListAsync()).Select(r => r.Id));
    }
}
