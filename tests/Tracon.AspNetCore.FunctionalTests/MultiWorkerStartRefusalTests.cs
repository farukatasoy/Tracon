using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Functional proof across two independent host instances sharing one store:
/// a continuation job and an approval-resume job whose pre-created run row was cancelled before the worker
/// starts them both refuse to invoke the model.
/// </summary>
public sealed class MultiWorkerStartRefusalTests
{
    private const string AgentName = "multi-worker-agent";

    [Fact]
    public async Task Continuation_and_approval_resume_jobs_do_not_call_the_model_when_their_run_was_cancelled_on_another_host()
    {
        var sharedRuns = new InMemoryRunStore();
        var sharedInputs = new InMemoryRunInputStore();
        var sharedSessions = new InMemorySessionStore();
        var sharedJobs = new InMemoryJobStore();
        var sharedDefinitions = new InMemoryAgentDefinitionStore();
        var modelCalls = 0;

        var countingProvider = new CountingModelProvider("multi-worker-provider", () => Interlocked.Increment(ref modelCalls));

        void ConfigureShared(ITraconBuilder builder)
        {
            builder.AddModelProvider(countingProvider);
        }

        void ConfigureServices(IServiceCollection services)
        {
            services.Replace(ServiceDescriptor.Singleton<IRunStore>(sharedRuns));
            services.Replace(ServiceDescriptor.Singleton<IRunInputStore>(sharedInputs));
            services.Replace(ServiceDescriptor.Singleton<ISessionStore>(sharedSessions));
            services.Replace(ServiceDescriptor.Singleton<IJobStore>(sharedJobs));
            services.Replace(ServiceDescriptor.Singleton<IAgentDefinitionStore>(sharedDefinitions));
        }

        await using var hostA = await TraconTestHost.StartAsync(ConfigureShared, configureServices: ConfigureServices);
        await using var hostB = await TraconTestHost.StartAsync(ConfigureShared, configureServices: ConfigureServices);

        var token = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;

        await sharedDefinitions.SaveAsync(new AgentDefinition
        {
            Name = AgentName,
            Instructions = "Reply briefly.",
            Model = new ModelBinding { Provider = "multi-worker-provider", Model = "m" },
        }, token);

        // 1. Continuation job: host A opens a cancelled run row and a source interrupted run; host B runs the continuation handler.
        var sourceRunId = Guid.CreateVersion7();
        var continuationRunId = Guid.CreateVersion7();
        const string contSessionId = "s-cont";
        await sharedSessions.SaveAsync(new SessionRecord
        {
            Id = contSessionId,
            AgentName = AgentName,
            TenantId = "default",
            State = JsonDocument.Parse("{}").RootElement.Clone(),
            CreatedAt = now,
            UpdatedAt = now,
        }, token);
        await sharedRuns.StartRunAsync(new RunStartInfo { RunId = sourceRunId, AgentName = AgentName, SessionId = contSessionId, StartedAt = now, TenantId = "default" }, token);
        await sharedRuns.CompleteRunAsync(new RunCompletion { RunId = sourceRunId, Status = RunStatus.Failed, CompletedAt = now }, token);
        await sharedInputs.SaveAsync(new RunInputRecord
        {
            RunId = sourceRunId,
            TenantId = "default",
            Messages = [new ChatMessage(ChatRole.User, "resume me")],
            CreatedAt = now,
        }, token);

        await sharedRuns.StartRunAsync(new RunStartInfo { RunId = continuationRunId, AgentName = AgentName, StartedAt = now, TenantId = "default", Status = RunStatus.Queued }, token);
        await sharedRuns.CompleteRunAsync(new RunCompletion { RunId = continuationRunId, Status = RunStatus.Canceled, CompletedAt = now }, token);

        var contPayload = JsonSerializer.SerializeToElement(new
        {
            sourceRunId,
            continuationRunId,
            agentName = AgentName,
            sessionId = contSessionId,
            agentVersion = (int?)null,
        });

        var contHandler = ActivatorUtilities.CreateInstance<RunContinuationJobHandler>(hostB.Services);
        await contHandler.ExecuteAsync(CreateJobContext(JobHandlerKeys.RunContinuation, contPayload, now), token);

        // 2. Approval-resume job: host A marks the resume run cancelled; host B runs the approval-resume handler.
        var approvalSourceRunId = Guid.CreateVersion7();
        var approvalResumeRunId = Guid.CreateVersion7();
        await sharedRuns.StartRunAsync(new RunStartInfo { RunId = approvalSourceRunId, AgentName = AgentName, StartedAt = now, TenantId = "default" }, token);
        await sharedRuns.CompleteRunAsync(new RunCompletion { RunId = approvalSourceRunId, Status = RunStatus.Canceled, CompletedAt = now }, token);
        await sharedRuns.StartRunAsync(new RunStartInfo { RunId = approvalResumeRunId, AgentName = AgentName, StartedAt = now, TenantId = "default", Status = RunStatus.Queued }, token);
        await sharedRuns.CompleteRunAsync(new RunCompletion { RunId = approvalResumeRunId, Status = RunStatus.Canceled, CompletedAt = now }, token);

        var approvalPayload = JsonSerializer.SerializeToElement(new
        {
            runId = approvalResumeRunId,
            sourceRunId = approvalSourceRunId,
            approvalId = Guid.CreateVersion7(),
            agentName = AgentName,
            sessionId = "s-cancelled",
            requestId = "req-1",
            approved = true,
            reason = (string?)null,
        });

        var approvalHandler = ActivatorUtilities.CreateInstance<ApprovalResumeJobHandler>(hostB.Services);
        await approvalHandler.ExecuteAsync(CreateJobContext(JobHandlerKeys.ApprovalResume, approvalPayload, now), token);

        Volatile.Read(ref modelCalls).ShouldBe(0, "neither handler may invoke the model when the run was already cancelled");
        (await sharedRuns.GetRunAsync(continuationRunId, token))!.Status.ShouldBe(RunStatus.Canceled);
        (await sharedRuns.GetRunAsync(approvalResumeRunId, token))!.Status.ShouldBe(RunStatus.Canceled);
    }

    private static JobContext CreateJobContext(string handlerKey, JsonElement payload, DateTimeOffset now)
        => new()
        {
            Job = new JobRecord
            {
                Id = Guid.CreateVersion7(),
                HandlerKey = handlerKey,
                TargetName = AgentName,
                TenantId = "default",
                Status = JobStatus.Running,
                Payload = payload,
                ScheduledFor = now,
                CreatedAt = now,
                Attempt = 1,
                MaxAttempts = 1,
            },
            MaxAttempts = 1,
            Items = [],
            ReportItemAsync = static (_, _) => ValueTask.CompletedTask,
            IsCancelledAsync = static _ => ValueTask.FromResult(false),
        };

    private sealed class CountingModelProvider(string name, Action onCall) : IModelProvider
    {
        public string Name { get; } = name;

        public IReadOnlyList<ModelDescriptor> Models { get; } = [new ModelDescriptor { Name = "m" }];

        public IChatClient CreateChatClient(ModelBinding binding) => new CountingChatClient(onCall);

        private sealed class CountingChatClient(Action onCall) : IChatClient
        {
            public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            {
                onCall();
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
            }

            public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
            {
                onCall();
                await Task.CompletedTask;
                yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
            }

            public object? GetService(Type serviceType, object? serviceKey = null) => null;

            public void Dispose()
            {
            }
        }
    }
}
