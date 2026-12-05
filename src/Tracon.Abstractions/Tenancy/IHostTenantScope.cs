namespace Tracon;

/// <summary>
/// Opens your application's own tenant scope around work Tracon does for a tenant your request middleware did not open:
/// a job that Tracon's job worker runs, a management request a platform operator sends to another tenant, and work that
/// outlives the request that started it (a streamed A2A turn, an MCP tool call, a live voice delegation).
/// </summary>
/// <remarks>
/// <para>
/// A queued or scheduled run starts on Tracon's job worker, with no request. The worker opens
/// <see cref="AmbientTenantScope"/> for the job's tenant, so Tracon's own code reads the right tenant. The scope of the
/// framework your application uses for its own tenant-filtered data (the current tenant of a multi-tenant framework, a
/// <c>AsyncLocal</c> of your own) does not change: a tool that reads that data sees no tenant, and reads the rows that
/// belong to none. Without this interface, each tool opens the framework's scope itself from
/// <c>TraconRunContext.Current.TenantId</c>. With it registered, the worker opens it once, around the whole job.
/// </para>
/// <para>
/// The worker calls <see cref="Begin"/> for the job's tenant after it opens its own scope and before it creates the
/// container scope the job runs in, and disposes the result when the job ends, whatever way it ends. Everything the
/// job runs sees it: the handler, the agent's tools and decorators, and the sub-agents it calls.
/// </para>
/// <para>
/// The management API calls it too. A request that names another tenant in the <c>X-Tracon-Target-Tenant</c> header
/// (<c>TraconEndpointOptions.CrossTenantAccess</c>) runs in that tenant: Tracon opens <see cref="AmbientTenantScope"/>
/// for it, then calls <see cref="Begin"/> with the same tenant, in the endpoint filter's body and again around a
/// streamed result, and disposes the scope when the request ends. Only then is your <see cref="ITenantContext"/> asked
/// whether it answers the target, as on the job worker, so a tenant context that reads your framework's own scope
/// works; one that answers neither scope refuses the request with <c>403</c>. Your framework's scope otherwise stays the caller's
/// own, so a run that a platform operator starts in another tenant would run your run gate, tools and sinks in the
/// operator's tenant. An application that binds its own <see cref="ITenantContext"/> and registers no implementation
/// therefore cannot make changes in another tenant: in <c>ReadWrite</c> mode such a request is refused with <c>403</c>;
/// reads, which touch only Tracon's stores, go on.
/// </para>
/// <para>
/// <strong>Your permission checks inside the scope look in the target tenant.</strong> Tracon decides the caller's own
/// rights (its platform authority, the session management view) before the scope opens, in the caller's tenant. Your
/// code that runs inside it — a run authorization handler, a tool, a sink — does not get that: when your framework keeps
/// permission grants per tenant, a host operator's host-level grant is not found there. Ask such a question in the
/// caller's own tenant (switch back for that check), or decide it by a claim.
/// </para>
/// <para>
/// Three paths run a tool after their request has returned, and Tracon calls it on each, in the body that starts the
/// work: a streamed A2A turn that outlives the caller (around the response; the scope is disposed when the response
/// ends, and the rest of a turn the caller left carries only the value <see cref="Begin"/> wrote), an MCP tool call (around the agent's run; a
/// task-mode call runs on a background task with no request), and each delegated run of a live voice session (around the
/// run; the session outlives the request that created it). On the first two it is called for every call, so it is also
/// called inside the scope your request middleware already opened for the same tenant: <see cref="Begin"/> may be
/// called again for the tenant that is already current, and disposing the inner scope must leave the outer one current.
/// A run that a request starts for the caller's own tenant otherwise runs inside your framework's own scope, which your
/// request middleware opened.
/// </para>
///
/// <para><strong>Lifetime and threading</strong></para>
/// <para>
/// An implementation is a <strong>singleton</strong>, resolved once when the worker starts, once per cross-tenant
/// request, A2A request and MCP tool call, and once when live voice is set up, and it is called
/// <strong>concurrently</strong>: two jobs or two requests of two tenants can begin at the same
/// moment. It must not capture a scoped service. <see cref="Begin"/> is synchronous on purpose. It runs in the caller's
/// own method body, so a value it writes to an <c>AsyncLocal</c> reaches the job or the endpoint; an asynchronous method
/// would lose the value on its way back. It runs on a pool thread of the job's own flow, not on the loop that leases
/// jobs, so a call that waits holds the slot of this job and delays no other. A scope bound to the request's
/// <c>HttpContext</c> is not one this interface can open: the job worker has no request.
/// </para>
///
/// <para><strong>Tenant mode</strong></para>
/// <para>
/// The tenant is the argument, not the ambient tenant: <see cref="Begin"/> is called inside Tracon's ambient tenant
/// scope, which already holds the same value, and the implementation maps the identifier to its own key. The identifier
/// is the canonical form (<see cref="AmbientTenantScope.Normalize"/>): lower case, never empty.
/// </para>
///
/// <para><strong>Failures and delivery</strong></para>
/// <para>
/// A <see cref="Begin"/> that throws fails the job before it runs, with <see cref="JobErrorCodes.HostTenantScopeFailed"/>,
/// and the job is not retried: an application that does not know the tenant will not know it on the next attempt either.
/// On a cross-tenant request it answers <c>500</c>, before the endpoint runs or, for the second call around a streamed
/// result, before anything is written; the exception is logged, never returned. A <see cref="IDisposable.Dispose"/> that
/// throws is logged there too and changes nothing about the answer. On a streamed A2A turn it answers <c>500</c> before
/// the turn starts; on an MCP tool call the call returns an error result and the agent does not run; on a live voice
/// delegation that delegation fails and the session goes on. The exception is logged on each, never returned.
/// A run that was queued for the job keeps the status it was queued with; the failed job is the record.
/// A <see cref="IDisposable.Dispose"/> that throws is logged and changes nothing about the job's result. No delivery
/// guarantee applies to the scope itself: it is opened for each attempt of a job, so a job that is leased again opens it again.
/// </para>
/// <para>
/// Register it with <c>services.AddSingleton&lt;IHostTenantScope, YourTenantScope&gt;()</c>; there is no default, and
/// without a registration nothing is called.
/// </para>
/// <example>
/// <code>
/// public sealed class AcmeTenantScope(Func&lt;string, IDisposable&gt; changeCurrentTenant) : IHostTenantScope
/// {
///     // The framework's own call, here a delegate, opens its scope for the tenant of the job.
///     public IDisposable? Begin(string tenantId) =&gt; changeCurrentTenant(tenantId);
/// }
/// </code>
/// </example>
/// </remarks>
public interface IHostTenantScope
{
    /// <summary>Opens the host's tenant scope for a job or a cross-tenant request of <paramref name="tenantId"/>.</summary>
    /// <param name="tenantId">The tenant of the job or the request, in the canonical form of <see cref="AmbientTenantScope.Normalize"/>.</param>
    /// <returns>
    /// The scope to dispose when the job or the request ends, or <see langword="null"/> when there is no scope to open for this tenant.
    /// </returns>
    /// <exception cref="Exception">
    /// Any exception fails the job before it runs (<see cref="JobErrorCodes.HostTenantScopeFailed"/>), or answers a
    /// cross-tenant request with <c>500</c> before its endpoint runs.
    /// </exception>
    IDisposable? Begin(string tenantId);
}
