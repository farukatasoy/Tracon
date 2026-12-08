---
title: Write your own error classifier
description: Override which provider failures retry, and how a failed run is classified, without losing Tracon's built-in rules.
---

A provider failure raises two separate questions, answered by two separate
extension points:

```mermaid
flowchart TD
    accTitle: Two questions, two extension points
    accDescr: A model call fails. First question, should the next fallback link be tried, answered by IProviderRetryClassifier falling back to the built-in rules on Unknown. Then, whatever the outcome, the run is closed and IRunErrorClassifier decides its stored error class and clustering fingerprint, also falling back to the built-in rules.
    FAIL["A model call throws"] --> RETRY{"IProviderRetryClassifier<br/>should the next fallback link answer?"}
    RETRY -->|Unknown| BUILTIN1["Built-in rules decide"]
    RETRY -->|Retry / DoNotRetry| DECIDED["Consumer decision wins"]
    BUILTIN1 --> OUTCOME["Run closes, with or without a fallback"]
    DECIDED --> OUTCOME
    OUTCOME --> CLASSIFY{"IRunErrorClassifier<br/>what class and fingerprint?"}
    CLASSIFY -->|no rule matches| BUILTIN2["Built-in classifier decides"]
    CLASSIFY -->|own rule matches| OWN["Consumer's class and fingerprint"]
```

Both are registered with `TryAddSingleton`, so your own registration
(`services.AddSingleton<...>()`, called before or after `AddTracon()` —
`TryAdd*` means your registration always wins) replaces the built-in default.
Neither one needs the other: register just the one you need.

## Decide whether a failure retries

`IProviderRetryClassifier` runs once per failed attempt, before Tracon's
[fallback chain](/guides/reliability/#fall-back-to-a-secondary-provider) falls
back to its own rules:

```csharp
public sealed class AcmeRetryClassifier : IProviderRetryClassifier
{
    public ProviderRetryDecision Classify(Exception exception)
        => exception.Message.Contains("Acme.Sdk.ThrottledException", StringComparison.Ordinal)
            ? ProviderRetryDecision.Retry
            : ProviderRetryDecision.Unknown;
}
```

```csharp
services.AddSingleton<IProviderRetryClassifier, AcmeRetryClassifier>();
```

`ProviderRetryDecision` has three values, not two. Returning `Unknown` for
every exception you do not recognize matters: Tracon's built-in rules are
a closed, positive set — an unrecognized failure does not retry by default,
because hiding a configuration error behind a silent provider switch costs
more than the switch saves. A `bool` contract would force your classifier to
take a side on every exception, silently breaking that guarantee the moment
it is registered.

The exception you receive is the failure of one fallback link. Its `Message` and its
`ToString()` have the key of the call replaced with `[redacted]`, but its `InnerException`
is the exception the provider's client threw, as it threw it. That is why a check such as
`exception.InnerException is AcmeSdkException` works, and why walking the inner exceptions
for an SDK type works. The inner exception holds the provider's text as it was sent, key
included: match on its type and its properties, and do not write it to a log or an error
tracker. Tracon's own logs, and the exception your callers catch, carry a masked copy of it
instead. The exception you receive is a copy built for this call and was never thrown, so its
`StackTrace` is empty and its `Data` carries nothing: read those from `InnerException`.

A cancellation is never offered to your classifier, however it is nested
inside the exception you receive — that check runs before this seam and
cannot be overridden. If your classifier throws, Tracon logs the failure
and falls back to the built-in rules for that call; a broken classifier does
not break the model call it decorates.

## Decide how a failed run is classified

`IRunErrorClassifier` runs once, when a run closes with an error, and
produces the `runs.error_class` value and the clustering fingerprint used to
group repeated failures. `DefaultRunErrorClassifier` is public and carries no
dependencies, so composing it needs no dependency injection:

```csharp
public sealed class AcmeErrorClassifier(DefaultRunErrorClassifier builtIn) : IRunErrorClassifier
{
    public RunErrorClassification Classify(RunError runError)
        => runError.Type.Contains("Acme.Sdk.ThrottledException", StringComparison.Ordinal)
            ? new RunErrorClassification
            {
                Class = RunErrorClass.RateLimited,
                Fingerprint = RunErrorFingerprint.Compute(runError.Message),
            }
            : builtIn.Classify(runError);
}
```

```csharp
services.AddSingleton<IRunErrorClassifier>(
    _ => new AcmeErrorClassifier(new DefaultRunErrorClassifier()));
```

Use `RunErrorFingerprint.Compute` for your own rule's fingerprint so it lands
in the same cluster convention the built-in classifier uses — identifiers,
numbers, and timestamps normalized out, quoted text kept (a tool name is
distinguishing). Return `RunErrorClass.Unknown` rather than guessing when
nothing matches; a high `Unknown` share in `RunStatistics` is a signal that
your taxonomy is incomplete, not a failure.

The message of an exception Tracon does not own is the same sentence for every failure,
`An internal error occurred. (ref: <id>)`, so a fingerprint of the message alone puts all
of them in one cluster. The built-in classifier fingerprints such a message together with
`runError.Type`, the exception's type name the run records. A rule of your own that
fingerprints a foreign failure does the same:
`RunErrorFingerprint.Compute($"{runError.Type}: {runError.Message}")`.

### The text of a provider in the message

With `Tracon:Observability:RecordProviderErrorText` on, the `Message` of a run that a provider rejected ends with the
provider's own sentence: `... (HTTP 400). Provider said: "Thinking level minimal is not supported."`. The built-in
classifier and `RunErrorFingerprint.Compute` read the message without that part, so the class and the cluster of a fault
do not depend on what a provider happened to write. **Your classifier gets the whole message.** A rule that matches on words
would match the provider's words too: a sentence that quotes "timeout" or "429" is not a timeout or a rate limit. Match on
`runError.Type` (`upstream_error` for every rejected provider call), and when you need the Tracon sentence, cut the message
at the text. Tracon appends the text only to its own `upstream_error` sentence, so cut only there: another message may
quote the same words.

```csharp
static string SentenceOf(RunError runError)
{
    const string ProviderSaid = " Provider said: \"";

    if (!string.Equals(runError.Type, TraconErrorTypes.UpstreamError, StringComparison.Ordinal))
    {
        return runError.Message;
    }

    var cut = runError.Message.IndexOf(ProviderSaid, StringComparison.Ordinal);

    return cut < 0 ? runError.Message : runError.Message[..cut];
}
```

`RunErrorFingerprint.Compute` and the built-in classifier leave the text out the same way: only after Tracon's
provider sentence, never from a message that merely quotes the marker.

If your classifier throws, the run still reaches its terminal state: the
class comes from the built-in classifier instead, and the failure is logged.

The same class decides whether a workflow function node with a
`WorkflowNodeRetryPolicy` is retried. One rule runs before your classifier
there: a failure that carries a permanent HTTP status (any `4xx` except `408`
and `429`) is never retried, whatever class you return.

## Read next

- [Reliable runs](/guides/reliability/#fall-back-to-a-secondary-provider) — the fallback chain this seam sits in front of
- [Observability and cost](/guides/observability/) — where `RunErrorClass` and fingerprints surface in the dashboard
- [Runs and recording](/concepts/runs/) — the run record `runs.error_class` and `runs.error_fingerprint` belong to
