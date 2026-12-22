---
title: Move from Semantic Kernel
description: Map Semantic Kernel plugins, agents, filters, and group chat to Tracon calls.
---

You have plugins, agents, and filters on Semantic Kernel (SK). Which Tracon call does the
same work? This page maps the concepts one by one. The SK type names were checked against
`Microsoft.SemanticKernel` 1.83.0 and its agent, process, and connector packages.

Tracon runs agents on Microsoft Agent Framework (MAF), so MAF runs the model and tool loop.
Tracon adds the agent definition, the run record, and the limits around each call. An agent
definition does not read a `Kernel`: a plugin or a filter you added to a kernel does nothing
for a definition until you register its counterpart. To move agent code that stays outside Tracon, use
Microsoft's [Semantic Kernel to Agent Framework migration guide](https://learn.microsoft.com/en-us/agent-framework/migration-guide/from-semantic-kernel/).

## Find the Tracon call

```mermaid
flowchart TD
    accTitle: From a Semantic Kernel piece to the Tracon call
    accDescr: A plugin method becomes a tool registered with AddTool. A kernel with an agent becomes an agent definition with a model binding. A template variable becomes a declared parameter. A filter around a tool call becomes tool middleware in an agent decorator or a tool authorization handler. A filter on the messages becomes a content guard. A filter on the rendered instructions becomes a chat client ring. A group chat or a process becomes a workflow.
    PIECE["A Semantic Kernel piece"] --> KIND{"What is it?"}
    KIND -->|"a plugin method"| TOOL["AddTool"]
    KIND -->|"a kernel and an agent"| DEF["AddAgent with an<br/>AgentDefinition"]
    KIND -->|"a template variable"| PARAM["AgentDefinition.Parameters"]
    KIND -->|"a filter"| FILTER{"Around what?"}
    FILTER -->|"a tool call"| DECO["Agent decorator, or<br/>IToolAuthorizationHandler"]
    FILTER -->|"the messages"| GUARD["IContentGuard"]
    FILTER -->|"the rendered instructions"| RING["A chat client ring"]
    KIND -->|"a group chat or a process"| FLOW["A workflow"]
```

## The mapping

| Semantic Kernel | Tracon | What changes |
|---|---|---|
| A `[KernelFunction]` method in a plugin | `AIFunctionFactory.Create` and `AddTool`; the agent lists the name in `ToolNames` | A tool is registered once on the host, with its policy. See [a plugin method](#a-plugin-method-becomes-a-tool). |
| `Kernel` and `ChatCompletionAgent` | `AgentDefinition` with a `Model` binding | The agent is data that Tracon compiles. Saved through the console or the API, it is versioned; registered with `AddAgent`, it is read-only there. See [the agent](#a-kernel-and-an-agent-become-a-definition). |
| Template variables such as `{{$customer}}` | `AgentDefinition.Parameters`, written `{{customer}}` | Value substitution only. See [variables](#template-variables-become-parameters). |
| `IFunctionInvocationFilter` | MAF function middleware in an agent decorator; `IToolAuthorizationHandler` to allow or refuse | See [filters](#filters). |
| `IAutoFunctionInvocationFilter` | The same function middleware; `context.Terminate = true` ends the tool loop | The run then ends without another model call, so it can end with no answer text. |
| `IPromptRenderFilter` | A chat client ring for the instructions; [`IContentGuard`](/concepts/governance/#content-guards) for the messages and for the values of `Parameters` | Not one to one. A content guard does not see the instructions that the author wrote. See [the instructions](#a-filter-on-the-rendered-instructions). |
| `AgentGroupChat` and the SK Process framework | `WorkflowKind.GroupChat`, or a workflow that you build in code with `AddWorkflow` | See [orchestration](#group-chat-and-processes). |
| The OpenAI, Azure OpenAI, Google, and Mistral connectors | `UseOpenAI`, `UseAzureOpenAI`, `UseGoogle`, or `UseOpenAICompatible` | A provider is host configuration; an agent picks it by name. Tracon has no Mistral package: a Mistral endpoint that speaks the OpenAI API goes through `UseOpenAICompatible`. See [Model providers](/guides/model-providers/). |
| Text search (`ITextSearch`) and Kernel Memory | [Knowledge](/guides/knowledge/) | Tracon keeps the collections and gives an agent a search tool over them. |
| The OpenAPI and gRPC plugins | No counterpart | Tracon imports no API description. Write a tool for each call you need, or serve them from an [MCP server](/concepts/tools/#mcp-servers). |

## A plugin method becomes a tool

A plugin class groups functions that the model can call. In Tracon each function is an
`AIFunction` that you register with `AddTool`. No `[KernelFunction]` attribute is needed;
`[Description]` still describes the function and its parameters to the model:

```csharp
using System.ComponentModel;
using Microsoft.Extensions.AI;
using Tracon;

public static class OrderPlugin
{
    [Description("Returns the shipping status of an order.")]
    public static string GetOrderStatus([Description("The order number.")] string orderId)
        => $"Order {orderId} has shipped.";
}

builder.AddTracon()
       .AddTool(AIFunctionFactory.Create(OrderPlugin.GetOrderStatus, "get_order_status"));
```

For a class with many functions, mark the methods with `[TraconTool]` and register them all
with one generated call. See [Add a tool](/getting-started/tools/).

## A kernel and an agent become a definition

SK builds a `Kernel` with a chat service and puts an agent on it. In Tracon the host
registers the provider once, and each agent names a provider and a model:

```csharp
tracon
    .UseOpenAI(apiKey)
    .AddAgent(new AgentDefinition
    {
        Name = "support",
        Instructions = "Answer questions about orders. Look orders up with the tool.",
        Model = new ModelBinding
        {
            Provider = OpenAIProviderNames.ChatCompletions,
            Model = "your-current-model-name",
        },
        ToolNames = ["get_order_status"],
    });
```

The agent runs over the [HTTP API](/concepts/starting-runs/) or from
[your own code](/guides/runs-from-host-code/), and Tracon records each run. An agent you
register in code with `AddAgent` is read-only in the console and keeps no version history:
your source history is its history. A definition you save through the console or the API has
[versions and rollback](/concepts/agents/#versions).

## Template variables become parameters

SK writes a variable as `{{$customer}}`. Tracon writes `{{customer}}` and the definition
declares the name:

```csharp
new AgentDefinition
{
    Name = "greeter",
    Instructions = "You help {{customer}}.",
    Parameters =
    [
        new AgentParameter { Name = "customer", Kind = AgentParameterKind.Text, Required = true },
    ],
    Model = new ModelBinding { Provider = OpenAIProviderNames.ChatCompletions, Model = "your-current-model-name" },
}
```

This is value substitution, not a template language: no expressions, conditions, or loops.
An SK template can also call a function from inside the braces; Tracon calls nothing from a
prompt, so give the agent a tool instead. A `{{$customer}}` that you copy over stays in the
text as written, so rewrite it. A run sends the values in the `parameters` field; see
[Parameters](/concepts/agents/#parameters).

## Filters

An SK function filter wraps every function call. The closest Tracon seam is MAF function
middleware, added by an [agent decorator](/guides/write-your-own-agent-decorator/). The
decorator wraps every agent in the catalog and keeps run recording and cost. This one is
from `samples/Tracon.Samples.MafFeatures`, whose tests run it against agents defined as data,
built by factories, and served by a custom source:

```csharp
using System.Collections.Concurrent;
using Microsoft.Agents.AI;

public sealed class ToolCallLog
{
    private readonly ConcurrentQueue<string> _calls = new();

    public IReadOnlyList<string> Calls => [.. _calls];

    public void Record(string agent, string tool) => _calls.Enqueue($"{agent}:{tool}");
}

public sealed class ToolCallLogDecorator(ToolCallLog log) : IAgentDecorator
{
    public int Order => 100;

    public AIAgent Decorate(AIAgent agent, AgentDescriptor descriptor)
        => agent.AsBuilder()
            .Use(async (innerAgent, context, next, cancellationToken) =>
            {
                log.Record(descriptor.Name, context.Function.Name);
                return await next(context, cancellationToken).ConfigureAwait(false);
            })
            .Build();
}

builder.Services.AddSingleton<ToolCallLog>();
tracon.AddAgentDecorator<ToolCallLogDecorator>();
```

Give the decorator an `Order` above `0`; run recording sits at `0`. The middleware also
serves for an `IAutoFunctionInvocationFilter` that stops the loop: set `context.Terminate`.
A hosted tool runs at the model provider, so the middleware does not see it.

A filter that only decides whether a call is allowed is simpler as an
[`IToolAuthorizationHandler`](/concepts/tools/#authorization-validation-and-timeout). It
runs before the tool body, and before an approval request opens. A refused call does not fail
the run: the model receives the reason as the tool result. The handler is not asked for a
hosted tool, an agent called as a tool, the skill tools, or the file memory, todo, and harness
tools: see [which tools reach it](/guides/embedding/#which-tools-reach-the-tool-authorization-handler).

### A filter on the rendered instructions

An SK prompt render filter sees the final prompt, template values included. In Tracon a
[content guard](/concepts/governance/#text-that-goes-into-the-instructions) reads each value a
caller passes in `Parameters` before it goes into the instructions, and can mask or block it.
It does not read the rest of the instructions: the author's text and the schema defaults. For a
rule on the whole rendered text, put a chat client ring in an
[agent extension](/guides/any-maf-feature/):

```csharp
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

public sealed class RedactInstructionsChatClient(IChatClient inner) : DelegatingChatClient(inner)
{
    public override Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => base.GetResponseAsync(messages, Redact(options), cancellationToken);

    public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        => base.GetStreamingResponseAsync(messages, Redact(options), cancellationToken);

    private static ChatOptions? Redact(ChatOptions? options)
    {
        if (options?.Instructions is not { } instructions)
        {
            return options;
        }

        var copy = options.Clone();
        copy.Instructions = Regex.Replace(
            instructions, @"[\w.+-]+@[\w-]+\.[\w.]+", "[email]", RegexOptions.None, TimeSpan.FromSeconds(1));
        return copy;
    }
}

tracon.AddAgentExtension("redact-email", context =>
    context.UseChatClient(ChatClientSlot.ModelCall, inner => new RedactInstructionsChatClient(inner)));
```

A definition selects the ring with `ExtensionNames = ["redact-email"]`. The ring changes what
the model receives. It does not change what is stored: the run records the parameter values as
the content guards left them (`Tracon:RunRecording:RecordRunInput`). Mask with a content guard,
or redact a value before the run, when it must not be kept.

## Group chat and processes

An `AgentGroupChat` maps to a workflow of kind `GroupChat`: the participants take turns in
the order of `AgentNames` (round robin), and `MaxIterations` bounds the turns. A definition has
no counterpart of an SK selection or termination strategy. Workflows need the
`Tracon.Workflows` package and `UseWorkflows()`:

```csharp
new WorkflowDefinition
{
    Name = "writers",
    Kind = WorkflowKind.GroupChat,
    AgentNames = ["writer", "reviewer"],
    MaxIterations = 4,
}
```

The SK Process framework builds a graph of steps. Build the same graph with MAF's workflow
builder and register it with `AddWorkflow`; see
[Graphs built in code](/concepts/workflows/#graphs-built-in-code).

## Read next

- [Add a tool](/getting-started/tools/): the generated registration, and what a tool can and cannot reach.
- [Agents and definitions](/concepts/agents/): parameters, versions, and where agents come from.
- [Use any Microsoft Agent Framework feature](/guides/any-maf-feature/): the doors for code that has no definition field.
