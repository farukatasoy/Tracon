---
title: MCP tools and OAuth across instances
description: Run an OAuth MCP server on two instances - where the token lives, how the provider's redirect reaches either one, and what the mode checks at start.
---

An MCP server that uses OAuth works on two instances when you change one setting. Two things differ
from a single instance, and the first needs no setting.

**Every instance discovers.** Each instance keeps its own catalog of remote tools and the live connection a tool
call goes through. Discovery therefore runs on every instance, also with `Tracon:SingletonExecution:Enabled` on.
With two instances, each opens one connection to each server and lists its tools once for each
`Tracon:Mcp:RefreshInterval` (5 minutes by default). A change you make in the console reaches the instance that
took the request at once and the other instance at its next refresh.

[Skills of an MCP server](/concepts/tools/#skills-from-an-mcp-server) use the same connection. Each instance lists a
server's skills when one of its runs needs them, keeps the list until its own next tool refresh, and reads a skill's
files when a run asks for them.

**A token must be where every instance can read it.** `Tracon:Mcp:OAuthTokenStore` says where:

| `OAuthTokenStore` | Token | A callback on the other instance | Cost |
|---|---|---|---|
| `Memory` (default) | The memory of the process that obtained it | The page says that this instance may not have started the authorization | None |
| `DistributedCache` | Your `IDistributedCache`, encrypted with the content protector | Completes the flow | One cache read for each request the MCP client sends |

Both modes keep the token out of the Tracon database. A token also belongs to the endpoint and client id it was
issued for: when you change either, the server asks for authorization again.

```json
{
  "Tracon": {
    "Mcp": {
      "OAuthCallbackBaseUri": "https://myapp.example.com/tracon/",
      "OAuthTokenStore": "DistributedCache"
    },
    "ContentProtection": {
      "Enabled": true,
      "ActiveKeyId": "2026-10",
      "Keys": { "2026-10": "ContentProtectionKeys:2026-10" }
    }
  }
}
```

```csharp
builder.Services.AddStackExchangeRedisCache(options =>
    options.Configuration = builder.Configuration.GetConnectionString("Redis"));

builder.AddTracon()
       .AddContentProtection()
       .UseMcp(builder.Configuration.GetSection(TraconMcpOptions.SectionName), configure: null);
```

Register your SQL provider on the same chain, as in [Persistence](/getting-started/persistence/). The refresh lease lives
in that provider's lease table; without a provider the lease lives in one process (see the list below).

The mode checks what it needs when the application starts:

- No `IDistributedCache` is registered: the application does not start, and the message names the missing
  registration.
- Content protection is off: the application does not start. A token is never written to a cache as plain text, and no
  setting allows it.
- The cache lives in one process (`AddDistributedMemoryCache`): the application starts with a warning, because other
  instances do not see its entries. ASP.NET Core registers this cache without being asked when you call
  `AddControllersWithViews` or `AddRazorPages`, so read the warning.
- The lease store lives in one process (no SQL provider): the application starts with a warning. Instances then refresh a
  token without waiting for each other.

The provider redirects the administrator's browser to the callback address, and the load balancer picks the instance.
The authorization itself cannot move: the connection call that waits for the code, and the PKCE verifier it holds, stay in
the process that started the flow. The instances meet in the cache.

```mermaid
sequenceDiagram
    accTitle: An OAuth callback that reaches the other instance
    accDescr: Instance A starts the authorization and announces the state in the shared cache. The provider redirects the browser to instance B. B finds the announcement, leaves the code in the cache, and waits. A takes the code, exchanges it with the PKCE verifier it holds, stores the token, and leaves the result. B reads the result and answers the browser.
    participant Browser as Administrator's browser
    participant A as Instance A (starts the flow)
    participant Cache as Shared IDistributedCache
    participant P as Provider
    participant B as Instance B
    Browser->>A: POST oauth/start
    A->>Cache: announce the state (10 minutes)
    A-->>Browser: authorization address
    Browser->>P: consent
    P->>B: GET oauth/callback?code&state
    B->>Cache: is the state announced?
    B->>Cache: leave the code, encrypted
    A->>Cache: take the code (once)
    A->>P: exchange the code with the verifier
    A->>Cache: store the token, leave the result
    B->>Cache: read the result
    B-->>Browser: Authorization complete
```

These rules apply to `OAuthTokenStore = DistributedCache`:

- The callback endpoint takes no bearer token (the provider's redirect cannot carry one), and in this mode it writes
  to your cache for the instance that does not own the flow. It writes only for a `state` that an instance announced,
  and it refuses a `state` that is not 16 to 128 URL-safe characters or a code longer than 4096 characters before it
  touches the cache. Every entry ends by itself, and the code and the result are encrypted. The endpoint has no rate
  limit of its own: it is outside the management API's limiter. Limit requests to it in your ingress.
- The cache entry of a token ends after `Tracon:Mcp:OAuthTokenSlidingLifetime` without a read or a write (30 days by
  default); a read starts the time again. A server that is switched on is read at each refresh interval, so its entry
  does not end. The entry of a deleted server ends after that time, unless the refresh that notices the deletion removes
  it first. A server that stays switched off is not read: after that time its entry ends and the server asks for
  authorization again. The 30 days is an estimate: a provider does not tell how long its refresh token lives.
- The cache key is a digest of the tenant and the server name; no name and no `state` is in a key.
- One instance at a time refreshes a token. The instance that reads an expired token takes a lease in the lease store; the
  other instance reads the cache until the new token is there, for at most 30 seconds, and then uses what it has. The lease
  is "eventually correct, not strictly exclusive" (see `ISingletonLeaseStore`): it makes two refreshes with one refresh
  token rare, not impossible. A provider that rotates refresh tokens and refuses a token it has seen can ask for a new
  authorization after such a refresh. The lease is released when the new token is stored. When the refresh fails (the
  provider answers with an error), nothing is stored and the lease ends by itself after 30 seconds; the other instance
  then waits for those 30 seconds, and after them it behaves as it does without the lease.
- A cache that fails does not stop the application. A read that fails returns no token and logs a warning, so the server's
  tools drop out of the next refresh as they do for a server that cannot be reached. A write that fails ends the
  authorization that stored the token. When it fails after a refresh, and the provider rotated the refresh token, the new
  token is lost and the old refresh token no longer works: the server asks for authorization again. The
  `Memory` mode has no such path: it keeps the token in the process.
- The process keeps no second copy of a token, because a copy could refresh with a refresh token the provider has
  replaced. The MCP client therefore reads the cache for each HTTP request it sends: connecting and listing the tools
  took two requests and two reads (measured 2026-10-29, `ModelContextProtocol.Core` 2.3.0, a token in the cache).
  The sequence is the SDK's, and a new SDK version can change it. Choose a cache whose read you can afford on that path.
- A token written under an encryption key that is no longer configured cannot be read. It counts as no token, and the
  server asks for authorization again. Keep an old key configured until its tokens are gone, as for other protected content.

## OAuth without a client registered by hand

An OAuth server needs to know which client asks for the token. Register a client with the provider and save its id
in `oauthClientId` (the default, `oauthClientRegistration: "PreRegistered"`). When the provider has no page to register
one, and it reads client ID metadata documents, let Tracon publish the document instead:

```json
{
  "endpoint": "https://mcp.example.com/mcp",
  "oauthEnabled": true,
  "oauthClientRegistration": "ClientMetadataDocument"
}
```

```csharp
app.MapTracon("/tracon", options => options.MapMcpOAuthClientMetadata = true);
```

The client id is then the address of the document,
`{Tracon:Mcp:OAuthCallbackBaseUri}api/mcp-servers/{name}/oauth/client-metadata`. The provider reads that address
during the authorization and finds the client name, the one callback address, and that the client is public:
it has no client secret, and `oauthClientId` and `oauthClientSecretConfigurationKey` must be empty. Four things
have to hold:

1. `OAuthCallbackBaseUri` is an **HTTPS** address the authorization server can reach. A provider on the public
   internet cannot read an address inside your network.
2. `MapMcpOAuthClientMetadata` is `true`. The route is anonymous, because the provider carries no credential of
   yours; see [the client ID metadata document is anonymous](/getting-started/security/#the-client-id-metadata-document-is-anonymous).
3. The provider supports these documents (`client_id_metadata_document_supported` in its metadata). Tracon does
   not check it first: a provider that does not support them refuses the unknown client id on its own page.
4. The provider lists `none` first in `token_endpoint_auth_methods_supported`. The MCP SDK takes the first entry
   and offers no way to choose. With `client_secret_basic` first, the token request carries the client id in a
   `Basic` header with an empty password, which a provider can refuse with `invalid_client`.

Tracon **never registers a client dynamically** (RFC 7591), with either kind. A dynamic registration can return a
client secret, and Tracon creates and stores none. Changing the kind, or the callback base of a document client,
makes another client: the token of the previous one is not used, and you authorize the server again.

## When a server names another authorization server

A registration belongs to one authorization server. The first authorization that succeeds records its address in the
registration's `oauthIssuer`, and you can also set it yourself before that. When the MCP server starts to name another
one in its metadata, nothing moves by itself:

```mermaid
flowchart TD
    accTitle: What happens when an MCP server names another authorization server
    accDescr: While no authorization server is recorded and no token is stored, nothing is compared and an authorization goes to the named server, client secret included. Otherwise the background connection never follows the change, fails, and a warning names both servers. When an administrator selects Authorize, a registration without a client secret starts a new authorization while the old token stays stored, and a registration with a client secret stops with status 409.
    M["The server names another authorization server"] --> T{"Is a server recorded, or a token stored?"}
    T -->|no| Z["No comparison: Authorize goes to the named server, client secret included"]
    T -->|yes| W{"Who connects?"}
    W -->|"background connection"| B["Fails, and a warning names both servers"]
    W -->|"administrator: Authorize"| S{"Client secret on the registration?"}
    S -->|no| N["New authorization at the new server, which is recorded"]
    S -->|yes| X["409: the request sends nothing to the new server"]
```

- **The background connection never follows the change.** The server's tools drop out after
  `Tracon:Mcp:StaleToolRetention`, and the log names the old and the new server and asks you to authorize again.
- **Without a client secret** (a public client, or a client ID metadata document), **Authorize** starts a new
  authorization at the new server. The old token is set aside for that flow only and is replaced when the new one
  arrives; if you close the tab, it is still there.
- **With a client secret**, the secret was registered with the old server, so **Authorize** answers `409` and that
  request sends nothing to the new one. Check that the new authorization server is the one you expect. Then save the MCP
  server with a client id and secret registered there and with `oauthIssuer` set to the new address, and authorize again.

Both outcomes of **Authorize** write `mcp.oauth.authorization-server-changed` to the audit trail, and a recorded
address writes `mcp.oauth.issuer-recorded`.

**The recorded address does not depend on the token.** It is in the MCP server's own record, so a restart, another
instance or a lost cache entry does not remove the check. A save that leaves `oauthIssuer` out keeps it; an empty string
removes it.

**The first authorization has nothing to compare with.** While `oauthIssuer` is empty and no token is stored, the
authorization goes to whichever server the MCP server names, and **the client secret is sent to that server**. This is
the case for a new registration, and for one that was last authorized before Tracon recorded the address. To decide the
server yourself, set `oauthIssuer` before you select **Authorize**. Its value is one of the `authorization_servers` in
the MCP server's protected resource metadata.

## Read next

- [Production deployment](/guides/production/#design-the-process-topology) — the other things that differ with more than one instance
- [Tools](/concepts/tools/) — how a remote MCP server's tools reach an agent, and the approval rule they carry
- [Threat model](/reference/threat-model/) — what a token in a shared cache is and is not protected against
