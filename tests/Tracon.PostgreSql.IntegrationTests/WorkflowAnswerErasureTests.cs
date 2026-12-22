using Microsoft.Agents.AI.Workflows;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Tracon.PostgreSql.IntegrationTests.Infrastructure;

namespace Tracon.PostgreSql.IntegrationTests;

/// <summary>
/// A queued answer whose run was erased before it reached the workflow starts it again on PostgreSQL: the record stays
/// (it hangs from the waiting run), the run and its job are gone, and no run continues it.
/// </summary>
/// <param name="schema">The schema shared by the tests of this class.</param>
public sealed class WorkflowAnswerErasureTests(PostgresSchemaFixture schema) : IClassFixture<PostgresSchemaFixture>
{
    private const string Flow = "single-gate";

    [Fact]
    public async Task An_answer_whose_run_was_erased_before_it_reached_the_workflow_is_queued_again()
    {
        await schema.ResetAsync();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddTracon()
            .UsePostgreSql(options =>
            {
                options.ConnectionString = schema.Context.Options.ConnectionString;
                options.SchemaName = schema.Context.SchemaName;
                options.AutoApplyMigrations = false;
            })
            .UseWorkflows()
            .AddWorkflow(Flow, static _ => Approval(), static options => options.ResponseMode = WorkflowResponseMode.SingleAnswer);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var runner = provider.GetRequiredService<IWorkflowRunner>();
        var queue = scope.ServiceProvider.GetRequiredService<IWorkflowRunQueue>();
        var runs = provider.GetRequiredService<IRunStore>();
        Guid source = default;

        await foreach (var runEvent in runner.RunStreamingAsync(new WorkflowRunRequest { WorkflowName = Flow, Message = "Episode 12" }))
        {
            source = runEvent.RunId;
        }

        (await runs.GetRunAsync(source)).ShouldNotBeNull().Status.ShouldBe(RunStatus.AwaitingInput);
        var requestId = (await runner.ListPendingRequestsAsync(source)).ShouldHaveSingleItem().RequestId;
        var answer = new WorkflowEnqueueRespondRequest { RunId = source, RequestId = requestId, Approved = true };
        var head = (await queue.EnqueueRespondAsync(answer)).RunId;

        // The queued run is cancelled before any worker takes it, then erased with its subject.
        await scope.ServiceProvider.GetRequiredService<IRunCancellationService>().CancelAsync(head);
        var tenant = provider.GetRequiredService<ITenantContext>().TenantId;
        await scope.ServiceProvider.GetRequiredService<IDataSubjectStore>()
            .EraseAsync(tenant, new DataSubjectScope { SessionIds = [], RunIds = [head], ConversationIds = [] }, static (_, _) => ValueTask.CompletedTask);
        (await runs.GetRunAsync(head)).ShouldBeNull();

        var again = (await queue.EnqueueRespondAsync(answer)).RunId;

        again.ShouldNotBe(head);
        (await runs.GetRunAsync(again)).ShouldNotBeNull().Status.ShouldBe(RunStatus.Queued);
        var records = await provider.GetRequiredService<IWorkflowResponseStore>().ListBySourceRunAsync(source);
        records.Single(record => record.ResponseRunId == head).Status.ShouldBe(WorkflowResponseStatus.Abandoned);
        records.Single(record => record.ResponseRunId == again).Status.ShouldBe(WorkflowResponseStatus.Accepted);
    }

    private static Workflow Approval()
    {
        var port = RequestPort.Create<string, bool>("answer-port").BindAsExecutor(allowWrappedRequests: false);
        var start = ExecutorBindingExtensions.BindAsExecutor<List<ChatMessage>, string>(
            static messages => $"Approve: {messages.LastOrDefault()?.Text ?? string.Empty}",
            id: "start");
        var finish = ExecutorBindingExtensions.BindAsExecutor<bool, string>(
            static approved => approved ? "approved" : "rejected",
            id: "end");

        return new WorkflowBuilder(start)
            .AddEdge(start, port)
            .AddEdge(port, finish)
            .WithOutputFrom(finish)
            .WithName(Flow)
            .Build();
    }
}
