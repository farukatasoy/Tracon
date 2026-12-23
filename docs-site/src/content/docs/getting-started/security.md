---
title: Securing the endpoints
description: Protect Tracon with network boundaries, bearer tokens, scoped API keys, roles, tenancy, and outbound guards.
sidebar:
  order: 5
---

Configure who can reach Tracon, what they can do, and which tenant they can access.
Protected endpoints restrict non-loopback callers by default. This restriction does
not replace host authorization or correct proxy configuration; the metadata endpoint
is an explicit exception.

## The layers

Four independent layers, applied in this order. Use as many as you need.

```mermaid
flowchart TD
    accTitle: HTTP authorization layers
    accDescr: A request passes authentication, role policy, optional API-key scope, and optional tenant isolation before an endpoint runs.
    REQ["Incoming request"] --> META{"path = /api/meta ?"}
    META -->|yes| OK["Endpoint runs"]
    META -->|no| POL{"Authorization policy set?"}
    POL -->|"set, fails"| F403["403 Forbidden"]
    POL -->|"unset or passes"| LB{"Remote access off<br/>and caller not loopback?"}
    LB -->|yes| F403b["403 Forbidden"]
    LB -->|no| HDR{"Authorization header present?"}
    HDR -->|no| TOKU{"AuthToken configured?"}
    TOKU -->|yes| F401["401 Unauthorized"]
    TOKU -->|no| ANON{"No policy, and the caller is remote<br/>or a web page of another site?"}
    ANON -->|"remote"| F401
    ANON -->|"foreign Host or Origin"| F403d["403 Forbidden"]
    ANON -->|no| OK
    HDR -->|yes| TOK{"Matches the static token?"}
    TOK -->|yes| OK
    TOK -->|no| KEY{"Valid API key?"}
    KEY -->|no| F401
    KEY -->|yes| SC{"Endpoint needs a scope<br/>the key lacks?"}
    SC -->|yes| F403c["403 Forbidden"]
    SC -->|no| OK
```

### 1. The loopback restriction

On protected routes, non-loopback requests receive `403` by default. A request that a
reverse proxy forwarded counts as remote too: if it still carries `X-Forwarded-For`,
`Forwarded`, or `X-Real-IP`, nothing consumed the header, so the connection address is
the proxy's and not the caller's. Review the host and proxy boundary before allowing
remote access:

```csharp
app.MapTracon("/tracon", options => options.AllowRemoteAccess = true);
```

The refused caller reads only `This endpoint is not reachable from your network location.`
The answer names no setting, because a caller on the network has no business learning
which switch would open the installation. The reason, with the settings that would let the
request in, is an `Information` line in the `Tracon.Security` log category on the server.

:::danger
Never turn this on without a token, an API key, or a policy behind it. With remote
access on and no authentication method configured, Tracon refuses an anonymous remote
request with `401` (`Authentication is required for remote requests.`); an API key still
works. Anonymous access stays a same-machine convenience.
:::

With no token and no policy, an anonymous caller counts as the local operator only
when it is not a web page of another site. The request's `Host` must be a loopback
name (`localhost`, `*.localhost`, `127.0.0.1`, `[::1]`), and an `Origin` header, when
present, must name one too. Otherwise the request receives `403`: another name that
resolves to this machine (DNS rebinding) or a page on another site is how a browser
takes over a local service. A request with a token or a key is not judged by its host
or origin.

### 2. A bearer token

A single shared token, compared in constant time:

```csharp
options.AuthToken = builder.Configuration["Tracon:AuthToken"];
```

Good enough for one operator or a private network. It cannot be revoked
individually, carries no identity, and gives everyone the same rights.

### 3. API keys

Issued from `/api/api-keys`, stored hashed, scoped per capability, revocable, and
optionally expiring. Each key belongs to a tenant.

Scopes **narrow** a role, they never widen it: what a caller may do is the
intersection of its role and its key's scopes. Scope values use the closed JSON enum;
for example, a key with only `RunsWrite` cannot
administer agents no matter what role the caller has.

The [compatibility reference](/reference/compatibility/#api-key-scopes)
lists every value and the capability each one grants.

A key also proves which tenant is calling — which is why it outranks any claim or
header for tenant resolution. A secret is proof; a header is a claim.

### 4. An authorization policy

The production path. Hand Tracon a policy name and it runs inside your own
authentication pipeline:

```csharp
options.RequireAuthorization("TraconAdmin");
```

### Your own bearer token

A host that signs its users in with a JWT (or any bearer token of its own) can send that token to Tracon in the
`Authorization` header. Tracon reads the same header for its static token and its API keys, so it decides whose a value
is. A value is **yours** when your authentication has identified the caller and the value does not start with the
installation's API key prefix, the mark of a Tracon API key: `ap_` by default, or the prefix your
[wire identity](#the-names-tracon-shows-on-the-wire) gives keys. Tracon then treats the request as one that presented no header: your policies, the role
policies, the run gate and the tenant checks decide it, and no key lookup is made. This holds on every endpoint
Tracon maps that reads the bearer token: the management API, the AG-UI endpoint, the OpenAI-compatible routes, A2A and MCP.

One surface keeps asking for a key: the MCP server and the A2A routes, once `AllowRemoteAccess` publishes them beyond
loopback, answer `401 API key required` to a request without an API key of the `external:invoke` scope, whoever your
authentication says the caller is.

What does not change: a caller your authentication did not identify and who sends a value Tracon does not know is
refused with `401`; a value that starts with the key prefix is Tracon's and must be a key the store accepts, whoever sent
it; and when `AuthToken` is set, it is required.

Only the prefix **in effect** marks a key. After you rename the installation (`Tracon:Identity:Name = "acme"`), a
value that starts with `acme_` is Tracon's, and one that starts with the old `ap_` is judged like any other bearer
value. When your authentication did not identify the caller, Tracon looks it up by its hash, so an `ap_` key issued
before the rename keeps working. When your authentication **did** identify the caller, the `ap_` value counts as your
credential: no key lookup is made, and the request runs with the rights your authentication gives that caller, not
with the key's scopes, and a revoked `ap_` key is not refused. If your host signs users in with its own bearer token,
issue new keys after the rename and revoke the old ones.

## Roles

Three policy names — `Reader`, `Operator`, `Admin` — that you bind to your own claims:

| Role | Can |
|---|---|
| Reader | Read agents, runs, sessions, traces, statistics |
| Operator | Reader, plus start runs, decide approvals, delete sessions |
| Admin | Everything: write definitions, add MCP servers, manage tenants and approval rules, read the audit trail |

Tracon stores no users and no roles. If a policy is not registered in your
application, that endpoint group simply falls back to the layers above — so upgrading
never breaks a working deployment. Turn on `RequireRolePolicies` and a missing policy
becomes a **startup** error instead of a silent gap. If your
`IAuthorizationPolicyProvider` throws while `MapTracon` resolves a role name, that
role is treated as not registered and a `Warning` is logged in the
`Tracon.RolePolicies` category; with `RequireRolePolicies` on, the startup error
carries the provider's exception as its inner exception.

With `AllowRemoteAccess` on, all three role policies are also enough to let a remote
caller in: a request whose caller your authentication has identified (a cookie, say) and
that passes its role policy needs no `AuthToken`, no `RequireAuthorization` and no API
key. The identity is read from the request, so a policy that lets everyone through does
not make an anonymous caller known, and a request from this machine is judged as before,
`Host` and `Origin` included. With one or two policies registered nothing changes: the
other roles' routes carry no policy. A bearer token in the `Authorization` header is
read by Tracon's own token layer, as an API key, unless your authentication has already identified the
caller and the value is not shaped like one (see [your own bearer token](#your-own-bearer-token)). `RequireProductionProfile()` still
asks for `AuthToken` or `RequireAuthorization`. The console shell, the OAuth callback and,
when you turn it on, the [client ID metadata document](#the-client-id-metadata-document-is-anonymous) sit outside the
role policies; the shell carries no data.

### A refused role answers with a body

When a role policy refuses a request, ASP.NET Core's authorization middleware writes the
answer, and its answer is empty: the status code and whatever header your authentication
scheme sets, but no body and no content type. Tracon's own refusals (a wrong token, an API
key without the scope, another tenant's resource) carry an `application/problem+json` body,
so by default one API speaks two shapes. One call makes them the same:

```csharp
builder.AddTracon()
    .UseProblemDetailsOnDenial();
```

With the call, a `401` or `403` that a role or policy produces for a Tracon endpoint gets a
problem document. Nothing else about the answer changes: the status code, the
`WWW-Authenticate` header your scheme sets, a cookie or OpenID Connect scheme's redirect
and the scheme's challenge events all stay as they were.

```json
{
  "type": "https://tools.ietf.org/html/rfc9110#section-15.5.4",
  "title": "Access denied",
  "status": 403,
  "detail": "The caller is not allowed to perform this operation.",
  "traceId": "00-7c1f…"
}
```

- **The text is fixed.** It is the same for every caller and every tenant, and it names no
  role, policy, tenant or user and does not echo the credential. What failed is in the
  server log, not in the answer.
- **Only Tracon's endpoints change.** The management API, the AG-UI, MCP and A2A endpoints and
  the voice socket get the body. The console shell and the OAuth callback page (a browser
  navigates to both), and every endpoint of your own application, answer as before.
- **The OpenAI-compatible endpoints keep their own error shape.** `/v1/*` answers every error as
  `{"error": {"message": …, "type": …}}`, which is what the OpenAI SDKs parse, so a refused role there
  is `authentication_error` (`401`) or `permission_error` (`403`) in that shape, not a problem document.
- **A refusal is never turned into anything else.** If the body cannot be written, the status
  stays and a warning is logged in the `Tracon.ProblemDetailsOnDenial` category.
- **Order does not matter, and a handler you register wins.** Call it before or after
  `AddAuthorization()`. If you registered your own `IAuthorizationMiddlewareResultHandler`
  with `AddSingleton` or `Replace`, Tracon leaves it alone. A `TryAddSingleton` of your own
  that comes after this call is skipped, because a handler is already registered.

Without the call nothing changes, and the refusal is still a refusal; it is only empty. A
host-wide alternative is `AddProblemDetails()` with `UseStatusCodePages()`, which gives
every empty `401` and `403` in the application a body, yours included. It depends on where
the middleware sits in your pipeline, so it is yours to place.

### Acting on another tenant

A few endpoints take the tenant from the request instead of the caller: another
tenant's provider bindings, egress policy and tool policy (`/api/tenants/{tenantId}/providers`,
`/api/tenants/{tenantId}/egress`, `/api/tenants/{tenantId}/tools`) and the tenant records (`/api/tenants`). The
caller's own tenant needs only the role and scope the endpoint names. Another tenant
needs platform authority, and each identity proves it differently:

| Caller | Platform authority |
|---|---|
| API key | The key also carries the `PlatformAdmin` scope |
| Static `AuthToken` | Always — it identifies the installation, not a tenant |
| Claims principal, tenants separated | The `TraconPolicies.PlatformAdmin` policy (`Tracon.PlatformAdmin`) passes |
| Anonymous, same machine | Always — the zero-configuration local operator |

Unlike the three role policies, a missing `Tracon.PlatformAdmin` registration
**denies**: a claims-authenticated Admin of one tenant does not reach another tenant's
secrets by default. Tenants count as separated when `UseTenancy()` turns resolution on
**or** when your application binds its own `ITenantContext`; a host that resolves tenants
itself (ABP, Finbuckle, its own claim) is held to the same rule. A single-tenant
installation needs no new policy.

`GET /api/meta` reports the answer for the caller as `roles.canAdministerPlatform`, true only
with the Admin level as well. The console offers its
[Tenants screen](/ui/#tenants) only then.

### Looking at another tenant

A platform operator often has to look at a customer's failed run, its event stream or its
pending approvals without going to the database. The management API lets that caller name
the tenant a request acts on in the `X-Tracon-Target-Tenant` header (the name follows the
[wire identity](#the-names-tracon-shows-on-the-wire): `X-Acme-Target-Tenant` for the name `acme`), and the console puts a
tenant switcher in its top bar for it. The feature is **off by default** and is switched on
in `MapTracon`:

```csharp
app.MapTracon("/tracon", options =>
{
    options.RequireAuthorization("TraconOperators");
    options.CrossTenantAccess = CrossTenantAccessMode.ReadOnly;
});
```

| `CrossTenantAccess` | A header that names another tenant |
|---|---|
| `Off` (default) | `403` |
| `ReadOnly` | `GET` and `HEAD` act on that tenant; every other method answers `403` |
| `ReadWrite` | Every method acts on that tenant; the endpoint's own role policy and API key scope still apply |

Each request is judged in this order, and every refusal except the first is a `403`:

1. The value must be one tenant id, sent once (`400` otherwise; the value is never repeated in the answer or the log).
2. A value that names the caller's own tenant is no switch at all.
3. The mode must not be `Off`, and the installation must separate tenants.
4. With `TraconTenancyOptions.AllowedTenants` set, the tenant must be on the list.
5. The caller needs platform authority, the table above.
6. In `ReadOnly`, the method must be `GET` or `HEAD`.

The request runs in the target tenant twice over: Tracon opens `AmbientTenantScope`, and a registered
`IHostTenantScope` (the one the job worker opens around a job) is called with the target too, in the
endpoint and around a streamed answer, so your run gate, tools and run event sinks work in the tenant
Tracon records the work in. Only then is your `ITenantContext` asked whether it answers the target, the
order the job worker keeps, so a context that reads your framework's current tenant works; one that
answers neither scope is refused, never run in the caller's own tenant. An application that binds its
own `ITenantContext` and registers no `IHostTenantScope` can read another tenant but not change it: in
`ReadWrite`, every request but `GET` and `HEAD` answers `403` (`Cross-tenant write unavailable`).
`UseTenancy` keeps no scope besides the ambient one and is not affected. A `Begin` that throws answers
`500`; the exception is logged and never returned.

**Who the caller is stays decided in the caller's own tenant.** Step 5 runs before the target tenant
comes into effect. Later questions about the caller inside the target are answered from that decision
and not asked again there: a route that names a tenant and `canSwitchTenant` on
`GET /api/tenants/current`. With [session ownership](/concepts/sessions/) on, the session management
policy is asked in the caller's own tenant too, before the switch: an operator who holds it sees every
session of the tenant it visits, and one who does not gets its own sessions, which in another tenant is
none. If your authorization requirements read the current tenant (permission grants kept per tenant, as
ABP keeps them), a host operator's grant is not found inside the target, and asking there would refuse
the operator on the tenant it was let into. A session a user owns still opens only for that user, the
same rule as inside the tenant; read its runs (`GET /api/runs?sessionId=…`) instead.

Your own code that runs inside the target is not covered by this: your run authorization handler, a
tool, a run event sink. Your `IHostTenantScope` has switched your framework to the target tenant, so a
permission check there looks up the target tenant's grants. Check a host-level permission in the
caller's own tenant (switch back for that call), or decide by a claim. A run your handler refuses is
answered `404`, the same as a missing run, even though the run list showed it: the list asks your
handler once for the listing, not once per run. The refusal is logged at `Debug` under
`Tracon.RunAuthorization` with the run, its agent and its session.

A tenant's **quota rules** are the platform's limit on that tenant, so they also have routes that name
the tenant, like its providers and its tool policy: `GET`, `PUT` and `DELETE
/api/tenants/{tenantId}/quotas` and `GET /api/tenants/{tenantId}/quotas/usage`. They answer as
`/api/quotas` does, need platform authority for a tenant other than the caller's own, write the audit
entry to that tenant's trail with the operator as the actor, and work in every mode, `Off` and
`ReadOnly` included, because the tenant is in the route and not in the header.

Only the management API honours the header. The OpenAI-compatible routes (`/v1/*`), AG-UI, A2A,
MCP, the voice socket and the inbound triggers refuse a request that names another tenant with
`403` rather than run it in the caller's own tenant. The audit trail records the operator who made
a change in `ReadWrite`, not the tenant. Streamed answers (the run and workflow event streams) stay
in the target tenant for their whole life.

`GET /api/tenants/current` answers `tenantId` (the tenant the request acts on), `ownTenantId`,
`canSwitchTenant` and `crossTenantAccess`, so a misconfigured host shows at once. The console's
tenant list comes from `GET /api/tenants/directory`, which answers only while the feature is on
and only to a caller with platform authority; see
[Governance](/concepts/governance/#acting-as-a-platform-operator).

:::caution[Reverse proxies change the network boundary]
The loopback rule sees the connection presented to ASP.NET Core. A proxy on the same
machine connects over loopback or a Unix socket, so Tracon also treats a request that
still carries `X-Forwarded-For`, `Forwarded`, or `X-Real-IP` as remote. Configure the
`ForwardedHeaders` middleware with your trusted proxies, so it consumes the header and
the client address becomes the connection address, and HTTPS at the proxy. In
production, require role policies even when the proxy already authenticates users.
:::

## The names Tracon shows on the wire

Some names leave the installation on every request: header names, the `User-Agent` of a webhook, the start of an
API key, the voice sub-protocols, the AG-UI event names, the health check entry and the names an MCP peer reads. By default they say `Tracon`, which tells a caller
or a receiver which product, and so which published advisories, sit behind your service. One setting renames them
all:

```json
{ "Tracon": { "Identity": { "Name": "acme" } } }
```

```csharp
builder.AddTracon();          // reads Tracon:Identity with the rest of the section
app.MapTracon("/acme");       // the path prefix is a separate choice: rename it too
```

| Surface | Default | With `Name = "acme"` |
|---|---|---|
| Tenant and target tenant headers | `X-Tracon-Tenant`, `X-Tracon-Target-Tenant` | `X-Acme-Tenant`, `X-Acme-Target-Tenant` |
| Data subject export count header | `X-Tracon-Unresolved-Conversations` | `X-Acme-Unresolved-Conversations` |
| Webhook and inbound trigger headers | `X-Tracon-Event`, `-Delivery`, `-Timestamp`, `-Signature` | `X-Acme-Event`, `-Delivery`, `-Timestamp`, `-Signature` |
| Webhook `User-Agent` | `Tracon/1.0` | `Acme/1.0` |
| New API keys | `ap_…` | `acme_…` |
| Voice sub-protocols | `tracon.voice.v1`, `tracon.token.` | `acme.voice.v1`, `acme.token.` |
| AG-UI `CUSTOM` events | `tracon.run`, `tracon.client_call_withheld`, `tracon.snapshot_unavailable` | `acme.run`, `acme.client_call_withheld`, `acme.snapshot_unavailable` |
| AG-UI message ids Tracon fills in | `tracon-message-1` | `acme-message-1` |
| Health check entry of `AddTraconHealthChecks()` | `tracon` | `acme` |
| MCP server and client name, version | `tracon`, `1.0.0` | `acme`, `1.0.0` |
| MCP tool names | `tracon_{agent}` | `acme_{agent}` |

A name with a `-` is capitalized part by part: `acme-ai` gives `X-Acme-Ai-Tenant` and `Acme-Ai/1.0`, and API keys
start with `acme_ai_`. Each derived name can also be set alone — `HeaderPrefix`, `ProtocolPrefix`, `ApiKeyPrefix`,
`UserAgent`, `McpServerName`, `McpServerVersion`, `McpClientName`, `McpClientVersion` — and a name set alone wins.
The MCP version is `1.0.0` unless you set one, so the library version is never shown. The rules for each value are in
the [configuration reference](/reference/configuration/#wire-identity); a value outside them stops the host at
startup.

Three settings you may already have keep their meaning. A `TraconTenancyOptions.HeaderName` you set wins over the
derived tenant header, a `TraconMcpServerOptions.ToolNamePrefix` you set wins over the derived tool prefix, and a
`McpServerOptions.ServerInfo` your application sets wins over the derived server name, and a name you pass to
`AddTraconHealthChecks("…")` wins over the derived entry name. The run's record keeps its stored event types: the
`tracon.client_call_withheld` event in `GET /api/runs/{id}/events` is a stored name, not a wire name.

Signed-in clients learn the names without a setting of their own: `GET /api/meta` returns them in `protocol`
(`targetTenantHeader`, `voiceSubProtocol`, `voiceTokenSubProtocolPrefix`, `unresolvedConversationsHeader`) to a
caller the other endpoints would let in, and the console reads them there. Webhook receivers and inbound trigger
senders do not call that endpoint, so change their header names when you rename the installation. Keys issued before
a rename keep working; read [Your own bearer token](#your-own-bearer-token) if your host has its own bearer
authentication.

## Two deliberate exemptions

**`/api/meta`** answers without authentication. The console has to learn which
authentication method to present before it can ask for anything. Every caller reads
the prefix, the authentication method and its own role levels. The build version and
the store implementations are installation detail: a caller on the network could match
an exact version against published advisories and learn which database is behind the
installation, and the header and sub-protocol names (`protocol`) tell which product is behind it. So `version`,
`storage` and `protocol` are filled only for a caller the data endpoints
would let in — a valid `AuthToken`, a valid API key, a caller your authorization policy
accepts (with a policy set, a token does not bypass it), or, with neither a token nor a
policy, the anonymous local operator. Every other caller reads `null` for all three: a remote
anonymous caller, a loopback request that still carries a forwarding header, a web page
of another site, and a revoked key or one outside its allow list. When the key store or
the authorization service fails, the answer is the narrow one, not a `500`, and the
server logs a warning. A host that serves no console turns the route off with
`MapMetaEndpoint = false`; it then answers `404` and leaves the OpenAPI document (see
[Endpoint options](/reference/endpoint-options/)).

**The console shell** — its HTML, JavaScript, and CSS — is exempt from the bearer
layer only. A browser cannot attach an `Authorization` header to a `<script src>`
request, so a locked shell would mean the user could never reach the screen that asks
for the token. The shell carries no data. The loopback restriction and the
authorization policy still apply to it, and every data endpoint behind it is fully
protected.

The real-time voice WebSocket is not an exemption: a browser cannot set a header on a
handshake either, so the token travels in the `Sec-WebSocket-Protocol` subprotocol and
is verified in constant time. A query string was rejected — it would be written to
server and proxy logs. A WebSocket is not bound by CORS, so an anonymous socket is held
to the same host and origin rule as an anonymous request. A socket that your authorization
policy authenticates (usually with a cookie, which a browser sends from any page) is held
to an origin rule too: it opens from the installation's own origin or from an entry of
`AllowedOrigins`. A socket that presents its own token or key is not judged by origin, and
neither is a client that sends no `Origin` header, such as a server.

## Outbound requests are guarded too

Tracon reaches the network from several places, and each one accepts an address that
ultimately came from a user or from a remote service. That makes each an SSRF risk —
cloud metadata endpoints (`169.254.169.254`) included, which often hand out
unauthenticated temporary credentials.

| Surface | Address comes from |
|---|---|
| Webhook delivery | A subscription's `url` |
| MCP server connections | A server definition's `endpoint` |
| Model provider calls | A tenant's provider binding `endpoint` (BYOK) |
| Generated images | The URL an image model returns instead of the image bytes |
| OpenAI live voice | The live voice `Endpoint` option |

One guard covers all of them. Private network targets are refused by default:

```json
{
  "Tracon": {
    "Egress": {
      "AllowPrivateNetworkTargets": false
    }
  }
}
```

Refused ranges include `10/8`, `172.16/12`, `192.168/16`, `169.254/16`, loopback,
CGNAT, and the IPv6 equivalents. An IPv6 address that *embeds* an IPv4 address is
reduced to that IPv4 address first and judged by the same rules, so
`::ffff:169.254.169.254`, `::169.254.169.254`, `64:ff9b::a9fe:a9fe` (NAT64) and
`2002:a9fe:a9fe::` (6to4) are all refused as well.

Turn the setting on if your MCP servers really do run inside the private network. The
rejection message names the setting, so an operator who hits it knows what to change.

The address you pass to a `Use...()` call is **not** guarded, whatever it points at.
`UseOpenAI`, `UseOpenAICompatible`, `UseAnthropic`, `UseGoogle` and `UseAzureOpenAI`
take their endpoint from your code or your configuration, so it is your decision, and a
sovereign cloud, an internal proxy or a local Ollama on `localhost` works with the
setting off. The same holds for an address you name a configuration key for
(`EndpointConfigurationName`): you write the name, so the address is your decision. Only an
address a tenant adds to its own provider binding passes through the guard; a binding that
adds no address of its own uses your setup address, which stays unguarded. The OpenAI live
voice address is the exception: it always passes through the guard.

The check lives inside the socket connect callback, so the address that is validated
is the address the socket connects to. Validating a URL and then calling it would
leave a time-of-check/time-of-use gap: `HttpClient` would resolve the name a second
time, and an attacker can change the answer between the two lookups (DNS rebinding).
Because the guard runs per connection, a name that passed when it was saved is checked
again every time it is used.

Webhook delivery keeps two extra rules of its own: only `https` is accepted (unless
`AllowInsecureHttp` is on, which permits loopback only), and redirects are not
followed — a redirect is an escape route into a private network.

### Configuration keys are fenced too

A stored record never holds a secret value; it holds the **name** of the configuration
key the value is read from. That alone is not enough, so each name must sit under an
allowed prefix. Without it, a record could name `ConnectionStrings:Default` as its
"API key" and Tracon would send that value to a remote server.

| Record | Field | Default prefix |
|---|---|---|
| Inbound trigger | `signingSecretConfigurationName` | `Tracon:TriggerSecrets:` |
| Tenant provider binding | `apiKeyConfigurationName` | `Tracon:ProviderKeys:` |
| MCP server | `headerConfigurationKeys`, `oauthClientSecretConfigurationKey` | `Tracon:McpSecrets:` |
| Webhook subscription | `headerConfigurationKeys`, `secretConfigurationKey` | `Tracon:WebhookSecrets:` |

The prefix is one per installation, so a name must also sit inside its record's
tenant. A tenant names keys under `{prefix}{tenant}:` — for tenant `acme`,
`Tracon:McpSecrets:acme:GithubToken`. A flat name directly under the prefix, such as
`Tracon:McpSecrets:GithubToken`, belongs to the default tenant, so a single-tenant
installation keeps its names unchanged. Without the tenant segment, one tenant could
name another tenant's key and point the record at an address it controls. The segment
matches the tenant id without regard to case, like configuration keys themselves.

Each prefix is configurable through the matching options section, and both rules are
enforced twice: where the record is saved, and again where the value is resolved — so
a record written before a rule existed cannot quietly read outside it.

### OAuth tokens of MCP servers

A token that an MCP server's OAuth flow returns is never written to the database. By default it stays in the
memory of the process that obtained it. With more than one instance, `Tracon:Mcp:OAuthTokenStore = DistributedCache`
keeps it in your `IDistributedCache`, encrypted with the content protector. The application does not start in that mode
while content protection is off. See
[MCP tools and OAuth across instances](/guides/mcp-across-instances/).

### The client ID metadata document is anonymous

`GET /api/mcp-servers/{name}/oauth/client-metadata` exists only when you set `MapMcpOAuthClientMetadata`, which is
off by default. It takes no bearer token, API key, or authorization policy, and the loopback restriction does not
apply: the caller is the authorization server of an MCP server, on the internet. It answers with the client's
public description and nothing else:

- The answer depends on the name in the path and on `Tracon:Mcp:OAuthCallbackBaseUri` only. The request's `Host`
  does not change it, so a forged header cannot move the redirect address.
- It reads no store and knows no tenant. A name no server has, a server of another tenant, and a disabled server
  answer the same way, so the route does not say what exists.
- It carries no secret. The client is public: authorization uses PKCE.

Revision 03 of the client ID metadata document draft tells a client not to derive a document from the request
path. Tracon does, so that it can answer for every name alike without reading a store: the name, restricted
to letters, digits, `_` and `-`, chooses which of your own callback addresses the document lists. It cannot point
anywhere else, and the client name and the base address come from your configuration only.

The provider shows the user the client name: `Tracon:Identity:McpClientName`, or the protocol prefix when that is
empty. See [OAuth without a client registered by hand](/guides/mcp-across-instances/#oauth-without-a-client-registered-by-hand).

### Credential headers are declared by key name

An MCP server or a webhook receiver often wants a credential in a header other than
`Authorization` — `X-Api-Key`, `Ocp-Apim-Subscription-Key`, `Cookie`. Declare it in
`headerConfigurationKeys`, a map from the header name to the configuration key its
value is read from:

```json
{
  "endpoint": "https://mcp.example.com/mcp",
  "headerConfigurationKeys": { "X-Api-Key": "Tracon:McpSecrets:acme:SearchKey" }
}
```

Every name in the map goes through the same prefix and tenant rules as the fields
above, on save and again on every connection or delivery. A webhook delivery whose
subscription names a key outside its tenant is dropped, and an MCP server in that
state does not connect. A response returns the map as stored: it holds names, not
values.

The extra plain `headers` of an MCP server or a webhook subscription are the one
free-text exception: they are stored in plain text and sent as given. A save rejects a
plain header whose name looks like a credential — `Authorization`, any name containing
`api-key`, `token`, `password` or `secret`, `Cookie`, or any name ending in `-key` —
with `400`, and the response names `headerConfigurationKeys` as the place for it. A
header name may appear only once across both maps, compared without regard to case.

The name rule is a heuristic. It also catches `X-Idempotency-Key`, which is harmless:
move the value into configuration. It misses names such as `X-Auth`, `X-Signature` or
`X-Session-Id`, so a credential under such a name would still be stored in plain text.
That is why no response returns a stored plain header value — every read and save
response carries the header names with the value `***`, and the audit trail records
the names only. A save that sends `***` back as a value is rejected with `400`: a
client that reads, edits and saves a record must send the real value of every header
again.

A save that leaves `headers` or `headerConfigurationKeys` out, or sends `null`, keeps
the stored map; `{}` removes it. The console's forms send a map only when you change it.
A save that does not touch the headers keeps them; a row you remove, or a map you
rewrite, is saved and replaces the stored map. The side effect: changing only the
address keeps the headers, so the stored plain values and the credential values resolved
from configuration go to the **new** address. The console names those headers when the
host changes, and the server logs a warning with the names when the save left their map
out. Change the maps in the same save, or clear them, when an address moves to a party
that should not receive them.

## What is stored in the clear

By default, Tracon does **not** encrypt content at rest. Your database holds
these in plain form unless you turn on [content protection](#at-rest-content-protection)
below, so plan for that before storing regulated data:

| Column | What it holds |
|---|---|
| `sessions.state` | Microsoft Agent Framework's serialized session state |
| `workflow_checkpoints.state` | A workflow run's serialized checkpoint, which carries its messages |
| `conversation_items.item` | One stored chat message |
| `run_inputs.messages` | The prompt a run was started with |
| `run_inputs.parameters` | The parameter values a run was started with |
| `run_events.text`, `run_events.payload` | Streamed output and event detail |
| `tool_invocations.arguments`, `.result` | What a tool was called with, and what it returned |
| `attachments.content`, `agent_files.content` | Uploaded bytes and agent file contents |
| `responses.payload` | Reserved for provider responses; no store writes to this table today |

Secrets are the exception and are handled separately: a credential value is never
written to the database. Only the **name** of the configuration key is stored, and the
value is resolved at call time from your configuration. API keys are stored as a
SHA-256 hash, never as a recoverable value.

Two columns hold operator text that can still carry a credential: the plain `headers`
of `mcp_servers` and `webhook_subscriptions`. A save rejects credential-looking names
there, but a credential under a name the rule misses (`X-Auth`, `X-Signature`) is
stored in plain text. Declare such a header in `headerConfigurationKeys` instead. Rows
written before that rule existed keep working; each connection or delivery logs a
warning that names the header, never its value.

## At-rest content protection

`AddContentProtection(...)` encrypts the twelve columns above with AES-256-GCM before
they reach the database, and decrypts them transparently on read — the rest of
Tracon, and your own code, never sees ciphertext. It is off by default (no
surprises); turning it on is a deliberate, explicit call: the call below sets `Enabled`
to `true` before your delegate runs, so naming the keys is enough.

```csharp
builder.AddTracon()
       .AddContentProtection(options =>
       {
           options.ActiveKeyId = "2026-08";
           options.Keys["2026-08"] = "ContentProtectionKeys:2026-08";
       })
       .UsePostgreSql(connectionString);
```

To keep the keys and switch protection off, write `options.Enabled = false` in the
delegate. A call with no delegate, as in `AddContentProtection()`, only registers the
protector and leaves `Tracon:ContentProtection:Enabled` to configuration.

`UsePostgreSql` comes from the `Tracon.PostgreSql` package, which the `Tracon` meta package does not include: `dotnet add package Tracon.PostgreSql --prerelease`.

`Keys` never holds a key's raw material — it maps a key id to the **name** of
another configuration key, the same indirection Tracon uses for provider
credentials. The raw 32-byte, base64-encoded key lives only in `dotnet user-secrets`
or an environment variable:

```
dotnet user-secrets set "ContentProtectionKeys:2026-08" "<32-byte base64 key>"
```

The host reads the **active** key when it starts, if the configuration holds a value for it. A value that is not base64,
or that does not decode to 32 bytes, stops the start, and the message names the configuration key and never the value.
Without that check the first protected write would fail inside the run's best-effort recording: the run would answer, the
protected columns would stay empty, and the only trace would be a counter. A key with no value at all stops the start of a host that has a
database provider (SQLite, PostgreSQL or SQL Server): every protected write reads the key, a recording write is best
effort, and without the check the runs would answer while their records and inputs were lost and no session was saved.
A host on in-memory stores never calls the protector, so it starts with the key name alone. Switch protection off
(`Tracon:ContentProtection:Enabled` false) if you want a database without a key. A key you
keep to read old rows is not read at the start either, so a rotation can add the new key before the old one is retired; a
row that needs the old key and cannot find it fails by name when it is read.

Three limits are worth knowing before you rely on this:

- **It protects data at rest, not a running process.** A process holding the key
  still sees plaintext once a value is read back — this closes a stolen backup, a
  discarded disk, or a misconfigured table permission, not a compromised
  application server. What leaves the process is plaintext too: a data subject
  export, and the rows a retention policy hands to your `IArchiveSink`. Encrypt the
  archive in the sink if it must stay encrypted at rest. A session's
  [workspace files](/guides/context-and-memory/#see-what-a-sessions-workspace-holds)
  come back as plain text from `GET /api/sessions/{id}/workspace/file` to any
  `Reader` with the `runs:read` scope who may read that session. The same holds for
  [conversation memory](/guides/context-and-memory/#remember-a-user-across-sessions):
  it stores the text of what a user and the agent said in your own vector store, in
  plain text, whatever protects the session tables. Protect that store yourself.
- **A protected column cannot be searched or filtered on the server.** Agent file
  search still returns correct results, but the server-side prefilter is skipped
  and every candidate file is decrypted and matched on the client instead.
- **Only new writes are protected.** Turning protection on does not retroactively
  encrypt existing rows, and turning it off does not decrypt them — each row stays
  readable either way, because Tracon decides whether a value is encrypted by
  looking at the value itself, never at configuration. Key rotation is lazy for the
  same reason: an old key id stays configured for as long as any row still carries
  it, and losing that key makes those rows unrecoverable.

An attachment kept in your own `IAttachmentStorage` (S3, Blob) is protected the same way:
with attachments in scope, the storage is handed the envelope the column would hold, not
the file, and Tracon opens it when the attachment is read. Its length is not the
attachment's `ByteSize`, which stays the file's, and the storage must give the bytes back
unchanged. An object it holds from before protection was on reads as it is. A storage
that encrypts on its own as well protects the content twice and still reads correctly.

Protect what this does not cover at the layer below: full-disk or tablespace
encryption, a managed database with encryption at rest, and retention policies that
delete what you no longer need.

## The boundaries Tracon enforces

The layers above are what you configure. This table is the other question — which
boundaries exist at all, what each one refuses, and where the detail lives. A security
report is assessed against this list; see the [security
policy](/reference/security-policy/) for what is in and out of scope.

| Boundary | What it refuses | Detail |
|---|---|---|
| Endpoint access | An unauthenticated or unauthorized caller | [The layers](#the-layers) |
| Tenant isolation | Reading or writing another tenant's rows | [Multi-tenancy](/concepts/governance/#multi-tenancy) |
| Cross-tenant access | A target tenant header while the feature is off, outside the management API, without platform authority, or with a write in read-only mode | [Looking at another tenant](#looking-at-another-tenant) |
| Session ownership | Continuing a conversation the caller does not own | [Session ownership](/concepts/governance/#below-the-tenant-session-ownership) |
| Tool authorization | A tool call the caller is not entitled to make, or a tool the tenant's tool policy does not name | [Tool authorization](/concepts/governance/#tool-authorization), [Per-tenant tool policy](/concepts/tools/#per-tenant-tool-policy) |
| Tool approval | An unapproved tool call, until a human decides | [Approvals](/concepts/governance/#approvals) |
| Tool definition | A tool written from the console — tools exist only in code | [Tools](/concepts/tools/) |
| Script execution gates | A skill script starting without a grant or with an interpreter off the allowlist, or a stored or code-defined one starting after its content changed since the grant | [Skill scripts](/concepts/tools/#skill-scripts--the-strict-exception) |
| Outbound egress | A request to a private network target or a disallowed host | [Outbound requests](#outbound-requests-are-guarded-too) |
| Tenant provider policy | A tenant's data reaching a model, speech, live voice, image or embedding provider its egress policy does not name, or a call billed to the shared key while the tenant has its own | [Per-tenant provider credentials and egress](/concepts/governance/#per-tenant-provider-credentials-and-egress) |
| Content guards | Input or output a configured guard rejects | [Content guards](/concepts/governance/#content-guards) |
| Secret handling | A secret value reaching storage, a log, or a response. A tenant's own provider key is also replaced in a provider's error text; the shared startup key and a partial quote are not ([limits](/guides/provider-error-text/#provider-error-text-in-logs)) | [What is stored in the clear](#what-is-stored-in-the-clear) |
| At-rest protection | Readable content in a database you do not fully trust | [At-rest content protection](#at-rest-content-protection) |
| Audit trail | Nine operations proceeding without their record | [What is guaranteed to be written](/concepts/governance/#what-is-guaranteed-to-be-written) |
| Quotas and rate limits | Spend and request volume above the configured ceiling | [Quotas and rate limits](/concepts/governance/#quotas-and-rate-limits) |
| Production profile | A host starting with a security decision never made | [Requiring a production decision](/concepts/governance/#requiring-a-production-decision) |

Individual .NET types restate the boundary they sit on in their own API reference
page, so the constraint is visible at the point of use as well as here.

This table says what each boundary refuses. For who it refuses — the attacker
profiles behind "unauthenticated", "another tenant", "a malicious MCP server" — and
which combinations are accepted risk rather than a covered boundary, see the [threat
model](/reference/threat-model/).

## A short checklist

- [ ] `AllowRemoteAccess` is on only together with a token, a key, or a policy
- [ ] `MapMetaEndpoint` is off on a host that serves no console
- [ ] If callers should not see the product name, `Tracon:Identity:Name` and the `MapTracon` path prefix are both set
- [ ] A multi-tenant installation registers `Tracon.PlatformAdmin` for its operators, and each tenant's secrets sit under `{prefix}{tenant}:`
- [ ] Secrets are in user-secrets, the environment, or a secret store — never a file
- [ ] Roles are bound to your claims, and `RequireRolePolicies` is on
- [ ] Quotas are set, so one caller cannot spend the whole model budget
- [ ] Retention policies exist for run events and traces
- [ ] Encryption at rest is provided by the database or the disk, `AddContentProtection(...)`, or both
- [ ] Skill script execution is left off unless you have read what it does; when it is on,
      scripts run in a container under an unprivileged user, or in your own
      [script executor](/guides/write-your-own-script-executor/) bound with
      `RequireCustomBinding<ISkillScriptExecutor>()`
- [ ] `Tracon:Egress:AllowPrivateNetworkTargets` is on only if your MCP servers or
      tenant provider endpoints really are on the internal network (the endpoint of a
      `Use...()` call is not guarded, so a private setup endpoint does not need it)
- [ ] `IToolAuthorizationHandler` is implemented for any tool that should not be callable
      by every caller — see [Tools: authorization and timeout](/concepts/tools/#authorization-validation-and-timeout) —
      or, in a multi-tenant host, `Tracon:Tools:RequireTenantPolicy` is on and each tenant has a
      [tool policy](/concepts/tools/#per-tenant-tool-policy)
- [ ] `RequireProductionProfile()` is called, so the production decisions (tenant
      separation, role policies, tool authorization, tenant egress and the rest) cannot be
      skipped in silence — see
      [Make a production decision required](/guides/embedding/#make-a-production-decision-required)

## Read next

- [Security policy](/reference/security-policy/) — reporting a vulnerability, and scope
- [Governance](/concepts/governance/) — audit trail, quotas, tenancy
- [Architecture](/concepts/) — how the pieces fit
