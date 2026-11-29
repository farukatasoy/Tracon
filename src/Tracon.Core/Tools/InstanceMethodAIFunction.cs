using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace Tracon;

/// <summary>
/// A tool whose method is an instance method: every call finds its target object in the call's service
/// scope, or builds it from that scope, then calls the method on it.
/// </summary>
/// <remarks>
/// <para>
/// Used only for a type scanned with <c>AddToolsFrom</c>; the source generator writes the same
/// behavior as code. It never opens a scope: it is registered inside <see cref="ScopedAIFunction"/>, which
/// opens the one scope of the call, and a second scope would hand the target a different
/// <c>DbContext</c> than the rest of the call sees.
/// </para>
/// <para>
/// The target is bound to the method on every call, not once: <c>AIFunctionFactory</c> disposes an
/// object it was handed, so a target the container holds, or a singleton, would be disposed by the
/// first call. Binding here keeps the release with whoever owns the object — the container's own scope
/// for what it holds, this function for what it built.
/// </para>
/// </remarks>
internal sealed class InstanceMethodAIFunction : DelegatingAIFunction
{
    private readonly MethodInfo _method;
    private readonly AIFunctionFactoryOptions _options;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    private readonly Type _targetType;

    /// <summary>Creates the function.</summary>
    /// <param name="template">A function over the same method, read for its name, description and schema; it is never invoked.</param>
    /// <param name="method">The instance method.</param>
    /// <param name="options">The options the template was made with, so every call binds the method the same way.</param>
    /// <param name="targetType">The type the method is called on.</param>
    public InstanceMethodAIFunction(
        AIFunction template,
        MethodInfo method,
        AIFunctionFactoryOptions options,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type targetType)
        : base(template)
    {
        _method = method ?? throw new ArgumentNullException(nameof(method));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _targetType = targetType ?? throw new ArgumentNullException(nameof(targetType));
    }

    /// <inheritdoc />
    protected override async ValueTask<object?> InvokeCoreAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        var services = arguments.Services
            ?? throw new InvalidOperationException(
                $"The tool '{Name}' resolves its target object from the call's service scope, and the call carried none.");

        var target = services.GetService(_targetType);
        var ownsTarget = target is null;

        target ??= ActivatorUtilities.CreateInstance(services, _targetType);

        try
        {
            var bound = AIFunctionFactory.Create(_method, target, _options);

            return await bound.InvokeAsync(arguments, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (ownsTarget)
            {
                await ReleaseAsync(target).ConfigureAwait(false);
            }
        }
    }

    private static async ValueTask ReleaseAsync(object target)
    {
        if (target is IAsyncDisposable asyncDisposable)
        {
            await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        }
        else if (target is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}
