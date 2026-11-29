using System.Net;
using Tracon.AGUI.FunctionalTests.Infrastructure;

namespace Tracon.AGUI.FunctionalTests;

/// <summary>
/// The AG-UI endpoint runs in the caller's own tenant and refuses the target tenant header that the management API
/// honours, even while cross-tenant access is on: ignoring the header would run the chat in a tenant the client did not
/// ask for.
/// </summary>
public sealed class AGUITargetTenantTests
{
    [Fact]
    public async Task A_target_tenant_header_naming_another_tenant_is_refused()
    {
        await using var host = await AGUITestHost.StartAsync(
            configureTracon: static builder =>
            {
                TestAgents.AddEcho(builder);
                builder.UseTenancy(static options =>
                {
                    options.Enabled = true;
                    options.AllowHeaderResolution = true;
                });
            },
            configureEndpoints: static options => options.CrossTenantAccess = CrossTenantAccessMode.ReadWrite);

        var refused = await host.RunAsync(
            TestAgents.Echo,
            AGUIInputs.User("t-target", "hello"),
            static request => request.Headers.Add(TraconEndpointOptions.TargetTenantHeaderName, "globex"));

        refused.Status.ShouldBe(HttpStatusCode.Forbidden, refused.Body);
        refused.Body.ShouldNotContain("Echo: hello");

        var own = await host.RunAsync(
            TestAgents.Echo,
            AGUIInputs.User("t-own", "hello"),
            static request => request.Headers.Add(TraconEndpointOptions.TargetTenantHeaderName, "default"));

        own.Status.ShouldBe(HttpStatusCode.OK, own.Body);
        own.Text.ShouldBe("Echo: hello");
    }
}
