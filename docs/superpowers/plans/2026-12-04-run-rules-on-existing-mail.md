# Run Rules on Existing Mail Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** From the Cleanup page, run every active rule set over the mail matching a Gmail search (default
`in:inbox`), in paced batches that never meet the hourly cap, with progress, pause, wait and cancel.

**Architecture:** A `backlog_runs` row holds the matched ids (oldest first) and a cursor. A Hangfire step job
processes up to 25 ids through `IMessageProcessor` (the normal pipeline), then enqueues the next step. It waits
instead when the cap, the kill switch, the Jev budget or a credential stands in the way. A Blazor panel on `/cleanup`
checks, starts, follows and cancels runs.

**Tech Stack:** .NET 10, ASP.NET Core Blazor (interactive server) + MudBlazor, EF Core SQLite, Hangfire, xUnit + bUnit.

**Spec:** `docs/superpowers/specs/2026-12-04-run-rules-on-existing-mail-design.md`

## Global Constraints

- There's no host SDK. Every `dotnet` command runs in `mcr.microsoft.com/dotnet/sdk:10.0` as the host user, with
  the repo at `/src`, a writable `HOME`, and `NUGET_PACKAGES` mounted from `~/.nuget/packages` (see the session's
  `dn.sh`). Below, `dn` stands for that wrapper.
- Warnings are errors, and CI runs `dotnet format Nullbox.sln --verify-no-changes`.
- Messages go only through `IMessageProcessor.ProcessAsync`. Nothing in this feature touches Gmail itself, apart from
  the read-only search.
- Options are `Nullbox:Backlog:BatchSize` = 25, `WaitMinutes` = 5, `MaxMessages` = 5000 and `CapMargin` = 5.
- The default query is `in:inbox`.
- Only one run is active (`Running`, `Waiting` or `Paused`) at a time.
- Nothing is logged with message content (README privacy rule). Log ids and counts only.
- Commits: the user hasn't okayed committing yet. Leave each task's changes staged and commit only once they say so.

## Review Focus

1. **The app restarts (or `hangfire.db` is recreated) mid-run.** The active run must carry on, not stay "Running"
   forever and block new runs. On startup, enqueue a step for the active run (Task 3), and Cancel always works (Task 4).
2. **A message is deleted in Gmail between Start and its turn.** That's a 404, which counts as permanent: record it as
   poison, count it failed and keep going (Task 3).
3. **The kill switch is flipped on mid-run.** Pause without advancing, then carry on once it's off (Task 3).
4. **Start is clicked twice, or a second tab starts a run.** The second one is refused with a clear message (Tasks 1
   and 4).
5. **The search matches nothing, or more than `MaxMessages`.** Say so, and offer no Start (Tasks 2 and 4).

---

### Task 1: Backlog run model, store and table

**Files:**
- Create: `src/Nullbox.Core/Backlog/BacklogRuns.cs` (enum, record, store interface)
- Modify: `src/Nullbox.Core/Options/NullboxOptions.cs` (add `BacklogSettings Backlog`)
- Create: `src/Nullbox.Data/Backlog/EfBacklogRunStore.cs`
- Modify: `src/Nullbox.Data/NullboxDbContext.cs` (`DbSet<BacklogRunRow> BacklogRuns`, entity `backlog_runs`, `BacklogRunRow`)
- Modify: `src/Nullbox.Data/DataServiceCollectionExtensions.cs` (`AddScoped<IBacklogRunStore, EfBacklogRunStore>()`)
- Create: migration `BacklogRuns` via `dn tool`/`dotnet ef migrations add BacklogRuns --project src/Nullbox.Data`
  (install `dotnet-ef` 10.x into the container's HOME first)
- Modify: `tests/Nullbox.Tests/Pipeline/PipelineTestSupport.cs` (`public EfBacklogRunStore Backlogs() => new(Context(), Time);`)
- Test: `tests/Nullbox.Tests/Backlog/BacklogRunStoreTests.cs`

**Interfaces (Produces):**
```csharp
namespace Nullbox.Core.Backlog;
public enum BacklogRunStatus { Running, Waiting, Paused, Completed, Cancelled, Failed }   // stored as string
public sealed record BacklogRun(long Id, string Query, BacklogRunStatus Status, int Total, int Processed, int Failed,
    string? Note, DateTimeOffset CreatedUtc, DateTimeOffset UpdatedUtc, DateTimeOffset? FinishedUtc)
{ public bool IsActive => Status is BacklogRunStatus.Running or BacklogRunStatus.Waiting or BacklogRunStatus.Paused; }
public sealed class BacklogRunAlreadyActiveException(long activeRunId) : InvalidOperationException(...) { public long ActiveRunId { get; } }
public interface IBacklogRunStore
{
    Task<BacklogRun> StartAsync(string query, IReadOnlyList<string> messageIds, CancellationToken ct = default); // Running; throws BacklogRunAlreadyActiveException
    Task<BacklogRun?> GetAsync(long id, CancellationToken ct = default);
    Task<BacklogRun?> GetActiveAsync(CancellationToken ct = default);
    Task<IReadOnlyList<BacklogRun>> ListAsync(int limit = 10, CancellationToken ct = default);           // newest first
    Task<IReadOnlyList<string>> NextAsync(long id, int count, CancellationToken ct = default);          // ids from the cursor on
    Task AdvanceAsync(long id, bool failed, CancellationToken ct = default);                           // cursor+1, Processed+1, Failed+1 if failed
    Task SetStatusAsync(long id, BacklogRunStatus status, string? note, CancellationToken ct = default); // FinishedUtc set for Completed/Cancelled/Failed
    Task<bool> CancelAsync(long id, CancellationToken ct = default);                                   // false when not active
}
// NullboxOptions: public BacklogSettings Backlog { get; set; } = new();
public sealed class BacklogSettings { int BatchSize = 25; int WaitMinutes = 5; int MaxMessages = 5000; int CapMargin = 5; }
```
Row columns: `Id`, `Query` (max 1000), `Status` (string, 16), `MessageIdsJson`, `Cursor`, `Total`, `Processed`, `Failed`,
`Note` (max 500), `CreatedUtc`, `UpdatedUtc`, `FinishedUtc`. `Processed` counts every message handled, failures
included, so `Processed == Total` means done.

- [ ] **Step 1: Write failing tests** in `BacklogRunStoreTests` (uses `PipelineDb`):
  - `Start_keeps_the_ids_in_order_and_Next_reads_from_the_cursor`: start with `["a","b","c"]`. `NextAsync(id, 2)` is
    `["a","b"]`. After `AdvanceAsync(id, false)`, `NextAsync(id, 5)` is `["b","c"]`, and the run has `Processed` 1,
    `Total` 3 and status `Running`.
  - `Advance_counts_failures`: advance once failed and once not, so `Processed` is 2 and `Failed` is 1.
  - `Only_one_run_is_active_at_a_time`: a second `StartAsync` throws `BacklogRunAlreadyActiveException` with the first
    id. Once the first is `Completed`, a new start succeeds.
  - `A_waiting_or_paused_run_is_still_active`: after `SetStatusAsync(Waiting, "hourly cap")`, `GetActiveAsync`
    returns it with `Note` "hourly cap". The same holds for `Paused`.
  - `Cancel_finishes_an_active_run_and_is_refused_after`: `CancelAsync` returns true, the status is `Cancelled`,
    `FinishedUtc` is the fake clock's time, and a second `CancelAsync` returns false.
- [ ] **Step 2: Run** `dn test Nullbox.sln --filter FullyQualifiedName~BacklogRunStoreTests`. Expect a compile failure
  until the stubs exist, then add the interface and an empty store and expect assertion failures.
- [ ] **Step 3: Implement** the model, options, row, entity config, store and DI line. Generate the migration with
  `dotnet ef`, and check that the generated `Up` creates only `backlog_runs`.
- [ ] **Step 4: Run** the filter again: PASS. Then run the full `dn test Nullbox.sln`: all green (the migration
  applies in `PipelineDb`).
- [ ] **Step 5: Stage** (commit once okayed): `feat: backlog run store and table`.

### Task 2: Check: what a run would do

**Files:**
- Modify: `src/Nullbox.Core/Pipeline/IDecisionLog.cs` and `src/Nullbox.Data/Pipeline/EfDecisionLog.cs` (add `CountJudgedAsync`)
- Create: `src/Nullbox.Web/Backlog/BacklogPlanner.cs`
- Test: `tests/Nullbox.Tests/Pipeline/AuditLogTests.cs` (one test), `tests/Nullbox.Tests/Backlog/BacklogPlannerTests.cs`

**Interfaces:**
- Consumes: `IGmailService.SearchAsync(query, maxResults)`, `IRuleSetStore.ListAsync()` / `GetVersionAsync(name, null)`, `NullboxOptions.Backlog`.
- Produces:
```csharp
// IDecisionLog: how many of messageIds have a non-error verdict from ruleSetKey (e.g. "promo-cleanup@v2").
Task<int> CountJudgedAsync(string ruleSetKey, IReadOnlyCollection<string> messageIds, CancellationToken ct = default);

namespace Nullbox.Web.Backlog;
public sealed record BacklogRuleSetCheck(string Name, string Key, RuleSetMode Mode, int AlreadyJudged);
public sealed record BacklogCheck(string Query, IReadOnlyList<string> MessageIds /* oldest first */, bool TooMany,
    IReadOnlyList<BacklogRuleSetCheck> RuleSets, int JevCalls)
{ public int Matched => MessageIds.Count; }
public sealed class BacklogPlanner(IGmailService gmail, IRuleSetStore ruleSets, IDecisionLog log, IOptions<NullboxOptions> options)
{ public Task<BacklogCheck> CheckAsync(string query, CancellationToken ct); }
```
`CheckAsync` searches with `maxResults: MaxMessages + 1`. More results than `MaxMessages` gives `TooMany = true`, an
empty id list and no rule-set counts. Otherwise the ids are reversed into oldest first. Each active rule set gets a
row. `JevCalls` is the sum of `Matched - AlreadyJudged` across rule sets. A blank query means `in:inbox`.

- [ ] **Step 1: Write failing tests:**
  - AuditLogTests `CountJudged_counts_messages_with_a_verdict_from_that_version_only`: records `m1` DryRun `p@v1`,
    `m1` Applied `p@v1` again, `m2` Error `p@v1`, `m3` DryRun `p@v2`. `CountJudgedAsync("p@v1", ["m1","m2","m3","m4"])`
    is 1.
  - BacklogPlannerTests (`PipelineDb`, `FakeInboxGmail` with `Search = _ => ["n3","n2","n1"]`, seeds activated with
    promo `Live` and guard `DryRun`):
    - `Check_lists_matches_oldest_first_with_each_rule_set_mode_and_the_jev_calls_left`: the ids are
      `["n1","n2","n3"]`. With one DryRun record for `n1` under the guard's key, the guard shows `AlreadyJudged` 1
      and mode `DryRun`, promo shows 0 and `Live`, and `JevCalls` is 5.
    - `A_blank_query_searches_the_inbox`: the Gmail fake's calls contain `search:in:inbox`.
    - `More_than_MaxMessages_is_too_many` with `MaxMessages = 2`: `TooMany`, and `Matched` is 0.
    - `No_matches_is_an_empty_check`: `Matched` 0, `JevCalls` 0.
- [ ] **Step 2: Run** `dn test ... --filter "FullyQualifiedName~BacklogPlannerTests|FullyQualifiedName~CountJudged"`: FAIL.
- [ ] **Step 3: Implement** `CountJudgedAsync` (distinct `MessageId`, `Outcome != Error`, `RuleSetKey == key`, ids
  in the list) and `BacklogPlanner`.
- [ ] **Step 4: Run** the filter: PASS.
- [ ] **Step 5: Stage**: `feat: check what running rules over existing mail would do`.

### Task 3: Start, step job, pacing and resume

**Files:**
- Create: `src/Nullbox.Web/Backlog/BacklogJobs.cs` (`BacklogLauncher`, `BacklogStepJob`, `BacklogResumer`)
- Create: `src/Nullbox.Web/Backlog/BacklogHosting.cs` (`AddNullboxBacklog()`)
- Modify: `src/Nullbox.Web/Program.cs` (call `AddNullboxBacklog()` after `AddNullboxCleanup()`)
- Create: `tests/Nullbox.Tests/Backlog/RecordingJobClient.cs` (an `IBackgroundJobClient` that records `(Job, IState)`)
- Test: `tests/Nullbox.Tests/Backlog/BacklogStepJobTests.cs`

**Interfaces:**
- Consumes: Task 1 store, Task 2 `BacklogPlanner`, `IMessageProcessor`, `IDecisionLog.CountAppliedSinceAsync`,
  `MarkPoisonAsync`, `RecordFailureAsync`, `IPipelineSettingsStore.GetKillSwitchAsync`, the injected
  `ProcessMessageJob` (`DeferUntil(ex)` and static `IsPermanent(ex)`), `IBackgroundJobClient`, `TimeProvider`.
- Produces:
```csharp
public sealed class BacklogTooManyException(int max) : InvalidOperationException($"More than {max} messages match; narrow the search.");
public sealed class BacklogLauncher(BacklogPlanner planner, IBacklogRunStore runs, IBackgroundJobClient jobs)
{   // Re-runs the check; throws BacklogTooManyException when TooMany and InvalidOperationException("No messages match.") when empty;
    // lets BacklogRunAlreadyActiveException through. Enqueues the first step.
    public Task<BacklogRun> StartAsync(string query, CancellationToken ct); }
[DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
[AutomaticRetry(Attempts = 0, LogEvents = true, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
public sealed class BacklogStepJob(...) { public Task ExecuteAsync(long runId, CancellationToken ct); }
public sealed class BacklogResumer(IServiceScopeFactory scopes) : IHostedService   // enqueues a step for the active run on start
```
Step algorithm (in this order). There's no run, or it isn't active: return.
1. Kill switch (option or store) on: set `Paused` with the note "The kill switch is on.", then schedule the next step
   in `WaitMinutes` and return.
2. Headroom is `MaxMessagesPerHour - CountAppliedSinceAsync(now - 1h) - CapMargin`. If it's 0 or less: set
   `Waiting` with the note "Waiting for room under the hourly cap of {MaxMessagesPerHour} changes.", schedule in
   `WaitMinutes`, and return.
3. Take the ids from `NextAsync(runId, min(BatchSize, headroom))` and process each in turn:
   - Success: `AdvanceAsync(failed: false)`.
   - `DeferUntil(ex) is { } at`: set `Waiting` with the note `ex.Message`, schedule at `at`, and return without
     advancing.
   - `IsPermanent(ex)`: `MarkPoisonAsync`, then `AdvanceAsync(failed: true)`.
   - Anything else (not cancellation): `RecordFailureAsync`, then `AdvanceAsync(failed: true)`.
4. Afterwards, `Processed >= Total` means `Completed`. Otherwise set `Running` with no note and enqueue the next step
   now. Log the run id and counts only.

- [ ] **Step 1: Write failing tests** in `BacklogStepJobTests` (`PipelineDb`, `RecordingProcessor` or a throwing
  `IMessageProcessor` stub, `RecordingJobClient`, options with `BatchSize = 2`, `MaxMessagesPerHour = 100`,
  `CapMargin = 5`):
  - `A_step_processes_one_batch_in_order_and_queues_the_next`: run over `a,b,c`. One step processes `["a","b"]`,
    `Processed` is 2, the status is `Running`, and exactly one enqueued `BacklogStepJob` has the run id.
  - `The_last_step_completes_the_run_and_queues_nothing`.
  - `Near_the_hourly_cap_it_waits_without_processing`: seed 95 `Applied` records in the last hour (100 - 95 - 5 = 0).
    Nothing is processed, the status is `Waiting`, the note contains "hourly cap", and one `ScheduledState` job is
    due in 5 minutes.
  - `Headroom_smaller_than_a_batch_shrinks_the_batch`: with 94 applied and `BatchSize = 25`, exactly one message is
    processed.
  - `With_the_kill_switch_on_it_pauses_and_carries_on_once_it_is_off`: switch it on and step, giving `Paused` with
    nothing processed. Switch it off and step again: two processed, status `Running`.
  - `A_used_up_jev_budget_waits_until_the_retry_time_without_advancing`: the processor throws
    `JevBudgetExceededException(reason, retryAfter)`. The status is `Waiting`, `Processed` is 0, and the job is
    scheduled at `retryAfter`.
  - `A_message_gone_from_gmail_is_poison_and_the_run_moves_on`: the processor throws `GoogleApiException` 404 for
    `a`. Then `ListPoisonAsync` has `a`, `Processed` is 2 and `Failed` is 1.
  - `Other_failures_count_as_failed_and_the_run_moves_on`: an `InvalidOperationException` gives `Failed` 1 and
    `Processed` 2.
  - `A_cancelled_run_does_nothing`.
  - `Start_refuses_too_many_and_empty_searches_and_queues_the_first_step`: Launcher tests with the planner over a
    fake Gmail.
  - `The_resumer_queues_a_step_for_the_active_run_only`.
- [ ] **Step 2: Run** `dn test ... --filter FullyQualifiedName~BacklogStepJobTests`: FAIL.
- [ ] **Step 3: Implement** the launcher, step job, resumer and hosting. Register `BacklogPlanner` and
  `BacklogLauncher` as scoped, `BacklogStepJob` as transient, and `BacklogResumer` as a hosted service.
- [ ] **Step 4: Run** the filter: PASS. Then run the full suite: green, including the `NullboxAppFactory` tests that
  boot the app with the hosted service.
- [ ] **Step 5: Stage**: `feat: paced step job runs rules over existing mail`.

### Task 4: Panel on the Cleanup page, and docs

**Files:**
- Create: `src/Nullbox.Web/Components/Ops/BacklogPanel.razor`
- Modify: `src/Nullbox.Web/Components/Pages/Cleanup.razor` (render `<BacklogPanel PollInterval="PollInterval" />`
  above the cleanup files and update the intro line)
- Modify: `tests/Nullbox.Tests/Ui/Ops/OpsPagesTests.cs` (`CleanupPageTests` registers the backlog services so the page
  still renders)
- Modify: `README.md` (the Cleanup bullet under Web UI, plus a short "Run rules on existing mail" section with the
  options), `docs/rules.md` ("Which tool to use" table row)
- Test: `tests/Nullbox.Tests/Ui/Ops/BacklogPanelTests.cs`

**Interfaces:**
- Consumes: `BacklogPlanner.CheckAsync`, `BacklogLauncher.StartAsync`, `IBacklogRunStore.GetActiveAsync` /
  `ListAsync(1)` / `CancelAsync`.
- Produces: the `BacklogPanel` component (`[Parameter] TimeSpan PollInterval`, default 2 s), with test ids
  `backlog-query`, `backlog-check`, `backlog-check-result`, `backlog-too-many`, `backlog-none`, `backlog-start`,
  `confirm-backlog` (`-yes`/`-no`), `backlog-run`, `backlog-status`, `backlog-cancel` and `backlog-error`.

The panel behaves like this:
- **Check** shows the match count, and each rule set's name with "live: will change mail" or "dry run: only
  records", plus how many it has already judged and the Jev calls left.
- **Start** appears only after a Check with matches. Its confirmation names the live rule sets, or says "No rule set
  is live, so this only records what would happen."
- **While a run is active**, the panel shows "Processed X of Y (Z failed)", the status and note, a Cancel button and
  a link to `/archived`. It re-reads the run every `PollInterval`.
- **The last finished run** shows its result.

- [ ] **Step 1: Write failing tests** in `BacklogPanelTests` (`OpsPageTest`, real stores, `FakeInboxGmail`,
  `RecordingJobClient`, seeds with promo `Live` and guard `DryRun`):
  - `Check_shows_matches_and_which_rule_sets_will_change_mail`: the text contains "3 messages",
    "promo-cleanup", "live", "important-mail-guard" and "dry run".
  - `Start_asks_first_naming_the_live_rule_sets_then_starts_a_run`: clicking `backlog-start` creates no run yet.
    `confirm-backlog` contains "promo-cleanup". Then `-yes` gives an active run and `backlog-run` showing "0 of 3".
  - `No_matches_offers_no_start` and `Too_many_matches_offers_no_start`.
  - `A_second_run_is_refused_while_one_is_active`: with an active run seeded through the store, the panel shows that
    run and Cancel, and no Check/Start.
  - `Cancel_stops_the_active_run`: the status is `Cancelled`, and the panel shows the finished run.
  - `Progress_updates_while_the_run_is_going`: advance the store in the background, and `backlog-run` shows
    "1 of 3".
- [ ] **Step 2: Run** `dn test ... --filter "FullyQualifiedName~BacklogPanelTests|FullyQualifiedName~CleanupPageTests"`: FAIL.
- [ ] **Step 3: Implement** the panel, place it on Cleanup, and update the test registrations and docs.
- [ ] **Step 4: Run** the full suite and `dn format Nullbox.sln --verify-no-changes`: green and clean.
- [ ] **Step 5: Rebuild and check for real**: `docker compose up -d --build`. On `/cleanup`, Check `in:inbox`
  should show 244 or more matches and the modes. Don't Start; that's the user's call.
- [ ] **Step 6: Stage**: `feat: run rules on existing mail from the Cleanup page`.
