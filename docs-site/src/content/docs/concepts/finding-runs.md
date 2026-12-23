---
title: Find runs
description: Filter the run list by status and labels, read the newest run of each label value, and read the events of a page of runs in one call.
---

`GET /api/runs` lists runs newest first. Every filter is optional, and the filters combine with AND.

| Filter | What it asks for |
|---|---|
| `status` | A run with **any** of the statuses. Repeat it: `status=Failed&status=Running`. A comma does not separate values: `status=Failed,Completed` is a `400`. |
| `label` | `key:value` asks for that value of the key; a bare `key` asks for any value of it. |
| `userId`, `agentName`, `kind`, `sessionId`, `errorType` | The run's own fields. |
| `errorClass` | The [error class](/concepts/run-errors/). `Unknown` asks for failed runs, those without a class included. |
| `startedAfter`, `startedBefore` | Start time, both exclusive. |

The same label key again adds an **alternative value**; a different key is an **extra condition** the run must also meet.
`label=team:payments&label=team:billing&label=env:prod` is `team IN (payments, billing) AND env = prod`. A bare key among
the values of one key matches any value of it, because "carries the key" already contains every value. A value is split on
the first colon only and never on a comma, so a value may contain either.

```bash
# The queued, running or failed runs of four content items, in one call
curl -G "http://localhost:5081/tracon/api/runs" \
  --data-urlencode "status=Queued" --data-urlencode "status=Running" --data-urlencode "status=Failed" \
  --data-urlencode "label=contentId:c-1" --data-urlencode "label=contentId:c-2" \
  --data-urlencode "label=contentId:c-3" --data-urlencode "label=contentId:c-4"
```

A request is refused with `400` when it names more than **8** different label keys, more than **100** values for one key,
a key longer than **64** characters or a value longer than **256**. These are the limits a run's own labels have, and the
refusal names the one that was broken. Matching is exact on every store: letter case and trailing spaces count, and a key
with a dot, a quote or a dollar sign in it means exactly that text.

From .NET the same question is one `RunQuery`. `RunStatus` is also the name of a type in
`Microsoft.Agents.AI.Workflows`, so the examples write `Tracon.RunStatus`; the short name works in a file that imports
only `Tracon`.

```csharp
public sealed class ContentRunQueries(IRunStore store)
{
    public ValueTask<IReadOnlyList<RunRecord>> ListAsync(CancellationToken cancellationToken)
        => store.QueryRunsAsync(
            new RunQuery
            {
                Statuses = [Tracon.RunStatus.Queued, Tracon.RunStatus.Running, Tracon.RunStatus.Failed],
                Labels = [new RunLabelFilter { Key = "contentId", Values = ["c-1", "c-2", "c-3", "c-4"] }],
            },
            cancellationToken);
}
```

On PostgreSQL the label conditions read the GIN index on `runs.labels`. SQL Server and SQLite keep no index on labels: the
store narrows by tenant first and reads that tenant's rows, so a label filter on a very large tenant is a scan there.

## The newest run of each label value

An application that keeps its own records and stores the record's id as a label wants "the latest run of each record"
and "the records whose latest run failed". Paging the whole history and grouping it in memory is the cost to avoid, so
the store answers it:

```csharp
public sealed class FailedContentReport(IRunStore store)
{
    public ValueTask<IReadOnlyList<RunRecord>> ListAsync(CancellationToken cancellationToken)
        => store.ListLatestByLabelAsync(
            new LatestRunQuery
            {
                LabelKey = "contentId",
                LabelValues = ["c-1", "c-2", "c-3", "c-4"],   // leave out for every value
                LatestStatuses = [Tracon.RunStatus.Failed],
            },
            cancellationToken);
}
```

The store narrows the runs by the filters of the query, keeps the run with the newest start for each value (the larger
run id wins a tie, compared as the text of the id), and **then** applies `LatestStatuses` to the run it kept. A record whose failure was followed by a run
that completed is therefore not in the answer; a status filter applied before the grouping would list it. The result is
ordered by the start of the kept run, newest first, and `Skip` and `Take` page it. Only root runs count unless
`OnlyRootRuns` is `false`: a child call carries its root's labels and starts after it.

This is a method of `IRunStore` and has no HTTP endpoint. A store of your own implements it
([write your own store](/guides/write-your-own-store/)).

## The events of a page of runs

A list screen that shows data your own code wrote into each run (a `Custom` event with a summary, see
[Writing your own event](/concepts/runs/#writing-your-own-event)) reads the events of the whole page in one call, instead of one
`ReadEventsAsync` per run:

```csharp
public sealed class ContentRunSummaries(IRunStore store)
{
    public async ValueTask<Dictionary<Guid, string?>> ReadAsync(
        IReadOnlyList<RunRecord> page,
        CancellationToken cancellationToken)
    {
        var runIds = new List<Guid>(page.Count);

        foreach (var run in page)
        {
            runIds.Add(run.Id);
        }

        var events = await store.ReadEventsOfRunsAsync(
            new RunEventsQuery { RunIds = runIds, CustomTypes = ["contoso.content.summary"] },
            cancellationToken);

        // Each run's events come in sequence order, so the last one written for a run wins.
        var summaries = new Dictionary<Guid, string?>();

        foreach (var runEvent in events)
        {
            summaries[runEvent.RunId] = runEvent.Payload;
        }

        return summaries;
    }
}
```

The read is in the ambient tenant, like `ReadEventsAsync`: a run of another tenant and a run that does
not exist add nothing. The answer lists the runs in the order `RunIds` names them, and each run's events
in sequence order. `Types` and `CustomTypes` both apply; name what the screen shows, because a run's
stream holds every text chunk and tool call. A query names at most 100 runs and 32 custom types, and the
query object refuses more when it is built. The SQL stores read the page in one statement. This is a
method of `IRunStore` and has no HTTP endpoint.

## Read next

- [Runs](/concepts/runs/)
- [Start runs](/concepts/starting-runs/)
