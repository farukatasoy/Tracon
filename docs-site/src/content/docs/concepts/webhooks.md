---
title: Webhooks
description: Subscribe an endpoint to signed Tracon events. Which events exist, what a payload carries, how signatures and secrets work, and what delivery guarantees.
sidebar:
  order: 9
---

Subscribe to events and Tracon posts them to your endpoint. This page lists the events,
says what a payload carries, shows how to verify the signature and where the secrets
live, and states what a delivery guarantees. Subscriptions are managed through the
[webhooks HTTP API](/http-api/webhooks/) and the console.

## Events

| Event | Fires when |
|---|---|
| `run.completed` | A root run completed successfully — an agent run or a workflow run (`run.kind`) |
| `run.failed` | A root run ended in an error — an agent run or a workflow run (`run.kind`) |
| `approval.pending` | A tool call is awaiting approval |
| `workflow.request.pending` | A workflow run is waiting for human input — one event per request |
| `job.completed` | A queued job completed successfully |
| `job.failed` | A queued job ended in an error on its last attempt |
| `eval.completed` | An evaluation run reached its final status: completed, cancelled, or failed on its last attempt |
| `quota.threshold` | A quota counter crossed a percentage in `Quotas:ThresholdPercents` — once per period |
| `run.score.low` | The online-evaluation window's average score dropped below `OnlineEvaluation:LowScoreThreshold`, once the minimum sample count is met |
| `test.ping` | You sent a test delivery to verify the subscription |

## The payload

A payload is a summary, never content. A root run's `run.*` event carries the call
tree's tokens and cost as the tree stands when the root closes: an agent root adds its
child agents to its own, and a workflow root (which has none of its own) sums its steps.
A child that ends after its root is not in it; the quota counter and `GET /api/runs/{runId}`
carry the exact total. Child runs publish nothing. `cost` is the token cost and the amount the tree
[reported beyond tokens](/concepts/workflow-function-nodes/#report-what-a-node-spent-beyond-tokens)
together; `nonTokenCost` is the reported part alone and is left out when nothing was
reported, so the token part is `cost - nonTokenCost`. `workflow.request.pending` carries the request id, the
run id and the workflow name — read the prompt and the form from
`GET /api/workflows/runs/{runId}/requests`. `job.*` carries the job id, its handler key
(`kind`), its target, its item counts and a display-safe error; a cancelled job publishes
nothing, and a webhook delivery job never publishes `job.*` (its own event would queue
another delivery). `eval.completed` carries the evaluation run id, the suite, the agent
and its version, the model, the case counts and the tokens.

## Signature and secrets

The signature is `HMAC-SHA256(timestamp + "." + body, secret)`, with the timestamp
inside the signature so a replay cannot be reused. Your receiver decides the tolerance
window.

Each delivery carries four headers Tracon sets itself — `X-Tracon-Event`, `X-Tracon-Delivery`,
`X-Tracon-Timestamp` and `X-Tracon-Signature` — and the `User-Agent` `Tracon/1.0`. An installation
that sets `Tracon:Identity:Name` sends its own names instead: `X-Acme-Signature` and `Acme/1.0` for
the name `acme` ([the names Tracon shows on the wire](/getting-started/security/#the-names-tracon-shows-on-the-wire)).
Read the names your installation uses in your receiver, and update the receiver when you rename.
A subscription's extra header that uses one of the four names in effect is dropped.

The secret is never stored: the subscription carries the **name** of the configuration
key it is read from. A receiver that wants its own credential header — `X-Api-Key`,
`Authorization` — gets it the same way: `headerConfigurationKeys` maps the header name
to a key under `Tracon:WebhookSecrets:`, and the value is read on every delivery. A
subscription whose key name sits outside its tenant has the delivery dropped. The
names of both header maps enter the audit trail; no header value does.

A read returns a plain header's name and masks its value, and a save that sends the mask
back is rejected. A save that leaves `headers` or `headerConfigurationKeys` out keeps the
stored map, and `{}` removes it. Changing the address keeps the maps you do not send, so
they go to the new address; [the console](/ui/#headers-of-a-webhook-or-an-mcp-server)
names them before you save.

## Delivery

Delivery goes through the job queue, so a `test` call reports that it was queued, not
how it went. The delivery history has one entry per event carrying the latest status and
attempt count — retries update that entry rather than adding rows. A delivery whose attempts
ran out is `Failed`. One that could not be sent at all is `Dropped`: its subscription was
turned off after it was queued, or its address or a key name was refused.
[Send it again](#send-a-delivery-again) once the cause is fixed.

A delivery your receiver accepted with a `2xx` is not sent again because Tracon could
not record the result. Tracon tries the result writes again for a third of the job
lease; a write that still fails is logged with a reference, and the history entry
keeps its earlier status. A retry of the job that finds the entry already `Delivered`,
`Failed`, or `Dropped` sends nothing. Delivery is still at-least-once: a worker that
stops between the send and the record can send the same event twice, so deduplicate
on the `X-Tracon-Delivery` header, which carries the delivery id.

The delivery of `workflow.request.pending` is recorded before any
[run event sink](/concepts/runs/#observing-events-beyond-the-store) hears that the run waits,
so it is queued before an answer that a sink gives. A delivery that cannot be recorded is
logged, and the run goes on. This orders the record only. The order in which HTTP deliveries
reach your receiver is not promised. A client that polls the
[list of waiting requests](/concepts/workflow-requests/) can also answer a request before its
webhook arrives.

```mermaid
flowchart LR
    accTitle: What happens before a run event sink hears that a workflow run waits
    accDescr: The run is stored as awaiting input, its requests become pending, and one workflow.request.pending delivery is queued for each request. Only then do the run event sinks hear that the run waits. The job queue sends each delivery to your receiver later, on its own schedule.
    WAIT["run is stored as<br/>AwaitingInput"] --> REQ["its requests<br/>are pending"]
    REQ --> QUEUE["a delivery is queued<br/>for each request"]
    QUEUE --> SINK["sinks hear<br/>RunAwaitingInput"]
    QUEUE -.->|"later, from the job queue"| RECV["your receiver"]
```

A subscription is disabled after `Tracon:Webhooks:DisableAfterConsecutiveFailures`
consecutive failed deliveries (20 by default); a success sets the count back to zero.
Saving the subscription also sets it back to zero, so fix the address and turn it on again
from [the console](/ui/#webhooks) or with a save.
Each delivery counts once: when the write of a failure is repeated because its answer
was lost, or the last attempt runs again because its result could not be recorded, the
subscription does not reach the limit one delivery early.

Address validation happens inside the socket connect callback, so the address
validated is the address connected to. See
[securing the endpoints](/getting-started/security/) for why.

## Send a delivery again

A receiver that was down for longer than the attempts last did not get the event; the
delivery history still holds its body. `POST /api/webhooks/{name}/deliveries/{id}/redeliver`
(role `Admin`, API key scope `PlatformAdmin`) makes a `Failed` or `Dropped` delivery `Pending`
and queues it again; the console has a **Redeliver** button on the same rows.

Only an event that was queued has an entry. While a subscription is off, also after it was
disabled for failing, or while `Tracon:Webhooks:Enabled` is `false`, an event creates no
delivery, so there is nothing to send again.

| What stays | What is taken anew at delivery time |
|---|---|
| The delivery id in `X-Tracon-Delivery` | The address, the headers and the values they are read from |
| The body, including `occurredAt` | The signing key, the timestamp and the signature |

- A receiver that processed the delivery and lost its answer sees the same id and can ignore
  it. An old event can arrive after newer ones: order by `occurredAt`, not by arrival.
- The answer is `202` with the delivery as queued. It does not say whether the receiver
  accepted it; read that from the history. The attempts start again at one.
- A `Pending` or `Delivered` delivery is `409`, and so is the second of two requests for one
  delivery, and every request while `Tracon:Webhooks:Enabled` is `false`. A disabled
  subscription is `400`: turn it on first. A delivery that is not the named subscription's
  is `404`.
- [Retention](/concepts/retention/) removes delivered entries only, so a `Failed` or
  `Dropped` delivery stays until its subscription is deleted.
- When the job cannot be queued, the delivery gets its previous status back and the answer
  is `500`. A queue can report an error for a job it kept; a delivery that job has already
  settled stays as the job left it, and the redelivery is audited, because the receiver was
  asked again. A process that stops between the two writes leaves the
  delivery `Pending` with no job; the same window exists when an event is first published.
- A redelivery that fails again does not count the delivery twice toward disabling the
  subscription, unless another delivery's failure was counted in between.
- There is no bulk redelivery: a receiver that just came back would get everything at once.
- Each redelivery is written to the audit trail as `webhook.redelivered`, with the
  subscription name and the delivery id, never the body.

## Read next

- [Governance](/concepts/governance/) — the audit trail that records every subscription change, and the quotas that raise `quota.threshold`.
- [Inbound triggers](/guides/inbound-triggers/) — the reverse direction: another system signs a request and starts a run.
- [Securing the endpoints](/getting-started/security/) — bind endpoint authorization and tenant resolution to your host.
