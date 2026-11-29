using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Tracon.AspNetCore.FunctionalTests.Infrastructure;

namespace Tracon.AspNetCore.FunctionalTests;

/// <summary>
/// Every service that closes a run from outside its runner and takes the closer as an optional constructor parameter is given
/// the container's closer, the one that reaches the registered sinks.
/// </summary>
/// <remarks>
/// A hand-built service falls back to a closer that writes the store alone, so a registration that forgot the parameter would
/// compile, pass every test of the service and leave the sinks silent. The container builds each of these types the way it
/// builds a registered one; the field the closer is kept in must be the container's own instance.
/// </remarks>
public sealed class RunClosureWiringTests
{
    [Theory]
    [InlineData(typeof(ApprovalExpirationService))]
    [InlineData(typeof(RunReconciliationService))]
    [InlineData(typeof(AgentRunJobHandler))]
    [InlineData(typeof(ApprovalResumeJobHandler))]
    [InlineData(typeof(RunContinuationJobHandler))]
    [InlineData(typeof(AgentBatchJobHandler))]
    [InlineData(typeof(EvalJobHandler))]
    public async Task A_service_that_closes_a_run_holds_the_closer_of_the_container(Type serviceType)
    {
        await using var host = await TraconTestHost.StartAsync();

        var built = ActivatorUtilities.CreateInstance(host.Services, serviceType);

        try
        {
            var field = serviceType.GetField("_closure", BindingFlags.Instance | BindingFlags.NonPublic)
                .ShouldNotBeNull($"{serviceType.Name} keeps the closer it closes runs with in '_closure'");

            field.GetValue(built).ShouldBeSameAs(host.Services.GetRequiredService<RunClosure>());
        }
        finally
        {
            (built as IDisposable)?.Dispose();
        }
    }
}
