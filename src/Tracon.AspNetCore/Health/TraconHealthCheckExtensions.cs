using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Extensions that connect Tracon to the standard.NET health check system.</summary>
public static class TraconHealthCheckExtensions
{
    /// <summary>
    /// Registers the Tracon health check. The consumer sets up its own <c>/health</c> path.
    /// </summary>
    /// <param name="builder">The health checks builder.</param>
    /// <param name="name">
    /// The name of the check. When <see langword="null"/>, the installation's identity names it
    /// (<see cref="TraconIdentityOptions.EffectiveProtocolPrefix"/>): <c>tracon</c> by default, <c>acme</c> with
    /// <c>Tracon:Identity:Name</c> set to <c>acme</c>. A name given here wins.
    /// </param>
    /// <param name="tags">Tags to add to the check. Example: readiness/liveness separation.</param>
    /// <returns>The builder, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
    /// <remarks>
    /// <para>
    /// Tracon does not call <c>MapHealthChecks</c> — taking over the consumer's path
    /// choice would break the no-surprises rule. Setup:
    /// </para>
    /// <example>
    /// <code>
    /// builder.Services.AddHealthChecks().AddTraconHealthChecks();
    /// app.MapHealthChecks("/health");
    /// </code>
    /// </example>
    /// <para>
    /// The check reads <see cref="TraconDiagnosticsCollector"/>; it produces no
    /// model call. For the three states, see <see cref="TraconHealthCheck"/>.
    /// </para>
    /// <para>
    /// This call only adds a service registration; whether <c>AddTracon()</c> is
    /// called before or after it does not matter (DI registration is order-independent).
    /// However, if <c>AddTracon()</c> is never called, <see cref="TraconDiagnosticsCollector"/>
    /// cannot be resolved on the first <c>/health</c> probe and DI raises a clear error.
    /// </para>
    /// </remarks>
    public static IHealthChecksBuilder AddTraconHealthChecks(
        this IHealthChecksBuilder builder,
        string? name = null,
        IEnumerable<string>? tags = null)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (name is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);

            return builder.AddCheck<TraconHealthCheck>(name, tags: tags);
        }

        // The identity is bound with the rest of the options, after this call: the registration is added when the health
        // check service first reads its options, from the identity in effect then.
        var tagList = tags?.ToArray();

        builder.Services
            .AddOptions<HealthCheckServiceOptions>()
            .Configure<IOptions<TraconOptions>>((options, tracon) => options.Registrations.Add(new HealthCheckRegistration(
                tracon.Value.Identity.EffectiveProtocolPrefix,
                static provider => ActivatorUtilities.GetServiceOrCreateInstance<TraconHealthCheck>(provider),
                failureStatus: null,
                tagList)));

        return builder;
    }
}
