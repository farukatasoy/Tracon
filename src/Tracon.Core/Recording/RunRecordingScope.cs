using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Tracon;

/// <summary>The recording state of a single run.</summary>
internal sealed record RunRecordingScope(
    RunEventWriter Writer,
    Activity? Activity,
    ToolInvocationTracker Tools,
    string AgentName,
    string TenantId,
    long StartedAt,
    AgentRunBudget? Budget,
    SideChannelUsageAccumulator? ExtraUsage,
    bool OwnsTrace,
    int? AgentVersion,
    Guid RunId,
    Guid RootRunId,
    int Depth,
    string? SessionId,
    RunKind Kind,
    FallbackModelAttribution? FallbackAttribution,
    string? UserId,
    NonTokenCostAccumulator? NonTokenCost,
    HostedCallLedger? HostedCalls = null,
    ToolCallLedger? ToolCalls = null,
    ObservedUsageAccumulator? ObservedUsage = null)
{
    private int _quotaWritten;

    /// <summary>Equality is by identity, so the mutable <see cref="QuotaWritten"/> state never participates in value equality.</summary>
    public bool Equals(RunRecordingScope? other) => ReferenceEquals(this, other);

    /// <inheritdoc />
    public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);

    /// <summary>Gets whether this run's entry has reached the quota counter (or was given up on after a store failure).</summary>
    /// <remarks>
    /// A run whose completion is cancelled after the entry was written completes again as cancelled, and that second
    /// completion must not write the entry a second time. Set only once the write returned: a write the caller's
    /// cancellation stopped before the store took it comes out as an exception and leaves this unset, so the cancelled
    /// completion still writes the entry.
    /// </remarks>
    internal bool QuotaWritten => Volatile.Read(ref _quotaWritten) == 1;

    /// <summary>Records that this run's entry has reached the quota counter.</summary>
    internal void MarkQuotaWritten() => Volatile.Write(ref _quotaWritten, 1);
}
