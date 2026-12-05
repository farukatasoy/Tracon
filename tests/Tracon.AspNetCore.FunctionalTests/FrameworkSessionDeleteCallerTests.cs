using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Microsoft.Agents.AI;

namespace Tracon.AspNetCore.FunctionalTests;

// MAAI001: the session store types are marked "evaluation purposes only"; this file reads the framework's calls to them.
#pragma warning disable MAAI001

/// <summary>
/// No Microsoft Agent Framework assembly deletes a session through the session store, except to pass the call on.
/// </summary>
/// <remarks>
/// <para>
/// Tracon's bridge deletes what the session endpoint deletes, but asks none of the endpoint's gates (run authorization,
/// session ownership): the framework calls the member from nowhere, and host code that holds the store is trusted. The day
/// a framework update starts calling it on a path a caller drives (an A2A or OpenAI endpoint), that call would delete a
/// session no gate allowed. This test turns red that day, so the gates move before the update ships.
/// </para>
/// <para>
/// It reads the IL of every method of every framework assembly in this project's output. A store that only passes the
/// call on (a delegating or partitioning store's own <c>DeleteSessionAsync</c>) is not a caller; the compiler moves an
/// <c>async</c> or lambda body into a generated type, so the call is traced back to the member that wrote it. Tracon's own
/// assemblies are not read: their callers are Tracon's code and are reviewed with it.
/// </para>
/// </remarks>
public sealed class FrameworkSessionDeleteCallerTests
{
    // Every framework assembly this project's graph brings. A missing one would leave the test green without reading it.
    private static readonly string[] FrameworkAssemblies =
    [
        "Microsoft.Agents.AI",
        "Microsoft.Agents.AI.Abstractions",
        "Microsoft.Agents.AI.Harness",
        "Microsoft.Agents.AI.Hosting",
        "Microsoft.Agents.AI.Hosting.A2A",
        "Microsoft.Agents.AI.Hosting.AspNetCore",
        "Microsoft.Agents.AI.Hosting.OpenAI",
        "Microsoft.Agents.AI.OpenAI",
        "Microsoft.Agents.AI.Workflows",
    ];

    [Fact]
    public void No_framework_assembly_deletes_a_session_except_to_pass_the_call_on()
    {
        var directory = AppContext.BaseDirectory;

        SessionDeleteCallScanner.MissingAssemblies(directory, FrameworkAssemblies).ShouldBeEmpty(
            "A framework assembly this test reads is no longer in the output; a renamed or split package must be added here.");

        var assemblies = Directory.EnumerateFiles(directory, "Microsoft.Agents.AI*.dll")
            .Select(static path => AssemblyLoadContext.Default.LoadFromAssemblyName(AssemblyName.GetAssemblyName(path)))
            .ToList();

        var scan = SessionDeleteCallScanner.Scan(assemblies, static _ => true);

        scan.Unread.ShouldBeEmpty("A method body or call the scan could not read would hide a caller.");
        scan.Callers.Where(static caller => !caller.PassesOn).Select(static caller => caller.ToString()).ShouldBeEmpty(
            "The framework now deletes sessions through the session store. Tracon's bridge asks no gate on that path: move " +
            "the run authorization and session ownership checks into the store before taking this framework version.");

        // The scan must see something, or it proves nothing: the framework's delegating store passes the call on.
        scan.Callers.ShouldContain(static caller => caller.PassesOn
            && caller.Owner == typeof(DelegatingAgentSessionStore).FullName);
    }

    [Fact]
    public void The_scan_sees_a_caller_and_traces_a_store_that_passes_the_call_on_to_its_own_member()
    {
        var fixtures = new HashSet<Type> { typeof(SessionReaper), typeof(AsyncForwardingStore), typeof(LambdaForwardingStore) };

        var scan = SessionDeleteCallScanner.Scan([typeof(FrameworkSessionDeleteCallerTests).Assembly], fixtures.Contains);

        scan.Unread.ShouldBeEmpty();
        scan.Callers
            .Select(static caller => (Owner: caller.Owner[(caller.Owner.LastIndexOf('+') + 1)..], caller.Member, caller.PassesOn))
            .Distinct()
            .Order()
            .ShouldBe(
                [
                    (nameof(AsyncForwardingStore), nameof(AgentSessionStore.DeleteSessionAsync), true),
                    (nameof(LambdaForwardingStore), nameof(AgentSessionStore.DeleteSessionAsync), true),
                    (nameof(SessionReaper), nameof(SessionReaper.ReapAsync), false),
                    (nameof(SessionReaper), nameof(SessionReaper.ReapLater), false),
                ]);
    }

    [Fact]
    public void A_framework_assembly_missing_from_the_output_is_reported()
        => SessionDeleteCallScanner.MissingAssemblies(AppContext.BaseDirectory, ["Microsoft.Agents.AI", "Microsoft.Agents.AI.NotShipped"])
            .ShouldBe(["Microsoft.Agents.AI.NotShipped"]);

    /// <summary>A caller that deletes a session and is not a store: the scan must report it.</summary>
    private static class SessionReaper
    {
        public static async ValueTask ReapAsync(AgentSessionStore store, AIAgent agent)
            => await store.DeleteSessionAsync(agent, new AgentSessionStoreKey("reaped")).ConfigureAwait(false);

        public static Func<ValueTask> ReapLater(AgentSessionStore store, AIAgent agent)
            => () => store.DeleteSessionAsync(agent, new AgentSessionStoreKey("reaped"));
    }

    /// <summary>A store whose <c>async</c> delete passes the call on: the compiler moves the call into a state machine.</summary>
    private sealed class AsyncForwardingStore(AgentSessionStore inner) : PassThroughStore(inner)
    {
        public override async ValueTask DeleteSessionAsync(AIAgent agent, AgentSessionStoreKey key, CancellationToken cancellationToken = default)
            => await Inner.DeleteSessionAsync(agent, key, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A store whose delete passes the call on from a lambda: the compiler moves the call into a closure class.</summary>
    private sealed class LambdaForwardingStore(AgentSessionStore inner) : PassThroughStore(inner)
    {
        public override ValueTask DeleteSessionAsync(AIAgent agent, AgentSessionStoreKey key, CancellationToken cancellationToken = default)
        {
            Func<ValueTask> forward = () => Inner.DeleteSessionAsync(agent, key, cancellationToken);

            return forward();
        }
    }

    private abstract class PassThroughStore(AgentSessionStore inner) : AgentSessionStore
    {
        protected AgentSessionStore Inner { get; } = inner;

        public override ValueTask<AgentSession?> GetSessionAsync(AIAgent agent, AgentSessionStoreKey key, CancellationToken cancellationToken = default)
            => Inner.GetSessionAsync(agent, key, cancellationToken);

        public override ValueTask SaveSessionAsync(AIAgent agent, AgentSessionStoreKey key, AgentSession session, CancellationToken cancellationToken = default)
            => Inner.SaveSessionAsync(agent, key, session, cancellationToken);
    }
}

/// <summary>Reads the calls to <see cref="AgentSessionStore.DeleteSessionAsync"/> out of compiled IL.</summary>
internal static class SessionDeleteCallScanner
{
    private const string DeleteMember = nameof(AgentSessionStore.DeleteSessionAsync);

    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(static field => field.FieldType == typeof(OpCode))
        .Select(static field => (OpCode)field.GetValue(null)!)
        .ToDictionary(static opCode => opCode.Value);

    /// <summary>The names in <paramref name="expected"/> that have no assembly file in <paramref name="directory"/>.</summary>
    public static IReadOnlyList<string> MissingAssemblies(string directory, IEnumerable<string> expected)
        => expected.Where(name => !File.Exists(Path.Combine(directory, name + ".dll"))).ToList();

    /// <summary>Every method of <paramref name="assemblies"/> whose body calls the delete member of a session store.</summary>
    /// <param name="assemblies">The assemblies to read.</param>
    /// <param name="include">Which types to read; a nested type is read with any type that holds it.</param>
    public static SessionDeleteScan Scan(IEnumerable<Assembly> assemblies, Func<Type, bool> include)
    {
        var callers = new List<SessionDeleteCaller>();
        var unread = new List<string>();

        foreach (var assembly in assemblies)
        {
            Type[] types;

            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException exception)
            {
                unread.Add($"{assembly.GetName().Name}: {exception.LoaderExceptions.Length} type(s) could not be loaded");
                types = exception.Types.OfType<Type>().ToArray();
            }

            foreach (var type in types.Where(type => DeclaringChain(type).Any(include)))
            {
                foreach (var method in type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared)))
                {
                    if (CallsDelete(method, unread))
                    {
                        var (owner, member) = Origin(method);

                        callers.Add(new SessionDeleteCaller(
                            owner.FullName ?? owner.Name,
                            member,
                            string.Equals(member, DeleteMember, StringComparison.Ordinal) && IsSessionStore(owner)));
                    }
                }
            }
        }

        return new SessionDeleteScan(callers, unread);
    }

    private static bool CallsDelete(MethodBase method, List<string> unread)
    {
        byte[]? il;

        try
        {
            il = method.GetMethodBody()?.GetILAsByteArray();
        }
        catch (Exception exception) when (exception is TypeLoadException or FileNotFoundException or BadImageFormatException)
        {
            unread.Add($"{method.DeclaringType}.{method.Name}: {exception.GetType().Name}");

            return false;
        }

        if (il is null)
        {
            return false;
        }

        var calls = false;

        for (var position = 0; position < il.Length;)
        {
            var code = il[position] == 0xFE ? (short)(0xFE00 | il[position + 1]) : il[position];
            position += il[position] == 0xFE ? 2 : 1;
            var opCode = OpCodesByValue[code];

            if (opCode.OperandType == OperandType.InlineMethod)
            {
                var token = BitConverter.ToInt32(il, position);

                try
                {
                    var called = method.Module.ResolveMethod(
                        token,
                        method.DeclaringType?.IsGenericType == true ? method.DeclaringType.GetGenericArguments() : null,
                        method.IsGenericMethod ? method.GetGenericArguments() : null);

                    calls |= called is not null
                        && string.Equals(called.Name, DeleteMember, StringComparison.Ordinal)
                        && called.DeclaringType is { } owner
                        && IsSessionStore(owner);
                }
                catch (Exception exception) when (exception is ArgumentException or TypeLoadException or FileNotFoundException or MissingMethodException)
                {
                    unread.Add($"{method.DeclaringType}.{method.Name} token 0x{token:X8}: {exception.GetType().Name}");
                }
            }

            position += opCode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + (4 * BitConverter.ToInt32(il, position)),
                _ => 4,
            };
        }

        return calls;
    }

    private static bool IsSessionStore(Type type)
        => typeof(AgentSessionStore).IsAssignableFrom(type.IsGenericType ? type.GetGenericTypeDefinition() : type);

    private static IEnumerable<Type> DeclaringChain(Type type)
    {
        for (Type? current = type; current is not null; current = current.DeclaringType)
        {
            yield return current;
        }
    }

    /// <summary>
    /// The type and member that wrote a method: a state machine (<c>&lt;M&gt;d__5</c>), a closure class (<c>&lt;&gt;c</c>,
    /// <c>&lt;&gt;c__DisplayClass5_0</c>), a lambda (<c>&lt;M&gt;b__5_0</c>) and a local function (<c>&lt;M&gt;g__Local|5_0</c>)
    /// carry the name of the member they came from.
    /// </summary>
    private static (Type Owner, string Member) Origin(MethodBase method)
    {
        var type = method.DeclaringType!;
        var member = GeneratedFrom(method.Name);

        while (type.Name.StartsWith('<') && type.DeclaringType is { } outer)
        {
            member ??= GeneratedFrom(type.Name);
            type = outer;
        }

        return (type, member ?? method.Name);
    }

    private static string? GeneratedFrom(string name)
    {
        var end = name.IndexOf('>', StringComparison.Ordinal);

        return name.StartsWith('<') && end > 1 ? name[1..end] : null;
    }
}

/// <summary>A member that calls the delete member of a session store.</summary>
/// <param name="Owner">The full name of the type that wrote the call.</param>
/// <param name="Member">The member that wrote the call.</param>
/// <param name="PassesOn">Whether the member is a session store's own delete, which only passes the call on.</param>
internal sealed record SessionDeleteCaller(string Owner, string Member, bool PassesOn)
{
    /// <inheritdoc />
    public override string ToString() => $"{Owner}.{Member}";
}

/// <summary>What a scan found, and what it could not read.</summary>
/// <param name="Callers">Every caller.</param>
/// <param name="Unread">The method bodies and calls the scan could not read.</param>
internal sealed record SessionDeleteScan(IReadOnlyList<SessionDeleteCaller> Callers, IReadOnlyList<string> Unread);
#pragma warning restore MAAI001
