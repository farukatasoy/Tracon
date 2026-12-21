// MEAI001: Microsoft.Extensions.AI marks its image surface "experimental" (11.1.0).
#pragma warning disable MEAI001

using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>Returns the image generator of a tenant's own credential.</summary>
/// <param name="credential">The tenant's resolved credential.</param>
/// <returns>The same generator for the same credential and model.</returns>
/// <remarks>
/// <para>
/// A provider package that builds its setup generator also registers this factory as a keyed singleton under the
/// provider's name. The generator it returns comes from the client the tenant's chat calls use, so there is one HTTP
/// connection pool for each tenant credential and a rotated key replaces both together.
/// </para>
/// <para>
/// <strong>One instance for each credential and model.</strong> <see cref="ImageGeneratorResolver"/> keeps one telemetry
/// ring for each instance it sees, and a ring owns an <see cref="System.Diagnostics.ActivitySource"/> and a
/// <see cref="System.Diagnostics.Metrics.Meter"/>.
/// </para>
/// </remarks>
internal delegate IImageGenerator TenantImageGeneratorFactory(ModelProviderCredential credential);

/// <summary>
/// Marks a generator a Tracon provider package built with the setup credential: the package can build the same
/// generator with a tenant's credential.
/// </summary>
/// <remarks>
/// The resolver asks the generator that would draw, not only the provider name: a consumer's own generator registered
/// under <c>openai</c>, <c>azure-openai</c> or <c>google</c> wins the name, and a package's generator for the tenant's
/// key must not stand in for it. A consumer's wrapper around a Tracon generator is not marked either, so the call is
/// refused rather than made around the wrapper.
/// </remarks>
internal interface ITraconImageGenerator : IImageGenerator;
