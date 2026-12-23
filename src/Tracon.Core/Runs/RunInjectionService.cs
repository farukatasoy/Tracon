using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Tracon;

/// <summary>
/// Default implementation of <see cref="IRunInjectionService"/>.
/// </summary>
internal sealed class RunInjectionService(
    IRunStore runs,
    AgentDefinitionLookup definitions,
    IRunInjectionStore injections,
    ITenantContext tenants,
    IRunAttributionContext? attribution = null,
    TimeProvider? timeProvider = null,
    RunCancellationAudit? audit = null,
    ILoggerFactory? loggers = null) : IRunInjectionService
{
    /// <summary>The audit action written for every accepted injection.</summary>
    public const string AuditAction = "run.inject";

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly ILogger _logger = loggers?.CreateLogger("Tracon.RunEndpoints")
        ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    /// <inheritdoc />
    public async ValueTask<RunInjectionResult> InjectAsync(
        Guid runId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (runId == Guid.Empty)
        {
            throw new ArgumentException("The run id must not be empty.", nameof(runId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        if (text.Length > RunInjection.MaxTextLength)
        {
            throw new ArgumentException(
                $"The injected text exceeds the maximum length of {RunInjection.MaxTextLength} characters.",
                nameof(text));
        }

        var run = await runs.GetRunAsync(runId, cancellationToken).ConfigureAwait(false);

        if (run is null || !string.Equals(run.TenantId, tenants.TenantId, StringComparison.Ordinal))
        {
            return new RunInjectionResult { Outcome = RunInjectionOutcome.NotFound };
        }

        if (run.Status is not (RunStatus.Queued or RunStatus.Running))
        {
            return new RunInjectionResult { Outcome = RunInjectionOutcome.NotRunning };
        }

        if (run.Kind != RunKind.Agent)
        {
            return new RunInjectionResult { Outcome = RunInjectionOutcome.NotEnabled };
        }

        var found = await definitions.FindAsync(run.AgentName, run.AgentVersion, cancellationToken).ConfigureAwait(false);

        // A source that could not be read is not an agent that refuses injection.
        found.ThrowIfSourceFailed();

        if (found.Definition is null && run.AgentVersion is not null && found.Origin == AgentDefinitionOrigin.Code)
        {
            found = await definitions.FindAsync(run.AgentName, version: null, cancellationToken).ConfigureAwait(false);
            found.ThrowIfSourceFailed();
        }

        if (found.Definition is not { AllowMessageInjection: true })
        {
            return new RunInjectionResult { Outcome = RunInjectionOutcome.NotEnabled };
        }

        var userId = RunAttributionReader.Read(attribution).UserId;
        var injection = new RunInjection
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            TenantId = tenants.TenantId,
            Text = text,
            UserId = userId,
            CreatedAt = _clock.GetUtcNow(),
        };

        var accepted = await injections.EnqueueAsync(injection, cancellationToken).ConfigureAwait(false);

        if (!accepted)
        {
            return new RunInjectionResult { Outcome = RunInjectionOutcome.QueueFull };
        }

        if (audit is not null)
        {
            await WriteAuditAsync(injection, cancellationToken).ConfigureAwait(false);
        }

        return new RunInjectionResult { Outcome = RunInjectionOutcome.Accepted, Injection = injection };
    }

    private async ValueTask WriteAuditAsync(RunInjection injection, CancellationToken cancellationToken)
    {
        try
        {
            await AuditRecorder.WriteAsync(
                audit!.Log,
                audit.Actors,
                _logger,
                audit.Metrics,
                injection.TenantId,
                action: AuditAction,
                entity: $"run:{injection.RunId}",
                before: null,
                after: AuditMetadataJson(injection),
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (OperationCancellation.IsFailure(ex, cancellationToken))
        {
            _logger.LogWarning(
                ex,
                "Run {RunId} injection {InjectionId} was queued, but its audit entry was not written.",
                injection.RunId,
                injection.Id);
        }
    }

    /// <summary>Writes <c>{"injectionId":"...","userId":"..."}</c> without the message text.</summary>
    private static string AuditMetadataJson(RunInjection injection)
    {
        var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("injectionId", injection.Id);

            if (injection.UserId is not null)
            {
                writer.WriteString("userId", injection.UserId);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
