---
title: Pricing
description: The price keys under Tracon:Pricing for models, voice, images and hosted tools, how a run's cost is computed from them, and the same prices filled in code.
slug: reference/pricing
---

These are the prices Tracon uses to compute the cost of a run. They are part of the `Tracon` settings
section; the other sections are on [Configuration](/reference/configuration/).

<p class="reads-this">Read by <code>Tracon.Core</code> at <code>AddTracon()</code>, from the <code>Tracon:Pricing</code> section and from <code>Configure</code>.</p>

Each kind of call reads its price from a section of its own. A call that no price covers is
recorded and listed, never priced at zero:

```mermaid
flowchart TD
    accTitle: Which price a call reads
    accDescr: A model turn reads the provider and model token prices, a speech call the Voice section, an image call the Images section and a hosted tool call the HostedTools section. A found price adds to the run's cost; a missing one leaves the cost empty or lists the call as not added.
    CALL["A priced call in a run"] --> TURN["Model turn<br/>Pricing:{provider}:{model}"]
    CALL --> SPEECH["Speech or transcription<br/>Pricing:Voice:{provider}:{model}"]
    CALL --> IMAGE["Image generation<br/>Pricing:Images:{provider}:{model}"]
    CALL --> HOSTED["Hosted tool call<br/>Pricing:HostedTools:{provider}:{kind}"]
    TURN & SPEECH & IMAGE & HOSTED --> FOUND{"Price set?"}
    FOUND -->|yes| COST["Added to the run's cost"]
    FOUND -->|no| UNPRICED["Recorded with no cost,<br/>named in a warning"]
```

## Keys

Pricing has no built-in values. `Currency`, provider/model token prices, and voice
and image prices all start empty. The supported shape is:

```text
Tracon:Pricing:Currency
Tracon:Pricing:{provider}:{model}:Input
Tracon:Pricing:{provider}:{model}:Output
Tracon:Pricing:{provider}:{model}:CachedInput
Tracon:Pricing:{provider}:{model}:CacheWrite
Tracon:Pricing:{provider}:{model}:CacheWriteLong
Tracon:Pricing:Voice:{provider}:{model}:PerMillionCharacters
Tracon:Pricing:Voice:{provider}:{model}:PerMinute
Tracon:Pricing:Images:{provider}:{model}:PerImage
Tracon:Pricing:Images:{provider}:{model}:SizeMultipliers:{provider-size}
Tracon:Pricing:Images:{provider}:{model}:OutputCostPerMillionTokens
Tracon:Pricing:HostedTools:{provider}:{kind}:PerCall
```

`HostedTools` prices the calls of a [hosted tool](/guides/hosted-tools/). The `{provider}` is the one that ran
the call (`openai-responses`, `anthropic`, `google`), and `{kind}` is `WebSearch`, `CodeInterpreter`, or
`FileSearch`; a name that is none of them stops the host at start. A kind with no price is listed on the
run and not added to its cost; Tracon never prices it at zero.

Prices can also be set in code. `Configure` runs after the section is bound, so a value set
here wins, and the same startup checks apply:

```csharp
builder.AddTracon().Configure(options =>
{
    var pricing = options.Pricing;
    pricing.Currency = "USD";

    PricesOf(pricing.Providers, "openai")["gpt-5.4-mini"] =
        new ModelPriceOverride { InputCostPerMillionTokens = 0.25m, OutputCostPerMillionTokens = 2.00m };
    PricesOf(pricing.Voice, "elevenlabs")["eleven_flash_v2_5"] = new VoicePriceOverride { PerMillionCharacters = 50m };
    PricesOf(pricing.Images, "openai")["gpt-image-2.5-flare"] = new ImagePriceOverride { OutputCostPerMillionTokens = 30m };
    PricesOf(pricing.HostedTools, "openai-responses")["WebSearch"] = new HostedToolPriceOverride { PerCall = 0.01m };

    // The provider's prices that configuration already bound, or a new, empty list when it bound none.
    static IDictionary<string, TPrice> PricesOf<TPrice>(IDictionary<string, IDictionary<string, TPrice>> section, string provider)
    {
        if (!section.TryGetValue(provider, out var prices))
        {
            prices = new Dictionary<string, TPrice>(StringComparer.OrdinalIgnoreCase);
            section[provider] = prices;
        }

        return prices;
    }
});
```

The values are examples. The block adds to the prices configuration bound for a provider and overwrites
only the models it names. Assigning a new dictionary to `options.Pricing.Providers["openai"]` instead
replaces the whole list: every other model of that provider loses its price, and its runs record no cost
and the pricing source `Unknown`. A list the block creates uses a case-insensitive comparer, as the binder
does, so a model name in another casing still finds its price.

A model that no price covers is recorded with empty cost columns and the pricing source `Unknown`.
Tracon says so at startup for the models a provider's catalog lists. A definition may bind a model the
catalog does not list, so it also warns once for each such model, the first time a price is looked up
for it (a run being recorded, a cost budget, a judge call or a recalculation of past runs): the line
names the model and the provider, and the model's price goes under `Tracon:Pricing`.
The speech, transcription and image models you configure are never in a catalog, so a second startup
warning and `pricing.unpricedMediaModels` in `GET /api/diagnostics` name the ones no rate covers; a model
that only a saved definition names belongs to a tenant and is in neither, only in the once-per-model
line. See [Observability](/guides/observability/#export-traces-and-metrics) for the rule and the keys to set.

A model's rates are read from the five short keys above, written with any casing. Any other key under
a model, such as `CacheRead` or `CachedInputCostPerMillionTokens`, is ignored: the host starts and one
startup warning names the key and the one it most likely meant. A model with neither `Input` nor
`Output` stops the start.

Values label and calculate reports only. Tracon performs no currency conversion, so
`Currency` also decides which reported amounts add up: an amount that a workflow function node or a
tool reported beyond tokens joins the run's non-token total only when it is in this
currency (an amount that names no currency is in it, and with no `Currency` set only such
an amount adds); any other is listed and counted as not added. A function node's amounts
are the amounts the node computed, not a price table Tracon applies.

The shorter configuration keys `Input`, `Output`, `CachedInput`, `CacheWrite` and
`CacheWriteLong` bind to the code properties `InputCostPerMillionTokens`,
`OutputCostPerMillionTokens`, `CachedInputCostPerMillionTokens`,
`CacheWriteCostPerMillionTokens` and `CacheWriteLongCostPerMillionTokens`.

`CachedInput` is the rate for input tokens the provider served from its prompt
cache. It is optional, and its absence is not a configuration error — unlike
`Input` and `Output`, where an entry with neither is rejected at startup as a
likely typo.

`CacheWrite` and `CacheWriteLong` are the rates for input tokens the provider
*wrote* into its prompt cache, by how long the entry lives: Anthropic bills a
five-minute entry at 1.25 times the input price and a one-hour entry at 2 times.
Both are optional and independent, and a negative value stops the host at start.
Which class a write belongs to is the provider's report; a response with no per-class
split counts the whole write under `anthropic.promptCaching.ttl` (the short class when it sets none).

Cost is computed by **subtraction**, because a provider counts cached and written
tokens *inside* the input total rather than beside it:

```text
full_price_input = InputTokens - CachedInputTokens
                   - CacheWriteInputTokens - CacheWriteLongInputTokens
cost             = full_price_input           * Input
                 + CachedInputTokens          * CachedInput
                 + CacheWriteInputTokens      * CacheWrite
                 + CacheWriteLongInputTokens  * CacheWriteLong
                 + OutputTokens               * Output
```

:::note
Leave `CachedInput`, `CacheWrite` or `CacheWriteLong` unset and the tokens of that
kind are priced at `Input`, exactly as before the rate existed; the two write classes
are decided one by one. A missing rate never makes a run's `pricingSource`
`Unknown` — that value means the **model** price is missing, which is a different
fault. Set a rate to `0` to state that cache reads, or writes, are free.
:::

Reasoning tokens are recorded (`reasoningTokens`) but priced at the output rate:
providers do not bill them separately today, and an unmeasured distinction is not
worth widening the price schema.

An image model uses either `PerImage` or `OutputCostPerMillionTokens`, never both.
`SizeMultipliers` applies only to a per-image price and uses the exact provider size
string, for example `1024x1024`. An image response with no matching configured price
records its real quantity but leaves `cost` as `null`; Tracon does not estimate
image prices. A flat `PerImage` rate is one price for every quality, so a call that
asks for another `openai.quality` is recorded at the same cost; price a token-billed
image model by tokens when you vary the quality per call.

## Price runs that have no price

A run's cost is fixed when the run ends. A run that ended while its model had no price keeps
the pricing source `Unknown` until you fill it in. Set the price, restart the host, then call
`POST /api/stats/recalculate-costs` with the Admin role, or press **Fill in missing costs** in
the [console's dashboard alerts](/ui/#dashboard). The call writes to the audit trail and
returns four numbers for the tenant:

| Number | What it counts |
|---|---|
| `runsConsidered` | Runs with a model and usage but no known cost |
| `runsUpdated` | Runs that now have a price |
| `runsStillUnknown` | Runs whose model still has no price |
| `runsSkipped` | Runs left as they were: already priced, or with tokens another model spent |

A run that already has a known cost is never priced again, even when the price list changed
since. A run that spent on more than one model is not priced by this call even when it has no
price: it counts in `runsSkipped`, and the dashboard alert still counts it as unpriced.

## Read next

- [Configuration](/reference/configuration/) — the other sections of `Tracon` and their defaults
- [Hosted tools](/guides/hosted-tools/#cost) — what a hosted call adds to a run's cost
- [Observability](/guides/observability/#export-traces-and-metrics) — the warnings for a model no price covers
