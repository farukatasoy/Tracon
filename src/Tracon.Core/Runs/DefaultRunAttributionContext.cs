namespace Tracon;

/// <summary>
/// The built-in <see cref="IRunAttributionContext"/>. It reports whatever
/// <see cref="AmbientRunAttributionScope"/> carries, and nothing otherwise.
/// </summary>
/// <remarks>
/// <para>
/// An application that registers nothing gets exactly its previous behaviour:
/// both members are <see langword="null"/>, the <c>user_id</c> and
/// <c>labels</c> columns stay NULL, and no other behaviour changes. This is the
/// no-surprises default.
/// </para>
/// <para>
/// The ambient scope is reflected here so that code reading the interface
/// directly sees what a queued job, a scheduled run or a direct .NET call
/// opened. Tracon's own reads do not depend on it: they give an open
/// <see cref="AmbientRunAttributionScope"/> precedence over any registered
/// context, this one or yours.
/// </para>
/// <para>
/// The registration uses <c>TryAdd</c>, so a consumer implementation that binds
/// the interface to a real identity pipeline replaces this one wherever no
/// ambient scope is open.
/// </para>
/// </remarks>
public sealed class DefaultRunAttributionContext : IRunAttributionContext
{
    internal DefaultRunAttributionContext()
    {
    }

    /// <inheritdoc />
    public string? UserId => AmbientRunAttributionScope.CurrentUserId;

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string>? Labels => AmbientRunAttributionScope.CurrentLabels;
}
