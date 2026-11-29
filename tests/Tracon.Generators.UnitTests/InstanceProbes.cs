using System.Collections.Concurrent;

namespace Tracon.Generators.UnitTests.InstanceProbes;

/// <summary>
/// A singleton the tool classes compiled in the instance-tool tests report to. The classes are
/// emitted into a throwaway assembly, so what they did can only be read from a type both sides
/// can name - this one, which the emitted source references.
/// </summary>
public sealed class ProbeLog
{
    private int _targetsCreated;
    private int _targetsDisposed;

    /// <summary>Every scoped probe the container created, in creation order.</summary>
    public ConcurrentQueue<ScopedProbe> Probes { get; } = new();

    /// <summary>How many tool objects were constructed.</summary>
    public int TargetsCreated => Volatile.Read(ref _targetsCreated);

    /// <summary>How many tool objects were disposed.</summary>
    public int TargetsDisposed => Volatile.Read(ref _targetsDisposed);

    /// <summary>Records that a tool object was constructed.</summary>
    public void TargetCreated() => Interlocked.Increment(ref _targetsCreated);

    /// <summary>Records that a tool object was disposed.</summary>
    public void TargetDisposed() => Interlocked.Increment(ref _targetsDisposed);
}

/// <summary>A scoped dependency whose identity and disposal can be read from outside its scope.</summary>
public sealed class ScopedProbe : IDisposable
{
    /// <summary>Creates a probe and records it.</summary>
    /// <param name="log">The log the probe is recorded in.</param>
    public ScopedProbe(ProbeLog log) => log.Probes.Enqueue(this);

    /// <summary>The identity of this probe.</summary>
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>Whether the scope that created the probe has been disposed.</summary>
    public bool Disposed { get; private set; }

    /// <inheritdoc />
    public void Dispose() => Disposed = true;
}

/// <summary>A service a tool's constructor may ask for but the container need not hold.</summary>
public interface IOptionalThing;

/// <summary>The registered implementation of <see cref="IOptionalThing"/>.</summary>
public sealed class OptionalThing : IOptionalThing;

/// <summary>A service no container in these tests holds.</summary>
public interface IMissingThing;

/// <summary>
/// Holds every caller until the expected number of them have arrived: the calls overlap
/// because they cannot finish without each other, not because a delay made them.
/// </summary>
/// <param name="parties">How many calls must arrive before any of them continues.</param>
public sealed class RendezvousGate(int parties)
{
    private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrived;

    /// <summary>Arrives, and completes when every party has.</summary>
    /// <returns>A task that completes when the last party arrives.</returns>
    public Task ArriveAsync()
    {
        if (Interlocked.Increment(ref _arrived) == parties)
        {
            _all.SetResult();
        }

        return _all.Task;
    }
}
