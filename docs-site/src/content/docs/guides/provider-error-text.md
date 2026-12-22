---
title: Provider error text
description: Where the words of a refused model call go, how Tracon replaces the key of the call in them, and the setting that records them in the run.
---

A model provider that refuses a call says why, and an operator needs that text. This page follows it:
where it goes by default (five loggers and the status of the `chat` span, which
[the trace store](/guides/observability/#configure-trace-persistence) keeps only with `RecordSensitiveData`),
how Tracon replaces the key of the call in it, and `RecordProviderErrorText`, the setting that puts it in the run
record as well.

```mermaid
flowchart LR
    accTitle: Where the text of a refused model call goes
    accDescr: A provider refuses a call and says why. Tracon replaces the key of the call in that text first. The text then reaches five loggers and the status of the chat span, and the trace store keeps the span status only when RecordSensitiveData is on. The run record keeps the text only when RecordProviderErrorText is on and the provider answered with a 4xx status other than 401, 403, and 407.
    PROV["Provider refuses a call<br/>and says why"] --> MASK["Key of the call replaced<br/>with [redacted]"]
    MASK --> LOG["Five loggers"]
    MASK --> SPAN["Status of the chat span<br/>to your exporter"]
    SPAN -->|"RecordSensitiveData on"| TRACE[("Trace store")]
    MASK -->|"RecordProviderErrorText on<br/>and a 4xx other than 401, 403, 407"| RUN[("Run record")]
```

## Provider error text in logs

A provider that refuses a call says why, and Tracon keeps what it says, because an operator needs
that text. It reaches five loggers that write the exception with its inner exceptions:
`Microsoft.Extensions.AI.OpenTelemetryChatClient` (at `Warning`), `Tracon.ModelProvider`,
`Tracon.RunRecordingAgent`, `Tracon.AgentEndpoints` and `Tracon.OpenAICompat`. It also becomes the
status description of the `chat` span. With `RecordSensitiveData` on, the trace store keeps that
status description. The same holds for a tool that throws an exception other than a `TraconException`:
the exception's message is the `error.message` of the `execute_tool` span, so with the flag on the stored
trace and `GET /api/runs/{id}/trace` carry it, and with the flag off they do not. The model is told a fixed
sentence either way, a Responses answer carries that sentence in `function_call_output`, and the log keeps the full exception. A `TraconException` is different: its message
is a sentence written for the model, so the model reads it.

Some providers quote the key they refused inside that text. Tracon replaces the key of the call with
`[redacted]` in the log lines, in the span status, in the stored trace, in the run record and in the
response a caller reads. Which key that is depends on how the call was made:

- **A tenant's own key** (see [Per-tenant provider credentials](/concepts/governance/#per-tenant-provider-credentials-and-egress)).
- **The key the provider was set up with**, such as `UseOpenAI(apiKey)`, `UseAnthropic`, `UseGoogle`,
  `UseAzureOpenAI` and `UseOpenAICompatible`, whether you pass it in code or read it from configuration.
  Every provider Tracon ships reports its key. A provider you write reports its key by overriding
  `IModelProvider.SetupApiKeys` (see [A provider without a package](/guides/write-your-own-provider/#a-provider-without-a-package)).

The match is exact. It finds the key as it is sent (a key that ends in a line break is sent without
it), escaped for JSON and encoded for a URL. Everything else the provider wrote stays: the sentence,
the HTTP status, the exception types and the stack. The one change you may see in a structured log:
the `Tracon.ModelProvider` line of such a call carries the exception type `Tracon.MaskedFailureView`,
and the original type is the first word of the exception text.

The inner exception of the exception a failed call ends with is the same view (when every link of a
fallback chain has failed, the chain's exception holds the first failure, and the view is one level
down). A writer that walks inner exceptions property by property (an error tracker, Serilog.Exceptions) reads the type names, the
messages and the stacks with the key replaced, and reaches no frame that holds it. A call that has
no key to hide keeps the real inner exception. If your code catches a Tracon exception and tests
`ex.InnerException is HttpRequestException`, that test is `false` for a call that had a key.

```text
Incorrect API key provided: Bearer [redacted]. Find your key at the provider's console.
```

An image call is covered the same way: the key set up for OpenAI, Azure OpenAI or Google is replaced in the log and in the span of a failed image generation. The speech clients of OpenAI and Gemini report a failure that never carries the service's text.

What this does **not** cover:

| Not replaced | Why | What to do |
|---|---|---|
| A key a custom provider holds and does not report | Tracon replaces only the values it is told of. `SetupApiKeys` is empty by default, so a provider written before it existed keeps working and keeps quoting. | Override `SetupApiKeys` and return the key as you send it. |
| A token a provider fetches while it runs, such as the Entra token of Azure OpenAI `CredentialFactory` | It is short-lived, it is not a configured key, and `SetupApiKeys` names static keys. | Nothing: the token expires. |
| A part of the key that the provider quotes itself | The match is exact. It is not a pattern of keys. At the time of writing, OpenAI quotes the first eight and the last four characters of a refused key, and the Anthropic and Google answers quote no part of it. | Nothing: the provider chose to show that part. |
| Your organization identifier (`org-…`) | OpenAI names it in the text of a rate-limit answer (`429`). It is not a credential. | Nothing, or keep `RecordProviderErrorText` off when the identifier must not be in a run record. |
| A key shorter than eight characters | A value that short is also ordinary text. | Use the key the provider issued. |
| The error of a live voice provider | This call does not pass through the model pipeline, and this replacement was not measured on it. | Treat the log line of a failed live voice call as readable by anyone who reads the log. |

If a log reader must never see what a provider quoted (the partial key above, for example), filter all
five loggers. The first two carry nothing but the provider's detail. The other three also carry the run
id and the `ref` that an operator uses to find a failed run, so filtering them hides those too.
Filtering only the first two leaves the provider's text in the other three.

```json
{
  "Logging": {
    "LogLevel": {
      "Microsoft.Extensions.AI.OpenTelemetryChatClient": "Error",
      "Tracon.ModelProvider": "None",
      "Tracon.RunRecordingAgent": "None",
      "Tracon.AgentEndpoints": "None",
      "Tracon.OpenAICompat": "None"
    }
  }
}
```

This keeps the provider's text out of the log. It does not keep it out of the `chat` span status.

## Provider error text in the run record

A failed run records the status and the type of the failure, and not the provider's own words:

```text
The model provider request failed. Provider: 'google', fault: 'HttpRequestException' (HTTP 400).
```

That is enough to tell a spent quota from a missing model, and it is not enough to tell why a provider refused a
setting. The reason is in the log (see [Provider error text in logs](#provider-error-text-in-logs)), and a host that
keeps no log, or filters it, has to guess. `RecordProviderErrorText` puts the provider's words in the run record.

```json
{
  "Tracon": {
    "Observability": {
      "RecordProviderErrorText": true
    }
  }
}
```

With it on, the error message of a run that a provider rejected ends with the provider's sentence:

```text
The model provider request failed. Provider: 'google', fault: 'HttpRequestException' (HTTP 400). Provider said: "Thinking level minimal is not supported by this model."
```

The same text is `ProviderInvocationException.ProviderErrorText` for code that catches the failure. The exception's `Message` never
carries it.

What happens to the text before it is kept:

- The key of the call is replaced with `[redacted]` first, and then the text is cut, so a cut cannot leave half a key.
- The status the SDK writes in front of the provider's sentence (`HTTP 400 (invalid_request_error: ...)`, and the
  status number the Anthropic SDK starts with) is left out: the status and the code are properties of the exception already.
  What follows may be the provider's JSON error body as it came (Anthropic answers with one).
- Line breaks and other control characters become spaces, and at most 200 characters stay.
- A message with nothing left, such as an answer with an empty body, adds no text.
- The text is read only from a `4xx` answer of the provider. A refused connection, a name that did not resolve and a timeout
  carry the HTTP client's own words, and those name the address of the call (`Connection refused (10.0.0.5:11434)`). A `5xx`
  is written by a gateway or a proxy in front of the provider, and its body names what it could not reach
  (`upstream connect error ... 10.0.0.7:8080`). None of these adds text.
- A `401`, `403` or `407` adds no text either. The sentence that comes with a refused key can quote part of it (the OpenAI client
  library writes the first eight and the last four characters), and the replacement of the key matches the whole value only; see
  [what the replacement does not cover](#provider-error-text-in-logs). The setting is for the answer to a setting the provider
  rejected: a `400`, a `404`, a `409`, a `422`, and also a `429`.
- The run's error class and fingerprint of the built-in classifier are computed without the text, so the same fault with a
  different request id in the provider's words is one cluster. A classifier you register reads the whole message (see
  [Write your own error classifier](/guides/write-your-own-error-classifier/#the-text-of-a-provider-in-the-message)).

**The text goes everywhere the run record goes.** These show it: the run row, and so the runs API, the run page and the run
comparison; the run's events (the `RunFailed` event carries the same message); the workflow event stream, which sends the run's
events; the status of an MCP task when it is built from the run record (a poll that reaches another instance of the host; the instance that ran the call hands back the tool's own result, which names the sentence only); the `run.failed` webhook; an export of the run; the status description of
the `tracon.run` span that your exporter receives; and the retention and erasure rules of a run record. The key of the call is
the only value Tracon replaces. A provider that quotes part of the prompt, an internal address, a customer's text or a
credential that is not the call's own puts it in the record. Turn the setting on for a provider whose messages you have read,
and where the people and systems that read run records may read them. It is **off by default**.

These never carry it, and say what they said before: the error message of the job that ran the failed call (a queued run is a
job, and `jobs.error_message` is the job's), the error of a batch item (`job_items.error`), a webhook delivery's error, the error
frame of an agent stream, the HTTP problem response, and the error of an MCP tool call that answers at once. A batch item and a
job are records of the queue, not of the run, so they keep the sentence only even when the run they started has the text.

Like every setting of Tracon, `RecordProviderErrorText` is read when the host starts, and a change needs a restart. The setting
covers the model calls of every provider Tracon ships and the image calls of OpenAI, Azure OpenAI and Google.

## Read next

- [Run errors](/concepts/run-errors/) — how a failed run's error class, fingerprint, and safe message are built from the same failure
- [Observability](/guides/observability/) — the spans, the trace store, and the recording switches this page names
- [Write your own model provider](/guides/write-your-own-provider/) — report the key of a provider you wrote so that it is replaced too
