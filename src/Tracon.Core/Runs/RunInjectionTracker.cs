using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>
/// Marker service exposed by a compiled agent when its definition enables message injection.
/// </summary>
internal sealed class MessageInjectionMarker
{
    /// <summary>The shared marker instance.</summary>
    public static MessageInjectionMarker Enabled { get; } = new();
}

/// <summary>
/// Tracks injected messages delivered within a single run execution so they survive fallback
/// link restarts and run continuations without being emitted as duplicate events.
/// </summary>
internal sealed class RunInjectionTracker
{
    /// <summary>Prefix placed on <see cref="ChatMessage.MessageId"/> and <see cref="ChatResponseUpdate.MessageId"/>.</summary>
    public const string MessageIdPrefix = "tracon.injection/";

    private readonly Lock _gate = new();
    private readonly List<RunInjection> _delivered = [];
    private readonly HashSet<Guid> _deliveredIds = [];
    private Guid[] _runIds;
    private Guid[] _sourceRunIds;
    private volatile bool _ancestorsLoaded;

    /// <summary>Creates a tracker for <paramref name="runId"/> and an optional continued run identifier.</summary>
    public RunInjectionTracker(Guid runId, Guid? continuedFromRunId = null)
    {
        RunId = runId;
        InitialContinuedFromRunId = continuedFromRunId is { } source && source != Guid.Empty && source != runId
            ? source
            : null;

        if (InitialContinuedFromRunId is { } firstSource)
        {
            _sourceRunIds = [firstSource];
            _runIds = [runId, firstSource];
        }
        else
        {
            _sourceRunIds = [];
            _runIds = [runId];
            _ancestorsLoaded = true;
        }
    }

    /// <summary>Gets the identifier of the current run.</summary>
    public Guid RunId { get; }

    /// <summary>Gets the immediate run this run continued from, if any.</summary>
    public Guid? InitialContinuedFromRunId { get; }

    /// <summary>Gets the run identifiers to claim pending injections from (current run plus ancestors).</summary>
    public IReadOnlyList<Guid> RunIds
    {
        get
        {
            lock (_gate)
            {
                return _runIds;
            }
        }
    }

    /// <summary>Gets the ancestor run identifiers whose already-delivered injections must be loaded once.</summary>
    public IReadOnlyList<Guid> SourceRunIds
    {
        get
        {
            lock (_gate)
            {
                return _sourceRunIds;
            }
        }
    }

    /// <summary>Gets whether ancestor delivered injections still need to be loaded from the store.</summary>
    public bool NeedsAncestorLoad => !_ancestorsLoaded;

    /// <summary>Updates the expanded ancestor chain discovered by walking <c>ContinuedFromRunId</c>.</summary>
    public void SetSourceRunIds(IReadOnlyList<Guid> sourceRunIds)
    {
        lock (_gate)
        {
            var unique = new List<Guid>(sourceRunIds.Count);
            var seen = new HashSet<Guid> { RunId };

            foreach (var source in sourceRunIds)
            {
                if (source != Guid.Empty && seen.Add(source))
                {
                    unique.Add(source);
                }
            }

            _sourceRunIds = [.. unique];
            _runIds = [RunId, .. _sourceRunIds];
        }
    }

    /// <summary>Builds the reserved message identifier for an injection.</summary>
    public static string MessageIdFor(Guid id) => MessageIdPrefix + id.ToString("D");

    /// <summary>Returns whether a message carries the injected-message marker.</summary>
    public static bool IsInjectedMessage(ChatMessage? message)
        => message?.MessageId?.StartsWith(MessageIdPrefix, StringComparison.Ordinal) == true;

    /// <summary>Returns whether a streaming update carries the injected-message marker.</summary>
    public static bool IsInjectedUpdate(ChatResponseUpdate? update)
        => update?.MessageId?.StartsWith(MessageIdPrefix, StringComparison.Ordinal) == true;

    /// <summary>Creates the user message added to requests and echoed in responses.</summary>
    public static ChatMessage CreateUserMessage(RunInjection injection)
        => new(ChatRole.User, injection.Text)
        {
            MessageId = MessageIdFor(injection.Id),
        };

    /// <summary>Creates the streaming echo update emitted before the model's updates.</summary>
    public static ChatResponseUpdate CreateUserUpdate(RunInjection injection)
        => new(ChatRole.User, injection.Text)
        {
            MessageId = MessageIdFor(injection.Id),
        };

    /// <summary>Records injections delivered in ancestor runs without marking them as newly claimed.</summary>
    public void SeedFromAncestors(IReadOnlyList<RunInjection> ancestorDelivered)
    {
        lock (_gate)
        {
            var added = false;

            foreach (var injection in ancestorDelivered)
            {
                if (_deliveredIds.Add(injection.Id))
                {
                    _delivered.Add(injection);
                    added = true;
                }
            }

            if (added)
            {
                _delivered.Sort(CompareAcceptanceOrder);
            }

            _ancestorsLoaded = true;
        }
    }

    /// <summary>Marks ancestor loading as complete when there were no delivered ancestor rows.</summary>
    public void MarkAncestorsLoaded() => _ancestorsLoaded = true;

    /// <summary>Adds newly claimed injections to the tracker and returns only those not yet recorded.</summary>
    public IReadOnlyList<RunInjection> RecordClaimed(IReadOnlyList<RunInjection> claimed)
    {
        if (claimed.Count == 0)
        {
            return [];
        }

        List<RunInjection>? added = null;

        lock (_gate)
        {
            foreach (var injection in claimed)
            {
                if (_deliveredIds.Add(injection.Id))
                {
                    _delivered.Add(injection);
                    (added ??= []).Add(injection);
                }
            }

            if (added is not null)
            {
                _delivered.Sort(CompareAcceptanceOrder);
            }
        }

        return added ?? (IReadOnlyList<RunInjection>)[];
    }

    /// <summary>
    /// Returns every tracked injection whose reserved <see cref="ChatMessage.MessageId"/>
    /// is not currently present in <paramref name="messages"/>, in acceptance order.
    /// </summary>
    public IReadOnlyList<RunInjection> MissingFrom(IList<ChatMessage> messages)
    {
        lock (_gate)
        {
            if (_delivered.Count == 0)
            {
                return [];
            }

            HashSet<string>? present = null;

            foreach (var message in messages)
            {
                if (IsInjectedMessage(message) && message.MessageId is { } id)
                {
                    (present ??= new HashSet<string>(StringComparer.Ordinal)).Add(id);
                }
            }

            if (present is null)
            {
                return [.. _delivered];
            }

            List<RunInjection>? missing = null;

            foreach (var injection in _delivered)
            {
                if (!present.Contains(MessageIdFor(injection.Id)))
                {
                    (missing ??= []).Add(injection);
                }
            }

            return missing ?? (IReadOnlyList<RunInjection>)[];
        }
    }

    private static int CompareAcceptanceOrder(RunInjection left, RunInjection right)
    {
        var timeCompare = left.CreatedAt.CompareTo(right.CreatedAt);
        return timeCompare != 0 ? timeCompare : left.Id.CompareTo(right.Id);
    }
}
