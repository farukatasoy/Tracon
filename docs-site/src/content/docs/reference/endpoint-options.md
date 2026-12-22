---
title: Endpoint options
description: The options of the MapTracon call, which no settings section binds, with the default of each and what the switches that start on remove.
slug: reference/endpoint-options
---

These are the options a host passes to `MapTracon()`: who may reach the endpoints, which routes are mapped, and how
long a stream or a request body may be. The sections that a settings file binds are on
[Configuration](/reference/configuration/).

<p class="reads-this">Read by <code>Tracon.AspNetCore</code> at the <code>MapTracon()</code> call, not from configuration.</p>

`TraconEndpointOptions` belongs to the `MapTracon()` call. It has no named
configuration section.

| Option | Default |
|---|---:|
| `AllowRemoteAccess` | `false` |
| `AuthToken` | `null` |
| `AuthorizationPolicy` | `null` |
| `RequireRolePolicies` | `false` |
| `EnableDiagnosticsEndpoint` | `false` |
| `MapOpenAIConversations` | `true` |
| `MapInboundTriggers` | `true` |
| `MapMcpOAuthCallback` | `true` |
| `MapMcpOAuthClientMetadata` | `false` |
| `MapMetaEndpoint` | `true` |
| `IgnoreChatCompletionsTuningSettings` | `false` |
| `RunEventPollInterval` | 250 ms |
| `StreamKeepAliveInterval` | 15 seconds |
| `MaxJsonBodyBytes` | 8 MiB |
| `AllowedOrigins` | empty (no CORS header sent) |

```csharp
app.MapTracon("/tracon", options =>
{
    options.AllowRemoteAccess = true;
    options.AuthToken = builder.Configuration["Tracon:AuthToken"];
    options.EnableDiagnosticsEndpoint = true;
    options.RequireAuthorization("TraconAccess");
});
```

Four options start on. `MapOpenAIConversations` is `true`.<!-- claim:option TraconEndpointOptions.MapOpenAIConversations=true --> `MapInboundTriggers` is `true`.<!-- claim:option TraconEndpointOptions.MapInboundTriggers=true --> `MapMcpOAuthCallback` is `true`.<!-- claim:option TraconEndpointOptions.MapMcpOAuthCallback=true --> `MapMetaEndpoint` is `true`.<!-- claim:option TraconEndpointOptions.MapMetaEndpoint=true --> Setting `MapOpenAIConversations` to `false`
leaves the four `/v1/conversations` routes unmapped: they answer `404` and
disappear from the OpenAPI document, while `/v1/responses` and
`/v1/chat/completions` are unaffected. It shrinks the surface a deployment that
never calls those routes exposes; it is not a security control, since the
routes go through the same role policies, API key scopes, session ownership and
`IRunAuthorizationHandler` gate as `/api/sessions`.

```mermaid
flowchart LR
    accTitle: The three addresses that take no bearer token
    accDescr: The trigger address relies on the request signature. The OAuth callback relies on its state value, the loopback restriction and the authorization policy. The client ID metadata document, off by default, takes no layer and holds no secret.
    T["POST /api/triggers/…<br/>MapInboundTriggers, on"] --> ST["Request signature"]
    C["GET …/oauth/callback<br/>MapMcpOAuthCallback, on"] --> SC["Single-use state,<br/>loopback, your policy"]
    D["GET …/oauth/client-metadata<br/>MapMcpOAuthClientMetadata, off"] --> SD["No layer: public client<br/>description, no secret"]
```

The other two switches remove the two addresses that no bearer token guards. `POST /api/triggers/{tenantId}/{name}` accepts a call from a third-party
server on the open internet and relies on the request's signature alone;
`GET /api/mcp-servers/{name}/oauth/callback` receives the browser redirect of an
MCP server that signs in with the authorization code flow, and relies on its
single-use `state` value (the loopback restriction and your authorization policy still
apply to it). A host that defines no trigger and connects no MCP server
through OAuth sets both to `false` and carries neither address: they answer `404`
and disappear from the OpenAPI document. With `MapInboundTriggers` off, a trigger
you define can no longer be fired from outside; with `MapMcpOAuthCallback` off, an
MCP server that needs the authorization code flow cannot finish its sign-in.

A third anonymous address is off until you ask for it. `MapMcpOAuthClientMetadata` is `false`.<!-- claim:option TraconEndpointOptions.MapMcpOAuthClientMetadata=false --> Set it to `true` when an MCP server is saved with `oauthClientRegistration: "ClientMetadataDocument"`:
`GET /api/mcp-servers/{name}/oauth/client-metadata` then publishes the client's description, which the server's
authorization server reads without any credential of yours. It takes neither the loopback restriction nor your
authorization policy, reads no store, and holds no secret; see
[OAuth without a client registered by hand](/guides/mcp-across-instances/#oauth-without-a-client-registered-by-hand).

`MapMetaEndpoint` keeps `GET /api/meta`, which the console reads before sign-in; a caller
the other endpoints would not let in reads `null` for its `version` and `storage`. A host
that serves no console sets it to `false`: the route answers `404` and leaves the OpenAPI
document, and the console cannot start.

`IgnoreChatCompletionsTuningSettings` is `false`.<!-- claim:option TraconEndpointOptions.IgnoreChatCompletionsTuningSettings=false --> A `/v1/chat/completions` request that sets `temperature`,
`max_tokens` or another generation tuning field is refused with `400`, because the agent
definition owns them. Set the option to `true` for a host that serves a client that sends those
fields with every request (a voice platform that uses your agent as its language model): the
eight tuning fields are dropped and every other request setting is still refused. See
[a client that sends tuning fields on every request](/guides/openai-api/#a-client-that-sends-tuning-fields-on-every-request).

`StreamKeepAliveInterval` is the longest a streaming response (an agent or
workflow run, a resume or answer, the OpenAI-compatible endpoints) stays
silent: when nothing else was written for that long, it writes an SSE comment
line, which SSE readers skip. A reader with an idle limit takes a silent
stream for a dead connection and closes it, and a closed connection cancels the
run. Keep the value below the shortest idle timeout between the server and its
readers - a reverse proxy's read timeout - and below 30 seconds while the
console is in use.

`MaxJsonBodyBytes` is the longest JSON request body the endpoints read; a longer one answers `413`
before any endpoint holds it. A body is read whole, parsed, recorded with its run and echoed, which costs about
thirty times its size in memory at once, and the only other limit was the server's own (30 MB on Kestrel). It counts
bytes as they arrive, so a body sent chunked, or with a length that lies, stops at it too. It covers every JSON body
under the endpoints, the definition import included; a file upload keeps its own limit, and the MCP, A2A and AG-UI
endpoints are not under it. Set a reverse proxy's body limit no higher.

Do not enable remote access without a token, API key, or authorization policy: with
none of them configured, an anonymous remote request receives `401`, and an anonymous
local request with a non-loopback `Host` or `Origin` receives `403`. Behind a reverse
proxy, configure forwarded headers and do not treat the proxy's loopback address as a
security boundary; a request that still carries `X-Forwarded-For`, `Forwarded`, or
`X-Real-IP` counts as remote. Set `RequireRolePolicies=true` only after
you register the Reader, Operator, and Admin policies; otherwise mapping fails at
startup by design.

## Read next

- [Securing the endpoints](/getting-started/security/) — the options above that decide who can call what
- [Production deployment](/guides/production/) — which of these you set differently per environment
- [Configuration](/reference/configuration/) — the sections a settings file binds, and the options that have none
