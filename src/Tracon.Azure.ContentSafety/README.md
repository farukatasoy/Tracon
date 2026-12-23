# Tracon.Azure.ContentSafety

Azure AI Content Safety guard for Tracon. It inspects the model calls of every provider, not only Azure OpenAI:

- **Prompt Shields** on user, system and developer messages, and on tool results, documents, attached text files,
  retrieved context and earlier model turns as documents.
- **Text moderation** for hate, self-harm, sexual and violent content, on input and output.
- **Image moderation** for the same four categories, on every image whose bytes a model call carries.

It calls the service's REST API (`api-version=2024-09-01`) with an API key or a Microsoft Entra credential. It takes no
Azure AI Content Safety SDK.

## Set it up

```csharp
builder.AddTracon()
       .AddAzureContentSafetyGuard(options =>
       {
           options.Endpoint = new Uri("https://my-resource.cognitiveservices.azure.com/");
           options.ApiKeyConfigurationName = "Secrets:ContentSafetyKey";
       });
```

The same settings are read from the `Tracon:ContentGuard:AzureContentSafety` section; a value set in code wins. Keep the
key in `dotnet user-secrets`, an environment variable or a secret manager. With an Entra credential, set
`CredentialFactory` instead of a key (for example `() => new DefaultAzureCredential()` from `Azure.Identity`, which this
package does not reference). Its token is requested for `https://cognitiveservices.azure.com/.default`; a resource in a
sovereign cloud needs `Audience` set to that cloud's scope (`https://cognitiveservices.azure.us/.default` in Azure
Government).

## What it blocks

| Rule name | When |
|---|---|
| `prompt-shield/user-attack` | Prompt Shields detects an attack in a user message |
| `prompt-shield/document-attack` | Prompt Shields detects an attack in a tool result, a document or a skill resource |
| `text/hate`, `text/self-harm`, `text/sexual`, `text/violence` | A text is rated at or above the category's threshold |
| `text/too-large` | A text needs more than `MaxSegmentsPerText` segments of 10,000 characters |
| `image/hate`, `image/self-harm`, `image/sexual`, `image/violence` | An image is rated at or above the category's threshold |
| `image/not-inspectable` | An image is larger than 4 MB, is not a JPEG, PNG, GIF, BMP, TIFF or WEBP image, or the service refuses it |

`SeverityThreshold` (default 4, from 1 to 6) applies to all four categories; `HateThreshold`, `SelfHarmThreshold`,
`SexualThreshold` and `ViolenceThreshold` override it for one. The service rates 0, 2, 4 or 6.

A block ends the run with `content_blocked`. The run event and the audit entry carry the guard name and the rule name,
never the content. Tracon blocks an attached `text/*` file the guards cannot read: over 1 MiB, or not UTF-8 (or UTF-16
or UTF-32 with a byte order mark).

## It fails closed

A throttled, timed out or failed request is repeated up to `MaxRetries` times. When the last try fails, or an answer is
incomplete, the run fails: content that was not inspected is not sent. The run ends with `content_guard_failed` and no
model fallback link is tried. The error names the operation and the HTTP status, never the content, the key or the
address. There is no fail-open mode.

## Cost and latency

Each model call inspects the whole request again, history included. Allowed verdicts are cached in the process
(`VerdictCacheSize`, `VerdictCacheDuration`), so only new content reaches the service. A text is checked by Prompt Shields
and by text moderation at the same time. The service bills per request and applies request rate limits; the charges are
not part of a run's cost. Metrics are on the `Tracon` meter: `tracon.content_safety.requests`,
`tracon.content_safety.request.duration` and `tracon.content_safety.cache.hits`.

With `Tracon:ContentGuard:BufferStreamingOutput` set to `false`, every streamed frame is inspected on its own: each frame
costs a request, and harmful text split over two frames can pass. Keep it on.

## What it does not see

- An image referenced by an external address or a provider file id: Tracon does not download it.
- Any frame of an animated image after the first one.
- A file that is neither an image nor `text/*`, such as a PDF, audio or a JSON file.
- Reasoning text, tool call arguments, and the user's voice in live voice.
- The agent's instructions and the schema defaults of its parameters. A parameter value a caller passes is checked as a
  user message before it goes into the instructions, and MCP resources are checked as documents.
- A call answered from the response cache.

Licence: MIT. The text ships in the package as LICENSE.md.
