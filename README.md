# nullbox

Gmail inbox helper: a Linux container running .NET + Hangfire that polls Gmail on a schedule, uses
[TypeSafe Jev](https://docs.typesafe.ai) to classify mail, and acts on it (label / mark read / archive / trash),
with a web UI to build and edit the Jev rules (choices, scores, nouls) on the fly.

See [PLAN.md](PLAN.md) for architecture and milestones, [docs/jev-api.md](docs/jev-api.md) for the Jev contract,
[docs/rules.md](docs/rules.md) for writing rule sets,
and the GitHub issues for the work breakdown. Gmail actions are a port of [emailBlaster](https://github.com/rdlucas2/emailblaster).

## Setup: fresh clone to a working container

1. **Google sign-in.** In Google Cloud, create (or reuse emailBlaster's) OAuth client of type **Desktop app** for the
   Gmail API, then make a token on a machine with a browser:
   `dotnet run --project tools/Nullbox.Auth -- --scopes full` writes `data/google/token.json`
   ([docs/gmail-auth.md](docs/gmail-auth.md); emailBlaster's `token.json` works as it is). For filter sync, also make
   `token_filters.json` with `--filters`.
2. **Jev key.** Create an API key at console.typesafe.ai.
3. **Settings.** `cp .env.example .env`, then set `ADMIN_PASSWORD` and `JEV_API_KEY`. Leave the delete settings alone:
   nothing is deleted until you lift the delete lock on purpose (see the safety model below).
4. **Run.** `docker compose up -d --build`, wait for `docker compose ps` to show `(healthy)`, open
   `http://localhost:8480`, and sign in. If you skipped step 1, upload `token.json` at `/settings/gmail`.
5. **Check.** The dashboard's Gmail card says **Connected** and **Deletes locked**; `/healthz/ready` (signed in) lists
   the database, Gmail and Jev as healthy. The two example rule sets are dry runs, so nothing changes in Gmail until
   you activate a live rule set.

For the home server (LAN-only bind, backups, Tailscale/Caddy), follow [docs/deploy.md](docs/deploy.md). Secrets and
HTTPS are covered in [docs/security.md](docs/security.md).

## Safety model

nullbox is built so that a wrong rule costs you a trip to a label, not lost mail.

- **Promote each rule.** Each rule's switch is Dry run | Keep in inbox | Archive | Delete, and new rules start on
  **Dry run**: they record what they match, change nothing and never take the first match from the rules below them.
  Promote a rule to Archive (it adds the review label `nullbox/review/<rule-set>/<rule>`) once its dry runs look
  right, then to Delete, which needs a confirmation in the editor.
- **Delete lock** (`Nullbox:Gmail:AllowDelete`, off by default): while it is on, nothing is moved to Trash, whatever a
  rule or job says, and Delete rules archive instead. Rules never delete permanently; bulk permanent delete also needs
  `AllowPermanentDelete` and is capped per run. Changing these on `/settings` asks for confirmation, is saved to
  `data/settings.json` and only takes effect after a restart.
- **Kill switch** (Jobs page or `Nullbox:Pipeline:KillSwitch`): live rule sets only record what they would do, and
  cleanup and bulk jobs only dry-run. An hourly cap (`MaxMessagesPerHour`) limits how many messages change.
- **Protected mail.** Starred and important mail is never marked read or removed unless a rule sets `allow_protected`.
- **Dry runs everywhere.** Example rule sets, new rules, cleanup files, filter sync and bulk jobs all dry-run unless
  asked; a cleanup file can only be applied after a finished dry run, and applying asks for confirmation in the UI.
- **Everything is logged and undoable.** The audit log keeps every decision with Jev's answers; applied decisions can be
  undone from `/audit` (labels off, back to the inbox, out of Trash), and each undo is logged so it can't run twice.
- **Privacy.** Message bodies, subjects and snippets are never written to logs (the smoke test checks); Jev only sees
  the fields a rule set's state template names, with the body cut short.

## Layout

| Path | What lives there |
|---|---|
| `src/Nullbox.Web` | ASP.NET Core host: endpoints, Hangfire, Blazor + MudBlazor UI (`Components/`) |
| `src/Nullbox.Core` | Domain model, rule model, interfaces (`IGmailService`, `IJevClient`, ...) |
| `src/Nullbox.Data` | EF Core + SQLite (`{data}/nullbox.db`): rule-set versions, migrations applied on start |
| `src/Nullbox.Gmail` | Gmail API implementation |
| `src/Nullbox.Jev` | TypeSafe Jev HTTP client |
| `deploy/` | Server compose file, `backup.sh`/`restore.sh` and their test ([docs/deploy.md](docs/deploy.md)) |
| `tools/Nullbox.Auth` | `nullbox-auth`: one-time Google consent on a PC, writes `token.json` ([docs/gmail-auth.md](docs/gmail-auth.md)) |
| `tests/Nullbox.Tests` | xUnit tests (unit + in-process integration via `WebApplicationFactory`) |

## Build and run

Requires the .NET 10 SDK (pinned in `global.json`, any 10.0 feature band works).

```sh
dotnet build Nullbox.sln
dotnet test Nullbox.sln
dotnet run --project src/Nullbox.Web
```

The app exposes `GET /healthz` (returns `Healthy`, no login needed) and `GET /api/info` (app name and version).

## Web UI

Sign in at `/login` with `ADMIN_PASSWORD`; every UI page redirects there until you do. The shell is Blazor
(interactive server) with MudBlazor: a side nav for Dashboard, Rule sets, Saved rules, Test, Archived, Audit, Cleanup,
Jobs and Settings, a light/dark toggle (follows the system setting until you switch it) and a sign-out button.

The dashboard at `/` shows the Gmail token state (scopes, access-token expiry, and a link to `/settings/gmail`
when it needs reauthorizing), the last inbox poll and scheduler heartbeat, Hangfire queue depth, and today's Jev
token budget. Rule sets (`/rules`) lists, edits, versions, imports and exports rule sets
([docs/rules.md](docs/rules.md#editing-in-the-ui)). Saved rules (`/saved-rules`) keeps the fixed sender and recipient
rules that act without Jev, with a test box for a sample From, To and Subject
([docs/rules.md](docs/rules.md#saved-rules)). Test (`/test`, and the Test tab in the editor) runs a rule set over
real messages in dry run and shows each verdict ([docs/rules.md](docs/rules.md#testing-a-rule-set)).

The ops pages ask before anything that changes Gmail or deletes data:

- **Archived (`/archived`):** what the inbox rules took out of the inbox, newest first and grouped by day (UTC): sender,
  subject, the rule that did it and Jev's answers in short (`category: promo 1.00 · from_a_person: 0.02`), an **Open in
  Gmail** link and Undo on each row. **Include dry runs** adds what trial rule sets would have archived. Mail held back
  as protected only gets a label, so it isn't listed. The search box looks for a sender or subject across every message
  nullbox has seen, archived or not, and says whether each was archived (and by what), left in the inbox, or only
  archived in a dry run; no match means the mail never reached the inbox (check Spam and Gmail filters). It covers
  the audit retention window and rule sets whose state sends `from` and `subject`; cleanup and bulk jobs keep only
  counts, so they aren't listed.
- **Audit (`/audit`):** the decision log with the same filters as `GET /pipeline/decisions`, and a detail panel with
  Jev's answers, the state sent and the actions. A decision applied in live mode can be undone: the message goes back
  in the inbox (out of Trash for a delete), gets UNREAD back and loses the star and labels the decision added. Steps
  the message's labels at the time show would change nothing are left out. Each undo is logged as an `undone` record
  with the steps taken, so it shows in the log and the same decision can't be undone twice. `?messageId=` and
  `?ruleSet=` start it filtered.
- **Cleanup (`/cleanup`):** **Run rules on existing mail** puts mail that was already in the mailbox through the rule
  sets ([below](#run-rules-on-existing-mail)). Below it, edit the `{data}/cleanup/*.json` files in a form or as JSON,
  dry-run one with a top-senders sample, and apply it only after a finished dry run of that file. The Gmail filters
  section dry-runs and applies the filter sync.
- **Jobs (`/jobs`):** the kill switch (pausing is immediate, resuming asks), pausing the inbox poll, its cron schedule,
  and each recurring job's last and next run with Run now. It still links to the Hangfire dashboard.
- **Settings (`/settings`):** each Gmail token's state with upload and disconnect, and the delete lock, permanent
  delete, filter sync, Jev budgets and audit retention. Saved values go to `{data}/settings.json`.

`{data}/settings.json` is read as the last configuration source when the app starts, so it wins over appsettings.json
and environment variables. Only the keys the pages offer are written; delete the file to go back to your
configuration. Saved settings apply after a restart, except the poll schedule, which also applies straight away.

## Configuration

Settings bind from the `Nullbox` section (`appsettings.json`, or env vars such as `Nullbox__Hangfire__WorkerCount=4`).
The container's plain env vars `ADMIN_PASSWORD` and `NULLBOX_DATA_DIR` apply when the `Nullbox:` keys are unset.

| Key | Default | Meaning |
|---|---|---|
| `Nullbox:AdminPassword` / `ADMIN_PASSWORD` | unset | Admin login for `/hangfire` and the UI. Unset means nobody can sign in. |
| `Nullbox:DataDirectory` / `NULLBOX_DATA_DIR` | `data` | SQLite databases, Google tokens and the login key ring in `keys/` (`/data` in the container). |
| `Nullbox:Hangfire:Storage` | `SQLite` | `SQLite` (file `hangfire.db` in the data directory) or `InMemory` (tests). |
| `Nullbox:Hangfire:WorkerCount` | `2` | Hangfire worker threads. |
| `Nullbox:Hangfire:DashboardPath` | `/hangfire` | Dashboard URL, behind the admin login. |
| `Nullbox:ForwardedHeaders:Enabled` / `KnownProxies` | off / none | Trust `X-Forwarded-*` from these proxy IPs, only if a proxy is added later ([docs/deploy.md](docs/deploy.md)). |
| `Nullbox:Jobs:HeartbeatCron` | `*/5 * * * *` | No-op heartbeat job (UTC) that proves the scheduler runs. |
| `Nullbox:Jobs:InboxPollCron` | `*/5 * * * *` | How often the `inbox-poll` job checks Gmail for new inbox mail (UTC). |
| `Nullbox:Jobs:InboxResyncWindow` | `2d` | Gmail `newer_than:` window listed on first run and when history has expired. |
| `Nullbox:Jobs:MessageWorkers` | `2` | Messages processed at once (workers on the `inbox` queue). |
| `Nullbox:Pipeline:KillSwitch` | `false` | `true` stops every Gmail change; live rule sets only record what they would do. |
| `Nullbox:Pipeline:MaxMessagesPerHour` | `100` | Most messages changed in any rolling hour; later live decisions are only recorded. |
| `Nullbox:Pipeline:MaxAttempts` | `4` | Failed attempts before a message is recorded as poison and not retried. |
| `Nullbox:Pipeline:AuthRetryDelay` | `01:00:00` | Wait before retrying when Gmail or Jev needs re-authorizing. |
| `Nullbox:Tester:MaxMessages` | `25` | Most messages one rule-tester run evaluates. |
| `Nullbox:Audit:RetentionDays` | `90` | Decision records older than this are deleted by the daily purge; `0` keeps them forever. |
| `Nullbox:Audit:PurgeCron` | `17 3 * * *` | When the purge runs (UTC). |
| `Nullbox:Audit:StoredBodyChars` | `280` | How much of the body sent to Jev a record keeps; `0` keeps none. Full bodies are never stored. |
| `Nullbox:Gmail:AllowDelete` | `false` | The app-wide **delete lock**. While false, nothing is moved to Trash or deleted, whatever a rule or job says; rules archive instead. The dashboard shows "Deletes locked". |
| `Nullbox:Gmail:AllowPermanentDelete` | `false` | Permanent delete (bulk jobs only, never rules). Also needs `AllowDelete`. |
| `Nullbox:Gmail:AllowFilterSync` | `false` | Lets the filter sync create labels and Gmail filters (dry runs work without it). Needs `token_filters.json`. |
| `Nullbox:Login:AttemptsPerWindow` / `WindowSeconds` | `10` / `300` | Sign-in attempts allowed per client address per window; more answer 429. |
| `Nullbox:Gmail:ApiBaseUri` / `TokenEndpoint` | unset | **Testing only** (the smoke test's fakes). A warning is logged at start when set. |

## Jobs and dashboard

Hangfire runs inside the web app. Sign in at `/login` with `ADMIN_PASSWORD` to open the dashboard at `/hangfire`,
where the `heartbeat` recurring job shows up and can be triggered by hand. Jobs are registered through
`IJobScheduler` (in `Nullbox.Core`), so nothing outside `Nullbox.Web` references Hangfire.

## Inbox polling

The `inbox-poll` recurring job reads Gmail's history since the last stored history id and enqueues one
`ProcessMessageJob` per new inbox message on the `inbox` queue. On first run, and when Gmail no longer has history
that far back, it lists `in:inbox newer_than:{InboxResyncWindow}` instead. Message ids already handed off are kept
in `{data}/nullbox.db`, so a message is enqueued once even when it shows up again. Polls never overlap and are not
retried (the next run carries on). Without a Gmail token the poll records "Gmail not configured" and does nothing.

Signed in as admin: `GET /inbox/status` shows the history id, pause flag and last result; `POST /inbox/pause` and
`POST /inbox/resume` (with an antiforgery token) stop and restart polling.

## Message pipeline

Each new message first goes through the saved rules, in order and without asking Jev
([docs/rules.md](docs/rules.md#saved-rules)). A live saved rule with `stop` on (the default) settles the message, and
the rule sets are skipped for it. Otherwise it goes through every active rule set ([docs/rules.md](docs/rules.md)): nullbox fetches the message
(the body only when a rule set's `state` asks for it), asks Jev, picks the matching decisions and records the verdict
in `{data}/nullbox.db`. Gmail is only changed when all of these hold:

- the rule set's (or saved rule's) `mode` is `live` (the default for rule sets, also for new rule sets made in the
  editor; the example rule sets, and new saved rules, are `dry_run`, which only records what would happen);
- the matching rule has been promoted past **Dry run**, which new rules start on;
- the kill switch is off (`Nullbox:Pipeline:KillSwitch`, or `POST /pipeline/kill-switch/on|off` at runtime);
- fewer than `Nullbox:Pipeline:MaxMessagesPerHour` messages were changed in the last hour.

Each rule's switch ([docs/rules.md](docs/rules.md)) is Dry run | Keep in inbox | Archive | Delete. `dry_run` records
the match and changes nothing, and never takes the first match from the rules below it. Mail leaves the inbox only
through the switch: `archive`
adds the rule's review label `nullbox/review/<rule-set>/<rule>`, and `delete` moves to Trash only when the delete lock
is lifted (`Nullbox:Gmail:AllowDelete`). While it is on, a delete archives with the review label and is recorded as
blocked; when several decisions match, the gentlest removal wins. Starred and important mail is never marked read
or removed unless the decision sets `allow_protected`. The pipeline never deletes permanently.

A Jev budget that runs out, or a Gmail or Jev credential that needs fixing, puts the message off until later. Other failures are retried with Hangfire's growing
delay up to `MaxAttempts`, then the message is recorded as poison and left alone.

Signed in as admin: `GET /pipeline/status`, `GET /pipeline/decisions` and `GET /pipeline/poison`.

### Audit log and replay

Every verdict is a record in the `decisions` table: the message, rule set and version, mode and outcome, Jev's
answers and model, the matched decisions, the actions taken (or that would have been), steps held back, the
message's labels, a SHA-256 of the full state sent to Jev, and that state with the body cut to
`Nullbox:Audit:StoredBodyChars`. `confidence` is Jev's least sure answer (a choice or score's confidence, or
`max(p, 1 - p)` for a noul). A failed Jev call or Gmail change is recorded with outcome `error` and the message is
retried. Records older than `Nullbox:Audit:RetentionDays` are purged daily.

`GET /pipeline/decisions` filters with `messageId`, `ruleSet`, `version`, `action` (a recorded action starting with
it, e.g. `archive` or `label:nullbox/promo`), `mode`, `outcome`, `minConfidence` and `maxConfidence`, newest first.
It returns `{ items, next }`; pass `next` as `before` for the next page (`limit` up to 500).

`POST /pipeline/replay` (antiforgery token in the `RequestVerificationToken` header) re-evaluates past messages against a
draft rule set and returns what would change, without reading or changing Gmail or recording anything:

```json
{ "rule_set": { "name": "promo-cleanup", ... }, "sample": { "rule_set": "promo-cleanup", "version": 3, "message_ids": [], "limit": 50 } }
```

The sample (optional) defaults to the newest verdict per message of the draft's own rule set. When the draft asks
Jev the same thing as the recorded version (same model, state fields and questions), the stored answers are reused
and Jev is not called. Otherwise Jev is asked again with the stored inputs; a message whose record lacks a field the
draft needs is skipped, and a stored body is only the first `StoredBodyChars` characters.

## Run rules on existing mail

New mail goes through the rule sets as it arrives; the panel at the top of `/cleanup` does the same for mail that was
already there. **Check** a Gmail search (default `in:inbox`): it says how many messages match, which active rule sets
are live (they will change mail) and which are on dry run (they only record), and how many Jev calls are left (a rule
set skips messages its current version has already judged). **Start** asks first, then a Hangfire job takes the
matches oldest first, `Nullbox:Backlog:BatchSize` (25) at a time, through the same pipeline as new mail, so saved
rules, rule switches, protected mail, the delete lock, review labels, the audit log, Undo and the Archived page all
apply.

It never lets the hourly cap be met, and leaves new mail its share: a run only works while the last hour's changes
are under `MaxMessagesPerHour` less `Nullbox:Backlog:ReservePercent` (50%) of it, so with the default cap of 100 a
run makes at most 50 changes an hour and live rules keep the rest. Otherwise it waits
`Nullbox:Backlog:WaitMinutes` (5) and looks again. The run, the kill switch and the cap are checked before every
message, so turning on the kill switch or cancelling stops it at once. While the kill switch is on it pauses; a
used-up Jev budget or a credential to fix makes it wait. A message Gmail no longer has is recorded as poison, and
other failures are counted and skipped (running again retries them). One run at a time, at most
`Nullbox:Backlog:MaxMessages` (5000) messages; progress is kept in `backlog_runs` in `{data}/nullbox.db`, and a run
left going when the app stops carries on when it starts again. To preview, run it with the rule set on dry run, look
at `/archived` with **Include dry runs**, then switch the rule set to live and run again: switching saves a new
version, so the messages are judged again.

## Cleanup rules

A port of emailBlaster's `cleanup.py`: bulk mark-read and archive of inbox mail by Gmail search, separate from the
Jev pipeline. Rule files live in `{data}/cleanup/<id>.json` (`./data/cleanup/` on the host) in emailBlaster's own
format, so its `cleanup_rules.json`, `cleanup_all_read.json` and `cleanup_all_unread.json` can be copied in as they are:

```json
{
  "label": "cleanup_unread",
  "keep": { "starred": true, "important": true, "senders": ["yourbank.com"] },
  "rules": [
    { "name": "Old promos", "query": "category:promotions older_than:30d", "mark_read": true, "archive": true }
  ]
}
```

Each rule's search becomes `in:inbox is:unread (<query>) -is:starred -is:important -from:(<senders>)`, exactly as
`build_query` builds it (`"unread_only": false` drops `is:unread`; the `keep` flags drop their exclusions). A message
matched by one rule isn't counted again by a later one. Matches are marked read and archived with the file's `label`
(or `cleanup_<yyyyMMdd>`, UTC). **Cleanup never deletes**, so the delete lock doesn't come into it.

Signed in as admin:

- `GET /cleanup/configs`: every file with the exact Gmail search of each rule, or why the file can't be read.
- `POST /cleanup/configs/{id}/run?sample=25` (antiforgery token): a **dry run**, counting matches per rule and the top
  senders of the first `sample` matches. Add `dryRun=false` to apply. Applying is refused (recorded as `Blocked`)
  while the pipeline kill switch is on; dry runs always go ahead.
- `GET /cleanup/runs` and `GET /cleanup/runs/{id}`: queued, running and finished runs with per-rule counts.

Differences from cleanup.py: the "type yes" prompt is the explicit `dryRun=false`; the default label uses the UTC date;
a rule with both `mark_read` and `archive` off makes no Gmail call (cleanup.py sends an empty modify).

## Filters and bulk jobs

Ports of emailBlaster's `create_filters.py`, `batch_archive.py`, `one_thousand_batch.py` and `main.py
--archive-all-mail / --mark-read`, as Hangfire jobs. Every one is a **dry run unless `dryRun=false`** is passed, and
applying is refused while the pipeline kill switch is on. Signed in as admin, each `POST` (with an antiforgery token)
answers 202 with the job id and its Hangfire page, where the result is shown:

| Endpoint | What it does |
|---|---|
| `POST /bulk/archive?query=in:inbox&label=` | Removes INBOX from every match and adds the label (default `archive_<yyyyMMdd_HHmmss>`, UTC). |
| `POST /bulk/mark-read` | Marks every unread message read (all mail, as main.py does). |
| `POST /bulk/delete?query=label:old&cap=1500` | **Permanently** deletes at most `cap` matches. Refused unless both `AllowDelete` and `AllowPermanentDelete` are on; a dry run counts. Needs a query. |
| `GET /gmail/filters` | The rules in `{data}/filters.json` (emailBlaster's file, copied in as it is). |
| `POST /gmail/filters/sync` | One Gmail filter per rule: label matching new mail and skip the inbox (`mark_read` also marks it read). Missing labels are created; existing filters are skipped, so it is safe to run again. Applying needs `AllowFilterSync`. |

The filter sync uses the separate filters token (`token_filters.json`, `gmail.settings.basic` + `gmail.labels`) that
emailBlaster's `create_filters.py` writes; the mail token is left alone. Differences from the scripts: confirmation
prompts are the explicit `dryRun=false`; labels use UTC timestamps; an archive with no matches creates no label;
batch_archive.py's 1000-per-run stop is gone (use a narrower query), and one_thousand_batch.py's delete is the `cap`.

## Operations

- **Health:** `/healthz` is liveness (the database answers) and drives the container HEALTHCHECK, so a missing Gmail
  token never marks the container unhealthy. `/healthz/ready` (admin) reports `database`, `gmail` and `jev` as JSON:
  Gmail is degraded when not connected and unhealthy when Google rejected the token; Jev is degraded without a key or
  over its daily budget.
- **Metrics:** `GET /api/metrics` (admin): decisions by outcome in the last 24 hours, messages changed in the last hour,
  Hangfire job counts, Jev tokens and requests with the estimated cost today, and cleanup runs by status.
- **Logs:** structured, `simple` by default or one JSON object per line with `NULLBOX_LOG_FORMAT=json`.
- **Sign-in rate limit:** `POST /login` allows `Nullbox:Login:AttemptsPerWindow` (10) attempts per client address every
  `Nullbox:Login:WindowSeconds` (300); more answer 429.
- **Backups and migrations:** the database migrates itself on start; nightly backups and restores are in
  [docs/deploy.md](docs/deploy.md#backups).
- **End-to-end smoke test:** `deploy/smoke/run-smoke.sh` runs nullbox against fake Gmail, token and Jev endpoints
  (`tools/Nullbox.FakeUpstream`) in compose, polls, checks that only dry-run decisions were made and nothing in Gmail
  changed, runs a cleanup dry run, checks component health, and greps the logs for message content. CI runs it on
  every push.

## Run in Docker

nullbox is meant to run entirely in a container. The image is a multi-stage build (`sdk:10.0` → `aspnet:10.0`),
runs the app as a non-root user, listens on 8080 inside the container, and has a `HEALTHCHECK`
that calls `/healthz`. All state (SQLite database, Google token files) lives in the `/data` volume.

```sh
cp .env.example .env              # fill in ADMIN_PASSWORD, JEV_API_KEY, ...
docker compose up -d --build
curl http://localhost:8480/healthz   # -> Healthy
docker compose ps                    # STATUS shows (healthy)
```

- No `chown` needed: on start the container creates `./data` if missing, gives anything in it that the app user
  doesn't own to that user, then drops root before the app runs ([docker/entrypoint.sh](docker/entrypoint.sh)).
  The app user is 1654 by default; set `NULLBOX_UID`/`NULLBOX_GID` in `.env` to your `id -u`/`id -g` to keep
  `./data` editable without sudo. If you start it with `--user` or compose `user:`, you own the permissions, and
  the start-up error names the folder and the fix.
- Host port defaults to **8480**; set `NULLBOX_PORT` in `.env` to change it, and `NULLBOX_BIND` to a LAN IP to
  publish on one interface only.
- Put emailBlaster's `credentials.json` and `token.json` in `./data/google/`, or upload the token at
  `/settings/gmail` after signing in. See [docs/gmail-auth.md](docs/gmail-auth.md). `./data` and `.env`
  are gitignored and excluded from the build context.
- On the home server, use `deploy/docker-compose.yml`. It publishes on the LAN IP only, keeps nightly backups and
  caps memory at 512 MB. See [docs/deploy.md](docs/deploy.md) for the checklist, backup/restore, updates and remote access.
- Without Compose: `docker build -t nullbox:local .` then
  `docker run -d -p 8480:8080 -v "$PWD/data:/data" --env-file .env nullbox:local`.

Builds treat warnings as errors and enforce code style; run `dotnet format Nullbox.sln` before committing.
CI (`.github/workflows/ci.yml`) runs restore, format check, build and test on every PR and push to `main`, and a second job validates the
compose file, builds the image (no push) and checks the container comes up healthy as the non-root user.
