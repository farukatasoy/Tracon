# Tracon.AspNetCore

The HTTP layer. One call maps the whole control plane into an existing ASP.NET Core
application.

```bash
dotnet add package Tracon.AspNetCore --prerelease
```

```csharp
builder.AddTracon()
       .UseOpenAI(apiKey)
       .UsePostgreSql(connectionString);

var app = builder.Build();

app.MapTracon("/tracon");
```

`UsePostgreSql` comes from the `Tracon.PostgreSql` package; add it with `dotnet add package Tracon.PostgreSql --prerelease`. Without a storage package every store is in memory.

189 operations over 148 paths, all under the prefix you choose. The prefix appears in
exactly one place; nothing else in your application has to know it.

## Two endpoint groups

**The management API** — everything the control plane needs: agents and their version
history, runs and their event streams, sessions, skills, workflows, evals,
experiments, the job queue, quotas, retention, webhooks, API keys, the audit trail,
and diagnostics.

**OpenAI-compatible endpoints** — `/v1/responses`, `/v1/conversations`, and
`/v1/chat/completions`, so an existing OpenAI client can point at your agents without
being rewritten.

Streaming endpoints answer with `text/event-stream`. A run can also be queued instead
of streamed by sending `Prefer: respond-async`, which returns `202 Accepted` with a
`Location` header, and deduplicated by sending `Idempotency-Key`.

## Access is layered

Each layer is independent; use as many as you need.

| Layer | Default | What it does |
|---|---|---|
| Loopback restriction | **on** | Nothing but `localhost` reaches the endpoints until you turn it off |
| Bearer token | off | `AuthToken` is compared in constant time |
| API keys | off | Keys issued from `/api/keys`, stored hashed, scoped per capability |
| Authorization policy | off | Your own ASP.NET Core policy runs on every endpoint |
| Role policies | off | Reader / Operator / Admin separated per endpoint |

```csharp
app.MapTracon("/tracon", options =>
{
    options.AllowRemoteAccess = true;
    options.RequireAuthorization("TraconAdmin");
    options.RequireRolePolicies = true;
});
```

The safe default is deliberate: an application that maps Tracon and forgets to
configure anything is not exposed to the network. Never ship `AllowRemoteAccess` on
without a token, a key, or a policy behind it.

A role or policy that refuses a request is answered by the ASP.NET Core authorization middleware,
and that answer has no body. Call `AddTracon().UseProblemDetailsOnDenial()` to give a refused
role a `ProblemDetails` body like the refusals Tracon writes itself; the status code and the
challenge header stay as your authentication scheme sets them.

In a multi-tenant installation a platform operator can look at another tenant through the
management API (and the console's tenant switcher) by sending the `X-Tracon-Target-Tenant`
header. It is off by default; `options.CrossTenantAccess = CrossTenantAccessMode.ReadOnly` admits
`GET`/`HEAD` for a caller with platform authority, and `ReadWrite` admits every method under each
endpoint's own role and scope. The OpenAI-compatible, AG-UI, A2A and MCP surfaces refuse the header.

The names Tracon puts on the wire (header names such as `X-Tracon-Target-Tenant`, the webhook
`User-Agent`, the `ap_` API key prefix, the voice sub-protocols and the MCP server name) derive from
one setting, `Tracon:Identity:Name`. Set it to `acme` and the headers become `X-Acme-*`, new keys
start with `acme_`, and the voice socket speaks `acme.voice.v1`; pass the same name to
`MapTracon("/acme")` to rename the path too. Keys issued before a rename keep working. See
[the names Tracon shows on the wire](https://tracon.dev/getting-started/security/#the-names-tracon-shows-on-the-wire).

> The UI shell is exempt from the bearer layer — a browser cannot attach an
> `Authorization` header to a script or stylesheet request. The loopback restriction
> and the authorization policy still apply to it.

## OpenAPI: metadata only, no dependency

Every route carries `WithName`, `WithTags`, `WithSummary`, `WithDescription`,
`Accepts`, and `Produces`. The package itself does **not** reference
`Microsoft.AspNetCore.OpenApi`, so it cannot force that dependency — and the CVE-bearing
`Microsoft.OpenApi` version it drags in — onto your graph.

Call `AddOpenApi()` in your own application and the Tracon endpoints appear in
your document, fully described, with your title and your servers.

A snapshot of the generated document is published on the documentation site.

## Pre-release dependencies live here

This package depends on `Microsoft.Agents.AI.Hosting` (preview) and
`Microsoft.Agents.AI.Hosting.OpenAI` (alpha). Every pre-release dependency in
Tracon is deliberately concentrated in this one package, so a consumer that uses
only the runtime never takes one.

## Also in this package

`MapTraconMcpServer()` exposes your agents as MCP tools, and `MapTraconA2A()`
speaks the agent-to-agent protocol. Both must be mapped **after** `MapTracon` so
they inherit its access settings. Set `TraconMcpServerOptions.EnableTasks` to
serve a long-running MCP call as a pollable task instead of holding the connection
open; it defaults to `false`.

## Compatibility

Targets `net10.0`. This package is **not** AOT-compatible —
the hosting dependencies are not — while the runtime packages below it are.

## Links

- Full documentation: <https://tracon.dev>
- HTTP API reference: <https://tracon.dev/http-api/>

License: MIT. The text ships in the package as LICENSE.md.
Details: <https://tracon.dev/reference/licensing/>
