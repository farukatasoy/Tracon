using System.ClientModel.Primitives;

namespace Tracon;

/// <summary>
/// Turns an error the server put inside a <c>200</c> answer of a model call into a failure of the call.
/// </summary>
/// <remarks>
/// <para>
/// When a stream of <c>/chat/completions</c> carries <c>data: {"error":{…}}</c>, the OpenAI client
/// library skips the event and ends the stream, so a generation that failed read as a finished one. A compatible server
/// reports a failure that way because its status line is already sent. The Responses API has the same shape with other
/// names (an <c>error</c> event, <c>response.failed</c>, a buffered answer whose <c>error</c> is set), and the adapter
/// above the library hands those on as content or drops them.
/// </para>
/// <para>
/// The policy is a per-call one: it sits outside the library's retry loop, so a call that failed inside its answer is not
/// sent again here. Tracon's circuit breaker and fallback chain decide about it. Only a <c>200</c> of the two model paths
/// is read; every other call (images, files, audio, embeddings, the model list) passes untouched.
/// </para>
/// </remarks>
internal sealed class OpenAIAnswerErrorPolicy : PipelinePolicy
{
    /// <summary>The one instance: the policy holds no state.</summary>
    internal static readonly OpenAIAnswerErrorPolicy Instance = new();

    private OpenAIAnswerErrorPolicy()
    {
    }

    /// <inheritdoc />
    public override void Process(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        ProcessNext(message, pipeline, currentIndex);
        Inspect(message);
    }

    /// <inheritdoc />
    public override async ValueTask ProcessAsync(PipelineMessage message, IReadOnlyList<PipelinePolicy> pipeline, int currentIndex)
    {
        await ProcessNextAsync(message, pipeline, currentIndex).ConfigureAwait(false);
        Inspect(message);
    }

    private static void Inspect(PipelineMessage message)
    {
        if (message.Response is not { Status: 200, ContentStream: { } content } response
            || !string.Equals(message.Request.Method, "POST", StringComparison.OrdinalIgnoreCase)
            || SurfaceOf(message.Request.Uri) is not { } surface)
        {
            return;
        }

        if (message.BufferResponse)
        {
            OpenAIAnswerError.ThrowWhenFailed(response.Content.ToMemory());

            return;
        }

        response.ContentStream = new OpenAIAnswerErrorStream(content, surface);
    }

    private static OpenAIAnswerSurface? SurfaceOf(Uri? address)
        => address?.AbsolutePath switch
        {
            { } path when path.EndsWith("/chat/completions", StringComparison.Ordinal) => OpenAIAnswerSurface.ChatCompletions,
            { } path when path.EndsWith("/responses", StringComparison.Ordinal) => OpenAIAnswerSurface.Responses,
            _ => null,
        };
}

/// <summary>Which model API an answer belongs to: the two say "complete" and "failed" with different words.</summary>
internal enum OpenAIAnswerSurface
{
    /// <summary><c>/chat/completions</c>: chunks, then a finish reason and <c>[DONE]</c>.</summary>
    ChatCompletions,

    /// <summary><c>/responses</c>: typed events, the last one <c>response.completed</c> or <c>response.incomplete</c>.</summary>
    Responses,
}
