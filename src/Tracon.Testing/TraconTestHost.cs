using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tracon.Testing.Internal;

namespace Tracon.Testing;

/// <summary>In-memory Tracon host.</summary>
/// <remarks>
/// <para>
/// Built on <c>WebApplication.CreateSlimBuilder()</c> + <c>UseTestServer()</c>;
/// <c>Microsoft.AspNetCore.Mvc.Testing</c>'s <c>WebApplicationFactory&lt;T&gt;</c>
/// is NOT used, because it requires an entry-point assembly and locks the
/// consumer into a hosting model. In-memory stores are a first-class
/// implementation, so the host needs no database.
/// </para>
/// <para>
/// <c>AIFunctionArguments.Services</c> is empty in the MAF pipeline: a
/// dependency your own tool needs is <strong>not resolved from DI</strong>. Take
/// the dependency in the tool's CONSTRUCTOR and register it through a factory
/// with <c>tracon.AddTool(provider =&gt; new MyTool(provider))</c>. A dependency that must be
/// fresh for every call goes through <c>AddScopedTool</c>, or through an instance method marked
/// <c>[TraconTool]</c>: both open a scope of their own for each call.
/// </para>
/// </remarks>
public sealed class TraconTestHost : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly WebApplication _app;
    private readonly string _prefix;
    private readonly StoppedHostGuard _guard;

    private TraconTestHost(WebApplication app, StoppedHostGuard guard, string prefix)
    {
        _app = app;
        _prefix = prefix;
        _guard = guard;
        Client = new HttpClient(guard) { BaseAddress = app.GetTestServer().BaseAddress };
    }

    /// <summary>HTTP client bound to the host.</summary>
    public HttpClient Client { get; }

    /// <summary>The host's service provider.</summary>
    public IServiceProvider Services => _app.Services;

    /// <summary>Builds and starts a host.</summary>
    /// <param name="configure">Changes the host settings.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The running host.</returns>
    public static async ValueTask<TraconTestHost> StartAsync(
        Action<TraconTestHostOptions>? configure = null,
        CancellationToken cancellationToken = default)
    {
        var options = new TraconTestHostOptions();
        configure?.Invoke(options);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        options.ConfigureServices?.Invoke(builder.Services);

        var tracon = builder.Services.AddTracon();
        tracon.AddModelProvider(options.ModelProvider);
        options.ConfigureTracon?.Invoke(tracon);

        var app = builder.Build();

        app.MapTracon(options.Prefix, options.ConfigureEndpoints);

        await app.StartAsync(cancellationToken).ConfigureAwait(false);

        // The client goes through a guard that refuses a request once the host has stopped: the test server would still
        // answer it, though a stopped deployment answers nothing, and a test that went on sending would pass for the wrong
        // reason.
        var guard = new StoppedHostGuard(app.GetTestServer().CreateHandler());

        return new TraconTestHost(app, guard, '/' + options.Prefix.Trim('/'));
    }

    /// <summary>
    /// Runs an agent, drains the stream to completion, and returns its record.
    /// </summary>
    /// <param name="agentName">The name of the agent to run.</param>
    /// <param name="message">The user message.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>An object for building assertions on the run.</returns>
    /// <exception cref="TraconAssertionException">
    /// The run was not accepted, or its record was not found in the store.
    /// </exception>
    public async ValueTask<RunAssertions> RunAsync(
        string agentName,
        string message,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentName);

        using var response = await Client
            .PostAsJsonAsync($"{_prefix}/api/agents/{Uri.EscapeDataString(agentName)}/run", new { message }, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            throw new TraconAssertionException(
                $"Failed to run '{agentName}'. Expected a successful status code, found '{(int)response.StatusCode}': {body}");
        }

        Guid? runId = null;

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        await using (stream.ConfigureAwait(false))
        {
            await foreach (var frame in SseReader.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(frame.Event, "run", StringComparison.Ordinal))
                {
                    runId = JsonSerializer.Deserialize<RunAcceptedFrame>(frame.Data, JsonOptions)?.RunId;
                }
            }
        }

        if (runId is not { } id)
        {
            throw new TraconAssertionException(
                $"Running '{agentName}' did not return a 'run' frame; the run ID could not be resolved.");
        }

        var runs = Services.GetRequiredService<IRunStore>();

        var record = await runs.GetRunAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new TraconAssertionException($"No run record with ID '{id}' was found in the store.");

        var events = new List<RunEvent>();

        await foreach (var runEvent in runs.ReadEventsAsync(id, cancellationToken: cancellationToken).ConfigureAwait(false))
        {
            events.Add(runEvent);
        }

        var invocations = await runs.ListToolInvocationsAsync(id, cancellationToken).ConfigureAwait(false);

        return new RunAssertions(record, events, invocations);
    }

    /// <summary>
    /// Stops the host the way a deployment stops a process (<c>SIGTERM</c>), and keeps its services readable.
    /// </summary>
    /// <param name="cancellationToken">Ends the graceful stop early, as a host's shutdown timeout does.</param>
    /// <returns>A task that completes when the host has stopped.</returns>
    /// <remarks>
    /// <para>
    /// The hosted services stop in order: the job worker sees its stopping token, as it does on a real shutdown, and
    /// closes the work it was running with the reason a stop gives. A queued workflow run that a stop cuts off closes
    /// <c>Canceled</c> with the error type <c>interrupted</c> and no cancellation request; that is the record a run event
    /// sink or a test reads to tell a stopped host from a cancel somebody asked for. No other path produces it: a job
    /// handler called directly, with a <c>JobContext</c> of the test's own, runs without the worker's stop signals.
    /// </para>
    /// <para>
    /// After the stop, <see cref="Services"/> still answers (the in-memory stores keep what was written), and
    /// <see cref="Client"/> no longer reaches the endpoints. <see cref="DisposeAsync"/> releases everything.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// public static class StoppedHostReads
    /// {
    ///     // run.Status == RunStatus.Canceled, run.Error?.Type == TraconErrorTypes.Interrupted, run.CancelRequestedAt == null
    ///     public static async Task&lt;RunRecord?&gt; ReadAfterStopAsync(TraconTestHost host, Guid runId)
    ///     {
    ///         await host.StopAsync();
    ///
    ///         return await host.Services.GetRequiredService&lt;IRunStore&gt;().GetRunAsync(runId);
    ///     }
    /// }
    /// </code>
    /// </example>
    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        _guard.Stop();

        return _app.StopAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    private sealed record RunAcceptedFrame(Guid RunId, string? SessionId);

    /// <summary>Passes requests to the test server until the host stops, and refuses them after.</summary>
    private sealed class StoppedHostGuard(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private volatile bool _stopped;

        public void Stop() => _stopped = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => _stopped
                ? throw new InvalidOperationException("The test host has stopped; its endpoints no longer answer.")
                : base.SendAsync(request, cancellationToken);
    }
}
