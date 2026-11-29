using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.DependencyInjection;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// Lets a test hold a call of an already registered service at a chosen moment, after the real call has answered, so two
/// callers meet at an exact point instead of by luck.
/// </summary>
/// <remarks>
/// <para>
/// A race test that starts two tasks and hopes they overlap proves nothing the day they do not. A gate holds a call after
/// the real store has answered it, so the answer is already stale when the caller sees it: the same state two callers see
/// when they read together. The test decides who is released and when.
/// </para>
/// <para>
/// Only members that return a <see cref="ValueTask"/>, a <see cref="Task"/> or their generic forms; every other member, and every
/// call the filter does not accept, goes straight to the real service.
/// </para>
/// </remarks>
internal static class CallGate
{
    /// <summary>
    /// Replaces the last registration of <typeparamref name="TService"/> with one that runs <paramref name="after"/> once
    /// the real <paramref name="memberName"/> has answered, and returns the answer when <paramref name="after"/> completes.
    /// </summary>
    /// <typeparam name="TService">The service.</typeparam>
    /// <param name="services">The service collection, after Tracon's own registrations.</param>
    /// <param name="memberName">The member to hold.</param>
    /// <param name="after">Runs with the call's arguments; the call returns when it completes.</param>
    /// <param name="when">Narrows the calls held; every other call is not.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection HoldAfter<TService>(
        this IServiceCollection services,
        string memberName,
        Func<object?[], Task> after,
        Func<object?[], bool>? when = null)
        where TService : class
    {
        var descriptor = services.Last(candidate => candidate.ServiceType == typeof(TService));

        services.Add(ServiceDescriptor.Describe(
            typeof(TService),
            provider => GatedCallProxy<TService>.Wrap(FaultInjection.Resolve<TService>(provider, descriptor), memberName, after, when),
            descriptor.Lifetime));

        return services;
    }

    /// <summary>
    /// A gate for exactly <paramref name="parties"/> callers: each waits at it until the last one has arrived, and then all
    /// are released together.
    /// </summary>
    /// <param name="parties">How many callers must arrive.</param>
    /// <returns>The gate; call <see cref="Meeting.ArriveAsync"/> where the callers must meet.</returns>
    public static Meeting MeetingOf(int parties) => new(parties);

    /// <summary>The point where a fixed number of callers wait for one another.</summary>
    internal sealed class Meeting(int parties)
    {
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        /// <summary>Gets how many callers have arrived.</summary>
        public int Arrived => Volatile.Read(ref _arrived);

        /// <summary>Arrives and waits until every party has.</summary>
        /// <returns>A task that completes when the last party arrives; callers past that count pass at once.</returns>
        public Task ArriveAsync()
        {
            if (Interlocked.Increment(ref _arrived) >= parties)
            {
                _released.TrySetResult();
            }

            return _released.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }
}

/// <summary>The forwarding proxy behind <see cref="CallGate.HoldAfter{TService}"/>.</summary>
/// <typeparam name="TService">The proxied interface.</typeparam>
#pragma warning disable CA1852 // DispatchProxy derives a runtime type from this class; it cannot be sealed.
internal class GatedCallProxy<TService> : DispatchProxy
#pragma warning restore CA1852
    where TService : class
{
    private TService _inner = null!;
    private string _memberName = null!;
    private Func<object?[], Task> _after = null!;
    private Func<object?[], bool>? _when;

    public static TService Wrap(TService inner, string memberName, Func<object?[], Task> after, Func<object?[], bool>? when)
    {
        var proxy = Create<TService, GatedCallProxy<TService>>();
        var self = (GatedCallProxy<TService>)(object)proxy;

        self._inner = inner;
        self._memberName = memberName;
        self._after = after;
        self._when = when;

        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);

        object? result;

        try
        {
            result = targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is { } inner)
        {
            ExceptionDispatchInfo.Capture(inner).Throw();
            throw;
        }

        if (!string.Equals(targetMethod.Name, _memberName, StringComparison.Ordinal) || (_when is not null && !_when(args ?? [])))
        {
            return result;
        }

        var returnType = targetMethod.ReturnType;
        var arguments = args ?? [];

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
        {
            return typeof(GatedCallProxy<TService>)
                .GetMethod(nameof(HoldValueTask), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(returnType.GetGenericArguments()[0])
                .Invoke(null, [result, _after, arguments]);
        }

        if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
        {
            return typeof(GatedCallProxy<TService>)
                .GetMethod(nameof(HoldTask), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(returnType.GetGenericArguments()[0])
                .Invoke(null, [result, _after, arguments]);
        }

        if (returnType == typeof(ValueTask))
        {
#pragma warning disable CA2012 // The ValueTask came out of a reflection call as a box and is awaited exactly once, by the helper.
            return HoldPlainValueTask((ValueTask)result!, _after, arguments);
#pragma warning restore CA2012
        }

        if (returnType == typeof(Task))
        {
            return HoldPlainTask((Task)result!, _after, arguments);
        }

        throw new NotSupportedException($"'{_memberName}' does not return a task; a gate cannot hold it.");
    }

    private static async ValueTask HoldPlainValueTask(ValueTask inner, Func<object?[], Task> after, object?[] arguments)
    {
        await inner.ConfigureAwait(false);
        await after(arguments).ConfigureAwait(false);
    }

    private static async Task HoldPlainTask(Task inner, Func<object?[], Task> after, object?[] arguments)
    {
        await inner.ConfigureAwait(false);
        await after(arguments).ConfigureAwait(false);
    }

    private static async ValueTask<TResult> HoldValueTask<TResult>(ValueTask<TResult> inner, Func<object?[], Task> after, object?[] arguments)
    {
        var result = await inner.ConfigureAwait(false);

        await after(arguments).ConfigureAwait(false);

        return result;
    }

    private static async Task<TResult> HoldTask<TResult>(Task<TResult> inner, Func<object?[], Task> after, object?[] arguments)
    {
        var result = await inner.ConfigureAwait(false);

        await after(arguments).ConfigureAwait(false);

        return result;
    }
}
