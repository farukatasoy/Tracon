using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Tracon;

/// <summary>The allowed verdicts of this process, bounded in number and in time.</summary>
/// <remarks>
/// <para>
/// Only an allow is remembered. A block is asked again, so each blocked run gets its own rule name and record, and a
/// wrong block is not held on to.
/// </para>
/// <para>
/// The key is a SHA-256 of the tenant, the check, the settings and the content, each preceded by its length, so two
/// different inputs cannot be read as one. The content itself is not kept.
/// </para>
/// </remarks>
internal sealed class VerdictCache
{
    private readonly int _capacity;
    private readonly TimeSpan _duration;
    private readonly TimeProvider _timeProvider;
    private readonly Dictionary<string, LinkedListNode<Entry>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _recency = [];
    private readonly Lock _gate = new();

    public VerdictCache(int capacity, TimeSpan duration, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);

        _capacity = capacity;
        _duration = duration;
        _timeProvider = timeProvider;
    }

    /// <summary>The key of one check of one content for one tenant.</summary>
    public static string KeyFor(string? tenantId, string check, string settings, ReadOnlySpan<byte> content)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(long)];

        // A missing tenant and an empty one are different inputs.
        Append(hash, tenantId is null ? [0] : [1], length);
        Append(hash, Encoding.UTF8.GetBytes(tenantId ?? string.Empty), length);
        Append(hash, Encoding.UTF8.GetBytes(check), length);
        Append(hash, Encoding.UTF8.GetBytes(settings), length);
        Append(hash, content, length);

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>The key of a text: its UTF-16 code units, so no two strings share one.</summary>
    public static string KeyFor(string? tenantId, string check, string settings, string text)
        => KeyFor(tenantId, check, settings, MemoryMarshal.AsBytes(text.AsSpan()));

    public bool Allowed(string key)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var node))
            {
                return false;
            }

            if (_timeProvider.GetElapsedTime(node.Value.StoredAt) >= _duration)
            {
                Remove(node);

                return false;
            }

            _recency.Remove(node);
            _recency.AddFirst(node);

            return true;
        }
    }

    public void Allow(string key)
    {
        if (_capacity <= 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                Remove(existing);
            }

            _entries[key] = _recency.AddFirst(new Entry(key, _timeProvider.GetTimestamp()));

            while (_entries.Count > _capacity)
            {
                Remove(_recency.Last!);
            }
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        _recency.Remove(node);
        _entries.Remove(node.Value.Key);
    }

    private static void Append(IncrementalHash hash, ReadOnlySpan<byte> part, Span<byte> length)
    {
        BinaryPrimitives.WriteInt64LittleEndian(length, part.Length);
        hash.AppendData(length);
        hash.AppendData(part);
    }

    private readonly record struct Entry(string Key, long StoredAt);
}
