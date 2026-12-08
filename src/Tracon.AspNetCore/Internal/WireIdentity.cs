using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tracon;

/// <summary>Reads the installation's wire identity (<see cref="TraconIdentityOptions"/>) from a service provider.</summary>
/// <remarks>
/// Every surface that writes or reads a header, a sub-protocol or a key prefix asks here, so no surface keeps its own
/// copy of a name. A provider without the core options (a test host that maps a surface alone) gets the default identity,
/// which carries the names Tracon always used.
/// </remarks>
internal static class WireIdentity
{
    private static readonly TraconIdentityOptions Default = new();

    /// <summary>Returns the identity in effect.</summary>
    /// <param name="services">The request's or the application's services.</param>
    /// <returns>The configured identity, or the default one.</returns>
    public static TraconIdentityOptions Of(IServiceProvider services)
        => services.GetService<IOptions<TraconOptions>>()?.Value.Identity ?? Default;
}
