---
title: Data subject rights
description: "Export or erase one person's sessions, runs and conversations, and what stays."
sidebar:
  order: 11
---

Retention removes data by **age**. Export and erasure remove it by **identity** — a
data subject's own sessions, runs, and conversations, on request (a GDPR-style
"right to erasure"). This page says how you map a subject to its records, what an
erasure removes, and what it does not reach.

## Register a resolver

Tracon does not store personal identity itself: `sessions.id` is a value your own
application chose, and only your application knows which session, run, or
conversation belongs to which end user. You supply that mapping by registering an
`IDataSubjectResolver`:

```csharp
public sealed class MyResolver : IDataSubjectResolver
{
    public ValueTask<DataSubjectScope> ResolveAsync(
        string subjectId, string tenantId, CancellationToken cancellationToken = default)
        => new(new DataSubjectScope
        {
            SessionIds = LookUpSessionIds(subjectId),
            RunIds = LookUpRunIds(subjectId),
            ConversationIds = LookUpConversationIds(subjectId),
        });
}

builder.Services.AddSingleton<IDataSubjectResolver, MyResolver>();
```

Without a resolver registered, both endpoints return `409` — never a silent empty
result that could be misread as "already erased". A server that keeps its data in
memory answers `409` for the same reason: it has no stored content to export or erase.

## Export and erase

The console's [Privacy screen](/ui/#privacy) runs both. Both need SQL
storage. The one thing they reach without it is content you store elsewhere: the copy
[conversation memory](/guides/context-and-memory/#remember-a-user-across-sessions) keeps
in your vector store, and workspace files in a file store of your own.

```bash
curl 'http://localhost:5081/tracon/api/data-subjects/user-42/export'
curl -X DELETE 'http://localhost:5081/tracon/api/data-subjects/user-42'
curl -X DELETE 'http://localhost:5081/tracon/api/data-subjects/user-42?dryRun=false'
```

:::caution[`dryRun` defaults to `true`]
A bare `DELETE` previews the row counts per target and deletes nothing.
`?dryRun=false` is required to actually erase.
:::

## The order of an erasure

```mermaid
flowchart TD
    accTitle: Order of a data subject erasure
    accDescr: A real erasure is refused without a resolver, and while a run of the subject is queued or running unless it is forced. It is also refused when attachment bytes are external and no storage is registered. It then deletes the copies outside the SQL rows, deletes the rows in one transaction, deletes the attachment bytes, writes the audit entry and commits. A failed byte delete or audit write rolls the rows back.
    E["erasure with dryRun=false"] --> R{"resolver registered?"}
    R -->|no| N["409"]
    R -->|yes| A{"run queued or running, and no force?"}
    A -->|yes| AR["409 with activeRunIds"]
    A -->|no| S{"external attachment bytes, and no storage?"}
    S -->|yes| F["the request fails, nothing is erased"]
    S -->|no| C["delete conversation memory and session workspace copies"]
    C -->|fails| RP["the request fails, every row stays"]
    C --> T["delete the rows in one transaction"]
    T --> B["delete the attachment bytes"]
    B --> W["write the audit entry"]
    W --> K["commit"]
    B -->|fails| RB["roll back the rows"]
    W -->|fails| RB
```

A real erasure answers `409` while one of the subject's runs is `Queued` or
`Running`: such a run writes its session and its workflow checkpoint as it goes, and
would write them back after the erasure. The problem lists the runs in
`activeRunIds`, and a preview lists them in `activeRunIds` of its result. Cancel
those runs and repeat the request. `force=true` erases anyway; it is meant for a run
row that a crashed process left `Running`, because a run that really runs can write
its rows again.

## What an erasure removes

Erasure removes the session, run, conversation, attachment, score, voice-session, and
[workflow checkpoint](/concepts/workflows/#checkpoints) rows that belong to the
subject — including summarized conversation messages, which retention otherwise keeps
forever. Four copies of a run's text go with the run: an eval case promoted from it,
the stored response of an idempotent request that started it, the job of a queued run,
and the batch item that started it (the batch job keeps its other items). Checkpoints are
matched by the subject's session ids and run ids, because their state can hold the
subject's own messages. Unlike retention, erasure has no exemption for a run that waits
for input: it deletes the run with its checkpoints. It never touches the audit trail: an
audit record is "who did what", not the subject's own data, and stays intact and
verifiable. The erasure itself **is** written there, with the row count per target; if
that write fails, the whole erasure rolls back. On SQLite the entry is written in the
erasure's own transaction, because SQLite lets one connection write at a time and a second
connection would wait for the erasure's lock. On PostgreSQL and SQL Server it is written
on its own connection, just before the commit. An `IAuditLog` you register in place of
Tracon's own writes on its own connection, so on SQLite it must not write to the same
database file.

If [conversation memory](/guides/context-and-memory/#remember-a-user-across-sessions)
is set up, the copy of the subject's sessions that your vector store keeps goes too, and so do the files of
their [session workspaces](/guides/context-and-memory/#give-an-agent-files-in-each-session). Both are found by
the subject's session ids and the caller's tenant, and both are deleted **first**, before the erasure
opens its SQL transaction: a store that cannot delete fails the request with every row still in place, so
repeat it when the store is back. A copy that is already gone when a later step fails stays gone; repeating
the request deletes the rest, and its audit entry counts only what was left. The preview counts them under `conversation_memory` and `session_workspace`, and the
export lists them (for a workspace file: `sessionId`, `agent`, `path` and `content`). Records the store keeps for its
own reasons, such as backups, are outside Tracon's reach.

## File memory is not part of an erasure or an export

A file an agent keeps in its
[file memory](/guides/context-and-memory/#manage-an-agents-file-memory) names no user, so the
erasure cannot tell which of the files came from this person, and its answer does not count
them. When an agent with file memory took part in the subject's
conversations, an administrator reads its file memory and, if needed, erases it as part of the
request.

## A workflow's session

A [workflow's session](/concepts/sessions/#delete-what-a-workflow-kept) has no session row. When
your resolver names a top-level workflow run in `RunIds`, the memory records and workspace files
its agent steps kept under the workflow's session id go with it, in the erasure, its preview and
the export. An id a session row carries is left to that session, which your resolver did not
name. Only those copies widen: the rows erased by session id stay the ones your
`SessionIds` name, so another user's runs under the same id stay.

## Attachment bytes

Attachment bytes held in a registered `IAttachmentStorage` go too. They are deleted
inside the erasure: after the rows are deleted, before the audit write and the
commit. If a byte delete fails, the erasure rolls back and the request fails —
repeat it when the storage is back. If the audit write or the commit fails after the
bytes are gone, the rows stay and point at nothing; repeating the request finishes
the erasure. A preview (`dryRun`) never touches the bytes.

Without an `IAttachmentStorage` registered, an erasure of a subject that has an attachment
with its bytes in external storage is refused before it erases anything, and the request
fails: the row is the only record of where the bytes are, and the subject must not be
reported erased while their files stay. The preview still counts the rows. Register the
storage that wrote the bytes and repeat the request.

## What an export holds

Export returns every matching row, keyed by target, as one JSON document.
A column that [content protection](/concepts/governance/#content-protection) encrypts is exported as
plaintext. Attachment file bytes are not included — only their metadata. A workflow checkpoint's
`state` is the framework's own serialized format: export returns it as the stored
JSON text (a string), the same way it returns session state.

## A session whose agent is gone

Tracon finds a session's chat history through the
session's own agent. If that agent is not registered, it reads the conversation's identifier
from the session's stored state instead, so an export lists the conversation and an erasure
deletes it with the session. When the stored state does not have the shape the agent framework
writes it in, the call still answers `200`, but an erasure deletes the session row and leaves
the conversation. `unresolvedConversations` counts such sessions (an upper bound) in a preview,
in an erasure and its audit entry, and in the `X-Tracon-Unresolved-Conversations` header of an
export; it is `0` when every conversation was found. A session whose state cannot be restored by
a registered agent is counted the same way. Preview first: a count above `0` means a conversation
may stay. An agent that cannot be compiled fails the call with `400`.

## Read next

- [Governance](/concepts/governance/) — the audit trail that records every erasure, and the tenant it is scoped to.
- [Retention](/concepts/retention/) — remove recorded data by age instead of by identity.
- [Manage an agent's file memory](/guides/context-and-memory/#manage-an-agents-file-memory) — read and erase the files an erasure does not reach.
