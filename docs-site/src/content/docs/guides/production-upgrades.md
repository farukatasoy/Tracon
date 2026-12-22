---
title: Upgrading a production deployment
description: The boundaries that tightened between releases, from outbound targets and key prefixes to tenant key space, anonymous access, and credential headers, and what to change.
---

Some releases tighten a boundary that a running deployment relied on. The sections
below say what is now refused, how the refusal reads, and what to change. Read them
before you upgrade an installation that was set up on an earlier preview. The last two
are about the upgrade itself: [the rolling window](#two-versions-are-up-during-a-rolling-upgrade)
and [a red state preflight](#when-the-state-preflight-comes-back-red).

```mermaid
flowchart LR
    accTitle: How a tightened boundary meets a record stored before the upgrade
    accDescr: A record stored by an earlier release can still be read and listed. Saving it again under the new rules returns 400, and the detail names the field and what to change. After the value is written under a key name in the secret store, the record is saved with that name, under the allowed prefix and inside the tenant's segment, or in headerConfigurationKeys. An MCP server then reconnects after a refresh.
    OLD["Record stored<br/>before the upgrade"] --> READ["Read and list<br/>still work"]
    OLD --> SAVE{"Saved again:<br/>follows the new rules?"}
    SAVE -->|"no"| R400["400 names the field<br/>and what to change"]
    R400 --> MOVE["Write the value under a<br/>key name in the secret store"]
    MOVE --> FIX["Save with the key name:<br/>allowed prefix, tenant segment,<br/>headerConfigurationKeys"]
    FIX --> OK["Saved; an MCP server<br/>reconnects after a refresh"]
    SAVE -->|"yes"| OK
```

## Outbound targets and configuration keys

Three boundaries tightened, and all three can refuse something a running setup
accepted before. Reading is unaffected in each case; only writing, connecting, and
long-running calls change.

**Private network targets are refused on all three outbound surfaces.** Webhook
delivery already behaved this way; MCP server connections and per-tenant provider
endpoints now do too. If your MCP servers run inside the internal network, this is a
one-line change:

```json
{
  "Tracon": {
    "Egress": {
      "AllowPrivateNetworkTargets": true
    }
  }
}
```

The rejection message names that setting, so an operator who hits it can act without
reading this page. `Tracon:Webhooks:AllowPrivateNetworkTargets` still works and
still applies to webhook delivery only; either setting being on is enough for a
webhook target.

**The agent-graph token budget now actually cuts a run off.** The default
(`AgentGraph.MaxTotalTokens`, 200,000) always existed, but earlier releases only
checked it before starting a *new* child run — a single agent's own tool loop could
run past it freely. It is now enforced between model turns for every run, so a tree
whose tool loop genuinely needs more than 200,000 tokens now ends `Failed` with
`error_class: QuotaExceeded` where it previously would have finished. Raise the
setting, or set it to `0` to remove the limit:

```json
{
  "Tracon": {
    "AgentGraph": {
      "MaxTotalTokens": 500000
    }
  }
}
```

**Configuration key names must sit under an allowed prefix.** MCP server definitions
and webhook subscriptions join inbound triggers and provider bindings in this rule. A
record whose key name sits outside its prefix can still be **read** and listed, but
saving it again is refused with a message naming both the field and the prefix.

| Record | Field | Required prefix |
|---|---|---|
| MCP server | `headerConfigurationKeys`, `oauthClientSecretConfigurationKey` | `Tracon:McpSecrets:` |
| Webhook subscription | `headerConfigurationKeys`, `secretConfigurationKey` | `Tracon:WebhookSecrets:` |

Fix each record by moving the key name under the prefix and re-writing the value under
the new name in your secret store. There is no migration helper and this is
deliberate: it is one field per record, and what moves is a **name**, not a secret
value. Alternatively, widen the prefix through
`Tracon:Mcp:AllowedConfigurationPrefix` or
`Tracon:Webhooks:AllowedConfigurationPrefix` — but a prefix broad enough to cover
an arbitrary key removes the boundary it exists to provide.

## Tenant key space and anonymous access

Three more boundaries tightened. Each one refuses something a running setup accepted
before, and each refusal names what to change.

**A secret's key name must sit inside its record's tenant.** The prefix is one per
installation, so a record of one tenant could name another tenant's key. Now a
non-default tenant names keys under `{prefix}{tenant}:` — for tenant `acme`,
`Tracon:ProviderKeys:acme:OpenAI` or `Tracon:McpSecrets:acme:GithubToken`. A flat name
directly under the prefix belongs to the default tenant, so a single-tenant
installation changes nothing. The rule covers MCP servers, provider bindings, webhook
subscriptions, and inbound triggers. A record that breaks it can still be read, but
saving it again returns `400`, and its value no longer resolves: the MCP server does
not authenticate, the provider call fails, the webhook delivery is dropped, and the
trigger refuses the signature. Move the value under the tenant's segment in your secret
store and save the record with the new name.

**Another tenant's settings require platform authority.** The provider binding, egress
policy, and tenant record endpoints act on the tenant named in the request. A caller
now reaches another tenant only with an API key that also carries `PlatformAdmin`, the
static `AuthToken`, or — for a claims principal while multi-tenancy is on — the
`TraconPolicies.PlatformAdmin` policy. Register that policy for your operators before
you upgrade; without it, their requests for other tenants return `403`.

**Anonymous access is a same-machine convenience only.** With `AllowRemoteAccess` on
and neither `AuthToken` nor an authorization policy configured, an anonymous remote
request now returns `401`; API keys keep working. A request that a local reverse proxy
forwarded counts as remote. An anonymous request with a non-loopback `Host` or `Origin`
returns `403`, which blocks DNS rebinding and cross-site requests from a browser. If
you reach a keyless local installation through a machine name, use `localhost` or
configure a token.

## Credential headers

A credential header of an MCP server or a webhook subscription now lives in
`headerConfigurationKeys`, as the **name** of the configuration key its value is read
from. Four saves that used to succeed now return `400`, and one field is removed.

**A credential-looking plain header is refused.** A save whose `headers` carry
`Authorization`, `Cookie`, a name containing `api-key`, `token`, `password` or
`secret`, or a name ending in `-key` returns `400`; the detail names the header and
`headerConfigurationKeys`, never the value. Only the headers a request sends are
judged: a stored row keeps working, is still sent, and each connection or delivery
logs a warning with the header name.

**A header name may appear only once.** `X-A` next to `x-a`, or the same name in
`headers` and `headerConfigurationKeys`, returns `400`. Before, the webhook save
answered `500` and the MCP server never connected.

**A header name must be a valid HTTP name.** An empty name, a space, `:`, or a line
break returns `400`.

**A webhook's two maps share `MaxExtraHeaders`.** Together they may carry at most
`Tracon:Webhooks:MaxExtraHeaders` entries (20 by default); more returns `400` instead of
being cut at delivery.

**`authorizationConfigurationKey` is removed.** `McpServerDefinition` and `McpServerRequest`
no longer have the member, and no response carries the field. Code that sets it no longer
compiles; use `headerConfigurationKeys["Authorization"]`. The first start on the new
version moves every stored key into that map and drops the column, in one migration
(PostgreSQL, SQL Server and SQLite). A row with OAuth on, or whose map already names
`Authorization` in any letter case, keeps its map: the connection never read the old
key in those two cases, so nothing changes on the wire. Every other connection
reconnects once after the upgrade. **The migration has no way back**: a build from
before it cannot read the table, so back up the database first.

A save whose body still carries `authorizationConfigurationKey`, with any value
including an empty one, returns `400` with the title `Removed field`; the detail names
`headerConfigurationKeys["Authorization"]`. Without this the field would be dropped
silently and the first tool call would fail with `401`. Other unknown fields are still
ignored. Naming `Authorization` in the map while OAuth is on returns `400`. So does
turning OAuth on while the kept plain `headers` still carry `Authorization`: the MCP
client does not send its bearer token while that header is present. Send `headers`
without it in the same save.

**Saves now keep what they leave out.** `headers` or `headerConfigurationKeys` absent or
`null` keeps the stored map; `{}` removes it. Before, a save without `headers` removed
every stored header, which is what the admin forms did on every save.

### Moving a plain credential to a key name

For a record whose plain `headers` hold `X-API-Key` next to `X-Team`:

1. Write the value under a key name in your secret store, inside the tenant's key
   space: `dotnet user-secrets set "Tracon:McpSecrets:acme:SearchKey" "<value>"`
   (the default tenant can use `Tracon:McpSecrets:SearchKey`).
2. Save the record once with **both** maps: `headers` without the credential but with
   every other plain header, and the new map.

```json
{
  "endpoint": "https://mcp.example.com/mcp",
  "headers": { "X-Team": "t1" },
  "headerConfigurationKeys": { "X-API-Key": "Tracon:McpSecrets:acme:SearchKey" }
}
```

Sending only `headerConfigurationKeys` returns `400` with "remove 'X-API-Key' from
headers": `headers` left out keeps the stored map, so the name would appear twice. A
read shows every plain value as `***`, so you have to know the values of the other plain
headers to send them again. `headers: {}` removes them instead. For an MCP server, call
`POST {prefix}/api/mcp-servers/refresh` afterwards to reconnect.

## Stored traces belong to one run

Earlier releases keyed a stored trace by tenant and W3C trace ID. The caller chooses that ID, and
a gateway that sends a `traceparent` header gives every run it starts the same one, so two runs
of one tenant could share one trace: the first run answered `404` on `GET /api/runs/{runId}/trace`,
the second answered the spans of both, and deleting one run took or kept the other run's spans.
A trace is now keyed by tenant and run. Each run reads its own spans together with the shared
`traceId`, and a run that is written under two IDs (a retried job) keeps one trace with the
spans of both.

The migration (`trace_run_key`, one file for each of PostgreSQL, SQL Server and SQLite) runs when
the new version starts. It merges the traces that one run holds under several IDs and moves
every span; it deletes none. It cannot be undone, so back up the database first.

- **Start the new nodes before you stop the old ones.** On PostgreSQL and SQLite an old node's trace
  write fails after the migration (`there is no unique or exclusion constraint matching the ON CONFLICT
  specification` on PostgreSQL) and the collector logs it; the run is not affected, but the trace of
  a run that ends on an old node is not stored. On SQL Server an old node keeps writing with the old
  key, so a run that shares an ID with a stored trace takes that trace over, as it did before.
- **Traces that already joined two runs under one ID stay joined.** The first run still answers `404`.
  The migration does not split them, because it would have to guess which run owns each span.
- **On SQLite the migration rebuilds the `traces` and `spans` tables.** Drop a view or trigger of
  your own that names either table before you start, and create it again afterwards: while such a
  view exists SQLite stops the migration with `error in view …` and changes nothing. The views that
  `EnableReadViews` adds do not name them. An index of your own on either table is dropped with it:
  create it again afterwards.
- **Allow for the time.** With 400 thousand runs (440 thousand traces and 880 thousand spans) the
  migration took 6.4 s on PostgreSQL and 5.5 s on SQL Server, measured in test containers (the SQL
  Server one emulated x86-64). On SQLite, 550 thousand spans in 5 500 traces took 3.3 s. SQL Server runs
  it as one command inside the 30-second command timeout; watch the first start of a much larger
  database.

A custom `ITraceStore` has to key by tenant and run, and `TraceSpanBatch.RunId` is now required.
See the [observability guide](/guides/observability/#configure-trace-persistence) for how a run's
trace is read.

## Knowledge base keyword index

The knowledge migration set gets a second file, `keyword_search`, for
[hybrid search](/guides/knowledge/#hybrid-search). It runs for every PostgreSQL host with
`EnableKnowledge` on, whatever the search mode; a database without the knowledge set is
not touched.

The migration adds a table, `document_embedding_terms`, that holds one keyword value per
chunk, with a GIN index. A trigger on `document_embeddings` fills it on every write, and a
chunk's row goes with the chunk. The migration fills it for the chunks you already have.
`document_embeddings` itself and its indexes, the HNSW vector index included, are not
rewritten.

- **Time and space.** With 20,000 chunks of 1,536 dimensions, about 1,000 characters each,
  the migration took under 3 seconds in a test container and the new table with its index
  took about 47 MB. It runs under `Tracon:PostgreSql:CommandTimeoutSeconds` (30 by
  default); for a knowledge base many times that size, raise it for the upgrade.
- **Searches run on; uploads wait.** The migration blocks writes to `document_embeddings`
  until it commits, so that no chunk is missed.
- **Old nodes keep working.** The trigger fills the table for an upload from an instance of
  the earlier version too.
- **Name the set when `tracon migrate` is your schema step.** Run it with
  `--knowledge --dimensions <n>` (your `Tracon:Knowledge:Dimensions`), and with `--schema`
  if you set `SchemaName`. Without `--knowledge` the tool neither creates nor lists the
  keyword table; it warns on standard error that the set exists. A host that applies its
  own migrations needs nothing extra.
- **Grant a restricted role before you upgrade.** If your application role gets
  table-by-table grants, the new table has none: from the moment the migration commits,
  every upload on every node fails with `permission denied for table
  document_embedding_terms`, in vector mode too, until you grant it. Close that window
  first, by running this as the role that applies the migrations (with your `SchemaName`):

  ```sql
  ALTER DEFAULT PRIVILEGES IN SCHEMA tracon
      GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO your_application_role;
  ```

  It covers tables that role creates later, this one included. A role that owns the
  schema and applies the migrations itself needs nothing.

## Two versions are up during a rolling upgrade

Migrations are additive, so a process running the older version keeps reading and
writing the tables it knows while the newer schema is already applied, and both
lease from the same queue without collision. One exception is on this page: an older node's
[trace writes](#stored-traces-belong-to-one-run). Verify the window before you open it
with `tracon state-check`, which reads and writes nothing. Keep the window
short and planned; an indefinite dual-version deployment is not a supported shape.

This behaviour is measured, not promised, and sets no service level. Unlike the
[other measured failures](/guides/reliability/#what-a-failure-actually-does), it is measured with **one** build
standing in for both sides — a process that enabled fewer optional migration sets
than the schema has. Two released Tracon versions running side by side is not
something we have measured, which is another reason to keep the window short.

A version that reads leases on the database server's clock still has to read the leases
an older version wrote with its own machine's clock. While both run, a lease written by
an older node whose clock is an hour ahead stays live for that hour on the newer
nodes, and one written by a node an hour behind reads as over at once. Check the clocks
of your nodes (NTP) before you start rolling, then roll.

## When the state preflight comes back red

Run `tracon state-check` with the **new** tool version against a copy of
production data before every upgrade — see [the upgrade
window](/reference/versioning/) for what the command reports and what its
answer is worth. Exit code `3` means it found stored state the new build
cannot read. This is what to do about it.

The command itself never changes anything, so a red result costs you nothing
but the time it took to run.

**1. Read which of the two answers came back red.** They call for different
actions:

| What the output says | What it means | What to do |
|---|---|---|
| `... NOT readable by this build` on a generation line | Rows carry a Tracon envelope generation **newer** than the build you are installing. You are downgrading, or deploying a mixed package graph | Do not deploy. Install the version that wrote those rows, or newer. This is a version selection mistake, not a data problem |
| `unreadable: session ...` on a sampled row | The Tracon envelope is fine; Microsoft Agent Framework cannot deserialize the body it wrote earlier. The message names both the recorded and the running framework version | Continue to step 2 |

**2. Decide whether those sessions have to survive the upgrade.** They often do
not — a session is a conversation, and most are minutes old. `state-check`'s
generation counts tell you how many rows are in play; your own retention policy
tells you how long they were going to live anyway.

If they do not have to survive: clear the affected sessions and checkpoints
before the upgrade, or let retention age them out and upgrade after. A run that
starts after the upgrade opens a new session and is unaffected.

**3. If they do have to survive, drain instead of cutting over.** Stop accepting
new work, let in-flight runs finish under the **old** build, and only then
deploy. Draining is a supported, tested shutdown path: the host stops taking new
jobs, waits for running ones, and does not abandon them. The sessions that
existed only for those runs are finished business by the time the new build
starts.

**4. Keep the old runtime available until you have a green preflight, and not
longer.** "Roll back the application" does not roll back the database —
migrations are forward-only, as [the migration
strategy](/guides/production/#choose-a-migration-strategy) above says. The old runtime is a way to
finish draining, not a permanent escape hatch, and the [supported upgrade
window](/reference/versioning/) is what bounds how long an old version stays
readable at all. Plan the drain window, not an indefinite dual-runtime setup.

**5. If none of the above fits, treat it as a compatibility defect and report
it** with the facts from [Record the version in incident
reports](/reference/versioning/): the exact package versions, the recorded and
running Microsoft Agent Framework versions from the failure line, and the
generation counts. Do not attach the state payload itself — it is conversation
content.

:::caution[What a clean preflight does and does not promise]
The generation count covers every row. The decode covers `--sample` rows of
each generation, five by default. A clean run says the rows that were read came
back readable; it does not say every row would. Raising `--sample` buys more
evidence at the cost of time, and no value of it turns the sample into a
survey.
:::

## Read next

- [Production deployment](/guides/production/) — storage, access control, topology, and retention for a production host
- [Versions and upgrades](/reference/versioning/) — how to pin the family and move between releases
- [Governance](/concepts/governance/) — tenants, key names, and the policies these boundaries enforce
