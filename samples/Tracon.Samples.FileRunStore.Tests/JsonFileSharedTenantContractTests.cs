using Tracon.Samples.FileRunStore;
using Tracon.Testing.Contracts.Storage;

namespace Tracon.Samples.FileRunStore.Tests;

/// <summary>
/// The storage one test class shares: one directory and one tenant context, built once for the class.
/// </summary>
/// <remarks>
/// A store set up once per class (one database schema per class, for example) captures ONE
/// <see cref="ITenantContext"/> object. The fixture owns that object, so the contract can switch the
/// tenant on it between calls.
/// </remarks>
public sealed class SharedFileStoreFixture : IDisposable
{
    /// <summary>Gets the tenant context every store of the class reads.</summary>
    public MutableTenantContext Tenant { get; } = new MutableTenantContext("tenant-a");

    /// <summary>Gets the directory every store of the class writes into.</summary>
    public string Directory { get; } = System.IO.Directory.CreateTempSubdirectory("tracon-file-run-store-").FullName;

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a lingering handle on a slow CI filesystem must
            // not fail the test that already passed or failed on its own merits.
        }
    }
}

/// <summary>
/// Runs every <see cref="NonTokenUsageContract"/> scenario against <see cref="JsonFileRunStore"/> built over the
/// tenant context of a class fixture, the shape a store with per-class setup takes.
/// </summary>
/// <remarks>
/// <see cref="TenantIsolationContract{TStore}.UseAmbientTenant"/> attaches the contract to the fixture's context
/// and resets it to the first tenant, so a tenant a previous test of the class left behind never leaks in.
/// </remarks>
public sealed class JsonFileSharedTenantContractTests(SharedFileStoreFixture fixture)
    : NonTokenUsageContract, IClassFixture<SharedFileStoreFixture>
{
    /// <inheritdoc />
    protected override ValueTask<IRunStore> CreateStoreAsync()
    {
        UseAmbientTenant(fixture.Tenant);

        return ValueTask.FromResult<IRunStore>(new JsonFileRunStore(
            Path.Combine(fixture.Directory, $"{Guid.NewGuid():N}.json"),
            tenantContext: fixture.Tenant));
    }
}
