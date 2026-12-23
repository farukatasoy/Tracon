---
title: Multimodal input and generated images
description: Upload images, documents, text, and audio safely, attach them to a run, or generate a durable image attachment with an agent tool.
---

Tracon treats binary input as a stored attachment, not as JSON inside a message.
The run carries an attachment id. The model receives the verified bytes only when the
provider call is made.

## Mental model: bytes out of history

```mermaid
flowchart LR
    accTitle: Attachment data flow
    accDescr: A verified upload becomes an attachment id, the run resolves it to model content, and conversation history stores only the reference.
    U["Upload<br/>multipart file"] --> S["Attachment store<br/>verified bytes"]
    S --> I["Attachment id"]
    I --> H["Session history<br/>small URI reference"]
    H --> R["Resolver before model call"]
    S --> R
    R --> D["DataContent<br/>bytes and MIME type"]
    D --> M["Provider model"]
```

This shape keeps session payloads small and makes attachment ownership enforceable.
It also avoids asking a provider to fetch a private URL it cannot reach.

## Upload, then run

Upload with a multipart field named `file`. `sessionId` is optional. When present, it
groups the attachment with that session for listing and lifecycle cleanup.

```bash
curl -sS -X POST \
  "http://localhost:5081/tracon/api/attachments?sessionId=case-4182" \
  -H "Authorization: Bearer $TRACON_TOKEN" \
  -F 'file=@invoice.png'
```

The response is `201 Created` with an `AttachmentDescriptor`. Copy its `id`, then put
that UUID in `attachmentIds`:

```bash
curl -N -X POST \
  http://localhost:5081/tracon/api/agents/invoice-reader/run \
  -H "Authorization: Bearer $TRACON_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{
    "sessionId": "case-4182",
    "message": "Read this invoice and identify missing fields.",
    "attachmentIds": ["6c825f61-85e1-4e5e-8ed4-247391e2a9bd"]
  }'
```

The run endpoint checks every id before it starts the SSE stream. An unknown id, or an
id owned by another tenant, returns `400` without contacting the model. A request can
contain attachments without text, because one of `message`, `attachmentIds`, or
`approvals` is sufficient.

The console Playground implements the same flow behind its attachment button. It
uploads first, sends the returned ids with the next turn, and fetches protected image
or audio bytes into object URLs for preview.

## What reaches the model

The stored message contains a `UriContent` reference. Immediately before each model
call, `AttachmentResolvingChatClient` loads the tenant-owned bytes and replaces that
reference with `DataContent`. The resolved bytes are not written back into chat
history.

:::caution[Upload support is not model support]
Passing the upload guard means Tracon can store and transport the file. It does
not mean the selected model understands that image, PDF, or audio format. Verify the
exact provider, model, and API surface. A text-only model can ignore the content or
reject the request.
:::

## What each provider sends

A client library leaves a file it has no part for out of the request without an
error, and the model then answers about a file it never saw. Tracon refuses such
a turn instead. This table is what each provider sends of a file in a user message:

| The turn holds | Chat Completions (`openai`, `azure-openai`, `{name}`) | Responses (`openai-responses`, `{name}-responses`) | `anthropic` | `google` |
|---|:-:|:-:|:-:|:-:|
| An image, inline or by address | sent | sent | sent | sent |
| A PDF document, inline | sent | sent | sent | sent |
| A PDF document by address | refused | sent | sent | sent |
| WAV or MP3 audio, inline | sent | refused | refused | sent |
| A text file (`text/*`), inline | sent as text | sent as text | sent | sent |
| A text file by address | refused | refused | refused | sent |
| Anything else, such as Ogg audio, video or JSON | refused | refused | refused | sent |

"Sent" means that the file reaches the provider. The model or the API can still
refuse the type.

- **A refused file fails the run before anything is sent.** The error type is
  `attachment_unsupported` (`TraconAttachmentUnsupportedException`), and a run
  endpoint that has not started its answer replies `422`. The message names the
  provider, the API and the media type, never the file's name or content.
- **A fallback link that can read the file takes the turn.** With a
  [fallback](/guides/reliability/#fall-back-to-a-secondary-provider) to a provider
  that accepts the type, the run succeeds there and records a
  `ModelFallbackUsed` event with the reason `attachment_unsupported`. Every model
  call of the turn goes that way, also the call after a tool approval and a later
  iteration of a [loop](/concepts/agent-loops/).
- **An old file does not break the conversation.** A file of an earlier turn, or
  of a message a context provider added, goes to the model as a short note with
  its name and type. So does a file a loop judge or the compaction summarizer
  quotes. A client that sends the history itself, over `/v1/chat/completions`
  for example, gets the same: a file that an answer of the model already follows
  is an earlier turn.
- **A refused file stays refused.** A refused turn has no answer. A client that
  keeps the history itself removes that message before the next request, or
  sends it to a model that reads it. A session that Tracon keeps does not store
  a refused turn.
- **In a sequential workflow, a file an earlier agent answered about is past.** The
  next agent gets the earlier agent's answer and a note in place of a file its
  model cannot read. This needs an agent that Tracon binds (`GetWorkflowAgent`, or
  a stored workflow); an agent of your own does not mark its answer.

Your own `IModelProvider` is not covered by this refusal.

### A file a tool returned

A file in a tool result does not fail the turn. Where the library sends it as a
file, the model reads it. Where the library would write the bytes into the request
as base64 text, Tracon sends a short note instead: the file's name, type and size,
and that the model did not see it.

| The tool returned | Chat Completions | Responses | `anthropic` | `google` |
|---|:-:|:-:|:-:|:-:|
| PNG, JPEG or WebP image, PDF, plain text | note | sent | sent | sent |
| Another image or `text/*` type | note | sent | sent | note |
| Anything else, such as audio or JSON | note | sent | note | note |

A stored conversation keeps a tool result as JSON, so in a later turn a file of an
earlier tool result is a note on every provider. To give a model on Chat
Completions the content of a text file, return the text from the tool, not a file.

To let an agent on an OpenAI model handle audio it cannot read, transcribe the
file first, or give the binding a fallback to a model that reads it.

## Keep large attachments at the provider

Without this feature, every turn of a conversation, and every model call of a
tool loop, sends an attachment's bytes again. With it on, Tracon uploads a large
attachment of a user message to the provider's Files API once, and later calls
name the provider's file instead. It is off by default:

```json
{
  "Tracon": {
    "Attachments": {
      "ProviderFiles": { "Enabled": true }
    }
  }
}
```

Only attachments of at least `MinimumBytes` (1 MiB by default) are uploaded.
`Providers` limits the feature to the provider names you list; empty means every
provider that can keep files:

| Provider | Named by file |
|---|---|
| `openai` (Chat Completions) | PDF |
| `openai-responses` | PDF, PNG, JPEG, WebP, GIF |
| `anthropic` | PDF, PNG, JPEG, WebP, GIF, plain text |
| Google, Azure OpenAI, an `UseOpenAICompatible` server, your own `IModelProvider` | Nothing: the bytes are sent |

The run works the same whether the upload happens or not:

- When an upload fails, the call carries the bytes and the run goes on. The next
  call tries again, so if `UseOpenAI()` points at a gateway without a Files API,
  leave that provider out of `Providers`.
- When the provider refuses a call that names a file, and the failure is one a
  retry would not fix, that model call is sent once more with the bytes. Tool
  calls that already ran do not run again. The next call uploads a new file.
- The conversation history and the recorded run input keep the attachment
  reference. A provider's file identifier is never written there.

A file belongs to one tenant, one provider, one credential and one provider
address. Another tenant never names it. A tenant that binds
[its own key](/guides/model-providers/#per-tenant-credentials-byok) uploads
again with that key, and so does a tenant whose binding you write again.

With a [content guard](/concepts/governance/) registered, nothing is uploaded:
attachments are sent with each call, where the guard inspects them before they
leave. Tracon says so once in the log at start. An upload is also skipped once the
run's budget is spent.

Model-call and turn rings that you add see the file reference, not the bytes. A
ring that inspects the content of attachments does not see it for an uploaded one,
and a ring that refuses a call runs after the upload. To check content before it
leaves, register a content guard.

### Deleting the provider's copy

Tracon deletes the copy when the attachment is deleted, whatever deleted it. The
delete endpoint, a session delete and a data subject erasure ask for it at once.
Retention removes rows in the database, so its copies are deleted at the next
pass (`ReapInterval`, five minutes by default). Each copy is also uploaded with an
expiry of 30 days, so the provider removes it even when Tracon cannot.

A delete that fails is tried again, a minute later and then with a longer pause,
up to `MaxDeleteAttempts` (10, about four hours). Then Tracon gives up, writes
`provider_file.abandoned` with the file identifier to the audit trail and logs
an error. Delete the file at the provider yourself. Turning the feature off stops
new uploads; a map kept in a database still has its copies deleted.

Three limits:

- A process that stops after an upload and before recording it leaves a file that
  nothing knows about. Its expiry removes it.
- With the in-memory store, a restart loses the map. The files expire.
- When the key behind the same configuration name moves to another provider
  account, a delete there finds nothing and is counted as done. The file in the
  old account expires.

The provider stores the file until it is deleted or expires. Check that your data
processing terms with the provider allow that before you turn the feature on.

## Default types and limits

One attachment is limited to 20 MiB by default. The default allow list is:

- `image/png`, `image/jpeg`, `image/webp`, and `image/gif`
- `application/pdf`
- UTF-8 `text/plain`; a model behind OpenAI, Azure OpenAI or a compatible server gets the text of the file as part of the
  message, with the file name in front, because those APIs take no text file
- `audio/*`; the built-in detector recognizes WAV, Ogg, and MP3

The client-provided `Content-Type` and file extension are not trusted. Tracon
derives the type from magic bytes. Plain text is the exception: when the first 1 KiB
is valid UTF-8 and has no NUL or disallowed control byte, it is treated as
`text/plain`.

Empty files, unknown signatures, files above the byte limit, and detected types
outside the allow list return `400`.

Change the limit and narrow the list through options:

```csharp
builder.Services.Configure<TraconOptions>(options =>
{
    options.Attachments.MaxBytes = 8 * 1024 * 1024;
    options.Attachments.AllowedMediaTypes.Clear();
    options.Attachments.AllowedMediaTypes.Add("image/png");
    options.Attachments.AllowedMediaTypes.Add("application/pdf");
});
```

Register this configuration after `AddTracon()` when code values must override
the values read from `Tracon:Attachments`.

## List, download, and delete

```bash
# Descriptors only. Defaults: skip=0, take=50. take is clamped to 1..200.
curl -H "Authorization: Bearer $TRACON_TOKEN" \
  "http://localhost:5081/tracon/api/attachments?sessionId=case-4182"

# Raw bytes with the stored MIME type and a SHA-256 ETag.
curl -OJ -H "Authorization: Bearer $TRACON_TOKEN" \
  "http://localhost:5081/tracon/api/attachments/{attachmentId}"

# Immediate hard delete.
curl -X DELETE -H "Authorization: Bearer $TRACON_TOKEN" \
  "http://localhost:5081/tracon/api/attachments/{attachmentId}"
```

Downloads send `Content-Disposition: attachment` and
`X-Content-Type-Options: nosniff`. A browser must fetch with the authorization header
and create an object URL for preview. A protected download URL cannot be used directly
as an `<img>` or `<audio>` source.

Deletion is not reversible. Stored messages keep their small reference, but the
reference stops resolving. Delete the owning session when the whole conversation is
finished; session deletion removes its attachments too.

## Persistence and production storage

With no SQL package, descriptors and bytes are in memory. SQL packages persist
attachment metadata and content. If the host registers an external
`IAttachmentStorage`, the SQL store keeps metadata while object storage holds the
bytes.

Every delete removes the bytes first and the metadata row second: a single
delete, a session delete, retention, and data subject erasure. If the byte
delete throws, the row stays, because it is the only record of where the bytes
are. A single or session delete then fails, erasure rolls back, and retention
logs a warning and tries the row again on its next run. Two rules follow for
your `IAttachmentStorage.DeleteAsync`:

- **Make it idempotent.** Deleting a location that is already gone must
  succeed. A retry, or two deletes that race, calls it again for bytes that
  are gone.
- **Throw only when the bytes may still exist.** A throw keeps the row, so the
  delete can be repeated later.

Without an `IAttachmentStorage` registered, a delete of a row that points at external
bytes is refused: deleting the row would leave the bytes in your store with nothing
that names them. A single delete, a session delete and an erasure fail with an error that
names no location, and nothing is deleted. A session with one such attachment keeps all
of its attachments until a call can delete them all, and an erasure is refused before it
erases anything, so the subject is not reported erased while their files stay. Rows with
their bytes in the database are deleted as usual. Register the `IAttachmentStorage`
that wrote the bytes and repeat the call.

Attachments are tenant-scoped. Listing, download, use in a run, and deletion all
resolve through the current tenant. A caller cannot use an id to cross that boundary.

Queued runs do not accept attachments. A request with `Prefer: respond-async` and a
non-empty `attachmentIds` list returns `400`. Use the live run endpoint for multimodal
input.

## Audio input and voice are separate

An audio attachment is model input. It is not automatically transcribed.
`Tracon.Voice` is a separate package for speech operations. `UseVoice()` registers
the code-defined `speak`, `transcribe`, and `list_voices` tools. Generated speech is
stored as an attachment.

The default speech output is `mp3_44100_128`. Headerless `pcm_*` and `ulaw_*` outputs
cannot pass attachment magic-byte validation and are rejected. For live WebSocket
conversation, register `UseVoiceConversation()` as well.

## Generate an image as an attachment

Image generation is off by default. Register an image-capable provider, then enable
the capability and choose its image model. The built-in `generate_image` tool is added
to the normal tool registry, so it has the same authorization, timeout, audit, quota,
and run-recording behavior as every other server-side tool.

```csharp title="Program.cs"
var tracon = builder.AddTracon()
    .UseOpenAI(builder.Configuration.GetSection(OpenAIProviderOptions.SectionName))
    .UseOpenAIImages(provider =>
    {
        provider.Model = "gpt-image-2.5-flare";

        // The one provider setting: the image quality (low, medium, high or auto).
        provider.ProviderSettings["openai.quality"] = JsonSerializer.SerializeToElement("medium");
    })
    .ConfigureImages(images =>
    {
        images.Enabled = true;
        images.MaxImagesPerRequest = 1;
    });
```

With two image providers registered, each keeps its own model and settings, and `images.Provider` names the one the tool
and the operator endpoint draw with.

Add `generate_image` to the agent's `ToolNames`. It accepts `prompt`, optional
`count`, and optional `size` such as `1024x1024`. Its result contains attachment ids
only. It never returns image bytes or base64 to the model. The saved attachment uses
the current tenant and the run's session id, so it appears in the existing transcript
and attachment UI.

Generated `DataContent` is written directly. A provider `UriContent` result is
downloaded immediately through Tracon's outbound-network guard, then stored as
bytes; an expired provider URL does not break later downloads. Hosted-file references
are rejected because an attachment store has no durable provider-file reference field.
If a multi-image response fails after an earlier image is saved, Tracon attempts
to delete the earlier attachments. That cleanup is best effort: a storage delete
failure is logged, the original generation failure is returned, and an operator can
remove any remaining attachment through the normal attachment API.

Code of your own that draws without an agent uses `IImageGenerationService`, which applies the same checks and records
what the call spent on a [step run](/guides/step-runs/).

The optional operator endpoint uses the same path outside a run:

```bash
curl -sS -X POST http://localhost:5081/tracon/api/images/generate \
  -H "Authorization: Bearer $TRACON_TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"prompt":"A teal lighthouse at dawn","sessionId":"case-4182"}'
```

It is mapped only when images are enabled. `provider` and `model` in the body choose what draws for one request;
without them the default provider and its model draw, and an unregistered provider returns `400`. The response has
attachment descriptors and the observed image usage. It does not create a `tool_invocations` row because it
is not part of a run.

Every path applies the tenant's provider checks before the prompt leaves the process.
If the tenant has an egress policy that does not name the image provider, the endpoint
returns `403` and the tool call fails.

A tenant with its own [binding](/guides/model-providers/#per-tenant-credentials-byok)
for the image provider draws on its own key. `openai`, `azure-openai` and `google`
build the generator of that key from the client the tenant's chat calls use, with the
model and the settings you registered. A binding's endpoint override applies to images
too, behind the outbound network guard; for `azure-openai` it is the tenant's own
resource. A generator you register yourself cannot take a tenant's key, even under one
of those three names: for a bound tenant, generation is refused with `403`, so the
tenant's images are not billed to your account. A binding whose key has no value is
refused in the same way.

When the provider names a configuration key for its key and address, the image generator
sends the pair that is current when it generates; see
[change the provider key without a restart](/guides/model-providers/#change-the-provider-key-without-a-restart).

### Change the quality of one call

The settings you register with `UseOpenAIImages` apply to every call. Code that calls `IImageGenerationService` can lay
its own over them for one call, in `TraconImageRequest.ProviderSettings`:

```csharp
app.MapPost("/cover", async (IImageGenerationService images, CancellationToken cancellationToken) =>
{
    var result = await images.GenerateAsync(
        new TraconImageRequest
        {
            Prompt = "A lighthouse at dawn",
            ProviderSettings = { ["openai.quality"] = JsonSerializer.SerializeToElement("high") },
        },
        cancellationToken);

    return Results.Bytes(result.Images[0].Data.ToArray(), result.Images[0].MediaType);
});
```

The call's value wins for that call. The next call starts from the registered value again, and the registered settings
are never changed. A key the provider does not support, a key of another provider, and a value that is not text throw a
`TraconException` before anything is sent; the message names the key and never the value.

The `generate_image` tool and `POST /api/images/generate` take no such setting. The quality changes what a call costs,
so a model or a client does not choose it: it is set in code.

The cost Tracon records does not follow the quality. A flat `PerImage` rate in `Tracon:Pricing:Images` is one price for
every quality, so a `high` call and a `low` call are recorded at the same cost. If you vary the quality per call, price a
token-billed image model by tokens (`OutputCostPerMillionTokens`): the token count is the one the provider reports for
that call.

A `with` copy of a `TraconImageRequest` shares its `ProviderSettings` dictionary with the original, and request equality
compares that dictionary by reference.

### Send a failed image call fewer times

An image call is billed. The OpenAI client sends a call again after a retryable failure (such as `429` or a `5xx`
answer), so with its default of three retries one failing call reaches the server four times. That count is shared with chat, and a count that suits chat can
be too high for a call that is priced per image. `Tracon:Images:Providers:{name}:MaxRetries` lowers the count for image
calls alone, from `0` (send once) to `10`:

```json
{
  "Tracon": {
    "Images": {
      "Providers": { "openai": { "MaxRetries": 0 } }
    }
  }
}
```

It is a ceiling: a value above the client's own count changes nothing, and chat calls on the same client keep the
client's count. The OpenAI and Azure OpenAI image providers take it, and so does the matching `MaxRetries` property of
`TraconImageProviderOptions` in code. Azure OpenAI has no retry option of its own, so this is the one way to ask its
client for fewer than three. Tracon does not retry Google image calls and offers no ceiling for them: a value on `google`
stops the host at start instead of being ignored.

## Troubleshooting

**Upload returns “type rejected.”** Changing the multipart `Content-Type` does not
help. Check the actual file bytes and the configured allow list.

**Upload returns “too large.”** Raise `TraconOptions.Attachments.MaxBytes` only
after reviewing proxy limits, memory pressure, database growth, and provider limits.
The smallest limit in the request path wins.

**Run returns “attachment not found.”** The id must exist in the current tenant. Also
check whether the attachment or owning session was deleted.

**The model ignores the attachment.** Confirm that the exact provider/model surface
supports the detected MIME type. Upload validation covers transport safety, not model
capability.

**Image generation returns `403`.** The tenant's egress policy does not allow the
image provider, or the tenant has a binding for it that the call cannot use: its key
has no value, or the generator is one you registered yourself. Add the provider to
the policy, or fix or remove the tenant's binding.

**A queued run returns `400`.** Attachments are not supported with
`Prefer: respond-async`. Use the live SSE run endpoint.

**A browser preview shows `401` or a broken image.** Fetch the download with the bearer
header, turn the response into a `Blob`, and use an object URL.

**An old conversation can no longer replay.** A referenced attachment was hard
deleted. Keep it for at least as long as any session or replay path that needs it.

## In the reference

- [Attachment HTTP API](/http-api/attachments/)
- [Agent run HTTP API](/http-api/agents/)
- [Voice HTTP API](/http-api/voice/)
- [Image HTTP API](/http-api/images/)
- [`TraconAttachmentOptions` API](/api/tracon.traconattachmentoptions/)
- [`TraconImageOptions` API](/api/tracon.traconimageoptions/)
- [`AgentRunRequest` API](/api/tracon.agentrunrequest/)
- [`UseVoice` API](/api/tracon.voicebuilderextensions/)

## Read next

- [Sessions and conversations](/concepts/sessions/) — retain conversation state and understand session lifetime.
