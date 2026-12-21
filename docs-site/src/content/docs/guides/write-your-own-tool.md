---
title: Write your own tool
description: Build a safe custom tool without bypassing Tracon's authorization, approval, timeout, and output boundaries.
---

Use `[TraconTool]` with `AddGeneratedTools()` for a custom tool. It is the AOT-safe
path. Tool instances are singletons and can run concurrently for different tenants and
runs. Keep no mutable run state in fields.

```csharp
using System.ComponentModel;
using System.Text.Json.Serialization;

[JsonSerializable(typeof(OrderReceipt))]
internal partial class OrderToolJsonContext : JsonSerializerContext;

public sealed record OrderReceipt(string OrderId, string Status);

public static class OrderTools
{
    [TraconTool(
        "submit_order",
        "Submits an order to the fulfillment system.",
        Effect = ToolEffect.External,
        RequiredPermission = "orders.submit",
        RequiresApproval = true,
        SafeToRepeat = true,
        TimeoutSeconds = 30,
        MaxOutputBytes = 4096,
        JsonSerializerContext = typeof(OrderToolJsonContext))]
    public static Task<OrderReceipt> SubmitOrderAsync(
        [Description("The identifier of the order to submit.")] string orderId,
        CancellationToken cancellationToken)
        => Task.FromResult(new OrderReceipt(orderId, "submitted"));
}
```

`[Description]` (`System.ComponentModel.DescriptionAttribute`) reaches the generated
JSON Schema as the parameter's `description` — the strongest signal the model has for
filling in that argument correctly. A parameter without one still compiles; the
generator reports it as a warning (`TRC0009`).

A standard `System.ComponentModel.DataAnnotations` attribute reaches the schema as a
constraint the model sees before it ever calls the tool:

```csharp
[TraconTool("search_orders_by_text", "Searches orders by free text.")]
public static string[] SearchOrdersByText(
    [Description("The search text.")] [MinLength(1)] [MaxLength(200)] string query,
    [Description("The maximum number of results.")] [Range(1, 100)] int limit = 20,
    [Description("Order codes to match, each 3 letters and 4 digits.")]
    [RegularExpression(@"^[A-Z]{3}-\d{4}$")]
    string[] orderCodes)
    => Array.Empty<string>();
```

| Attribute | Applies to | Schema key(s) |
|---|---|---|
| `[Range(min, max)]` | `int`/`double`/other numeric types (scalar or array element) | `minimum`, `maximum` |
| `[MinLength(n)]` / `[MaxLength(n)]` | `string` | `minLength` / `maxLength` |
| `[MinLength(n)]` / `[MaxLength(n)]` | an array | `minItems` / `maxItems` — the array's own length, never its elements' |
| `[StringLength(max, MinimumLength = min)]` | `string` | `minLength` + `maxLength` |
| `[RegularExpression(pattern)]` | `string` | `pattern`, copied as-is — .NET regex syntax is not translated to ECMA-262 |

When two attributes set the same key (`[MinLength(2)]` together with
`[StringLength(10, MinimumLength = 3)]`), the narrower bound wins. A constraint
attribute that does not apply to its parameter's type or shape — `[Range]` on a
`string`, a length constraint on a `bool`, `[Range(typeof(decimal), "0", "1")]` (its
`Type`-based overload gives no compile-time constant) — is left out of the schema and
reported as a warning (`TRC0010`); it never blocks generation.

The schema is the only place this constraint is enforced. Binding rejects a type
mismatch or a missing required field, but nothing else checks `minimum`/`maxLength`/
`pattern` at run time — a validator that wants to enforce them reads
`tool.JsonSchema` inside `IToolArgumentsValidator` (below).

**What the generator can express:** a parameter's scalar type (primitive types,
`string`, `Guid`, `DateTime`/`DateTimeOffset`, `enum`), an array of these,
`description`, whether it is required, the constraints above, and a supported
**object** — a public record or class with a single public constructor, up to 3
nested object levels deep:

```csharp
public sealed record Criterion([Description("The criterion's name.")] string Name, [Description("The weight, 1-5.")] [Range(1, 5)] int Weight);
public sealed record Rubric([Description("The rubric's title.")] string Title, [Description("Its scoring criteria.")] IReadOnlyList<Criterion> Criteria);

// Every type the parameter's graph reaches needs its own [JsonSerializable] on
// the SAME context - Rubric nests Criterion, so both are declared here.
[JsonSerializable(typeof(Rubric))]
[JsonSerializable(typeof(Criterion))]
internal partial class ScoringJsonContext : JsonSerializerContext;

[TraconTool("score_submission", "Scores a submission against a rubric.", JsonSerializerContext = typeof(ScoringJsonContext))]
public static string ScoreSubmission([Description("The rubric to score against.")] Rubric rubric)
    => $"Scored against '{rubric.Title}'.";
```

Binding deserializes the whole object in one call through this same context — never
through reflection — so every type in the graph must be declared on it or the build
fails with `TRC0011`, naming the type that is missing. A graph deeper than 3 nested
object levels, or one that reaches itself again through its own members, fails to
build with `TRC0012` instead of risking a schema the model's own error rate rises
against once it gets this deep.

**Put the attribute directly on the parameter, never with an explicit
`[property: ...]` target.** `[Description]`/`[Range]`/etc. on a positional record's
parameter (`Rubric(... int Weight)`) reach the generator only when the attribute has
no explicit target — `[property: Description(...)]` moves it to the generated
property instead, which the generator never reads, and the member silently loses its
description or constraint instead of failing to build.

**Do not give the context a non-default naming policy.** Binding deserializes the
whole object through `JsonSerializerContext.Default`, so a
`[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]`
on the context changes what JSON KEY binding expects (`camelCase`) while the schema
still advertises the member's declared name (`PascalCase`, unchanged) — a model that
sends exactly what the schema shows leaves the member silently unset instead of
throwing. Leave the context's naming policy at its default until the schema side
picks one too.

For any other type — a `Dictionary<,>`, a tuple, a type with more than one public
constructor — register the tool by hand instead:

```csharp
public sealed record OrderFilter(string Status, int MinAmount);

[JsonSerializable(typeof(OrderFilter))]
internal partial class OrderFilterJsonContext : JsonSerializerContext;

tracon.AddTool(AIFunctionFactory.Create(
    (OrderFilter filter) => SearchOrders(filter),
    "search_orders",
    "Searches orders matching a filter.",
    OrderFilterJsonContext.Default.Options));
```

The source generator preserves all this metadata. For a complex result, declare its
`JsonSerializerContext` in your own source as shown above; Roslyn does not let one
source generator feed a context to another in the same compilation. The context makes
the result canonical JSON, so content guards, the output limit, run records, and the
model inspect the same data. Returning `AIContent` blocks instead — the shape an MCP
tool answers with — is also inspected and also counts against `MaxOutputBytes`; the
blocks survive as long as the result fits.

Do not resolve dependencies from `AIFunctionArguments.Services`: MAF supplies an empty
provider. Take a singleton dependency when Tracon builds the tool. `AddTool` has an
overload that gets the host's service provider for this:

```csharp
tracon.AddTool(provider =>
{
    var repository = provider.GetRequiredService<IOrderRepository>();

    return AIFunctionFactory.Create(
        (string orderId) => repository.Find(orderId), "get_order", "Fetches an order.");
});
```

The factory runs once, when Tracon builds its tool registry at start. Do not ask it for
`IToolRegistry`, or for a service that needs the registry: the registry is built from the
result of the factory, and Tracon stops the host with a `TraconException` that names this
(the container's own `InvalidOperationException` is its inner exception). For a
dependency that must be new on every call, use `AddScopedTool`.

`ToolRegistrationOptions` contains `RequiresApproval`, `Effect`,
`RequiredPermission`, `Timeout`, `SafeToRepeat`, `MaxOutputBytes`, and `Source`.
Code-defined tools normally leave `Source` unset.

## Hold a tool back with a policy

`RequiresApproval` is not the only way to hold a tool back. A code-defined
[approval policy](/concepts/governance/) registered with `AddToolApprovalPolicy("refund_order", ...)` decides for every
call of the tool whether or not the flag is set: a tool with a policy waits for approval when the policy says `Required`,
and runs without a person when it says `NotRequired` or has no opinion (`Undecided`). You do not have to set the flag as
well, so a tool you forgot to flag is still held. Two things follow:

- **Every call goes through the approval step**, `NotRequired` included: one more round of the model loop than a tool
  without a policy.
- **The tool is reported as asking for approval** (`requiresApproval` in `GET /api/tools`). An agent that carries it cannot
  be exposed over [MCP or A2A](/guides/external-agents/), and a live replay of its runs is refused, as for a flagged tool.

The host stops at start-up for a policy named for a hosted tool, which runs on the provider's side, where Tracon holds
no call back. A name that no tool in code carries is allowed: a tool of an MCP server, one an agent extension brings, or
one a run brings with it, can arrive after the host has started. For a tool an agent extension or a run brings, a policy
with no opinion falls to the data rules and asks when none matches. A policy holds only the tools that run through
Tracon's tool chain: tools registered in code, tools of MCP servers, the tools an agent extension brings and the tools
Tracon adds to a run. It holds nothing for a client-side tool, the skill tools or an agent called as a tool.

To read what a run was started for, a tool uses `TraconRunContext.Current?.Parameters` together with `ParameterSource`:
a `Client` value is text the user chose and decides nothing about who may see or change what, while `Caller` and `Host`
values were produced by your own code. See [Agents](/concepts/agents/#parameters).

Do not replace `IToolRegistry`. It is Tracon's immutable startup snapshot and owns
authorization, timeout, approval, and output truncation. Startup rejects an unverified
replacement unless `Tools.AllowUnverifiedToolRegistry` is explicitly enabled.

Timeout is not a forced abort: the model stops waiting, but a tool body can still have
started an external side effect. Make external calls idempotent. Tracon records and
streams controlled error text, but arguments and successful results can be persisted;
never return a secret.

## Call pipeline order

Every registration — code-defined or MCP-sourced — passes through the same layers, in
the same fixed order, before your method body ever runs:

```mermaid
flowchart LR
    accTitle: Tool call pipeline order
    accDescr: A tool call passes through the budget check, authorization, argument validation, timeout, approval, and output truncation, in that fixed order, before the real method body runs.
    Z["Budget<br/>(is the call tree's budget spent)"] --> A["Authorization<br/>(can this caller call it at all)"]
    A --> B["Argument validation<br/>(are these arguments acceptable)"]
    B --> C["Timeout<br/>(bounds the call)"]
    C --> D["Approval<br/>(does a person need to say yes)"]
    D --> E["Output truncation"]
    E --> F["your method body"]
```

The budget check runs before everything else. Once the run's call tree has spent its token,
cost or time budget, the call does not start: your authorization handler is not asked, your
body does not run, and the result is "The tool call did not start." (with the limit named). A
streaming run records the call as failed. A tool that reports what it spent with
`TraconToolUsage.Report` feeds this check the moment it reports, so the call that crosses
the ceiling is the last one that starts. See [Bound multi-agent
trees](/guides/reliability/#a-spent-budget-stops-a-tool-call-from-starting).

Authorization runs next: asking a person to approve, waiting out a timeout, or
validating arguments for a call the caller could never make at all is backwards.
Argument validation runs next, still before the timeout and the approval wait — a
malformed call should not consume a timeout budget or wait on a human decision. The
scope `AddScopedTool` opens (below) surrounds only the innermost box, `your method
body`: nothing outside it ever resolves a scoped dependency.

## Scoped dependencies

A singleton dependency is resolved once, at registration. When the dependency has to
be fresh **per call** — a repository, a `DbContext` — use `AddScopedTool` instead of
`AddTool`. Its shape is identical; the difference is one word, and the word means
exactly this: every call opens its own dependency-injection scope, exposes it through
`AIFunctionArguments.Services`, and closes it as soon as the call ends.

```csharp
tracon.AddScopedTool(
    AIFunctionFactory.Create(
        async (string orderId, AIFunctionArguments arguments) =>
        {
            var writer = arguments.Services!.GetRequiredService<IOrderWriter>();
            return await writer.SubmitAsync(orderId);
        },
        "submit_order",
        "Submits an order."),
    options =>
    {
        options.RequiresApproval = true;
        options.Effect = ToolEffect.External;
        options.RequiredPermission = "orders.submit";
        options.Timeout = TimeSpan.FromSeconds(30);
        options.SafeToRepeat = true;
        options.MaxOutputBytes = 4096;
    });
```

`AIFunctionArguments.Services` is real inside a tool registered this way — the empty
provider MAF otherwise supplies is only ever seen by a plain `AddTool` registration. Two
concurrent calls to the same scoped tool never share a scope.

### Instance methods

A `[TraconTool]` method may be an instance method. Its class takes the dependency in
its constructor, and every call gets a new one, built inside the scope of that call:

```csharp
using System.ComponentModel;

internal interface IOrderStatusReader
{
    Task<string> GetStatusAsync(string orderId, CancellationToken cancellationToken);
}

internal sealed class OrderLookupTools(IOrderStatusReader statuses)
{
    [TraconTool("find_order_status", "Returns the shipping status of an order.")]
    public Task<string> FindOrderStatusAsync(
        [Description("The order number.")] string orderId,
        CancellationToken cancellationToken)
        => statuses.GetStatusAsync(orderId, cancellationToken);
}
```

`AddGeneratedTools()` registers it through the same scope as `AddScopedTool`, with the
same approval, permission, timeout and output settings on the attribute. The object the
method is called on comes from the scope in one of two ways:

- the container holds the class (`services.AddScoped<OrderLookupTools>()`): the call uses
  that object, and the scope releases it when the call ends;
- the container does not: the generated code builds one with the class's single public
  constructor, taking each parameter from the scope, and releases it after the call when
  the class implements `IDisposable` or `IAsyncDisposable`. A constructor parameter with
  a default value is optional; the call supplies the default when the container holds
  nothing of that type.

Register the class yourself when its constructor needs something the container cannot
supply, or when you want to choose its lifetime. Register it as scoped or transient, not
as a singleton: a singleton would keep the scoped dependencies of the first call.

The class must be concrete and non-generic, with exactly one public constructor and no `required` member that constructor leaves unset;
[TRC0007](/guides/build-diagnostics/#the-class-of-an-instance-tool-method-cannot-be-built-trc0007)
reports one that is not when you build. A static method needs none of this: it has no
object to build, and a class may mix static and instance tool methods. An instance method whose body reads no instance state is flagged by the `CA1822` analyzer in a strict build; make such a method `static`. Authorization,
argument validation and the approval wait sit outside the scope, so a call a caller may
not make, or a person has not approved, builds no object.

`AddToolsFrom<T>()` applies the same rule through reflection, and throws at startup, not
on the first call, for a class that cannot be built this way.

## Argument validation

Binding a call's JSON arguments already rejects a type mismatch, a missing `required`
field, or an invalid `enum` value, but it never rejects an extra field the schema does
not declare. Register `IToolArgumentsValidator` to add your own check, applied
uniformly before every server-side call — a code-defined tool and an MCP-sourced tool
share the same gate:

```csharp
public sealed class NoExtraFieldsValidator : IToolArgumentsValidator
{
    public ValueTask<ToolArgumentsValidationResult> ValidateAsync(
        ToolDescriptor tool, AIFunctionArguments arguments, CancellationToken cancellationToken = default)
        => arguments.Count > ExpectedFieldCount(tool)
            ? new(ToolArgumentsValidationResult.Invalid("Unexpected argument field."))
            : new(ToolArgumentsValidationResult.Valid);
}

services.AddSingleton<IToolArgumentsValidator, NoExtraFieldsValidator>();
```

There is no built-in JSON Schema validator — validation stays inside your own trust
boundary, the same stance [structured output](/guides/structured-output/) takes on the
response side. Nothing is registered by default, so an application that never adds a
validator keeps today's behavior exactly. A rejected call is recorded as `ToolFailed`,
never runs the real body, and the model receives your `Invalid` reason as its result —
never write an argument's actual value into that reason; a run event is persistent and
an argument can carry a secret. If your validator throws, the call is rejected
(fail-closed), the same way a throwing `IToolAuthorizationHandler` denies instead of
crashing the run.

Writing `NoExtraFieldsValidator` above does not prove it actually rejects a
malformed call — a validator that always returns `Valid` compiles just as
cleanly. `ToolArgumentValidationContract` fuzzes your validator against one of
your own tools:

```csharp
using Tracon.Testing.Contracts.Tools;
using Microsoft.Extensions.AI;

public sealed class NoExtraFieldsValidatorTests : ToolArgumentValidationContract
{
    protected override ValueTask<AIFunction> CreateToolAsync() => new(MyOrderTool);

    protected override ValueTask<IToolArgumentsValidator> CreateValidatorAsync()
        => new(new NoExtraFieldsValidator());
}
```

It reads `MyOrderTool`'s own JSON Schema and tries a missing required field, a
type mismatch, an out-of-range number, a pattern violation, an unrecognized
extra property, and a call crafted to fault a naive validator's own code —
every one must end up rejected (a thrown exception counts too; that is what
fail-closed means). A scenario your tool's schema does not exercise (no
numeric bound, no pattern) is skipped with an explicit reason instead of
passing silently. `ToolAuthorizationContract` does the same for
`IToolAuthorizationHandler`, except authorization has no schema to derive an
"invalid" call from — you supply `DeniedRequest` and `AllowedRequest`, two
calls your own policy decides oppositely, the same way `CustomToolContract`
below asks for the tool's expected result.

## Prove the registration

The `Tracon.Testing.Contracts.Xunit` package ships `CustomToolContract`.
Derive it in your test project to check the registration name, metadata, and concurrent
server-side invocation.

```csharp
using Tracon.Testing.Contracts;
using Tracon.Testing.Contracts.Tools;

public sealed class OrderToolTests : CustomToolContract
{
    protected override ValueTask<TraconToolRegistration> CreateRegistrationAsync()
        => new(new TraconToolRegistration(MyOrderTool));

    // The text the tool returns for a call with no arguments.
    protected override string ExpectedResultText => "ok";
}

[Fact]
public void All_tool_contracts_are_covered()
    => ContractCoverage.MissingDerivedTypes(
        typeof(OrderToolTests).Assembly,
        ContractCoverage.ToolContracts).ShouldBeEmpty();
```

## Read next

- [Tools, skills, and MCP](/concepts/tools/) — the governance model
- [Adding a tool](/getting-started/tools/) — the generated and reflection paths
