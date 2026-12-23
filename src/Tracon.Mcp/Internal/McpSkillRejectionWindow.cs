namespace Tracon;

/// <summary>What makes two refusals of a remote skill the same one.</summary>
/// <param name="TenantId">The tenant whose run refused the skill.</param>
/// <param name="Server">The MCP server's name.</param>
/// <param name="Skill">The skill's name.</param>
/// <param name="Reason">Tracon's reason; another reason is another refusal.</param>
internal readonly record struct McpSkillRejectionKey(string TenantId, string Server, string Skill, string Reason);

/// <summary>Whether a refusal gets an audit line.</summary>
internal enum McpSkillRejectionAdmission
{
    /// <summary>A line for the same refusal was written within the window, or is being written.</summary>
    Suppressed = 0,

    /// <summary>Write the line, then report whether it was written.</summary>
    Reserved = 1,

    /// <summary>Write the line; the window holds as many refusals as it can and keeps nothing about this one.</summary>
    Untracked = 2,
}

/// <summary>
/// Gives one audit line an hour to the same refusal: the same tenant, server, skill and reason.
/// </summary>
/// <remarks>
/// <para>
/// A pin that no longer matches refuses a skill on every run; without this, the audit trail holds one line a run.
/// The window belongs to one process: two instances can write a line each, which a lock shared between them would
/// not be worth for an audit entry. The warning and the metric are written for every refusal.
/// </para>
/// <para>
/// It leaves a line out while one for the same refusal is being written, even if that write then fails, and for the
/// hour after one was written; a failed write starts no window, and a full window writes the line.
/// </para>
/// </remarks>
internal sealed class McpSkillRejectionWindow
{
    /// <summary>How long one line stands for the same refusal.</summary>
    public static readonly TimeSpan Length = TimeSpan.FromHours(1);

    /// <summary>The most refusals the window keeps.</summary>
    public const int MaxKeys = 10_000;

    // The entry of a line that is being written.
    private static readonly DateTimeOffset BeingWritten = DateTimeOffset.MaxValue;

    private readonly TimeProvider _clock;
    private readonly int _capacity;
    private readonly Lock _gate = new();

    // When each refusal's window ends.
    private readonly Dictionary<McpSkillRejectionKey, DateTimeOffset> _closedUntil = [];

    // When the first of the windows ends: a full window is not swept again before that.
    private DateTimeOffset _nextSweep = DateTimeOffset.MinValue;

    public McpSkillRejectionWindow(TimeProvider clock, int capacity = MaxKeys)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);

        _clock = clock;
        _capacity = capacity;
    }

    /// <summary>Gets how many refusals the window keeps now.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _closedUntil.Count;
            }
        }
    }

    /// <summary>Asks for the line of a refusal.</summary>
    /// <param name="key">The refusal.</param>
    /// <returns>
    /// <see cref="McpSkillRejectionAdmission.Reserved"/> must be followed by <see cref="Written"/> or
    /// <see cref="NotWritten"/>; the other two need nothing.
    /// </returns>
    public McpSkillRejectionAdmission Admit(in McpSkillRejectionKey key)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();

            if (_closedUntil.TryGetValue(key, out var until))
            {
                if (now < until)
                {
                    return McpSkillRejectionAdmission.Suppressed;
                }

                _closedUntil[key] = BeingWritten;

                return McpSkillRejectionAdmission.Reserved;
            }

            if (_closedUntil.Count >= _capacity)
            {
                Sweep(now);

                if (_closedUntil.Count >= _capacity)
                {
                    return McpSkillRejectionAdmission.Untracked;
                }
            }

            _closedUntil.Add(key, BeingWritten);

            return McpSkillRejectionAdmission.Reserved;
        }
    }

    /// <summary>Starts the window of a reserved refusal: its line is in the audit trail.</summary>
    public void Written(in McpSkillRejectionKey key)
    {
        lock (_gate)
        {
            var until = _clock.GetUtcNow() + Length;
            _closedUntil[key] = until;

            if (_nextSweep > until)
            {
                _nextSweep = until;
            }
        }
    }

    /// <summary>Releases a reserved refusal whose line was not written: the next one writes it.</summary>
    public void NotWritten(in McpSkillRejectionKey key)
    {
        lock (_gate)
        {
            _closedUntil.Remove(key);
        }
    }

    private void Sweep(DateTimeOffset now)
    {
        if (now < _nextSweep)
        {
            return;
        }

        var next = DateTimeOffset.MaxValue;

        foreach (var (key, until) in _closedUntil)
        {
            if (until <= now)
            {
                _closedUntil.Remove(key);
            }
            else if (until < next)
            {
                next = until;
            }
        }

        _nextSweep = next;
    }
}
