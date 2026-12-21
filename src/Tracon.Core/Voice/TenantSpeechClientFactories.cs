// MEAI001: Microsoft.Extensions.AI marks its speech clients "experimental" (11.1.0). Only this file and
// SpeechClientAdapters.cs name them in Tracon.Core, and no public member does.
#pragma warning disable MEAI001

using Microsoft.Extensions.AI;

namespace Tracon;

/// <summary>Returns the text-to-speech client of a tenant's own credential.</summary>
/// <param name="credential">The tenant's resolved credential.</param>
/// <returns>The same client for the same credential.</returns>
/// <remarks>
/// A package that binds a text-to-speech client also registers this factory as a keyed singleton under the binding's
/// service key; the bridged synthesizer then says it takes a tenant credential. The instance must be stable for a
/// credential: the bridge builds one telemetry ring around each instance it sees.
/// </remarks>
internal delegate ITextToSpeechClient TenantTextToSpeechClientFactory(ModelProviderCredential credential);

/// <summary>Returns the speech-to-text client of a tenant's own credential.</summary>
/// <param name="credential">The tenant's resolved credential.</param>
/// <returns>The same client for the same credential.</returns>
/// <remarks>The counterpart of <see cref="TenantTextToSpeechClientFactory"/> for a transcriber.</remarks>
internal delegate ISpeechToTextClient TenantSpeechToTextClientFactory(ModelProviderCredential credential);
