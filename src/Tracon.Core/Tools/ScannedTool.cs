using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Tracon;

/// <summary>One tool <see cref="ToolMethodScanner"/> found on a type, before it becomes a registration.</summary>
/// <remarks>
/// A tool whose method is an instance method needs the container's <see cref="IServiceScopeFactory"/> to
/// become a registration, and that is only available once the container is built. The scan itself runs
/// at registration time, so it stops at this type and the registration is created later.
/// </remarks>
internal sealed class ScannedTool
{
    private readonly AIFunction _function;
    private readonly TraconToolAttribute _attribute;

    /// <summary>Creates a scanned tool.</summary>
    /// <param name="function">The tool's function.</param>
    /// <param name="isScoped">Whether the tool runs inside a scope of its own on every call.</param>
    /// <param name="attribute">The attribute the method is marked with.</param>
    public ScannedTool(AIFunction function, bool isScoped, TraconToolAttribute attribute)
    {
        _function = function ?? throw new ArgumentNullException(nameof(function));
        _attribute = attribute ?? throw new ArgumentNullException(nameof(attribute));
        IsScoped = isScoped;
    }

    /// <summary>
    /// <see langword="true"/> when the call runs inside a scope of its own, so
    /// <see cref="CreateRegistration"/> needs a scope factory.
    /// </summary>
    public bool IsScoped { get; }

    /// <summary>Creates the registration of the tool.</summary>
    /// <param name="scopeFactory">
    /// The container's scope factory. Required when <see cref="IsScoped"/> is <see langword="true"/> and
    /// ignored otherwise.
    /// </param>
    /// <returns>The registration, with the settings the attribute declares.</returns>
    public TraconToolRegistration CreateRegistration(IServiceScopeFactory? scopeFactory)
    {
        AIFunction function = IsScoped
            ? new ScopedAIFunction(_function, scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory)))
            : _function;

        return new TraconToolRegistration(function)
        {
            RequiresApproval = _attribute.RequiresApproval,
            Effect = _attribute.Effect,
            RequiredPermission = _attribute.RequiredPermission,
            Timeout = _attribute.TimeoutSeconds > 0 ? TimeSpan.FromSeconds(_attribute.TimeoutSeconds) : null,
            SafeToRepeat = _attribute.SafeToRepeat,
            MaxOutputBytes = _attribute.MaxOutputBytes > 0 ? _attribute.MaxOutputBytes : null,
        };
    }
}
