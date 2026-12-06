---
title: Recurring schedules
description: Create a recurring schedule over HTTP or from code, give each item its own values, and attribute the runs a schedule starts.
---

A schedule turns a cron expression into jobs. When it is due, the worker creates a job from
it, with the items its payload names, and that job runs on the
[job queue](/guides/background-work/) like any other: leased, retried, cancelled, and recorded.
This page covers the schedule itself: the request that creates it, the cron grammar, the
values an item can carry, the user its runs belong to, and how to save one from code.

```mermaid
flowchart LR
    accTitle: How a schedule becomes a job
    accDescr: A schedule holds a handler key, a target, a cron expression, a time zone, and a payload. The worker takes the schedule whose next run time has passed, creates a job with one item for each payload element, and computes the following time from the cron expression. A manual trigger creates a job without changing the next calendar time. The job then runs on the ordinary job queue.
    SCHED["Schedule<br/>handler key · target · cron · payload"]
    WORKER["Worker<br/>takes the schedule whose NextRunAt has passed"]
    JOB["Job<br/>one item for each payload element"]
    QUEUE["Job queue<br/>lease · retry · cancel"]
    TRIGGER["POST /api/schedules/{name}/trigger"]
    SCHED --> WORKER
    WORKER -->|"creates"| JOB
    WORKER -->|"computes the next NextRunAt"| SCHED
    TRIGGER -->|"creates; the next time stays"| JOB
    JOB --> QUEUE
```

## Create a recurring schedule

The schedule name is part of the URL. The body selects the handler key, target,
calendar, time zone, and payload:

```bash
curl -sS -X PUT \
  https://agents.example.com/tracon/api/schedules/weekday-support-review \
  -H "Authorization: Bearer $TRACON_API_KEY" \
  -H 'Content-Type: application/json' \
  -d '{
    "handlerKey": "tracon.agent-batch",
    "targetName": "support",
    "cron": "0 8 * * 1-5",
    "timeZone": "UTC",
    "payload": [
      "Review unresolved priority-one tickets.",
      "Summarize breaches of the response-time objective."
    ],
    "enabled": true
  }'
```

`handlerKey` names the handler that runs the jobs this schedule produces. Only
the keys the server allows over HTTP are accepted —
`GET /api/schedules/handler-keys` returns exactly that list, and anything else
is a `400`. It is Tracon's own built-in keys unless the host set
`Scheduling.HttpSchedulableHandlerKeys`, so making one of your own handlers
schedulable from outside is a deliberate opt-in. A non-empty setting
**replaces** that default rather than extending it — which is what lets an
operator narrow the surface, and also what makes a list naming only a consumer
key turn every built-in key off. See
[Write your own job handler](/guides/write-your-own-job-handler/).

The schedule name `handler-keys` is reserved for that list: a schedule saved under it
could not be read back, so `PUT /api/schedules/handler-keys` answers `400`.

Four built-in keys can never be scheduled: `tracon.workflow-run`, `tracon.agent-run`,
`tracon.approval-resume` and `tracon.run-continuation`. Each carries **one** run that was
checked when it was queued, so a schedule would run it again past those checks, under the
identity of the user it belongs to. `PUT` refuses them with `400` even when
`Scheduling.HttpSchedulableHandlerKeys` names them (a list built from `JobHandlerKeys.BuiltIn`
does, and the host still starts), `GET /api/schedules/handler-keys` leaves them out, and
**Trigger now** refuses a schedule that names one with `400`. A schedule for one of them that
is already stored, saved by an earlier version or written from code, stays in the store but no
longer fires: when it comes due, the worker moves its next run time on, queues no job and logs
a warning that asks you to delete it. To run an agent on a schedule, use
`tracon.agent-batch`; to run a workflow, use `tracon.workflow`.

One built-in key is left out of that default list: `tracon.retention.fanout`, which
queues a `tracon.retention` job for every tenant. It runs only in the default tenant:
a schedule for it is refused from any other tenant, and a job of another tenant fails
for good. A host that wants to schedule it over HTTP names it in
`Scheduling.HttpSchedulableHandlerKeys`; only the default tenant sees it in the list
then. See [Cleaning every tenant](/getting-started/persistence/#cleaning-every-tenant).

Tracon accepts five-field cron expressions: minute, hour, day of month, month,
and day of week. It supports `*`, fixed values, ranges, lists, and `/step`. It does
not support seconds or the `L`, `W`, and `#` extensions. A value with a step runs from
that value to the end of the range: `5/15` is `5-59/15`. When both day-of-month and
day-of-week are restricted, either field can match. An expression whose days never occur
in its months, such as `0 0 30 2 *`, is refused as invalid. Time-zone identifiers are
validated by `TimeZoneInfo` on the host.

A JSON array creates one item for each element. Any other JSON value creates one
item. A missing payload creates no items. Each job accepts at most
`MaxItemsPerJob` items.

### Give an item its own values

For `tracon.agent-batch` and `tracon.workflow`, an item that is a JSON object with a
string `message` member is a **structured item**. It may add `parameters` (an object of
string values), for an agent batch `documents` (an array of `{name, content}`), and for
a workflow batch `sessionId`:

```json
"payload": [
  "Plain text still works.",
  { "message": "Review this", "parameters": { "tone": "formal" },
    "documents": [{ "name": "brief.txt", "content": "Ship on Friday." }] },
  { "message": "Summarize", "parameters": { "tone": "casual" } }
]
```

A workflow item's `sessionId` becomes the run's execution session, so you can
correlate the run with your own record — a production id, say. The run, its
`run.completed` webhook and a run that resumes it all carry that id. It is a
correlation, not a de-duplication: two items with the same id are two runs. The id
follows the workflow execution id rule — at most 128 letters, digits, `-` or `_`, which is narrower than the
[session id rule](/concepts/sessions/#session-identifiers) of an agent — and an item
that breaks it fails alone. An agent batch item that names a `sessionId` fails alone
too: an agent batch runs every item without a session. For the same reason, an item
whose run asks for a tool approval fails, and its run is closed as `Failed`: an
approval is answered in the session's next turn, which the item does not have.

```json
"payload": {
  "items": [ { "message": "Episode 12", "sessionId": "episode-12" } ]
}
```

With `Tracon:Workflows:ResumeInterruptedRuns` on, a workflow batch writes each item's
run id on the item before its run starts. A job leased again after a crash finds the
item still pending, and its run is continued from the latest checkpoint instead of
starting over; an item whose run had already finished is reported without running
again. Each such lease counts against the job's own attempt limit
(`Scheduling.MaxAttempts`, or the job's `maxAttempts`).

Saving the schedule, or triggering it with a payload, refuses an item whose shape is
wrong — `parameters` that is not an object of strings, a `documents` entry without a
`name` and a `content`, a member the shape does not name — with a `400` that names the
item's position. The values themselves are checked when each item runs, against the
agent's or the workflow's schema at that moment. An item with an invalid value fails
**alone**: the other items run and the batch still finishes `Completed`. When no item in
an agent batch carries a value, an agent with a required parameter that has no default
fails the whole job once, up front. A workflow item cannot carry `documents`; it fails
with that reason instead of running without them.

:::note[A text item that looks like a structured item is one]
A stored item is text, and a plain-text item whose content happens to be a JSON object
with a string `message` member is read as structured. Quote or reshape such text if it
is ever a real input.
:::

### Attribute the runs a schedule starts

A schedule has no caller when it fires, so its runs belong to the user who **last saved**
it. Every `PUT /api/schedules/{name}` reads the caller's
[user](/concepts/starting-runs/#who-ran-it-and-for-what) from `IRunAttributionContext`, as a
run request does, and stores it on the schedule; the `userId` field of the schedule shows it.
An edit writes it again, and so does a save that only sets `enabled` to `false`: the last
person to save the schedule is the user its runs belong to. A caller with no user saves a
schedule whose runs have no user. `createdBy` is a different value: the audit actor of the
first save.

Each time the schedule fires, the worker writes that user into the job it queues. The runs
are recorded under that user, counted against that user's quota, and their tools are
authorized for that user; a workflow's nodes and tools read it from
`TraconRunContext.Current`.

The payload cannot name the user. For `tracon.workflow` and `tracon.agent-batch`, a payload
that is an object whose only members are `items`, `userId` and `labels` is an
**envelope**, and an envelope with a `userId` is refused with `400`: "The user a schedule
runs as is the caller who saves it; remove 'userId' from the payload." A `tracon.eval`
payload with a `userId` is refused the same way. The labels of the payload are kept, so
wrap the items in an envelope to give the runs labels:

```json
"payload": {
  "items": [ "Summarize yesterday's escalations." ],
  "labels": { "job": "nightly-digest" }
}
```

The items read exactly as a top-level array does, and every run the job starts carries
those labels. A `tracon.eval` payload takes `labels` next to `suiteName`. The labels obey
the same limits as on every run — at most 8, keys up to 64 characters, values up to 256 —
and saving or triggering a schedule whose labels break one, or whose envelope names a
member of the wrong type, is a `400`. An object with any other member keeps its old
meaning: one item.

**Trigger now** (`POST /api/schedules/{name}/trigger`) runs as **its caller**, the user who
pressed it, and not as the schedule's user. A trigger body whose payload names a `userId`
is refused with `400` too. The labels are the ones the trigger body's payload names, or the
schedule's when the body has no payload.

A schedule saved by an earlier version has no user until it is saved again, so its runs run
with no user. A `userId` its stored payload names is not read. Save again each schedule
whose runs must belong to a user.

Work you queue yourself carries an attribution without an envelope. A workflow or agent
batch queued through `IJobDispatcher` keeps the user and labels `IRunAttributionContext`
resolves at the time of the call — your request's, or an open
`AmbientRunAttributionScope`'s with the built-in context — and Tracon writes them into
the stored payload as this envelope. A workflow an
[inbound trigger](/guides/inbound-triggers/) starts keeps the accept request's.

## Write a schedule from code

A host with no HTTP surface, such as a migrator or a seed step, saves its schedules to
`IJobScheduleStore`. The worker picks a due schedule by `NextRunAt` and computes every later
time itself, so a schedule saved without a first `NextRunAt` never runs. Take that time from
`CronExpression`, the parser the worker and `PUT /api/schedules/{name}` use, and the time is the
one the worker would compute:

```csharp
var schedules = provider.GetRequiredService<IJobScheduleStore>();
var now = TimeProvider.System.GetUtcNow();
var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");
var cron = CronExpression.Parse("30 0,6,12,18 * * *");

await schedules.SaveAsync(
    new JobSchedule
    {
        TenantId = "default",
        Name = "nightly-report",
        HandlerKey = "contoso.nightly-report",
        TargetName = "reports",
        Cron = "30 0,6,12,18 * * *",
        TimeZone = zone.Id,
        Enabled = true,
        UserId = "reporting-service",
        NextRunAt = cron.GetNextOccurrence(now, zone),
        CreatedAt = now,
        UpdatedAt = now,
    });
```

`CronExpression.Parse` throws `FormatException` for an expression outside the subset above, and
`CronExpression.TryParse` answers `false` instead. `GetNextOccurrence` takes the instant to search
after and the time zone the expression is read in, and answers a UTC time.

`UserId` is the user the schedule's runs belong to; leave it `null` for runs with no user. The
payload never decides it: each time the schedule fires, the worker writes `UserId` over any
`userId` the payload names, and keeps the payload's labels.

The checks of `PUT /api/schedules/{name}`, such as the handler-key allow-list, do not apply to a
schedule you write yourself, with one exception: a schedule for one of the four keys that carry
one run (`tracon.workflow-run`, `tracon.agent-run`, `tracon.approval-resume`,
`tracon.run-continuation`) is saved but never fires.

## Manage schedules

Useful operations are:

| Operation | Endpoint |
|---|---|
| List schedules | `GET /api/schedules` |
| List the handler keys a schedule may use | `GET /api/schedules/handler-keys` |
| Read, replace, or delete one schedule | `GET`, `PUT`, or `DELETE /api/schedules/{name}` |
| Trigger now | `POST /api/schedules/{name}/trigger` |
| List jobs | `GET /api/jobs?handlerKey=&status=&lane=&scheduleId=&skip=&take=` |
| Inspect one job and its items | `GET /api/jobs/{id}` |
| Request cancellation | `POST /api/jobs/{id}/cancel` |

Manual trigger works even when the schedule is disabled. It does not change the next
calendar occurrence. Deleting a schedule does not cancel jobs that it already
created.

## Read next

- [Jobs, schedules, and queues](/guides/background-work/) — how the job a schedule creates is leased, retried, and cancelled, and which lane it takes
- [Write your own job handler](/guides/write-your-own-job-handler/) — make a handler of your own a key that a schedule can name
- [Starting runs and attribution](/concepts/starting-runs/) — what the user and the labels of a run mean, and where code reads them
