using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.VectorData;

namespace Tracon.Tests.Common;

/// <summary>
/// The smallest <see cref="VectorStore"/> that behaves like a real one for the records of conversation
/// memory and of the knowledge base: it keeps the dictionary records, applies a filter by RUNNING the
/// expression a caller builds, ranks a text search by the words the query and a record share, and ranks a
/// vector search by the cosine of the two vectors, reporting it as the collection's distance function says.
/// </summary>
/// <remarks>
/// <para>
/// A filter is executed, not skipped, so a test that scopes a search by tenant, agent, user and
/// session proves the expression the framework built selects what the test says it selects. What this
/// store cannot prove is a real connector's translation of the expression: that is the connector's own
/// contract, and the site tells a host to check it.
/// </para>
/// <para>
/// A test makes the store fail with <see cref="FailOn"/>.
/// </para>
/// </remarks>
internal sealed class InMemoryVectorStore : VectorStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, InMemoryCollection> _collections = new(StringComparer.Ordinal);

    /// <summary>Gets the definition the first <see cref="GetDynamicCollection"/> call handed over.</summary>
    public VectorStoreCollectionDefinition? Definition { get; private set; }

    /// <summary>Gets or sets which operation throws. <see langword="null"/> when none does.</summary>
    public Func<string, Exception?>? FailOn { get; set; }

    /// <summary>
    /// Gets or sets which operation waits for ever, until the caller gives up: the search of a store that does not answer.
    /// <see langword="null"/> when none does. Only the search takes it.
    /// </summary>
    public Func<string, bool>? HangOn { get; set; }

    /// <summary>Gets or sets whether a delete reports success and removes nothing, as a store with a stale read would.</summary>
    public bool IgnoreDeletes { get; set; }

    /// <summary>
    /// Gets or sets whether every filtered read and search returns every record, as a connector that drops the filter would.
    /// </summary>
    public bool IgnoreFilters { get; set; }

    /// <summary>
    /// Gets or sets the most records one filtered read returns, whatever it asks for, as a connector with a page limit
    /// would. <see langword="null"/> when the read gets what it asks for.
    /// </summary>
    public int? MaxPageSize { get; set; }

    /// <summary>Gets or sets whether a filtered read ignores the records it was told to skip.</summary>
    public bool IgnoreSkip { get; set; }

    /// <summary>
    /// Gets or sets whether a collection offers keyword hybrid search (<see cref="IKeywordHybridSearchable{TRecord}"/>).
    /// </summary>
    public bool HybridSearch { get; set; }

    /// <summary>Gets the records of a collection, a snapshot.</summary>
    /// <param name="name">The collection name.</param>
    /// <returns>The records; empty when the collection does not exist.</returns>
    public IReadOnlyList<Dictionary<string, object?>> Records(string name)
    {
        lock (_gate)
        {
            return _collections.TryGetValue(name, out var collection) ? collection.Snapshot() : [];
        }
    }

    /// <inheritdoc />
    public override VectorStoreCollection<object, Dictionary<string, object?>> GetDynamicCollection(string name, VectorStoreCollectionDefinition definition)
    {
        lock (_gate)
        {
            Definition ??= definition;

            if (!_collections.TryGetValue(name, out var collection))
            {
                _collections[name] = collection = new InMemoryCollection(name, definition, this);
            }

            return collection;
        }
    }

    /// <inheritdoc />
    [RequiresDynamicCode("The typed collection of the base class needs dynamic code; conversation memory uses the dynamic collection.")]
    [RequiresUnreferencedCode("The typed collection of the base class needs unreferenced code; conversation memory uses the dynamic collection.")]
    public override VectorStoreCollection<TKey, TRecord> GetCollection<TKey, TRecord>(string name, VectorStoreCollectionDefinition? definition = null)
        => throw new NotSupportedException("Conversation memory uses a dynamic collection.");

    /// <inheritdoc />
    public override async IAsyncEnumerable<string> ListCollectionNamesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        string[] names;

        lock (_gate)
        {
            names = [.. _collections.Keys];
        }

        foreach (var name in names)
        {
            yield return name;
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override Task<bool> CollectionExistsAsync(string name, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            return Task.FromResult(_collections.TryGetValue(name, out var collection) && collection.Exists);
        }
    }

    /// <inheritdoc />
    public override Task EnsureCollectionDeletedAsync(string name, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _collections.Remove(name);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override object? GetService(Type serviceType, object? serviceKey = null) => null;

    private Func<Dictionary<string, object?>, bool> Predicate(Expression<Func<Dictionary<string, object?>, bool>>? filter)
        => filter is null || IgnoreFilters ? static _ => true : filter.Compile();

    private void ThrowIfFailing(string operation)
    {
        if (FailOn?.Invoke(operation) is { } failure)
        {
            throw failure;
        }
    }

    private sealed class InMemoryCollection(string name, VectorStoreCollectionDefinition definition, InMemoryVectorStore owner)
        : VectorStoreCollection<object, Dictionary<string, object?>>, IKeywordHybridSearchable<Dictionary<string, object?>>
    {
        private readonly Lock _gate = new();
        private readonly List<Dictionary<string, object?>> _records = [];
        private readonly VectorStoreVectorProperty? _vector = definition.Properties.OfType<VectorStoreVectorProperty>().FirstOrDefault();

        public bool Exists { get; private set; }

        public override string Name => name;

        public List<Dictionary<string, object?>> Snapshot()
        {
            lock (_gate)
            {
                return [.. _records];
            }
        }

        public override Task<bool> CollectionExistsAsync(CancellationToken cancellationToken = default) => Task.FromResult(Exists);

        public override Task EnsureCollectionExistsAsync(CancellationToken cancellationToken = default)
        {
            Exists = true;

            return Task.CompletedTask;
        }

        public override Task EnsureCollectionDeletedAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _records.Clear();
            }

            Exists = false;

            return Task.CompletedTask;
        }

        public override Task<Dictionary<string, object?>?> GetAsync(object key, RecordRetrievalOptions? options = null, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                return Task.FromResult(_records.FirstOrDefault(record => Equals(record["Key"], key)));
            }
        }

        public override async IAsyncEnumerable<Dictionary<string, object?>> GetAsync(
            Expression<Func<Dictionary<string, object?>, bool>> filter,
            int top,
            FilteredRecordRetrievalOptions<Dictionary<string, object?>>? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            owner.ThrowIfFailing("get");

            var matches = owner.Predicate(filter);

            List<Dictionary<string, object?>> page;

            lock (_gate)
            {
                page = [.. _records.Where(matches).Skip(owner.IgnoreSkip ? 0 : options?.Skip ?? 0).Take(Math.Min(top, owner.MaxPageSize ?? top))];
            }

            foreach (var record in page)
            {
                yield return record;
            }

            await Task.CompletedTask.ConfigureAwait(false);
        }

        public override Task DeleteAsync(object key, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            owner.ThrowIfFailing("delete");

            if (owner.IgnoreDeletes)
            {
                return Task.CompletedTask;
            }

            lock (_gate)
            {
                _records.RemoveAll(record => Equals(record["Key"], key));
            }

            return Task.CompletedTask;
        }

        public override Task DeleteAsync(IEnumerable<object> keys, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            owner.ThrowIfFailing("delete");

            if (owner.IgnoreDeletes)
            {
                return Task.CompletedTask;
            }

            var set = keys.ToHashSet();

            lock (_gate)
            {
                _records.RemoveAll(record => set.Contains(record["Key"]!));
            }

            return Task.CompletedTask;
        }

        public override Task UpsertAsync(Dictionary<string, object?> record, CancellationToken cancellationToken = default)
            => UpsertAsync([record], cancellationToken);

        public override Task UpsertAsync(IEnumerable<Dictionary<string, object?>> records, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            owner.ThrowIfFailing("upsert");

            lock (_gate)
            {
                foreach (var record in records)
                {
                    _records.RemoveAll(existing => Equals(existing["Key"], record["Key"]));
                    _records.Add(new Dictionary<string, object?>(record, StringComparer.Ordinal));
                }
            }

            return Task.CompletedTask;
        }

        public override async IAsyncEnumerable<VectorSearchResult<Dictionary<string, object?>>> SearchAsync<TInput>(
            TInput searchValue,
            int top,
            VectorSearchOptions<Dictionary<string, object?>>? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            owner.ThrowIfFailing("search");

            if (owner.HangOn?.Invoke("search") is true)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken); // delay: simulated
            }

            var matches = owner.Predicate(options?.Filter);
            List<VectorSearchResult<Dictionary<string, object?>>> found;

            if (searchValue is ReadOnlyMemory<float> vector)
            {
                lock (_gate)
                {
                    found = [.. Nearest(vector, matches).Take(top).Select(ranked => Result(ranked.Record, ranked.Similarity))];
                }

                foreach (var result in found)
                {
                    yield return result;
                }

                yield break;
            }

            var query = Words(searchValue as string);

            lock (_gate)
            {
                found =
                [
                    .. _records
                        .Where(matches)
                        .Select(record => (Record: record, Score: Words(record["Content"] as string).Intersect(query, StringComparer.OrdinalIgnoreCase).Count()))
                        .Where(static scored => scored.Score > 0)
                        .OrderByDescending(static scored => scored.Score)
                        .Take(top)
                        .Select(static scored => new VectorSearchResult<Dictionary<string, object?>>(scored.Record, scored.Score)),
                ];
            }

            foreach (var result in found)
            {
                yield return result;
            }

            await Task.CompletedTask.ConfigureAwait(false);
        }

        /// <summary>
        /// The hybrid search of the double: reciprocal rank fusion of the vector ranking and of the records whose content
        /// holds any keyword, both filtered.
        /// </summary>
        public async IAsyncEnumerable<VectorSearchResult<Dictionary<string, object?>>> HybridSearchAsync<TInput>(
            TInput searchValue,
            ICollection<string> keywords,
            int top,
            HybridSearchOptions<Dictionary<string, object?>>? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
            where TInput : notnull
        {
            cancellationToken.ThrowIfCancellationRequested();
            owner.ThrowIfFailing("hybrid");

            var matches = owner.Predicate(options?.Filter);
            List<VectorSearchResult<Dictionary<string, object?>>> found;

            lock (_gate)
            {
                var byVector = Nearest((ReadOnlyMemory<float>)(object)searchValue, matches).Select(static ranked => ranked.Record).ToList();
                var byWords = byVector
                    .Where(record => keywords.Any(word => ((string?)record["Content"])?.Contains(word, StringComparison.OrdinalIgnoreCase) is true))
                    .ToList();

                found =
                [
                    .. byVector
                        .Select(record => (Record: record, Score: Rank(byVector, record) + Rank(byWords, record)))
                        .OrderByDescending(static scored => scored.Score)
                        .Take(top)
                        .Select(static scored => new VectorSearchResult<Dictionary<string, object?>>(scored.Record, scored.Score)),
                ];
            }

            foreach (var result in found)
            {
                yield return result;
            }

            await Task.CompletedTask.ConfigureAwait(false);
        }

        public override object? GetService(Type serviceType, object? serviceKey = null)
            => owner.HybridSearch && serviceType == typeof(IKeywordHybridSearchable<Dictionary<string, object?>>) ? this : null;

        private static double Rank(List<Dictionary<string, object?>> ranking, Dictionary<string, object?> record)
            => ranking.IndexOf(record) is var index and >= 0 ? 1d / (61 + index) : 0d;

        private IEnumerable<(Dictionary<string, object?> Record, double Similarity)> Nearest(
            ReadOnlyMemory<float> query,
            Func<Dictionary<string, object?>, bool> matches)
            => _records
                .Where(matches)
                .Select(record => (Record: record, Similarity: Cosine(query.Span, ((ReadOnlyMemory<float>)record[_vector!.Name]!).Span)))
                .OrderByDescending(static ranked => ranked.Similarity);

        private VectorSearchResult<Dictionary<string, object?>> Result(Dictionary<string, object?> record, double similarity)
            => new(record, string.Equals(_vector!.DistanceFunction, DistanceFunction.CosineDistance, StringComparison.Ordinal)
                ? 1d - similarity
                : similarity);

        private static double Cosine(ReadOnlySpan<float> left, ReadOnlySpan<float> right)
        {
            double dot = 0, leftNorm = 0, rightNorm = 0;

            for (var i = 0; i < left.Length; i++)
            {
                dot += (double)left[i] * right[i];
                leftNorm += (double)left[i] * left[i];
                rightNorm += (double)right[i] * right[i];
            }

            return dot / (Math.Sqrt(leftNorm) * Math.Sqrt(rightNorm));
        }

        private static HashSet<string> Words(string? text)
            => text is null
                ? []
                : text.Split([' ', '.', ',', '?', '!', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Where(static word => word.Length > 2)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
