# Tracon.Testing.Contracts.Xunit

Behavior contract suites for Tracon's extension points — the store
interfaces (`IRunStore` and 34 others), `IModelProvider`, `IRunJudge`,
`IAgentSource`, `IJobHandler`, `ISkillScriptExecutor`, and code-defined custom tools — packaged as
xunit.v3 test base classes.

Tracon ships four store implementations (in-memory, PostgreSQL, SQL
Server, SQLite) and they all pass the same tests — the base classes in this
package. If you write your own store (a fifth SQL dialect, a document
database, a hand-rolled adapter over an existing system), derive one
contract class per interface you implement and inherit the same scenarios.

The same applies to a model provider or run judge Tracon ships no package for. Most
of what `IModelProvider` requires cannot be checked by a compiler — returning
an already-wrapped chat client, capturing a scoped service, rejecting a model
the catalog does not list — so deriving `ModelProviderContract` is how you
find out before a deployment does.

## Install

```bash
dotnet add package Tracon.Testing.Contracts.Xunit --prerelease
```

The package name says what it needs: xunit.v3 and Shouldly are ordinary
dependencies, not private ones — a consuming test project's runner discovers
and runs the `[Fact]` methods the contract classes inherit. The package asks for
xunit.v3 `3.2.2` or newer and was run on xunit.v3 `4.0.2` (on the .NET 10 SDK, xunit.v3 4
also needs `"test": { "runner": "Microsoft.Testing.Platform" }` in `global.json`). There is no
NUnit or MSTest edition; a project on either framework cannot use this
package.

## Use

```csharp
using Tracon.Testing.Contracts.Storage;

public sealed class MyRunStoreTests : RunStoreContract
{
    protected override ValueTask<IRunStore> CreateStoreAsync()
        => new(new MyRunStore());
}
```

`dotnet test` then runs every scenario `RunStoreContract` defines —
idempotent `StartRunAsync`, tenant isolation (both directions), event
ordering, statistics aggregation, cancellation requests that cross instances
(`RequestCancellationAsync` and the requests `TouchHeartbeatAsync` hands back),
and more — against your implementation.
A method your store does not implement makes the inherited test fail with
your own exception; it does not fail to compile.

## What is covered

### Stores — `Tracon.Testing.Contracts.Storage`

One abstract class per `Tracon.Abstractions` store interface:
`RunStoreContract`, `SessionStoreContract`, `AgentDefinitionStoreContract`,
`ExperimentStoreContract`, and 30 more. Every one derives from
`TenantIsolationContract<TStore>`, which supplies the shared lifecycle
plumbing (`InitializeAsync`/`DisposeAsync`) and the two-directional tenant
check every store must pass: a tenant reads its own records, and never
another tenant's. A tenant that differs only in letter case is the same
tenant: the base writes a record under `Tenant-A` and reads, lists and
deletes it under `tenant-a`, and the other way round, so a store must fold
the tenant with `AmbientTenantScope.Normalize` on every write and query. A tenant is
made of ASCII letters, digits, `_`, `.` and `-` only: the base hands the store a tenant
with an accented letter, a full-width letter, a space or a colon and expects an
`ArgumentException` on a write and on a read, with nothing written. Normalizing the tenant
as above is enough.

`RateLimitCounterStoreContract` is the one to run if you count rate limits somewhere
other than the SQL provider's database (Redis, for example): implement
`IRateLimitCounterStore` and derive the class. Its centre is one scenario that
increments a single partition from 64 callers at once and requires 64 different
counts, because a counter that reads and then writes loses increments under load. A
counter has no tenant dimension (the tenant is part of the opaque partition key), so
that class derives from `StoreCancellationContract<TStore>`, as the lease store's does.

`TestData` supplies ready-made sample records (`TestData.Run(...)`,
`TestData.Session(...)`, and so on) for writing additional scenarios beside
the inherited ones.

### Knowledge stores — `Tracon.Testing.Contracts.Knowledge`

Derive `VectorSearchStoreContract` for an `IVectorSearchStore`, or for a `VectorData` connector
behind `UseVectorDataKnowledgeStore()`. It writes three-dimensional embeddings by hand and checks
ranking by cosine distance, rewriting and deleting a source, the tenant and collection
boundary and, when the store declares `SupportsKeywordSearch`, hybrid search. The store is
optional, so these scenarios are a family of their own.

```csharp
using Tracon.Testing.Contracts.Knowledge;

public sealed class MyVectorStoreTests : VectorSearchStoreContract
{
    protected override ValueTask<IVectorSearchStore> CreateStoreAsync(int dimensions)
        => new(new MyVectorStore(dimensions));
}
```

Override `SupportsMaxDistanceWithKeywordSearch` with `false` when your engine cannot apply
`MaxDistance` to the vector ranking of a hybrid search alone; your store must then refuse the
combination with `NotSupportedException`.

### Model providers — `Tracon.Testing.Contracts.Providers`

`ModelProviderContract` is what **every** provider owes. Fill in one member:

```csharp
using Tracon.Testing.Contracts.Providers;

public sealed class ContosoProviderTests : ModelProviderContract
{
    protected override ValueTask<IModelProvider> CreateProviderAsync()
        => new(new ContosoModelProvider("any-key"));
}
```

It asserts that the provider returns a **raw** chat client (the tool-call
loop, telemetry, the content guard and the circuit breaker belong to
Tracon, and building them inside a provider hides the tool-result turn
from the guard), that `CreateChatClient` survives concurrent calls, that a
model absent from the catalog is not rejected, that a binding whose provider
name differs in casing still works, and that a client nobody disposes does
not break the provider.

Two more classes cover behavior beyond that core:

| Class | Derive it when |
|---|---|
| `ModelProviderCredentialContract` | The provider honors a per-tenant credential (BYOK) |
| `ModelProviderSettingsContract` | Always — every provider rejects a `ModelBinding.ProviderSettings` key it does not support |

Derive `ModelProviderCredentialContract` only if you offer BYOK — deriving is
the statement of intent. Derive `ModelProviderSettingsContract` for every
provider. Override `SupportedSetting` with one key the provider accepts; a
provider that supports no key leaves it `null`, and the two scenarios that need
an accepted key are reported as skipped, not passed.

When a key you support takes a closed set of values (an effort level, a
threshold name), also override `InvalidSettingValue` with that key and a value
of the right JSON type outside the set. The scenario then proves that a wrong
value fails `CreateChatClient` with a message naming the key, the same way an
unknown key does. For a text value it also proves the message does not repeat
the value: a value can be a credential pasted into the wrong field, and the
message reaches logs. Leave it `null` when no key has such a set — for example a
provider whose only key is a boolean — and the scenario is reported as skipped.

`ModelProviderCredentialContract` also requires
`AssertCredentialIsApplied(IChatClient, ModelProviderCredential)`. Make that
assertion observe the provider request boundary, such as a recording transport
or SDK request factory. A different client object is not enough proof: it can
still send the setup-time key and bill the wrong tenant.

### Run judges — `Tracon.Testing.Contracts.Judges`

Derive `RunJudgeContract` for a judge that scores completed runs. It checks the
stable metric-safe name, the 0–100 score boundary, large `Reason` values,
repeat calls, concurrent calls, and a pre-cancelled token. The suite does not
require a judge to use cancellation because deterministic judges need no I/O.

```csharp
using Tracon.Testing.Contracts.Judges;

public sealed class ResponseQualityJudgeTests : RunJudgeContract
{
    protected override ValueTask<IRunJudge> CreateJudgeAsync()
        => new(new ResponseQualityJudge());
}
```

### Agent sources — `Tracon.Testing.Contracts.AgentSources`

Derive `AgentSourceContract` for an `IAgentSource`. It checks stable source metadata,
repeat and concurrent list/resolve behavior, listed-name consistency, and cancellation.
Derive `VersionedAgentSourceContract` only when the source implements
`IVersionedAgentSource`. Derive `TenantAwareAgentSourceContract` only when it changes
its list for the ambient tenant.

### Custom tools — `Tracon.Testing.Contracts.Tools`

Derive `CustomToolContract` for a code-defined tool registration. It checks the
registration's declared shape against what the tool actually returns when the
runtime invokes it. Derive `RepeatableToolContract` instead — it extends
`CustomToolContract` — only when the tool sets
`TraconToolRegistration.SafeToRepeat`, because that flag is a promise the
runtime acts on and the extra scenarios are what hold you to it.

Two more classes test your **own** implementations of Tracon's two tool
gates, not a tool itself:

```csharp
using Tracon.Testing.Contracts.Tools;
using Microsoft.Extensions.AI;

public sealed class MyValidatorTests : ToolArgumentValidationContract
{
    protected override ValueTask<AIFunction> CreateToolAsync() => new(MyTools.Search);

    protected override ValueTask<IToolArgumentsValidator> CreateValidatorAsync() => new(new MyValidator());
}
```

`ToolArgumentValidationContract` reads `Tool`'s own JSON Schema and fuzzes
`Validator` against it: a missing required field, a type mismatch, an
out-of-range number, a pattern violation, an unrecognized extra property, and
a poisoned call most likely to fault a naive validator's own code. Every
scenario accepts either a rejection or a thrown exception — Tracon's own
wrapper turns a thrown exception into a rejection (fail-closed), so both count
as the call being turned away. A scenario your tool's schema does not exercise
(no numeric bound, no pattern, a nested-object parameter this generator does
not model) is skipped with an explicit reason, not silently passed. Override
`ExtraPropertyIsRejected` to state whether your validator accepts an
undeclared property — Tracon does not mandate either way.

`ToolAuthorizationContract` tests your `IToolAuthorizationHandler` the same
way `CustomToolContract` tests a tool: you supply the ground truth. Authorization
is your own business policy — there is no schema to derive an "invalid" call
from — so you declare `DeniedRequest` and `AllowedRequest`, two calls your
handler's own policy decides oppositely. The contract checks the handler
actually reaches that denial (by returning it directly, or by throwing and
relying on Tracon's fail-closed wrapper), never runs the protected call
once denied, and genuinely bases its decision on the request it was given —
a handler that returns the same verdict regardless of who is calling cannot
pass by ignoring its input.

### Job handlers — `Tracon.Testing.Contracts.Scheduling`

Derive `JobHandlerContract` for an `IJobHandler`. Job delivery is
**at-least-once**: a lease can expire and hand the same items to your handler
again. The contract holds you to the two behaviors this requires — a
handler must not reprocess an item it already reported, and it must observe
cancellation between items.

```csharp
using Tracon.Testing.Contracts.Scheduling;

public sealed class NightlyReportHandlerTests : JobHandlerContract
{
    protected override ValueTask<IJobHandler> CreateHandlerAsync()
        => new(new NightlyReportHandler());

    protected override JobItemRecord CreateItem(int sequence, JobItemStatus status)
        => new()
        {
            Id = Guid.NewGuid(), JobId = JobId, Seq = sequence,
            Input = $"customer-{sequence}", Status = status,
        };
}
```

### Script executors — `Tracon.Testing.Contracts.Scripts`

Derive `SkillScriptExecutorContract` for an `ISkillScriptExecutor`. The
scenarios send POSIX `sh` scripts and check what a script receives (JSON on
standard input, `TRACON_SKILL_NAME`, a temporary directory of its own, nothing
from the host environment) and what the executor reports (exit code, standard
error, the output cap without a notice, a timeout without an exit code, and a
caller's cancellation as `OperationCanceledException`). They do not check
isolation: where a script runs is your executor's decision.

```csharp
using Tracon.Testing.Contracts.Scripts;

public sealed class ContainerScriptExecutorTests : SkillScriptExecutorContract
{
    protected override ValueTask<ISkillScriptExecutor> CreateExecutorAsync()
        => new(new ContainerScriptExecutor());
}
```

Override `Extension`, `Interpreter`, and the script bodies for another
runtime; `SkipReason` skips the suite where the runtime is missing.

### Checking you derived them all

`ContractCoverage` reports contract classes your test assembly has no derived
type for, so a class added in a later release does not silently go
uncovered. Every call names one family:

```csharp
using Tracon.Testing.Contracts;

[Fact]
public void Every_provider_contract_has_a_derived_test()
    => ContractCoverage.MissingDerivedTypes(
        Assembly.GetExecutingAssembly(), ContractCoverage.ProviderContracts).ShouldBeEmpty();
```

One constant per family: `ContractCoverage.StorageContracts`,
`ProviderContracts`, `JudgeContracts`, `AgentSourceContracts`,
`AgentDefinitionSourceContracts`, `ToolContracts`, `SchedulingContracts`, `ScriptContracts`,
`TenancyContracts`, and `KnowledgeContracts`. A contract you deliberately do
not implement goes in the `except` argument, where a name that matches
nothing is itself reported — a stale exemption must not pass quietly.

## How this package grows

A test you inherit can start to fail after an upgrade, because a newer
version of this package can add tests. The rules, from `1.0.0-rc.1`:

- **A new test measures behavior the documentation already states.** The XML
  documentation or the [versions page](https://tracon.dev/reference/versioning/)
  said it before the version that adds the test. A test that asks for new
  behavior waits for a major version.
- **The release notes name every new test** as `Class.Method`, for example
  `EvalStoreContract.ReplaceCasesAsync_round_trips_an_expected_argument_of_every_json_kind`.
  The release process stops when a new test is not named.
- **A test added in a patch version is a defect fix.** A patch adds no other
  public member.
- **A new test that fails against your implementation is an issue.** Either
  your implementation breaks the documented behavior, or the documentation is
  wrong. Do not skip the test; report which one it is.

Pin the version of this package to the version of `Tracon.Abstractions` you
test against, and read the release notes when you move both.

## See also

- [Write your own store](https://tracon.dev/guides/write-your-own-store/) —
  a worked example, using this package against a from-scratch `IRunStore`.
- [`IRunStore` reference](https://tracon.dev/api/tracon.irunstore/) —
  the largest and most-documented contract; start there if you are writing a
  custom run store.
- [Model providers](https://tracon.dev/guides/model-providers/) —
  the runtime contract `ModelProviderContract` checks, stated in prose.
- [`IModelProvider` reference](https://tracon.dev/api/tracon.imodelprovider/) —
  the full contract: lifetime, threading, naming, catalog semantics,
  failure classification, and who owns the returned client.

Licence: MIT. The text ships in the package as LICENSE.md.
Details: <https://tracon.dev/reference/licensing/>
