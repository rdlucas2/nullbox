using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Nullbox.Core.Backlog;

namespace Nullbox.Data.Backlog;

/// <summary><see cref="IBacklogRunStore"/> over EF Core (<c>backlog_runs</c>).</summary>
public sealed class EfBacklogRunStore(NullboxDbContext db, TimeProvider time) : IBacklogRunStore
{
    /// <summary>Notes are for people; longer ones are cut.</summary>
    public const int MaxNoteLength = 500;

    private static readonly BacklogRunStatus[] Active = [BacklogRunStatus.Running, BacklogRunStatus.Waiting, BacklogRunStatus.Paused];

    public async Task<BacklogRun> StartAsync(string query, IReadOnlyList<string> messageIds, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentNullException.ThrowIfNull(messageIds);
        if (await ActiveRowAsync(cancellationToken) is { } active)
        {
            throw new BacklogRunAlreadyActiveException(active.Id);
        }

        var now = time.GetUtcNow().UtcDateTime;
        var row = new BacklogRunRow
        {
            Query = query,
            Status = BacklogRunStatus.Running,
            MessageIdsJson = JsonSerializer.Serialize(messageIds),
            Total = messageIds.Count,
            CreatedUtc = now,
            UpdatedUtc = now,
        };
        db.BacklogRuns.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        return ToRun(row);
    }

    public async Task<BacklogRun?> GetAsync(long id, CancellationToken cancellationToken = default)
        => await db.BacklogRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken) is { } row ? ToRun(row) : null;

    public async Task<BacklogRun?> GetActiveAsync(CancellationToken cancellationToken = default)
        => await ActiveRowAsync(cancellationToken) is { } row ? ToRun(row) : null;

    public async Task<IReadOnlyList<BacklogRun>> ListAsync(int limit = 10, CancellationToken cancellationToken = default)
    {
        var rows = await db.BacklogRuns.AsNoTracking().OrderByDescending(r => r.Id).Take(Math.Clamp(limit, 1, 100)).ToListAsync(cancellationToken);
        return [.. rows.Select(ToRun)];
    }

    public async Task<IReadOnlyList<string>> NextAsync(long id, int count, CancellationToken cancellationToken = default)
    {
        var row = await db.BacklogRuns.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken) ?? throw Missing(id);
        var ids = JsonSerializer.Deserialize<string[]>(row.MessageIdsJson) ?? [];
        return [.. ids.Skip(row.Cursor).Take(Math.Max(0, count))];
    }

    public Task AdvanceAsync(long id, bool failed, CancellationToken cancellationToken = default)
        => UpdateAsync(
            id,
            row =>
            {
                row.Cursor++;
                row.Processed++;
                if (failed)
                {
                    row.Failed++;
                }
            },
            cancellationToken);

    public Task<bool> SetStatusAsync(long id, BacklogRunStatus status, string? note, CancellationToken cancellationToken = default)
        => SetIfActiveAsync(id, status, note is { Length: > MaxNoteLength } ? note[..MaxNoteLength] : note, cancellationToken);

    public Task<bool> CancelAsync(long id, CancellationToken cancellationToken = default)
        => SetIfActiveAsync(id, BacklogRunStatus.Cancelled, null, cancellationToken);

    /// <summary>
    /// One conditional UPDATE, so a step holding an old copy of the run can't write over a cancel (or anything else
    /// that finished it) and bring it back.
    /// </summary>
    private async Task<bool> SetIfActiveAsync(long id, BacklogRunStatus status, string? note, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow().UtcDateTime;
        DateTime? finished = Active.Contains(status) ? null : now;
        var changed = await db.BacklogRuns
            .Where(r => r.Id == id && Active.Contains(r.Status))
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(r => r.Status, status)
                    .SetProperty(r => r.Note, note)
                    .SetProperty(r => r.UpdatedUtc, now)
                    .SetProperty(r => r.FinishedUtc, finished),
                cancellationToken);
        return changed == 1;
    }

    private Task<BacklogRunRow?> ActiveRowAsync(CancellationToken cancellationToken)
        => db.BacklogRuns.AsNoTracking().Where(r => Active.Contains(r.Status)).OrderByDescending(r => r.Id).FirstOrDefaultAsync(cancellationToken);

    private async Task UpdateAsync(long id, Action<BacklogRunRow> change, CancellationToken cancellationToken)
    {
        var row = await db.BacklogRuns.SingleOrDefaultAsync(r => r.Id == id, cancellationToken) ?? throw Missing(id);
        change(row);
        row.UpdatedUtc = time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(cancellationToken);
    }

    private static KeyNotFoundException Missing(long id) => new($"No run {id}.");

    private static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static BacklogRun ToRun(BacklogRunRow row) => new(
        row.Id,
        row.Query,
        row.Status,
        row.Total,
        row.Processed,
        row.Failed,
        row.Note,
        Utc(row.CreatedUtc),
        Utc(row.UpdatedUtc),
        row.FinishedUtc is { } finished ? Utc(finished) : null);
}
