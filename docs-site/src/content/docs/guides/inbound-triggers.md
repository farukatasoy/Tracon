---
title: Inbound triggers
description: Let an external system such as Slack start a queued agent or workflow run over a signed HTTP request, with no bearer token.
---

An inbound trigger is the reverse of an [outbound webhook](/concepts/webhooks/):
instead of Tracon notifying another system, another system starts a run in
Tracon. A Slack slash command, a support-desk ticket event, or a queue
consumer can all become the start of an agent or workflow run without holding
a Tracon API key.

The accept endpoint is always queued and always returns `202 Accepted` — there
is no synchronous mode. A caller that needs the model's answer inline should
use the normal run endpoint instead; see
[Jobs, schedules, and queues](/guides/background-work/) for how
queued runs execute.

```mermaid
flowchart TD
    accTitle: What a signed inbound event passes before a run starts
    accDescr: The accept endpoint carries no bearer token. The tenant comes from the URL, the trigger must exist and be enabled, the timestamp must be inside the tolerance window, and the HMAC signature must verify. The signature is then reserved as the replay key, so an identical retry gets 409 rather than a second run. Every rejection returns the same generic 401.
    REQ["POST /api/triggers/tenant/name<br/>no Authorization header"] --> TEN["Tenant from the URL only"]
    TEN --> TRG["Trigger exists and is enabled"]
    TRG --> TS["Timestamp inside TimestampTolerance"]
    TS --> SIG["HMAC signature verifies"]
    SIG --> IDEM{"Signature already reserved?"}
    IDEM -->|yes| CONF["409 Conflict<br/>never a second run"]
    IDEM -->|no| Q["202 Accepted<br/>queued run"]
    TEN -.->|any failure| GEN["One generic 401<br/>names cannot be enumerated"]
    TRG -.->|any failure| GEN
    TS -.->|any failure| GEN
    SIG -.->|any failure| GEN
```

## Define a trigger

```bash
dotnet user-secrets set "Tracon:TriggerSecrets:Slack" "whsec_..." \
  --project samples/Tracon.Api
```

```bash
curl -sS -X PUT \
  https://agents.example.com/tracon/api/triggers/slack \
  -H "Authorization: Bearer $TRACON_API_KEY" \
  -H 'Content-Type: application/json' \
  -d '{
    "targetKind": "agent",
    "targetName": "support",
    "signingSecretConfigurationName": "Tracon:TriggerSecrets:Slack",
    "payloadMode": "path",
    "payloadPath": "event.text",
    "enabled": true
  }'
```

A trigger saved without `enabled` is saved paused and accepts nothing until you save it with `true`.

`signingSecretConfigurationName` carries only the configuration **key's
name** — never the secret value. Tracon reads the value from
`IConfiguration` at request time, the same rule tenant provider bindings and
MCP server credentials follow. The name must be under
`TraconInboundTriggerOptions.AllowedConfigurationPrefix`, which defaults
to `Tracon:TriggerSecrets:`, and inside the trigger's own tenant. The example
above uses a flat name, which belongs to the default tenant; a trigger of tenant
`acme` names `Tracon:TriggerSecrets:acme:Slack`. A name in another tenant's space
is rejected with `400`.

`targetKind` is `agent` or `workflow`. `payloadMode` controls how the request
body becomes the run's message:

| Mode | Behavior |
|---|---|
| `wholeBody` (default) | The whole request body becomes the message, as JSON text |
| `path` | A single field, selected by a dotted `payloadPath` (for example `event.text`), becomes the message |

There is no template language here — the same rule that keeps tool
approval conditions free of expression evaluation. A consumer that needs to
reshape the payload does so before it reaches Tracon.

## Send a signed event

```bash
curl -sS -i -X POST \
  https://agents.example.com/tracon/api/triggers/default/slack \
  -H 'Content-Type: application/json' \
  -H "X-Tracon-Timestamp: $(date +%s)" \
  -H "X-Tracon-Signature: sha256=$SIGNATURE" \
  -d '{"event":{"text":"Reset my password"}}'
```

The signature is the same HMAC-SHA256 contract
[outbound webhooks](/concepts/webhooks/#signature-and-secrets) use, in the reverse
direction — sign `{unixTimestamp}.{rawBody}` with the trigger's secret:

```csharp
var signature = WebhookSigner.Sign(rawBody, DateTimeOffset.UtcNow, secret);
```

The header names follow the installation's
[wire identity](/getting-started/security/#the-names-tracon-shows-on-the-wire). With
`Tracon:Identity:Name` set to `acme`, the sender signs the same string and sends
`X-Acme-Timestamp` and `X-Acme-Signature`; the `X-Tracon-*` names are then not read, and a request
that carries only them answers `401`.

A valid request returns `202 Accepted` with a `Location` header, exactly like
a queued agent run. For an agent target, the response also carries `runId`;
poll `GET /api/runs/{runId}` for the outcome. For a workflow target, `runId`
is `null` until the queued job runs — poll `GET /api/jobs/{jobId}` instead.

The queued run carries the user and labels your `IRunAttributionContext`
resolves for the accept request — for example labels read from a header the
sender sets. An attribution that breaks a label limit is a `400`, as on every
endpoint that starts a run
([run attribution](/concepts/starting-runs/#who-ran-it-and-for-what)).

```json
{
  "runId": "01a01890-1652-7183-9d50-6efd430644a3",
  "jobId": "01a01890-1652-7183-9d50-6efd430644a3",
  "location": "/tracon/api/runs/01a01890-1652-7183-9d50-6efd430644a3",
  "eventsLocation": "/tracon/api/runs/01a01890-1652-7183-9d50-6efd430644a3/events"
}
```

## No bearer token, by design

The accept endpoint (`POST /api/triggers/{tenantId}/{name}`) carries no
`Authorization` requirement — an external system cannot present a Tracon
API key or the static `AuthToken`. Its entire authentication story is the
HMAC signature: a request without a valid, in-window signature never reaches
the queue.

- The tenant comes from the URL, not from an ambient header or claim; a
  segment that does not match a saved trigger never falls back to a default
  tenant.
- An unknown tenant, an unknown or disabled trigger name, and every
  signature/timestamp failure all return the **same** generic `401` body.
  A caller without a valid secret cannot enumerate trigger names, or even
  learn that a tenant exists, by comparing responses.
- The timestamp must fall within `TimestampTolerance` (default five minutes)
  of the server's clock. This is the first line of defense against a
  captured request being replayed.
- The signature itself is also the replay key: Tracon reserves it in the
  idempotency store on the first accepted request, so an identical replay —
  even inside the timestamp window — gets `409 Conflict`, never a second run.

Every trigger definition write (`PUT`/`DELETE`) enters the audit trail
**before** the mutation is applied — the same rule the approval-decision
endpoint follows: a write that cannot be audited is not applied.

## Limits

| Setting | Default | Effect |
|---|---:|---|
| `TimestampTolerance` | 5 minutes | Requests outside this window are rejected (`401`) regardless of signature validity |
| `MaxBodyBytes` | 256 KB | A larger body is rejected (`413`) before it is fully read |
| `MaxRequestsPerMinute` | 60 | Per trigger (`429` beyond the limit); counted per process unless `Tracon:RateLimit:Scope` is `Deployment` |
| `AllowedConfigurationPrefix` | `Tracon:TriggerSecrets:` | The only prefix a signing secret's configuration key name may start with; inside it, a tenant uses `{prefix}{tenant}:` and a flat name belongs to the default tenant |

The three limits must be positive: a `TimestampTolerance` of zero or less, a `MaxBodyBytes` below `1` or a
`MaxRequestsPerMinute` below `1` stops the host at startup and the message names the setting. A body limit of zero
would refuse every request that has a body, and a tolerance of zero would call every request stale.

```json
{
  "Tracon": {
    "InboundTriggers": {
      "TimestampTolerance": "00:05:00",
      "MaxBodyBytes": 262144,
      "MaxRequestsPerMinute": 60,
      "AllowedConfigurationPrefix": "Tracon:TriggerSecrets:"
    }
  }
}
```

:::caution[The rate limit is per process unless you ask for the deployment]
Like Tracon's general rate limiter, the trigger limit lives in process memory by
default. In a multi-instance deployment the limit then applies per instance, not per
trigger across the whole deployment. Set `Tracon:RateLimit:Scope` to `Deployment` to
count it in the database: the setting covers the endpoint limiter and the trigger limiter
together, and the trigger limit is then one window for each trigger across all instances.
The trigger limit is always on and `Tracon:RateLimit:Enabled` does not switch it; the scope
only decides where it is counted. The signature is still checked before the request is counted, so an
unsigned request never spends the sender's allowance. See
[Rate limits across instances](/guides/multiple-instances/#rate-limits-across-instances).
:::

## Manage triggers

| Operation | Endpoint |
|---|---|
| List a tenant's triggers | `GET /api/triggers` |
| Read, replace, or delete one trigger | `GET`, `PUT`, or `DELETE /api/triggers/{name}` |
| Accept an event (no bearer token) | `POST /api/triggers/{tenantId}/{name}` |

The management console's **Triggers** screen covers the same list-and-edit
flow; the editor shows the exact accept URL to paste into the external
system's webhook configuration.

## Troubleshooting

| Symptom | Check |
|---|---|
| Every request returns `401` | Confirm the sender uses the header names of the installation's identity (`X-Tracon-*` unless `Tracon:Identity` renames them); confirm the tenant segment and trigger name are both correct and the trigger is enabled — a missing trigger, a disabled trigger, and a wrong signature are all reported as this SAME response; confirm the secret's configuration key actually has a value (`dotnet user-secrets list`); confirm the signed string is exactly `{unixTimestamp}.{rawBody}` with no re-serialization in between |
| A retried request returns `409` | This is by design — the signature is the replay key. A genuine retry from the external system carries a fresh timestamp and therefore a fresh signature |
| The request returns `400` with a payload-path detail | `payloadMode` is `path` and the field named by `payloadPath` was not found in this request's body |
| The trigger stopped accepting requests after a burst | `MaxRequestsPerMinute` was exceeded; the caller should back off and retry, honoring the response |

## Read next

- [Jobs, schedules, and queues](/guides/background-work/) — how a queued run actually executes
- [Starting runs and who they belong to](/concepts/starting-runs/) — the four ways a run starts
- [Security](/getting-started/security/) — bind endpoint authorization and tenant resolution to your host.
