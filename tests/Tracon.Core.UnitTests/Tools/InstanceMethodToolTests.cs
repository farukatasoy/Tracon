// A tool method on these classes is an instance method on purpose: that is the shape under test, whether or not
// the body reads instance data.
#pragma warning disable CA1822

using System.Collections.Concurrent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Tracon.Core.UnitTests.Tools;

/// <summary>
/// An instance method marked <c>[TraconTool]</c> on a type scanned with <c>AddToolsFrom</c>: every call resolves its
/// target from a scope of its own, through the registry's real wrapper chain and a real container.
/// </summary>
/// <remarks>
/// The source generator writes the same behavior as code; <c>InstanceToolRuntimeTests</c> in the generator's
/// test project calls that output. The two paths follow one rule and say the same thing when a type breaks it.
/// </remarks>
public sealed class InstanceMethodToolTests
{
    [Fact]
    public async Task Each_call_builds_its_target_from_its_own_scope_and_closes_the_scope_afterwards()
    {
        await using var host = Host(builder => builder.AddToolsFrom<ScopedTools>());

        var first = await host.InvokeAsync("probe_state");
        var second = await host.InvokeAsync("probe_state");

        var seen = host.Log.Probes.ToArray();
        seen.Length.ShouldBe(2, "one scoped probe per call");
        seen[0].Id.ShouldNotBe(seen[1].Id);

        // The target saw a probe that was still alive while it ran; the scope closed it when the call ended.
        first.ShouldBe($"{seen[0].Id}|False");
        second.ShouldBe($"{seen[1].Id}|False");
        seen.ShouldAllBe(static probe => probe.Disposed);
    }

    [Fact]
    public async Task A_target_the_container_holds_is_resolved_from_the_call_scope_instead_of_built()
    {
        await using var host = Host(
            builder => builder.AddToolsFrom<RegisteredTools>(),
            services => services.AddScoped(static provider => new RegisteredTools(provider.GetRequiredService<ScopedProbe>()) { Origin = "resolved from the container" }));

        var result = await host.InvokeAsync("registered_origin");

        result.ShouldBe($"resolved from the container|{host.Log.Probes.Single().Id}");
    }

    [Fact]
    public async Task The_arguments_are_bound_and_the_cancellation_token_reaches_the_target()
    {
        await using var host = Host(builder => builder.AddToolsFrom<EchoTools>());

        var result = await host.InvokeAsync("echo", new AIFunctionArguments(StringComparer.Ordinal) { ["text"] = "hello" });

        result.ShouldBe("hello|token");
    }

    [Fact]
    public async Task A_static_method_beside_an_instance_method_stays_a_plain_singleton_registration()
    {
        await using var host = Host(builder => builder.AddToolsFrom<MixedTools>());

        (await host.InvokeAsync("static_tool")).ShouldBe("static");
        (await host.InvokeAsync("instance_tool")).ShouldBe("instance");

        host.Log.Probes.Count.ShouldBe(1, "only the instance method opened a scope with a probe in it");
    }

    [Fact]
    public async Task A_target_built_by_the_tool_is_disposed_once_the_call_ends()
    {
        await using var host = Host(builder => builder.AddToolsFrom<DisposableTools>());

        (await host.InvokeAsync("disposable_ping")).ShouldBe("pong");

        host.Log.TargetsCreated.ShouldBe(1);
        host.Log.TargetsDisposed.ShouldBe(1);
    }

    [Fact]
    public async Task A_target_the_container_holds_is_disposed_by_its_scope_and_never_a_second_time()
    {
        await using var host = Host(
            builder => builder.AddToolsFrom<DisposableTools>(),
            static services => services.AddScoped<DisposableTools>());

        (await host.InvokeAsync("disposable_ping")).ShouldBe("pong");

        host.Log.TargetsCreated.ShouldBe(1);
        host.Log.TargetsDisposed.ShouldBe(1, "disposed by the scope once, not again after the call");
    }

    [Fact]
    public async Task A_singleton_target_the_container_holds_is_never_disposed_by_a_call()
    {
        // The framework function factory disposes any object it is handed. A singleton disposed by the
        // first call would be a dead object for the second.
        await using var host = Host(
            builder => builder.AddToolsFrom<DisposableTools>(),
            static services => services.AddSingleton<DisposableTools>());

        await host.InvokeAsync("disposable_ping");
        await host.InvokeAsync("disposable_ping");

        host.Log.TargetsCreated.ShouldBe(1);
        host.Log.TargetsDisposed.ShouldBe(0);
    }

    [Fact]
    public async Task A_target_built_by_the_tool_is_disposed_when_the_tool_throws()
    {
        await using var host = Host(builder => builder.AddToolsFrom<ThrowingTools>());

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () => await host.InvokeAsync("throwing"));

        exception.Message.ShouldBe("the tool failed");
        host.Log.TargetsDisposed.ShouldBe(1);
    }

    [Fact]
    public async Task An_async_disposable_target_built_by_the_tool_is_disposed_asynchronously()
    {
        await using var host = Host(builder => builder.AddToolsFrom<AsyncDisposableTools>());

        (await host.InvokeAsync("async_disposable_ping")).ShouldBe("pong");

        host.Log.TargetsDisposed.ShouldBe(1);
    }

    [Fact]
    public async Task An_optional_constructor_parameter_the_container_lacks_takes_its_default()
    {
        await using var host = Host(builder => builder.AddToolsFrom<OptionalTools>());

        (await host.InvokeAsync("optional_state")).ShouldBe("none|3");
    }

    [Fact]
    public async Task A_required_constructor_parameter_the_container_lacks_fails_the_call_naming_the_type()
    {
        await using var host = Host(builder => builder.AddToolsFrom<MissingTools>());

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () => await host.InvokeAsync("missing_dependency"));

        exception.Message.ShouldContain(nameof(IMissingThing));
    }

    [Fact]
    public async Task Two_overlapping_calls_never_share_a_scope_or_a_target()
    {
        // Neither call can finish before the other has built its own target and arrived at the gate,
        // so the two scopes are open at the same moment without any delay to make them so.
        await using var host = Host(
            builder => builder.AddToolsFrom<RendezvousTools>(),
            static services => services.AddSingleton(new RendezvousGate(2)));

        var results = await Task.WhenAll(host.InvokeAsync("rendezvous"), host.InvokeAsync("rendezvous"))
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        var seen = host.Log.Probes.ToArray();
        seen.Length.ShouldBe(2);
        seen[0].Id.ShouldNotBe(seen[1].Id);
        results.Order(StringComparer.Ordinal).ShouldBe(
            seen.Select(static probe => $"{probe.Id}|False").Order(StringComparer.Ordinal));
        seen.ShouldAllBe(static probe => probe.Disposed);
    }

    [Fact]
    public async Task A_target_built_by_the_tool_is_disposed_when_the_arguments_do_not_bind()
    {
        // The framework function factory binds the arguments inside the call, so this path builds the target first
        // (the generated code binds first). What it must not do is leak the target when the binding fails.
        await using var host = Host(builder => builder.AddToolsFrom<ArgumentDisposableTools>());

        await Should.ThrowAsync<Exception>(async () => await host.InvokeAsync("needs_argument"));

        host.Log.TargetsCreated.ShouldBe(1);
        host.Log.TargetsDisposed.ShouldBe(1);
    }

    [Fact]
    public async Task A_target_that_releases_both_ways_is_released_asynchronously()
    {
        await using var host = Host(builder => builder.AddToolsFrom<BothReleasesTools>());

        (await host.InvokeAsync("both_releases_ping")).ShouldBe("pong");

        host.Log.TargetsCreated.ShouldBe(1);
        host.Log.TargetsDisposed.ShouldBe(1);
    }

    [Fact]
    public async Task A_required_member_the_constructor_sets_does_not_stop_the_type_from_being_a_target()
    {
        await using var host = Host(builder => builder.AddToolsFrom<SetsRequiredTools>());

        (await host.InvokeAsync("sets_required_tool")).ShouldBe("set by the constructor");
    }

    [Fact]
    public async Task A_permitted_call_builds_the_target_the_denied_call_below_never_does()
    {
        await using var host = Host(builder => builder.AddToolsFrom<GuardedTools>());

        (await host.InvokeAsync("guarded")).ShouldBe("ran");

        host.Log.TargetsCreated.ShouldBe(1);
    }

    [Fact]
    public async Task A_denied_call_is_answered_before_a_scope_is_opened_or_a_target_is_built()
    {
        // Authorization sits outside the scope wrapper: a call the caller may not make costs no target
        // and no connection. The constructor counts, so zero means the target was never built.
        await using var host = Host(
            builder => builder.AddToolsFrom<GuardedTools>(),
            static services => services.AddSingleton<IToolAuthorizationHandler>(new DenyingHandler("not for you")));

        var result = await host.InvokeAsync("guarded");

        result.ShouldBe("not for you");
        host.Log.TargetsCreated.ShouldBe(0);
    }

    [Fact]
    public async Task The_settings_of_the_attribute_reach_the_registration_of_an_instance_tool()
    {
        await using var host = Host(builder => builder.AddToolsFrom<GuardedTools>());

        var registration = host.Provider.GetServices<TraconToolRegistration>().Single(static r => string.Equals(r.Function.Name, "guarded", StringComparison.Ordinal));

        registration.RequiredPermission.ShouldBe("orders.read");
        registration.Effect.ShouldBe(ToolEffect.Write);
        registration.Timeout.ShouldBe(TimeSpan.FromSeconds(7));
    }

    [Theory]
    [InlineData(typeof(AbstractTools), "the type is abstract or an interface")]
    [InlineData(typeof(IInterfaceTools), "the type is abstract or an interface")]
    [InlineData(typeof(GenericTools<int>), "the type is generic, or nested in a generic type")]
    [InlineData(typeof(StructTools), "the type is a struct")]
    [InlineData(typeof(TwoConstructorTools), "2 public constructors, and exactly one is required")]
    [InlineData(typeof(NoPublicConstructorTools), "the type has no public constructor")]
    [InlineData(typeof(ByReferenceTools), "constructor parameter 'count' is passed by reference")]
    [InlineData(typeof(RequiredMemberTools), "the type has a required member that its constructor does not set")]
    [InlineData(typeof(RequiredFromBaseTools), "the type has a required member that its constructor does not set")]
    public void A_type_that_cannot_be_built_from_a_scope_is_refused_at_registration(Type type, string reason)
    {
#pragma warning disable CA2263 // The type is data of the theory: a type argument cannot carry it.
        var exception = Should.Throw<TraconException>(() => new ServiceCollection().AddTracon().AddToolsFrom(type));
#pragma warning restore CA2263

        exception.Message.ShouldContain(reason);
        exception.Message.ShouldContain("exactly one public constructor");
        exception.Message.ShouldContain("make the method `static`");
        exception.Message.ShouldContain("AddScopedTool(");
        exception.Message.ShouldNotContain("empty provider");
    }

    [Fact]
    public void A_static_method_on_a_type_the_rule_would_refuse_is_still_accepted()
    {
        // The rule is about the target of an INSTANCE method: a static method needs no target at all.
        Should.NotThrow(() => new ServiceCollection().AddTracon().AddToolsFrom<AbstractStaticTools>());
    }

    private static InstanceHost Host(Action<ITraconBuilder> configure, Action<IServiceCollection>? services = null)
        => new(configure, services);

    /// <summary>A container with Tracon's registry on top, kept alive for the test.</summary>
    private sealed class InstanceHost : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IToolRegistry _registry;

        public InstanceHost(Action<ITraconBuilder> configure, Action<IServiceCollection>? services)
        {
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton<ProbeLog>();
            collection.AddScoped<ScopedProbe>();
            services?.Invoke(collection);
            configure(collection.AddTracon());

            _provider = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            _registry = _provider.GetRequiredService<IToolRegistry>();
        }

        public ProbeLog Log => _provider.GetRequiredService<ProbeLog>();

        public IServiceProvider Provider => _provider;

        public async Task<string> InvokeAsync(string toolName, AIFunctionArguments? arguments = null)
        {
            _registry.TryGet(toolName, out var tool).ShouldBeTrue($"the registry holds no tool named '{toolName}'");

            var result = await ((AIFunction)tool!).InvokeAsync(
                arguments ?? new AIFunctionArguments(StringComparer.Ordinal),
                TestContext.Current.CancellationToken);

            return Unquote(result?.ToString() ?? string.Empty);
        }

        // The registry's chain hands the model canonical JSON: a string result is a JSON string literal.
        private static string Unquote(string text)
        {
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(text);

                return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.String
                    ? document.RootElement.GetString()!
                    : text;
            }
            catch (System.Text.Json.JsonException)
            {
                return text;
            }
        }

        public ValueTask DisposeAsync() => _provider.DisposeAsync();
    }

    private sealed class DenyingHandler(string reason) : IToolAuthorizationHandler
    {
        public ValueTask<ToolAuthorizationResult> AuthorizeAsync(
            ToolAuthorizationRequest request, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(ToolAuthorizationResult.Deny(reason));
    }

    private sealed class ProbeLog
    {
        private int _targetsCreated;
        private int _targetsDisposed;

        public ConcurrentQueue<ScopedProbe> Probes { get; } = new();

        public int TargetsCreated => Volatile.Read(ref _targetsCreated);

        public int TargetsDisposed => Volatile.Read(ref _targetsDisposed);

        public void TargetCreated() => Interlocked.Increment(ref _targetsCreated);

        public void TargetDisposed() => Interlocked.Increment(ref _targetsDisposed);
    }

    private sealed class ScopedProbe : IDisposable
    {
        public ScopedProbe(ProbeLog log) => log.Probes.Enqueue(this);

        public Guid Id { get; } = Guid.NewGuid();

        public bool Disposed { get; private set; }

        public void Dispose() => Disposed = true;
    }

    private sealed class RendezvousGate(int parties)
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrived) == parties)
            {
                _all.SetResult();
            }

            return _all.Task;
        }
    }

    private interface IOptionalThing;

    private interface IMissingThing;

    private sealed class ScopedTools(ScopedProbe probe)
    {
        [TraconTool("probe_state", "Reports the scoped probe this call saw.")]
        public string ProbeState() => $"{probe.Id}|{probe.Disposed}";
    }

    private sealed class RegisteredTools(ScopedProbe probe)
    {
        public string Origin { get; init; } = "built by the tool";

        [TraconTool("registered_origin", "Reports how this object was made.")]
        public string WhereFrom() => $"{Origin}|{probe.Id}";
    }

    private sealed class EchoTools
    {
        [TraconTool("echo", "Echoes its text.")]
        public Task<string> EchoAsync(string text, CancellationToken cancellationToken)
            => Task.FromResult(cancellationToken.CanBeCanceled ? text + "|token" : text);
    }

    private sealed class MixedTools(ScopedProbe probe)
    {
        [TraconTool("static_tool", "A static method beside an instance one.")]
        public static string StaticTool() => "static";

        [TraconTool("instance_tool", "An instance method beside a static one.")]
        public string InstanceTool() => probe.Disposed ? "disposed" : "instance";
    }

    private sealed class DisposableTools : IDisposable
    {
        private readonly ProbeLog _log;

        public DisposableTools(ProbeLog log)
        {
            _log = log;
            log.TargetCreated();
        }

        public void Dispose() => _log.TargetDisposed();

        [TraconTool("disposable_ping", "Answers pong.")]
        public string Ping() => "pong";
    }

    private sealed class AsyncDisposableTools : IAsyncDisposable
    {
        private readonly ProbeLog _log;

        public AsyncDisposableTools(ProbeLog log) => _log = log;

        public ValueTask DisposeAsync()
        {
            _log.TargetDisposed();
            return default;
        }

        [TraconTool("async_disposable_ping", "Answers pong, asynchronously.")]
        public async Task<string> PingAsync()
        {
            await Task.Yield();
            return "pong";
        }
    }

    private sealed class ThrowingTools : IDisposable
    {
        private readonly ProbeLog _log;

        public ThrowingTools(ProbeLog log) => _log = log;

        public void Dispose() => _log.TargetDisposed();

        [TraconTool("throwing", "Throws.")]
        public string Fail() => throw new InvalidOperationException("the tool failed");
    }

    private sealed class OptionalTools(IOptionalThing? thing = null, int retries = 3)
    {
        [TraconTool("optional_state", "Reports the optional parameters it received.")]
        public string State() => $"{(thing is null ? "none" : "thing")}|{retries}";
    }

    private sealed class MissingTools(IMissingThing missing)
    {
        [TraconTool("missing_dependency", "Needs a service nothing registers.")]
        public string Get() => missing.ToString() ?? string.Empty;
    }

    private sealed class RendezvousTools(ScopedProbe probe, RendezvousGate gate)
    {
        [TraconTool("rendezvous", "Waits for the other call, then reports its probe.")]
        public async Task<string> HoldAsync()
        {
            await gate.ArriveAsync();
            return $"{probe.Id}|{probe.Disposed}";
        }
    }

    private sealed class GuardedTools
    {
        public GuardedTools(ProbeLog log) => log.TargetCreated();

        [TraconTool("guarded", "Needs a permission.", RequiredPermission = "orders.read", Effect = ToolEffect.Write, TimeoutSeconds = 7)]
        public string Get() => "ran";
    }

    private sealed class ArgumentDisposableTools : IDisposable
    {
        private readonly ProbeLog _log;

        public ArgumentDisposableTools(ProbeLog log)
        {
            _log = log;
            log.TargetCreated();
        }

        public void Dispose() => _log.TargetDisposed();

        [TraconTool("needs_argument", "Needs an argument.")]
        public string Get(string text) => text;
    }

    private sealed class BothReleasesTools : IDisposable, IAsyncDisposable
    {
        private readonly ProbeLog _log;

        public BothReleasesTools(ProbeLog log)
        {
            _log = log;
            log.TargetCreated();
        }

        // A caller that awaits the target releases it asynchronously; the synchronous release must not run.
        public void Dispose() => throw new NotSupportedException("The synchronous release ran for a type that releases asynchronously.");

        public ValueTask DisposeAsync()
        {
            _log.TargetDisposed();
            return default;
        }

        [TraconTool("both_releases_ping", "Answers pong.")]
        public string Ping() => "pong";
    }

    private sealed class RequiredMemberTools
    {
        public required string Name { get; init; }

        [TraconTool("required_member_tool", "A required member the constructor does not set.")]
        public string Get() => Name;
    }

    private abstract class RequiredBase
    {
        public required string Name { get; init; }
    }

    private sealed class RequiredFromBaseTools : RequiredBase
    {
        [TraconTool("required_from_base_tool", "A required member of the base class.")]
        public string Get() => Name;
    }

    private sealed class SetsRequiredTools
    {
        [System.Diagnostics.CodeAnalysis.SetsRequiredMembers]
        public SetsRequiredTools() => Name = "set by the constructor";

        public required string Name { get; init; }

        [TraconTool("sets_required_tool", "A required member the constructor sets.")]
        public string Get() => Name;
    }

    private abstract class AbstractTools
    {
        [TraconTool("abstract_tool", "Abstract.")]
        public string Get() => "x";
    }

    private interface IInterfaceTools
    {
        [TraconTool("interface_tool", "Interface.")]
        string Get();
    }

    private sealed class GenericTools<T>
    {
        [TraconTool("generic_tool", "Generic.")]
        public string Get() => typeof(T).Name;
    }

    private struct StructTools
    {
        [TraconTool("struct_tool", "Struct.")]
        public readonly string Get() => "x";
    }

    private sealed class TwoConstructorTools
    {
        public TwoConstructorTools()
        {
        }

        public TwoConstructorTools(int count) => _ = count;

        [TraconTool("two_constructor_tool", "Two constructors.")]
        public string Get() => "x";
    }

    private sealed class NoPublicConstructorTools
    {
        private NoPublicConstructorTools()
        {
        }

        [TraconTool("no_public_constructor_tool", "No public constructor.")]
        public string Get() => "x";
    }

    private sealed class ByReferenceTools
    {
        public ByReferenceTools(ref int count) => _ = count;

        [TraconTool("by_reference_tool", "By reference.")]
        public string Get() => "x";
    }

    private abstract class AbstractStaticTools
    {
        [TraconTool("abstract_static_tool", "A static method on an abstract class.")]
        public static string Get() => "x";
    }
}
