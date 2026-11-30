using System.Runtime.CompilerServices;

namespace Tracon.AspNetCore.FunctionalTests.Infrastructure;

/// <summary>
/// A fake voice provider that makes no network calls: transcription and synthesis.
/// </summary>
/// <remarks>
/// No test calls a real voice provider (a decision in force).
/// The voice layer only knows about the abstractions; this class proves that
/// the server uses those abstractions correctly.
/// </remarks>
internal sealed class StubVoiceProvider : ISpeechTranscriber, ISpeechSynthesizer
{
    /// <summary>A valid MP3 first frame (ID3 tag + frame sync).</summary>
    private static readonly byte[] Mp3 =
        [0x49, 0x44, 0x33, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFB, 0x90, 0x00];

    /// <summary>The text the transcription returns.</summary>
    public string Transcript { get; set; } = "where is my order";

    /// <summary>The MIME type of the audio received for transcription.</summary>
    public string? ReceivedMediaType { get; private set; }

    /// <summary>The byte count of the audio received for transcription.</summary>
    public int ReceivedBytes { get; private set; }

    /// <summary>The chunks that were spoken.</summary>
    public List<string> Spoken { get; } = [];

    /// <summary>The voice identifier of every chunk that was spoken (<see langword="null"/> for the provider's default), in order.</summary>
    public List<string?> VoiceIds { get; } = [];

    /// <summary>The model identifier the transcription reports; <see langword="null"/> reports none.</summary>
    public string? TranscriptionModelId { get; set; }

    /// <summary>Gets or sets whether streaming synthesis starts and never finishes until the caller cancels it.</summary>
    /// <remarks>
    /// The barge-in test needs the response to be still in progress when it sends the
    /// interrupt message; a synthesis that waits for the cancellation holds it there for
    /// exactly as long as the test needs, however slow the machine is.
    /// </remarks>
    public bool HoldSynthesis { get; set; }

    /// <summary>Gets or sets whether transcription fails as a provider that cannot be reached does.</summary>
    public bool FailTranscription { get; set; }

    /// <summary>Gets or sets whether synthesis fails as a provider that cannot be reached does.</summary>
    public bool FailSynthesis { get; set; }

    /// <inheritdoc />
    public string ProviderName => "test-voice";

    /// <inheritdoc />
    /// <remarks>A test lowers it to prove the conversation driver respects the synthesizer's limit.</remarks>
    public int MaxCharactersPerRequest { get; set; } = 5000;

    /// <inheritdoc />
    public async ValueTask<SpeechTranscript> TranscribeAsync(
        Stream audio,
        string mediaType,
        SpeechTranscriptionOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        using var copy = new MemoryStream();
        await audio.CopyToAsync(copy, cancellationToken);

        if (FailTranscription)
        {
            throw new HttpRequestException("The transcription provider could not be reached.");
        }

        ReceivedMediaType = mediaType;
        ReceivedBytes = (int)copy.Length;

        return new SpeechTranscript
        {
            Text = Transcript,
            LanguageCode = "en",
            AudioDuration = TimeSpan.FromSeconds(1.5),
            ModelId = TranscriptionModelId,
        };
    }

    /// <inheritdoc />
    public ValueTask<SpeechAudio> SynthesizeAsync(
        SpeechRequest request,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(new SpeechAudio
        {
            Data = Mp3,
            MediaType = "audio/mpeg",
            CharactersBilled = request.Text.Length,
            UsageSource = SpeechUsageSource.Provider,
        });

    /// <inheritdoc />
    public async IAsyncEnumerable<ReadOnlyMemory<byte>> SynthesizeStreamingAsync(
        SpeechRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (HoldSynthesis)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); // delay: simulated
        }

        if (FailSynthesis)
        {
            throw new HttpRequestException("The synthesis provider could not be reached.");
        }

        lock (Spoken)
        {
            Spoken.Add(request.Text);
            VoiceIds.Add(request.VoiceId);
        }

        yield return Mp3;
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<VoiceDescriptor>> ListVoicesAsync(CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<VoiceDescriptor>>(
            [new VoiceDescriptor { VoiceId = "voice-1", Name = "Test" }]);
}
