using System.Buffers;

namespace Tracon;

/// <summary>
/// The body of a streamed model answer, read by the client library as before, that fails when an event reports an error or
/// when the body ends before the provider said the answer was complete.
/// </summary>
/// <remarks>
/// <para>
/// The bytes pass through unchanged and are never held back: a line is looked at when its end has been read. What came
/// before an error event is delivered first, so the caller sees the partial answer and then the failure, as it does for a
/// connection that breaks.
/// </para>
/// <para>
/// Only the unfinished line is kept. A line is looked for the few words that matter without parsing it; the JSON of an
/// event is parsed only when it has an <c>error</c> with a value or is one of the Responses API's failure events.
/// </para>
/// <para>
/// "Complete" is a finish reason or <c>[DONE]</c> on Chat Completions (a compatible server may send only one of them) and
/// the terminal event on Responses. A body with neither ended early, also one with no event at all: an empty body, or a
/// page of a gateway that answered <c>200</c>.
/// </para>
/// </remarks>
/// <param name="inner">The body as the transport gives it.</param>
/// <param name="surface">The API the answer belongs to.</param>
internal sealed class OpenAIAnswerErrorStream(Stream inner, OpenAIAnswerSurface surface) : Stream
{
    private readonly ArrayBufferWriter<byte> _line = new();
    private BrokenProviderAnswerException? _failure;
    private bool _complete;

    /// <inheritdoc />
    public override bool CanRead => inner.CanRead;

    /// <inheritdoc />
    public override bool CanSeek => false;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override bool CanTimeout => inner.CanTimeout;

    /// <inheritdoc />
    public override int ReadTimeout
    {
        get => inner.ReadTimeout;
        set => inner.ReadTimeout = value;
    }

    /// <inheritdoc />
    public override long Length => throw new NotSupportedException();

    /// <inheritdoc />
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        ThrowWhenFailed();

        return buffer.IsEmpty ? inner.Read(buffer) : Inspect(buffer[..inner.Read(buffer)]);
    }

    /// <inheritdoc />
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    /// <inheritdoc />
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ThrowWhenFailed();

        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

        return buffer.IsEmpty ? read : Inspect(buffer.Span[..read]);
    }

    /// <inheritdoc />
    public override void Flush() => inner.Flush();

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    // Returns how many of the bytes the caller may see now: all of them, or those before the event that failed.
    private int Inspect(ReadOnlySpan<byte> read)
    {
        if (read.IsEmpty)
        {
            // The last line can lack its line break.
            _failure = LookAt(_line.WrittenMemory);
            _line.ResetWrittenCount();

            if (_failure is null && !_complete)
            {
                _failure = new BrokenProviderAnswerException(
                    "The provider's stream ended before the answer was complete.",
                    statusCode: null);
            }

            ThrowWhenFailed();

            return 0;
        }

        var start = 0;

        while (read[start..].IndexOfAny((byte)'\n', (byte)'\r') is var length and >= 0)
        {
            _line.Write(read.Slice(start, length));
            _failure = LookAt(_line.WrittenMemory);
            _line.ResetWrittenCount();

            if (_failure is not null)
            {
                if (start == 0)
                {
                    ThrowWhenFailed();
                }

                return start;
            }

            start += length + 1;
        }

        _line.Write(read[start..]);

        return read.Length;
    }

    private BrokenProviderAnswerException? LookAt(ReadOnlyMemory<byte> line)
    {
        if (!line.Span.StartsWith("data:"u8))
        {
            return null;
        }

        var data = line[5..].Trim((byte)' ');

        if (surface == OpenAIAnswerSurface.ChatCompletions)
        {
            _complete = _complete || data.Span.SequenceEqual("[DONE]"u8) || OpenAIAnswerError.HasValue(data.Span, "\"finish_reason\""u8);

            return OpenAIAnswerError.HasValue(data.Span, "\"error\""u8) ? OpenAIAnswerError.Read(data) : null;
        }

        _complete = _complete
            || data.Span.IndexOf("\"response.completed\""u8) >= 0
            || data.Span.IndexOf("\"response.incomplete\""u8) >= 0;

        return data.Span.IndexOf("\"error\""u8) >= 0 || data.Span.IndexOf("\"response.failed\""u8) >= 0
            ? OpenAIAnswerError.Read(data)
            : null;
    }

    private void ThrowWhenFailed()
    {
        if (_failure is not null)
        {
            throw _failure;
        }
    }
}
