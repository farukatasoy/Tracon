---
title: Local models without an API key
description: Run agents on Ollama or Foundry Local with no API key, and the measured limits.
---

How do you get a first run with no API key? Run a model on your own machine and register
its OpenAI-compatible address. Tracon needs no extra package for this: `UseOpenAICompatible`,
in the `Tracon` package, does it for Ollama and for Foundry Local. The registration rules are
in [OpenAI and compatible endpoints](/guides/model-providers/#openai-and-compatible-endpoints);
this page has the commands and the limits that were measured.

```mermaid
flowchart LR
    accTitle: A run on a local model
    accDescr: An agent definition names a provider and a model. The Tracon host sends the request to the OpenAI-compatible address of a server on the same machine, Ollama or Foundry Local, and records the run.
    AGENT["AgentDefinition<br/>Provider + Model"] --> HOST["Tracon host"]
    HOST -->|"/v1/chat/completions"| SERVER["Ollama or Foundry Local<br/>on localhost"]
    HOST --> RUNS[("Run record")]
```

## Ollama

Start Ollama and pull a model that supports tool calling. These commands run the container
that was measured; a native Ollama install was not measured here. Ollama has no
authentication, so the port is bound to this machine only:

```bash
docker run -d --name ollama -p 127.0.0.1:11434:11434 -v ollama:/root/.ollama ollama/ollama:0.40.25
docker exec ollama ollama pull qwen3:1.7b
```

Register it, add the tool, and bind an agent. The API key stays empty:

```csharp
using Microsoft.Extensions.AI;

tracon
    .AddTool(AIFunctionFactory.Create(
        (string orderId) => $"Order {orderId} has shipped.", "get_order_status", "Returns the status of an order."))
    .UseOpenAICompatible("ollama", options =>
    {
        options.Endpoint = new Uri("http://localhost:11434/v1");
        options.Timeout = TimeSpan.FromMinutes(10);
    })
    .AddAgent(new AgentDefinition
    {
        Name = "support",
        Instructions = "Answer questions about orders. Use the tool for an order question.",
        Model = new ModelBinding { Provider = "ollama", Model = "qwen3:1.7b" },
        ToolNames = ["get_order_status"],
    });
```

The model name is the Ollama tag. The sample AppHost can start the container for you: see
[Run Tracon with Aspire](/guides/aspire/#start-a-local-model-from-the-apphost).

Two limits matter on a machine with no GPU:

- **Context length.** Ollama 0.40.25 chose a context of 4096 tokens when it found no GPU
  memory. A prompt of 11,724 tokens was cut to 2,050: the run completed, and the answer did
  not know what stood at the start of the prompt. The only signs were a warning in the Ollama
  log and a small `inputTokens` value on the run. With `-e OLLAMA_CONTEXT_LENGTH=16384` the
  same prompt was read whole. Pick a size your memory allows.
- **Request time.** On a busy machine, reading that 11,724-token prompt took longer than
  the OpenAI client waits: the run failed after several tries with `fault: 'timeout'`.
  `Timeout` on the provider sets the time for one request; raise it for a model on a CPU,
  as the registration above does.

## Foundry Local

Foundry Local is Microsoft's local model runtime; its CLI is in preview. On macOS with Apple
silicon, Microsoft's documentation installs it with Homebrew:

```bash
brew tap microsoft/foundrylocal
brew install foundrylocal
```

:::caution[Check the version you get]
On 2026-12-22 the formula installed CLI 0.14.0, and its server did not start on macOS 27:
`Daemon startup failed at step sdk.eps`. This is an
[open upstream issue](https://github.com/microsoft/Foundry-Local/issues/1398). The
[0.13.0 release](https://github.com/microsoft/Foundry-Local/releases/tag/cli-preview-0.13.0)
started on the same machine. Its macOS zip does not mark `foundrylocald` executable, so run
`chmod +x bin/foundrylocald` before the first start.
:::

Start the server on a fixed port, load a model, and read the exact model names:

```bash
foundry server start --port 39839
foundry model load qwen3-1.7b
curl http://127.0.0.1:39839/v1/models
```

Then register the address. The agent uses the `get_order_status` tool registered above:

```csharp
tracon
    .UseOpenAICompatible("foundry-local", options =>
    {
        options.Endpoint = new Uri("http://127.0.0.1:39839/v1");
    })
    .AddAgent(new AgentDefinition
    {
        Name = "local-support",
        Instructions = "Answer questions about orders. Use the tool for an order question.",
        Model = new ModelBinding
        {
            Provider = "foundry-local",
            Model = "qwen3-1.7b-generic-gpu:2",
            ReasoningEffort = "None",
        },
        ToolNames = ["get_order_status"],
    });
```

Four things differ from Ollama:

- **The model name is the full model ID**, version included, as `/v1/models` returns it. The
  alias `qwen3-1.7b` answered `Model not found`.
- **Load the model first.** A request for a model that is not loaded was refused.
  `/v1/models` also lists the whole catalog, not only what you downloaded, so the Tracon
  health check reports every catalog model.
- **Turn thinking off for a tool.** With thinking on, `qwen3-1.7b` never answered a run with
  a tool; see [what was measured](#what-was-measured).
- **The JSON schema is not applied.** With a `JsonSchema` response format, both models
  answered a bare value such as `false` or a string that ignores the schema. Do not rely on
  structured output here.

## What was measured

The runs went through `samples/Tracon.Api` on 2026-12-22, on a Mac with Apple silicon. Ollama
0.40.25 ran in its container on the CPU; Foundry Local 0.13.0 ran on the GPU. Each row is six
runs of an agent with one tool, `get_order_status`, asked where an order is (three streamed,
three not), and three runs of an agent with a JSON schema response format.

| Server and model | Thinking | Called the tool and answered | Answer matched the JSON schema |
|---|---|:-:|:-:|
| Ollama, `qwen3:1.7b` | on | 6 of 6 | 3 of 3 |
| Ollama, `qwen3:1.7b` | off | 0 of 6 | 3 of 3 |
| Foundry Local, `qwen3-0.6b-generic-gpu:2` | on | 0 of 6 | 0 of 3 |
| Foundry Local, `qwen3-0.6b-generic-gpu:2` | off | 0 of 6 | 0 of 3 |
| Foundry Local, `qwen3-1.7b-generic-gpu:2` | on | 0 of 6 | 0 of 3 |
| Foundry Local, `qwen3-1.7b-generic-gpu:2` | off | 6 of 6 | 0 of 3 |

Off means `ReasoningEffort = "None"` on the binding. The misses were different:

- Ollama with thinking off answered that it could not check the order, without calling the tool.
- `qwen3-1.7b` on Foundry Local with thinking on called the tool again and again, up to 21
  times, and never answered.
- `qwen3-0.6b` wrote the call as text, or produced no answer.

Thinking helped on Ollama and got in the way on Foundry Local. Test both settings on your
model.

The sample's own `support` agent, which has six tools, answered all four runs tried on Ollama.
On Foundry Local, with either model and thinking on, none of its twelve runs produced an
answer.

**Token usage on a streamed run** was recorded on every run above that finished generating. It
was missing when Foundry Local failed in the middle of a stream;
[such a run ends `Failed`](#a-generation-that-breaks-fails-the-run).

A small model varies from run to run. These numbers are what was seen on one day, not a
guarantee, and they say nothing about your model. Measure your own with the same three checks.

### A generation that breaks fails the run

When Foundry Local could not read a tool call out of the model's output, a request without
streaming answered `HTTP 500`, and the run failed after the client's retries. A streamed
request had already answered `200`, so the error came as an event inside the stream. Tracon
treats that event as a failed call: the run ends `Failed` with error type `upstream_error`. The
text the model wrote before the error has already reached the caller, so do not use it as a
complete answer.

The client does not send such a call again. A [fallback model](/guides/reliability/#fall-back-to-a-secondary-provider)
can take over only when no part of the answer was delivered yet.
[Run errors](/concepts/run-errors/#decide-a-retry-from-the-failure-not-from-its-text) has the full rule,
also for a stream that stops with no sign of its end.

## When something fails

| Symptom | Check |
|---|---|
| The run fails with `fault: 'error'` and the health check says `Connection error` | The server is not running, or listens on another port |
| Ollama: the run fails with `HTTP 404` | The model is not pulled. `docker exec ollama ollama list` shows what is there |
| Foundry Local: the run fails with `HTTP 404` | Use the full model ID from `/v1/models`, not the alias |
| Foundry Local: the run fails with `HTTP 400` | Load the model: `foundry model load <alias>` |
| The run completes with an answer that ignores part of the input | Ollama cut the prompt. Raise `OLLAMA_CONTEXT_LENGTH` |

Tracon records the provider's status code and, by default, not its message. Turn on
[provider error text](/guides/provider-error-text/) to read it.

## Read next

- [Model providers](/guides/model-providers/): every provider registration, retries, and sampling fields.
- [Run Tracon with Aspire](/guides/aspire/): the AppHost that starts the database, the host, and Ollama.
- [Observability and cost](/guides/observability/): the run record, the spans, and what a model with no price shows.
