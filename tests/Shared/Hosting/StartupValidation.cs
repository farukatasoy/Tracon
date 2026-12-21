using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon.Tests.Common;

/// <summary>
/// Runs the options validation a host runs when it starts, on a bare container.
/// </summary>
/// <remarks>
/// <para>
/// A host started on Microsoft.Extensions.Hosting 11 asks every
/// <see cref="IAsyncStartupValidator"/> before the first hosted service starts; the older
/// <c>IAsyncStartupValidator</c> is obsolete there. A test that wants "what the host does"
/// without a host calls this, so the path lives in one place.
/// </para>
/// <para>
/// The validators Tracon registers are synchronous, so each task is complete when it is
/// returned and waiting on it does not block. A container that registered no validator is
/// a failure, not a pass: a test that calls this means to prove a <c>ValidateOnStart</c> registration.
/// </para>
/// </remarks>
internal static class StartupValidation
{
    /// <summary>Runs every startup validator of the container.</summary>
    /// <param name="services">The container a host would start.</param>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">The container registered no startup validator.</exception>
    /// <exception cref="OptionsValidationException">An options class failed its validation.</exception>
    public static void RunStartupValidation(this IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var validators = services.GetServices<IAsyncStartupValidator>().ToArray();

        if (validators.Length == 0)
        {
            throw new InvalidOperationException(
                "The container registered no startup validator: nothing in it calls ValidateOnStart.");
        }

        foreach (var validator in validators)
        {
            validator.ValidateAsync(CancellationToken.None).GetAwaiter().GetResult();
        }
    }
}
