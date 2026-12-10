# Run rules on existing mail: design

Status: approved 2026-12-04 (short design: a small feature).

## Why

nullbox only judges mail as it arrives. That covers new inbox messages, plus a 2-day catch-up on first run or when
Gmail history has expired. Switching `promo-cleanup` to live therefore leaves the backlog alone: about 244 inbox
messages, including the 34 that last week's dry run would have archived. The user wants to run their rules over the
mail already in the inbox from the UI, "just archive for now". Deletes stay behind the delete lock.

## Goals

- **Start a run from the UI over a Gmail search.** The default is `in:inbox`. A **Check** first says how many messages
  match, which active rule sets are live (they will change mail) and which are on dry run (they only record), and how
  many Jev calls the run needs.
- **Each message goes through the normal pipeline** (`IMessageProcessor.ProcessAsync`), so saved rules, rule-set and
  rule modes, protected mail, the delete lock, review labels, audit records, Undo and the Archived page all apply
  unchanged.
- **Stay under the hourly cap.** A message that meets the cap is recorded as `CapReached` and never retried, so the
  run must not let that happen. It waits when the hour's change count is close to the cap.
- **Pause while the kill switch is on**, so messages aren't recorded as held back. Wait when the Jev budget is used
  up or a credential needs fixing. In both cases the run picks up where it stopped.
- **Show progress (done of total), whether the run is waiting or paused and why, and a Cancel button.** The run is
  saved in `nullbox.db`, so a restart doesn't lose it.
- **Allow a preview by running twice.** Leave a rule set on dry run, run it, and review the result on Archived with
  "Include dry runs". Then switch the rule set to live and run again.

## Non-goals

- Picking a subset of rule sets. Every active rule set runs, as for new mail. Put a rule set on dry run to keep it
  from acting.
- Deleting. The delete lock and the rule switches still decide that.
- Mail outside the search, and more than `MaxMessages` matches.
- An HTTP API. The UI is enough for now.

## Anti-goals

- Acting on mail in any way that bypasses the pipeline's safety checks.
- Burning messages: recording them as `CapReached` or `KillSwitch` so that they can never be acted on later.

## Approaches considered

1. **Feed matches through the existing pipeline in paced batches (chosen).** This reuses every safety check and the
   audit trail. The only new pieces are the run record, the pacing loop and the panel.
2. **A separate engine that evaluates and archives in one pass**, like the rule tester but live. Dropped: it would
   duplicate the pipeline's safety logic.
3. **Clearing the poller's seen-list or history id** so the poller re-reads the inbox. Dropped: its catch-up only looks
   back 2 days, and it would re-enqueue mail that is already handled.

## How it works

- **A message the poller already processed must not be skipped.** `ProcessMessageJob` returns early in that case. The
  run calls `IMessageProcessor.ProcessAsync` directly instead. The processor skips any rule-set version that already
  has a verdict, so running again is safe. Switching a rule set to live saves a new version, so the messages it judged
  in dry run get judged again under the live version.
- **The run record**: a `backlog_runs` table with the query, the matched message ids (oldest first), a cursor,
  counts (total, processed, failed), the status (`Running`, `Waiting`, `Paused`, `Completed`, `Cancelled`,
  `Failed`), a note saying why it's waiting or paused, and timestamps. Only one run can be active at a time.
- **The step job** (Hangfire, default queue, one at a time) handles up to `BatchSize` (25) messages, then enqueues the
  next step:
  - Cancelled: stop.
  - Kill switch on: set the status to `Paused` with a note, and check again after `WaitMinutes`.
  - Headroom is `MaxMessagesPerHour` minus the messages changed in the last hour, minus a margin of 5 for mail
    arriving at the same time. With no headroom, set `Waiting` ("hourly cap") and check again after `WaitMinutes`.
    Otherwise the batch is `min(BatchSize, headroom)` messages.
  - A Jev budget or credential problem (`ProcessMessageJob.DeferUntil`) sets `Waiting` until that time, without
    moving the cursor.
  - A permanent failure (`ProcessMessageJob.IsPermanent`) marks the message as poison and moves on. Any other failure
    counts as failed and moves on. Its `error` record doesn't count as a verdict, so a later run retries it.
- **Options**: `Nullbox:Backlog:BatchSize` (25), `WaitMinutes` (5) and `MaxMessages` (5000).
- **UI**: a "Run rules on existing mail" panel on the Cleanup page, as its own component. It has a search box,
  **Check**, then **Start** with a confirmation that names the live rule sets. While a run is active it shows
  progress, status and note, and **Cancel**. Each run links to the Archived page.

## Left to the builder

The exact panel layout and wording, whether progress updates by polling (the Cleanup page polls), the migration
details, and the test seams.
