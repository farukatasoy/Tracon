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

    private TraconTestHost(WebApplication app, HttpClient client, string prefix)
    {
        _app = app;
        _prefix = prefix;
        Client = client;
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

        var client = app.GetTestClient();

        return new TraconTestHost(app, client, '/' + options.Prefix.Trim('/'));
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

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    private sealed record RunAcceptedFrame(Guid RunId, string? SessionId);
}
