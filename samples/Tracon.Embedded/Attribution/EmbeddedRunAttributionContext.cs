using Microsoft.AspNetCore.Http;

namespace Tracon.Embedded;

/// <summary>
/// 🚨 <strong>DEMONSTRATION ONLY.</strong> Resolves run attribution from a
/// header that stands in for the host's own identity pipeline — a claim on an
/// authenticated principal in a real deployment.
/// </summary>
/// <remarks>
/// It reads only the request. Background work opens
/// <see cref="AmbientRunAttributionScope"/> directly (see
/// <c>Jobs/EmbeddedJobWorker.cs</c>) since there is no request header to read,
/// and Tracon gives an open scope precedence over this context on every read.
/// </remarks>
internal sealed class EmbeddedRunAttributionContext(IHttpContextAccessor accessor) : IRunAttributionContext
{
    /// <summary>The header carrying the host's own user identity.</summary>
    public const string UserHeader = "X-Host-User";

    public string? UserId => NullIfEmpty(accessor.HttpContext?.Request.Headers[UserHeader].ToString());

    /// <inheritdoc />
    /// <remarks>This sample assigns no labels; a real host can add its own job or feature labels here.</remarks>
    public IReadOnlyDictionary<string, string>? Labels => null;

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
