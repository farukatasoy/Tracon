using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Tracon.Generators.UnitTests.InstanceProbes;

namespace Tracon.Generators.UnitTests;

/// <summary>
/// The generated instance tools, called: the tool classes below are compiled by the generator, emitted,
/// loaded and invoked through the registration <c>AddGeneratedTools()</c> writes into a real container.
/// </summary>
/// <remarks>
/// A tool's own scope is opened by the registration's scope wrapper, so every call here goes through
/// <c>registration.Function</c> exactly as the registry's chain does, never through the generated class directly.
/// </remarks>
public sealed class InstanceToolRuntimeTests(InstanceToolRuntimeTests.SubjectFixture fixture) : IClassFixture<InstanceToolRuntimeTests.SubjectFixture>
{
    private const string Subject = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Tracon;
        using Tracon.Generators.UnitTests.InstanceProbes;

        namespace Subject;

        internal sealed class ScopedTools(ScopedProbe probe)
        {
            [TraconTool("probe_state", "Reports the scoped probe this call saw.")]
            public string ProbeState() => probe.Id + "|" + probe.Disposed;
        }

        internal sealed class RegisteredTools(ScopedProbe probe)
        {
            public string Origin { get; set; } = "built by the generated code";

            [TraconTool("registered_origin", "Reports how this object was made.")]
            public string WhereFrom() => Origin + "|" + probe.Id;
        }

        internal sealed class EchoTools
        {
            [TraconTool("echo", "Echoes its text.")]
            public Task<string> EchoAsync([System.ComponentModel.Description("The text.")] string text, CancellationToken cancellationToken)
                => Task.FromResult(cancellationToken.CanBeCanceled ? text + "|token" : text);
        }

        internal sealed class DisposableTools : IDisposable
        {
            public DisposableTools(ProbeLog log)
            {
                Log = log;
                log.TargetCreated();
            }

            private ProbeLog Log { get; }

            public void Dispose() => Log.TargetDisposed();

            [TraconTool("disposable_ping", "Answers pong.")]
            public string Ping() => "pong";
        }

        internal sealed class AsyncDisposableTools : IAsyncDisposable
        {
            public AsyncDisposableTools(ProbeLog log)
            {
                Log = log;
                log.TargetCreated();
            }

            private ProbeLog Log { get; }

            public ValueTask DisposeAsync()
            {
                Log.TargetDisposed();
                return default;
            }

            [TraconTool("async_disposable_ping", "Answers pong, asynchronously.")]
            public async Task<string> PingAsync()
            {
                await Task.Yield();
                return "pong";
            }

            [TraconTool("async_disposable_sync_ping", "Answers pong, synchronously.")]
            public string SyncPing() => "pong";
        }

        internal sealed class ThrowingTools : IDisposable
        {
            public ThrowingTools(ProbeLog log) => Log = log;

            private ProbeLog Log { get; }

            public void Dispose() => Log.TargetDisposed();

            [TraconTool("throwing", "Throws.")]
            public string Fail() => throw new InvalidOperationException("the tool failed");
        }

        internal sealed class OptionalTools(ScopedProbe probe, IOptionalThing? thing = null, int retries = 3, TimeSpan? timeout = null, int? max = 5)
        {
            [TraconTool("optional_state", "Reports the optional parameters it received.")]
            public string State() => (thing is null ? "none" : "thing") + "|" + retries + "|" + (probe is null ? "-" : "probe")
                + "|" + (timeout is null ? "-" : timeout.Value.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture))
                + "|" + (max is null ? "-" : max.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        internal sealed class StrictTools(ScopedProbe probe)
        {
            [TraconTool("strict_echo", "Echoes its text with the probe of its call.")]
            public string Echo([System.ComponentModel.Description("The text.")] string text) => text + "|" + probe.Id;
        }

        internal sealed class BothReleasesTools : IDisposable, IAsyncDisposable
        {
            public BothReleasesTools(ProbeLog log)
            {
                Log = log;
                log.TargetCreated();
            }

            private ProbeLog Log { get; }

            // A caller that awaits the target releases it asynchronously; the synchronous release must not run.
            public void Dispose() => throw new NotSupportedException("The synchronous release ran for a type that releases asynchronously.");

            public ValueTask DisposeAsync()
            {
                Log.TargetDisposed();
                return default;
            }

            [TraconTool("both_releases_ping", "Answers pong.")]
            public string Ping() => "pong";
        }

        internal sealed class MissingTools(IMissingThing missing)
        {
            [TraconTool("missing_dependency", "Needs a service nothing registers.")]
            public string Get() => missing.ToString() ?? string.Empty;
        }

        internal sealed class RendezvousTools(ScopedProbe probe, RendezvousGate gate)
        {
            [TraconTool("rendezvous", "Waits for the other call, then reports its probe.")]
            public async Task<string> HoldAsync()
            {
                await gate.ArriveAsync();
                return probe.Id + "|" + probe.Disposed;
            }
        }
        """;

    private EmittedTools _tools => fixture.Tools;

    [Fact]
    public async Task Each_call_builds_its_target_from_its_own_scope_and_closes_the_scope_afterwards()
    {
        await using var provider = _tools.BuildProvider();
        var log = provider.GetRequiredService<ProbeLog>();

        var first = await InvokeAsync(provider, "probe_state");
        var second = await InvokeAsync(provider, "probe_state");

        log.Probes.Count.ShouldBe(2, "one scoped probe per call");

        var seen = log.Probes.ToArray();
        seen[0].Id.ShouldNotBe(seen[1].Id);

        // The target saw a probe that was still alive while it ran, and the scope closed it when the call ended.
        first.ShouldBe($"{seen[0].Id}|False");
        second.ShouldBe($"{seen[1].Id}|False");
        seen.ShouldAllBe(static probe => probe.Disposed);
    }

    [Fact]
    public async Task A_target_the_container_holds_is_resolved_from_the_call_scope_instead_of_built()
    {
        await using var provider = _tools.BuildProvider(services =>
        {
            var type = _tools.Type("Subject.RegisteredTools");

            // A factory registration: the property proves the registered object was the one called.
            services.AddScoped(type, serviceProvider =>
            {
                var instance = ActivatorUtilities.CreateInstance(serviceProvider, type);
                type.GetProperty("Origin")!.SetValue(instance, "resolved from the container");
                return instance;
            });
        });
        var log = provider.GetRequiredService<ProbeLog>();

        var result = await InvokeAsync(provider, "registered_origin");

        log.Probes.Count.ShouldBe(1);
        result.ShouldBe($"resolved from the container|{log.Probes.Single().Id}");
    }

    [Fact]
    public async Task The_arguments_are_bound_and_the_cancellation_token_reaches_the_target()
    {
        await using var provider = _tools.BuildProvider();

        var result = await InvokeAsync(provider, "echo", new AIFunctionArguments(StringComparer.Ordinal) { ["text"] = "hello" });

        result.ShouldBe("hello|token");
    }

    [Fact]
    public async Task A_missing_required_argument_fails_before_a_target_is_built()
    {
        // StrictTools asks for a scoped probe in its constructor: building the target would leave a probe in the log.
        await using var provider = _tools.BuildProvider();
        var log = provider.GetRequiredService<ProbeLog>();

        await Should.ThrowAsync<Exception>(async () => await InvokeAsync(provider, "strict_echo"));

        log.Probes.ShouldBeEmpty("no scoped dependency was resolved for a call whose arguments did not bind");

        // The same tool with its argument builds exactly one target, so the empty log above can fail.
        await InvokeAsync(provider, "strict_echo", new AIFunctionArguments(StringComparer.Ordinal) { ["text"] = "hello" });

        log.Probes.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_target_the_generated_code_built_is_disposed_once_the_call_ends()
    {
        await using var provider = _tools.BuildProvider();
        var log = provider.GetRequiredService<ProbeLog>();

        (await InvokeAsync(provider, "disposable_ping")).ShouldBe("pong");

        log.TargetsCreated.ShouldBe(1);
        log.TargetsDisposed.ShouldBe(1);
    }

    [Fact]
    public async Task A_target_the_generated_code_built_is_disposed_when_the_tool_throws()
    {
        await using var provider = _tools.BuildProvider();
        var log = provider.GetRequiredService<ProbeLog>();

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () => await InvokeAsync(provider, "throwing"));

        exception.Message.ShouldBe("the tool failed");
        log.TargetsDisposed.ShouldBe(1);
    }

    [Fact]
    public async Task A_target_the_container_holds_is_disposed_by_its_scope_and_never_a_second_time_by_the_tool()
    {
        await using var provider = _tools.BuildProvider(services =>
        {
            // The container holds the target and owns it: the scope disposes it when the call ends.
            services.AddScoped(_tools.Type("Subject.DisposableTools"));
        });
        var log = provider.GetRequiredService<ProbeLog>();

        (await InvokeAsync(provider, "disposable_ping")).ShouldBe("pong");

        log.TargetsCreated.ShouldBe(1);
        log.TargetsDisposed.ShouldBe(1, "disposed by the scope once, not again by the generated code");
    }

    [Theory]
    [InlineData("async_disposable_ping")]
    [InlineData("async_disposable_sync_ping")]
    public async Task An_async_disposable_target_the_generated_code_built_is_disposed_asynchronously(string toolName)
    {
        await using var provider = _tools.BuildProvider();
        var log = provider.GetRequiredService<ProbeLog>();

        (await InvokeAsync(provider, toolName)).ShouldBe("pong");

        log.TargetsCreated.ShouldBe(1);
        log.TargetsDisposed.ShouldBe(1);
    }

    [Fact]
    public async Task An_optional_constructor_parameter_the_container_lacks_takes_its_default()
    {
        await using var provider = _tools.BuildProvider();

        (await InvokeAsync(provider, "optional_state")).ShouldBe("none|3|probe|-|5");
    }

    [Fact]
    public async Task An_optional_constructor_parameter_the_container_holds_is_supplied()
    {
        await using var provider = _tools.BuildProvider(static services => services.AddSingleton<IOptionalThing, OptionalThing>());

        (await InvokeAsync(provider, "optional_state")).ShouldBe("thing|3|probe|-|5");
    }

    [Fact]
    public async Task An_optional_nullable_value_type_parameter_the_container_holds_is_supplied()
    {
        // int? and TimeSpan? are asked of the container as the nullable type itself, and an instance of the
        // underlying value type is what a container holds for it.
        await using var provider = _tools.BuildProvider(static services =>
        {
            services.AddSingleton(typeof(int?), 9);
            services.AddSingleton(typeof(TimeSpan?), TimeSpan.FromSeconds(2));
        });

        (await InvokeAsync(provider, "optional_state")).ShouldBe("none|3|probe|2|9");
    }

    [Fact]
    public async Task A_target_that_releases_both_ways_is_released_asynchronously()
    {
        await using var provider = _tools.BuildProvider();
        var log = provider.GetRequiredService<ProbeLog>();

        (await InvokeAsync(provider, "both_releases_ping")).ShouldBe("pong");

        log.TargetsCreated.ShouldBe(1);
        log.TargetsDisposed.ShouldBe(1);
    }

    [Fact]
    public async Task A_required_constructor_parameter_the_container_lacks_fails_the_call_with_the_missing_type()
    {
        await using var provider = _tools.BuildProvider();

        var exception = await Should.ThrowAsync<InvalidOperationException>(async () => await InvokeAsync(provider, "missing_dependency"));

        exception.Message.ShouldContain(nameof(IMissingThing));
    }

    [Fact]
    public async Task Two_overlapping_calls_never_share_a_scope_or_a_target()
    {
        // Neither call can finish before the other has built its own target and arrived at the gate,
        // so the two scopes are open at the same moment without any delay to make them so.
        await using var provider = _tools.BuildProvider(static services => services.AddSingleton(new RendezvousGate(2)));
        var log = provider.GetRequiredService<ProbeLog>();

        var results = await Task.WhenAll(
                InvokeAsync(provider, "rendezvous"),
                InvokeAsync(provider, "rendezvous"))
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        var seen = log.Probes.ToArray();
        seen.Length.ShouldBe(2);
        seen[0].Id.ShouldNotBe(seen[1].Id);
        results.Order(StringComparer.Ordinal).ShouldBe(
            seen.Select(static probe => $"{probe.Id}|False").Order(StringComparer.Ordinal));
        seen.ShouldAllBe(static probe => probe.Disposed);
    }

    [Fact]
    public async Task A_generated_tool_called_without_the_scope_wrapper_says_it_has_no_scope()
    {
        // A tool called without that wrapper has no scope to resolve its target from: it must say so,
        // not fall back to some other container.
        var generated = _tools.Assembly.GetTypes()
            .Single(static type => string.Equals(type.Namespace, "Tracon.Generated", StringComparison.Ordinal) && type.Name.StartsWith("ProbeState_", StringComparison.Ordinal));

        var bare = (AIFunction)Activator.CreateInstance(generated)!;
        var exception = await Should.ThrowAsync<InvalidOperationException>(async () => await bare.InvokeAsync(new AIFunctionArguments(StringComparer.Ordinal), TestContext.Current.CancellationToken));

        exception.Message.ShouldContain("probe_state");
        exception.Message.ShouldContain("service scope");
    }

    private static TraconToolRegistration FindRegistration(IServiceProvider provider, string toolName)
        => provider.GetServices<TraconToolRegistration>().Single(registration => string.Equals(registration.Function.Name, toolName, StringComparison.Ordinal));

    private static async Task<string> InvokeAsync(IServiceProvider provider, string toolName, AIFunctionArguments? arguments = null)
    {
        var function = (AIFunction)FindRegistration(provider, toolName).Function;
        var result = await function.InvokeAsync(arguments ?? new AIFunctionArguments(StringComparer.Ordinal), TestContext.Current.CancellationToken);

        return result?.ToString() ?? string.Empty;
    }

    /// <summary>Compiles the subject once for the whole class: the emit is the slow part, not the calls.</summary>
    public sealed class SubjectFixture : IDisposable
    {
        /// <summary>The loaded subject assembly.</summary>
        public EmittedTools Tools { get; } = EmittedTools.Compile(Subject);

        /// <inheritdoc />
        public void Dispose() => Tools.Dispose();
    }
}
