using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Tracon.ProviderCore.Tests;

/// <summary>
/// A one-request HTTP/1.1 server on a loopback port. It records the request
/// line and headers, then writes a canned response - or never answers, to
/// drive a timeout. <see cref="RespondToEvery"/> keeps answering, one connection
/// per request, and counts them: what a client that sends a call again does.
/// </summary>
/// <remarks>
/// Linked into the four provider test projects. A real socket, not
/// a fake <see cref="HttpMessageHandler"/>: the provider health checks own
/// their <see cref="HttpClient"/>, so the only seam is the network.
/// </remarks>
internal sealed class StubHttpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _serve;
    private readonly TaskCompletionSource<string> _request = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<string> _body = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> _bodies = [];
    private int _requests;

    private StubHttpServer(int statusCode, string reason, string? body, bool repeat = false)
    {
        _listener.Start();
        BaseAddress = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
        _serve = ServeAsync(statusCode, reason, body, repeat);
    }

    /// <summary>The server's base address, with a trailing slash.</summary>
    public Uri BaseAddress { get; }

    /// <summary>Starts a server that answers with <paramref name="statusCode"/> and a JSON body.</summary>
    public static StubHttpServer Respond(int statusCode, string reason, string body) => new(statusCode, reason, body);

    /// <summary>Starts a server that answers every request, one after the other, with the same status and JSON body.</summary>
    public static StubHttpServer RespondToEvery(int statusCode, string reason, string body) => new(statusCode, reason, body, repeat: true);

    /// <summary>Starts a server that reads the request and never answers.</summary>
    public static StubHttpServer NeverRespond() => new(0, string.Empty, body: null);

    /// <summary>The raw request head (request line + headers) the server received.</summary>
    public Task<string> RequestHead => _request.Task;

    /// <summary>
    /// The request body the server received, read up to its <c>Content-Length</c>
    /// (UTF-8). Empty when the request carried none.
    /// </summary>
    public Task<string> RequestBody => _body.Task;

    /// <summary>How many requests the server has read so far.</summary>
    public int Requests => Volatile.Read(ref _requests);

    /// <summary>The body of every request the server has read, in the order they arrived.</summary>
    public IReadOnlyList<string> RequestBodies
    {
        get
        {
            lock (_bodies)
            {
                return [.. _bodies];
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();

        try
        {
            await _serve;
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException or IOException or InvalidOperationException)
        {
            // The listener was stopped while the server waited; that is the normal end. A server that answers every
            // request can also be between two requests when the listener stops: its next accept then finds the
            // listener no longer listening and throws InvalidOperationException, which is the same end.
        }

        _stop.Dispose();
    }

    private async Task ServeAsync(int statusCode, string reason, string? body, bool repeat)
    {
        do
        {
            using var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            await using var stream = client.GetStream();

            var (head, requestBody) = await ReadRequestAsync(stream, _stop.Token);

            lock (_bodies)
            {
                _bodies.Add(requestBody);
            }

            Interlocked.Increment(ref _requests);
            _request.TrySetResult(head);
            _body.TrySetResult(requestBody);

            if (body is null)
            {
                // Hold the connection open until the test ends.
                await Task.Delay(Timeout.Infinite, _stop.Token); // delay: simulated
                return;
            }

            var payload = Encoding.UTF8.GetBytes(body);
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {statusCode} {reason}\r\n" +
                "Content-Type: application/json\r\n" +
                $"Content-Length: {payload.Length}\r\n" +
                "Connection: close\r\n\r\n");

            await stream.WriteAsync(header, _stop.Token);
            await stream.WriteAsync(payload, _stop.Token);
            await stream.FlushAsync(_stop.Token);
        }
        while (repeat);
    }

    private static async Task<(string Head, string Body)> ReadRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var received = new MemoryStream();
        var headEnd = -1;

        while (headEnd < 0)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);

            if (read == 0)
            {
                return (Encoding.ASCII.GetString(received.ToArray()), string.Empty);
            }

            received.Write(buffer, 0, read);
            headEnd = IndexOfHeadEnd(received.GetBuffer(), (int)received.Length);
        }

        var all = received.ToArray();
        var head = Encoding.ASCII.GetString(all, 0, headEnd + 4);
        var contentLength = ContentLength(head);

        using var body = new MemoryStream();
        body.Write(all, headEnd + 4, all.Length - headEnd - 4);

        while (body.Length < contentLength)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);

            if (read == 0)
            {
                break;
            }

            body.Write(buffer, 0, read);
        }

        return (head, Encoding.UTF8.GetString(body.ToArray()));
    }

    private static int IndexOfHeadEnd(byte[] bytes, int length)
    {
        for (var index = 0; index + 3 < length; index++)
        {
            if (bytes[index] == '\r' && bytes[index + 1] == '\n' && bytes[index + 2] == '\r' && bytes[index + 3] == '\n')
            {
                return index;
            }
        }

        return -1;
    }

    private static int ContentLength(string head)
    {
        foreach (var line in head.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture, out var length))
            {
                return length;
            }
        }

        return 0;
    }
}
